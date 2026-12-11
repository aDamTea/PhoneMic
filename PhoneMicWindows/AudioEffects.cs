// PhoneMic for Windows - the audio processing ("Advanced audio settings") and the echo reference.
//
//   AudioEffects       the chain for one session: echo / reverb before noise suppression, the rest after it
//   EqBand, Equalizer  six-point parametric equalizer (shelves at the ends, peaks between; RBJ biquads)
//   Compressor         compressor with a look-ahead limiter behind it
//   VoiceTools         rumble filter, noise gate, automatic gain, de-esser
//   LoopbackReference  what the PC is playing (WASAPI loopback), as one continuous timeline
//   Silence            endless silence, played so Windows keeps the loopback running
//   ReferenceTimeline  that timeline, read in step with the phone's sound (pure logic, unit-tested)
//   SpectralStage      built-in echo cancellation and reverb reduction in the short-time spectrum
//   Fft                a small radix-2 FFT for the spectral stage
//
// All processing is on float samples (-1 to 1), one array per channel, in blocks as they arrive (usually
// 10 ms). The phone app has the same equalizer, gate, de-esser and compressor (VoiceEffects.kt) for when no
// PC applies them; the equalizer is checked against shared test vectors.

using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace PhoneMic;

/// <summary>
/// The "Advanced audio settings" chain for one streaming session, applied to the decoded phone audio
/// (16 bit, interleaved) in place, in two calls around noise suppression:
///   <see cref="ProcessBefore"/>: echo cancellation (WebRTC AEC3, or the built-in spectral stage) and
///                               reverb reduction (spectral stage);
///   <see cref="ProcessAfter"/>:  volume, rumble filter, gate, automatic gain, equalizer, de-esser,
///                               compressor with limiter.
/// Every part reads its switch from the settings on each block, so changes apply while streaming.
/// Not thread-safe: one session thread calls it (the engine holds its audio lock).
/// </summary>
public sealed class AudioEffects : IDisposable
{
    /// <summary>
    /// The live settings object: read on every block, never copied.
    /// </summary>
    private readonly Settings _settings;
    private readonly int _rate;
    private readonly int _channels;
    //The processing stages. The spectral stage is shared by echo cancellation and reverb reduction (both
    //work on the same short-time spectrum).
    private readonly SpectralStage _spectral;
    private readonly Equalizer _equalizer;
    private readonly Compressor _compressor;
    private readonly VoiceTools _tools;
    /// <summary>
    /// What the PC is playing, for echo cancellation (null while not listening).
    /// </summary>
    private LoopbackReference? _reference;
    private Task<ReferenceOpening>? _opening; // a reference being opened on a worker thread
    //Opening the playback capture failed (or would listen to PhoneMic's own output): try again after
    //<see cref="_referenceRetryAt"/> (Environment.TickCount64).
    private bool _referenceFailed;
    private long _referenceRetryAt;
    /// <summary>
    /// The current block as floats, one array per channel (grows when a longer block arrives).
    /// </summary>
    private float[][] _work;

    /// <summary>
    /// A chain for one session's stream format. Starts loading the WebRTC DLL in the background if it will be
    /// needed, so the first blocks do not wait for it.
    /// </summary>
    public AudioEffects(Settings settings, int sampleRate, int channels)
    {
        _settings = settings;
        _rate = sampleRate;
        _channels = Math.Max(1, channels);
        _spectral = new SpectralStage(sampleRate, _channels);
        _equalizer = new Equalizer(sampleRate, _channels);
        _compressor = new Compressor(sampleRate);
        _tools = new VoiceTools(sampleRate, _channels);
        _work = NewWork(4096);
        if (settings.EchoCancel && settings.EchoWebRtc) WebRtcAec.Preload(); // unpacking takes a moment
    }

    /// <summary>
    /// Work arrays for <paramref name="frames"/> frames per channel.
    /// </summary>
    private float[][] NewWork(int frames)
    {
        var work = new float[_channels][];
        for (int c = 0; c < _channels; c++) work[c] = new float[frames];
        return work;
    }

    /// <summary>False where the sound being processed is itself played on this PC (the test loop).</summary>
    public bool AllowEcho { get; init; } = true;

    /// <summary>
    /// "Hear myself" is on: the PC's speakers then play this very voice, and an echo canceller listening to
    /// them would take the voice for echo and remove it. Echo cancellation waits while this is set.
    /// </summary>
    public volatile bool MonitorOn;

    /// <summary>
    /// The playback device the phone's sound goes to (normally the virtual cable). When it is also the PC's
    /// default playback device, listening there would hear the voice itself, so the echo canceller does not.
    /// </summary>
    public volatile string? OutputDeviceId;

    //Set from another thread by RecheckReference; the two flags keep repeated log lines out.
    private volatile bool _recheck;
    private bool _echoPausedLogged;
    private bool _sameDeviceLogged;

    /// <summary>The default playback device or the monitor changed: look again before listening on.</summary>
    public void RecheckReference() => _recheck = true;

    /// <summary>
    /// Echo cancellation should run: switched on, allowed for this stream, and "hear myself" off.
    /// </summary>
    private bool EchoWanted => _settings.EchoCancel && AllowEcho && !MonitorOn;

    /// <summary>
    /// The spectral stage has work: echo (when WebRTC does not take it) or reverb.
    /// </summary>
    private bool SpectralWanted => EchoWanted || _settings.Dereverb;

    // WebRTC's echo canceller (AEC3), when wanted and available; the spectral stage then only reduces reverb.
    private WebRtcEchoStage? _webRtc;
    //WebRTC could not be created this session (the spectral stage cancels echo instead); WebRTC exists but has
    //no playback to compare with; the spectral stage was reset while WebRTC owns the echo and reverb is off.
    private bool _webRtcFailed;
    private bool _webRtcIdle;     // no playback to compare with: the sound goes past it
    private bool _spectralIdle;   // reverb reduction off while WebRTC cancels the echo
    private bool WebRtcActive => _webRtc != null && EchoWanted && _settings.EchoWebRtc && _reference != null;

    // WebRTC handles (or is about to handle) the echo, so the spectral stage does not, even while WebRTC
    // waits for the playback capture or for its DLL: no switching between the two at the start.
    private bool WebRtcOwnsEcho => EchoWanted && _settings.EchoWebRtc &&
                                   (_webRtc != null || (!_webRtcFailed && WebRtcAec.Ready == null));

    /// <summary>
    /// Rough delay of the echo as the canceller sees it (PC playback to the phone's sound arriving here),
    /// set by the engine from its measurements; a starting point for WebRTC after a reset. 0 = unknown.
    /// </summary>
    public volatile int EchoDelayHintMs;

    /// <summary>
    /// The phone's sound skipped <paramref name="frames"/> frames (packets lost in a stall): the playback
    /// timeline skips them as well, so the echo stays where the canceller expects it.
    /// </summary>
    public void SkipReference(long frames)
    {
        if (frames > 0) _reference?.Skip(frames);
    }

    /// <summary>Delay this chain adds right now, for the delay estimate.</summary>
    public int LatencyMs => WebRtcOwnsEcho
        ? (WebRtcActive ? _webRtc!.LatencyMs : 0) + (_settings.Dereverb ? _spectral.LatencyMs : 0)
        : SpectralWanted ? _spectral.LatencyMs : 0;

    /// <summary>
    /// Copies 16-bit interleaved PCM into the float work arrays (-1 to 1). Returns the number of frames.
    /// </summary>
    private int Load(byte[] pcm, int count)
    {
        int frames = count / (2 * _channels);
        if (_work[0].Length < frames) _work = NewWork(frames * 2);
        for (int c = 0; c < _channels; c++)
        {
            var target = _work[c];
            for (int i = 0, o = c * 2; i < frames; i++, o += _channels * 2)
                target[i] = (short)(pcm[o] | (pcm[o + 1] << 8)) / 32768f;
        }
        return frames;
    }

    /// <summary>
    /// Writes the work arrays back as 16-bit PCM, rounded and clipped.
    /// </summary>
    private void Store(byte[] pcm, int frames)
    {
        for (int c = 0; c < _channels; c++)
        {
            var source = _work[c];
            for (int i = 0, o = c * 2; i < frames; i++, o += _channels * 2)
            {
                int value = (int)MathF.Round(source[i] * 32767f);
                value = Math.Clamp(value, short.MinValue, short.MaxValue);
                pcm[o] = (byte)value;
                pcm[o + 1] = (byte)(value >> 8);
            }
        }
    }

    /// <summary>Echo cancellation and reverb reduction. Call before noise suppression.</summary>
    public void ProcessBefore(byte[] pcm, int count)
    {
        if (_settings.EchoCancel && AllowEcho && MonitorOn != _echoPausedLogged)
        {
            _echoPausedLogged = MonitorOn;
            Log.Write(MonitorOn
                ? "echo cancellation: paused while \"hear myself\" plays the voice on the speakers"
                : "echo cancellation: on again");
        }
        if (_recheck)
        {
            _recheck = false;
            StopReference();
        }
        bool echo = EchoWanted;
        bool reverb = _settings.Dereverb;
        if (!echo && !reverb)
        {
            _spectral.Reset();
            StopReference();
            StopWebRtc();
            return;
        }

        if (_reference is { Stopped: true })
        {
            Log.Write("echo cancellation: the playback device changed, listening to the new one");
            StopReference();
        }
        if (echo && _reference == null && !_referenceFailed)
        {
            // Opening (and closing) Windows audio streams can take a few hundred milliseconds. This runs on
            // the thread that receives the phone's sound, so that work goes to a worker thread; until it is
            // done, the sound passes without echo cancellation.
            if (_opening == null)
            {
                string? output = OutputDeviceId;
                int rate = _rate;
                _opening = Task.Run(() => OpenReference(output, rate));
            }
            else if (_opening.IsCompleted)
            {
                var opened = _opening.Result;
                _opening = null;
                if (opened.Reference != null)
                {
                    _reference = opened.Reference;
                    _sameDeviceLogged = false;
                }
                else
                {
                    _referenceFailed = true;
                    _referenceRetryAt = Environment.TickCount64 + 10000;
                    if (opened.SameDevice)
                    {
                        // The sound that would be listened to is the phone's own: nothing to cancel there.
                        if (!_sameDeviceLogged)
                            Log.Write("echo cancellation: the PC's default playback device is the one PhoneMic plays into; not listening to it");
                        _sameDeviceLogged = true;
                    }
                    else
                    {
                        Log.Write("echo cancellation: cannot listen to the PC's playback: " + opened.Error);
                    }
                }
            }
        }
        else if (!echo)
        {
            StopReference();
        }
        else if (_referenceFailed && Environment.TickCount64 >= _referenceRetryAt)
        {
            _referenceFailed = false; // speakers may have been plugged in meanwhile: try again
        }

        int frames = Load(pcm, count);
        if (frames == 0) return;

        // WebRTC's echo canceller first, on the sound as it came (it needs the echo still linear); the
        // spectral stage then only takes the reverb out. Without the DLL, or switched off: the spectral stage
        // does both, as before.
        if (echo && _settings.EchoWebRtc && _webRtc == null && !_webRtcFailed && WebRtcAec.Ready is { } ready)
        {
            // (Ready is null while the DLL is still being unpacked and loaded on a worker thread.)
            _webRtc = ready ? WebRtcEchoStage.TryCreate(_rate, _channels) : null;
            _webRtcFailed = _webRtc == null;
            if (_webRtc != null) Log.Write("echo cancellation: WebRTC (AEC3)");
        }
        else if ((!echo || !_settings.EchoWebRtc) && _webRtc != null)
        {
            StopWebRtc(); // switched off: it starts afresh when it comes back
        }
        if (WebRtcOwnsEcho)
        {
            if (_webRtc == null)
            {
                // The DLL is still loading: the sound passes as it is for these first moments.
            }
            else if (_reference != null)
            {
                _webRtcIdle = false;
                _webRtc.Process(_work, frames, _reference, EchoDelayHintMs);
            }
            else if (!_webRtcIdle)
            {
                // Nothing to compare with (no playback device, or it is PhoneMic's own): the sound goes past
                // without the canceller's delay. What it learned no longer applies when it comes back.
                _webRtcIdle = true;
                _webRtc.Reset();
            }
            if (reverb)
            {
                _spectralIdle = false;
                _spectral.Process(_work, frames, null, true, Math.Clamp(_settings.DereverbAmount, 0, 100) / 100f);
            }
            else if (!_spectralIdle)
            {
                _spectralIdle = true;
                _spectral.Reset(); // nothing old may come out of it when reverb reduction is switched on again
            }
        }
        else
        {
            if (_spectralIdle)
            {
                _spectralIdle = false; // takes the echo over (WebRTC off or unavailable), from a clean start
                _spectral.Reset();
            }
            _spectral.Process(_work, frames, echo ? _reference : null, reverb,
                Math.Clamp(_settings.DereverbAmount, 0, 100) / 100f);
        }
        Store(pcm, frames);
    }

    /// <summary>
    /// Drops the WebRTC stage (switched off, or echo cancellation off); the spectral stage restarts clean if it
    /// takes the echo over.
    /// </summary>
    private void StopWebRtc()
    {
        _webRtc?.Dispose();
        _webRtc = null;
        _webRtcIdle = false;
        if (_spectralIdle)
        {
            _spectralIdle = false; // the spectral stage takes over the echo, from a clean start
            _spectral.Reset();
        }
    }

    /// <summary>How many dB the compressor and limiter are holding the sound back right now (0 = not at all).</summary>
    public float ReductionDb { get; private set; }

    /// <summary>
    /// The volume slider (1 = unchanged). It is applied here, in full precision and ahead of the gate,
    /// compressor and limiter, so turning the phone up cannot clip before the limiter gets to see it.
    /// </summary>
    public float Gain { get; set; } = 1f;
    /// <summary>
    /// Volume used at the end of the previous block (the next block glides from it).
    /// </summary>
    private float _appliedGain = 1f;
    /// <summary>
    /// Which effects ran on the previous block: one switched off is reset, so it starts fresh when switched on.
    /// </summary>
    private bool _compressorOn, _gateOn, _autoGainOn;

    /// <summary>
    /// Rumble filter, gate, automatic gain, equalizer, de-esser, compressor with limiter - in that order.
    /// Call after noise suppression.
    /// </summary>
    public void ProcessAfter(byte[] pcm, int count)
    {
        bool highPass = _settings.HighPass, gate = _settings.Gate, autoGain = _settings.AutoGain;
        bool equalizer = _settings.Equalizer, deEsser = _settings.DeEsser, compressor = _settings.Compressor;
        float gain = Math.Clamp(Gain, 0f, 4f);
        bool volume = gain != 1f || _appliedGain != 1f;
        if (!compressor) ReductionDb = 0;
        // An effect that was switched off starts from scratch when it comes back, not from where it was.
        if (!compressor && _compressorOn) _compressor.Reset();
        if (!gate && _gateOn) _tools.ResetGate();
        if (!autoGain && _autoGainOn) _tools.ResetAutoGain();
        _compressorOn = compressor;
        _gateOn = gate;
        _autoGainOn = autoGain;
        if (!volume && !highPass && !gate && !autoGain && !equalizer && !deEsser && !compressor) return;

        int frames = Load(pcm, count);
        if (frames == 0) return;
        if (volume)
        {
            // Glide from the last block's volume to the new one: a step would be heard as a click.
            float from = _appliedGain, step = (gain - _appliedGain) / frames;
            for (int c = 0; c < _channels; c++)
            {
                var samples = _work[c];
                for (int i = 0; i < frames; i++) samples[i] *= from + step * (i + 1);
            }
            _appliedGain = gain;
        }
        if (highPass) _tools.HighPass(_work, frames);
        if (gate) _tools.Gate(_work, frames, _settings.GateDb);
        if (autoGain) _tools.AutoGain(_work, frames);
        if (equalizer) _equalizer.Process(_work, frames, _settings.EqBands);
        if (deEsser) _tools.DeEss(_work, frames, Math.Clamp(_settings.DeEsserAmount, 0, 100) / 100f);
        if (compressor)
        {
            _compressor.Process(_work, frames, Math.Clamp(_settings.CompressorAmount, 0, 100) / 100f, _settings.LimiterDb);
            ReductionDb = _compressor.LastReductionDb;
        }
        Store(pcm, frames);
    }

    /// <summary>
    /// True when <paramref name="deviceId"/> is the PC's default playback device (where the loopback listens).
    /// </summary>
    private static bool DefaultPlaybackIs(string? deviceId)
    {
        if (string.IsNullOrEmpty(deviceId)) return false;
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        return device.ID == deviceId;
    }

    /// <summary>
    /// Result of opening the playback capture on a worker thread: the capture, or why there is none.
    /// </summary>
    private readonly record struct ReferenceOpening(LoopbackReference? Reference, bool SameDevice, string? Error);

    /// <summary>
    /// Runs on a worker thread: opens the playback capture unless the default playback device is PhoneMic's own
    /// output (listening there would hear the voice itself).
    /// </summary>
    private static ReferenceOpening OpenReference(string? outputId, int rate)
    {
        try
        {
            if (DefaultPlaybackIs(outputId)) return new ReferenceOpening(null, true, null);
            return new ReferenceOpening(new LoopbackReference(rate), false, null);
        }
        catch (Exception e)
        {
            return new ReferenceOpening(null, false, e.Message); // no playback device to listen to right now
        }
    }

    /// <summary>
    /// Stops listening to the PC's playback (closing happens on a worker thread).
    /// </summary>
    private void StopReference()
    {
        var old = _reference;
        _reference = null;
        _referenceFailed = false;
        // Closed on a worker thread as well (stopping the capture waits for its thread). One still being
        // opened is closed as soon as it is there.
        if (old != null) Task.Run(() => CloseReference(old));
        if (_opening is { } opening)
        {
            _opening = null;
            opening.ContinueWith(done => CloseReference(done.Result.Reference), TaskScheduler.Default);
        }
        _webRtc?.Reset(); // another playback device, or none: the echo it learned is gone
    }

    /// <summary>
    /// Closes a playback capture; errors are only logged.
    /// </summary>
    private static void CloseReference(LoopbackReference? reference)
    {
        try
        {
            reference?.Dispose();
        }
        catch (Exception e)
        {
            Log.Write("echo cancellation: closing the playback capture: " + e.Message);
        }
    }

    /// <summary>One line for the log: what echo cancellation has found out so far.</summary>
    public string? Describe()
    {
        if (!_settings.EchoCancel) return null;
        string line = WebRtcActive ? _webRtc!.Describe()
            : WebRtcOwnsEcho ? "WebRTC (AEC3): waiting for the PC's playback to listen to"
            : _spectral.Describe();
        if (_reference is { } reference) line += $"; playback timeline set {reference.Jumps} time(s)";
        return line;
    }

    /// <summary>
    /// Stops listening to the playback and frees WebRTC.
    /// </summary>
    public void Dispose()
    {
        StopReference();
        StopWebRtc();
    }
}

// ====================================================================== equalizer

/// <summary>One point of the equalizer curve.</summary>
public sealed class EqBand
{
    /// <summary>Centre (or corner) frequency in Hz.</summary>
    public double Frequency { get; set; }

    /// <summary>Boost or cut in dB, -12 to +12.</summary>
    public double Gain { get; set; }

    /// <summary>Sharpness (Q): small = wide and gentle, large = narrow.</summary>
    public double Width { get; set; } = 1.0;

    /// <summary>
    /// An independent copy (bands are changed in place while dragging).
    /// </summary>
    public EqBand Copy() => new() { Frequency = Frequency, Gain = Gain, Width = Width };

    /// <summary>
    /// Where the six points start, in Hz: low shelf, four peaks, high shelf.
    /// </summary>
    public static readonly double[] DefaultFrequencies = { 80, 250, 800, 2500, 6000, 12000 };

    /// <summary>Six points with the given gains (flat when omitted).</summary>
    public static EqBand[] Create(params double[] gains)
    {
        var bands = new EqBand[DefaultFrequencies.Length];
        for (int i = 0; i < bands.Length; i++)
        {
            bool shelf = i == 0 || i == bands.Length - 1;
            bands[i] = new EqBand
            {
                Frequency = DefaultFrequencies[i],
                Gain = i < gains.Length ? gains[i] : 0,
                Width = shelf ? 0.7 : 1.0
            };
        }
        return bands;
    }

    /// <summary>Ready-made curves, in the order of the preset list.</summary>
    public static EqBand[] Preset(int index) => index switch
    {
        1 => Create(-6, -2, 0, 3, 2, 0),      // voice clarity
        2 => Create(3, 2, 0, 0, -2, -1),      // warm
        3 => Create(0, 0, 0, 1, 4, 4),        // bright
        4 => Create(-12, -4, 0, 0, 0, 0),     // bass cut
        5 => Create(-12, -3, 3, 4, -3, -12),  // radio
        _ => Create()
    };

    /// <summary>
    /// True for a complete curve: six points, each with a frequency.
    /// </summary>
    public static bool Valid(EqBand[]? bands) =>
        bands != null && bands.Length == DefaultFrequencies.Length && bands.All(b => b != null && b.Frequency > 0);
}

/// <summary>
/// Parametric equalizer: the first point is a low shelf, the last a high shelf, the ones between are peaks
/// (RBJ biquads). Each point has its own frequency, gain and width.
/// </summary>
public sealed class Equalizer
{
    //Filter state: coefficients and a "flat" flag per band (a flat band is skipped), the delay state per
    //channel and band, the curve the coefficients were made for, and how many bands it has.
    private const int MaxBands = 8;
    private readonly int _rate;
    private readonly double[,] _coefficients = new double[MaxBands, 5]; // b0 b1 b2 a1 a2
    private readonly bool[] _flat = new bool[MaxBands];
    private readonly double[,,] _state;                                  // channel, band, (z1 z2)
    private EqBand[]? _bands;
    private int _count;

    /// <summary>
    /// An equalizer for the stream's rate and channel count (filters are designed on first use).
    /// </summary>
    public Equalizer(int sampleRate, int channels)
    {
        _rate = sampleRate;
        _state = new double[channels, MaxBands, 2];
    }

    /// <summary>Filter coefficients (normalised) for one point of a curve.</summary>
    public static void Design(int rate, EqBand band, bool lowShelf, bool highShelf,
        out double b0, out double b1, out double b2, out double a1, out double a2)
    {
        double gain = Math.Clamp(band.Gain, -12, 12);
        double frequency = Math.Clamp(band.Frequency, 20, rate * 0.45);
        double q = Math.Clamp(band.Width, 0.3, 6);
        double a = Math.Pow(10, gain / 40);
        double w = 2 * Math.PI * frequency / rate;
        double cos = Math.Cos(w), sin = Math.Sin(w);
        double alpha = sin / (2 * q);
        double a0;
        if (lowShelf || highShelf)
        {
            double root = 2 * Math.Sqrt(a) * alpha;
            if (lowShelf)
            {
                b0 = a * ((a + 1) - (a - 1) * cos + root);
                b1 = 2 * a * ((a - 1) - (a + 1) * cos);
                b2 = a * ((a + 1) - (a - 1) * cos - root);
                a0 = (a + 1) + (a - 1) * cos + root;
                a1 = -2 * ((a - 1) + (a + 1) * cos);
                a2 = (a + 1) + (a - 1) * cos - root;
            }
            else
            {
                b0 = a * ((a + 1) + (a - 1) * cos + root);
                b1 = -2 * a * ((a - 1) + (a + 1) * cos);
                b2 = a * ((a + 1) + (a - 1) * cos - root);
                a0 = (a + 1) - (a - 1) * cos + root;
                a1 = 2 * ((a - 1) - (a + 1) * cos);
                a2 = (a + 1) - (a - 1) * cos - root;
            }
        }
        else
        {
            b0 = 1 + alpha * a;
            b1 = -2 * cos;
            b2 = 1 - alpha * a;
            a0 = 1 + alpha / a;
            a1 = -2 * cos;
            a2 = 1 - alpha / a;
        }
        b0 /= a0;
        b1 /= a0;
        b2 /= a0;
        a1 /= a0;
        a2 /= a0;
    }

    /// <summary>What a whole curve does at one frequency, in dB (used to draw it).</summary>
    public static double ResponseDb(int rate, EqBand[] bands, double frequency) =>
        ResponseDb(Coefficients(rate, bands), rate, frequency);

    /// <summary>
    /// The filters of all bands that are not flat, five numbers each (b0 b1 b2 a1 a2): worked out once,
    /// then evaluated at as many frequencies as needed (the curve in the window: one per column).
    /// </summary>
    public static double[] Coefficients(int rate, EqBand[] bands)
    {
        var list = new List<double>(bands.Length * 5);
        for (int i = 0; i < bands.Length; i++)
        {
            if (bands[i].Gain == 0) continue;
            Design(rate, bands[i], i == 0, i == bands.Length - 1,
                out double b0, out double b1, out double b2, out double a1, out double a2);
            list.Add(b0); list.Add(b1); list.Add(b2); list.Add(a1); list.Add(a2);
        }
        return list.ToArray();
    }

    /// <summary>Gain in dB of the filters from <see cref="Coefficients"/> at one frequency.</summary>
    public static double ResponseDb(double[] coefficients, int rate, double frequency)
    {
        double w = 2 * Math.PI * frequency / rate;
        double c1 = Math.Cos(w), s1 = Math.Sin(w), c2 = Math.Cos(2 * w), s2 = Math.Sin(2 * w);
        double ratio = 1;
        for (int k = 0; k + 4 < coefficients.Length; k += 5)
        {
            double b0 = coefficients[k], b1 = coefficients[k + 1], b2 = coefficients[k + 2];
            double a1 = coefficients[k + 3], a2 = coefficients[k + 4];
            double numeratorRe = b0 + b1 * c1 + b2 * c2, numeratorIm = -(b1 * s1 + b2 * s2);
            double denominatorRe = 1 + a1 * c1 + a2 * c2, denominatorIm = -(a1 * s1 + a2 * s2);
            double numerator = numeratorRe * numeratorRe + numeratorIm * numeratorIm;
            double denominator = denominatorRe * denominatorRe + denominatorIm * denominatorIm;
            ratio *= Math.Max(numerator, 1e-12) / Math.Max(denominator, 1e-12);
        }
        return 10 * Math.Log10(ratio); // one logarithm for all bands
    }

    /// <summary>
    /// Applies the curve to a block. New filters are designed only when the curve object changes.
    /// </summary>
    public void Process(float[][] channels, int frames, EqBand[]? bands)
    {
        if (!EqBand.Valid(bands)) return;

        // The window hands over a new array for every change, so a different reference means new filters.
        if (!ReferenceEquals(bands, _bands))
        {
            _bands = bands;
            _count = Math.Min(bands!.Length, MaxBands);
            for (int b = 0; b < _count; b++)
            {
                _flat[b] = bands[b].Gain == 0;
                Design(_rate, bands[b], b == 0, b == _count - 1,
                    out _coefficients[b, 0], out _coefficients[b, 1], out _coefficients[b, 2],
                    out _coefficients[b, 3], out _coefficients[b, 4]);
            }
        }

        for (int c = 0; c < channels.Length; c++)
        {
            var samples = channels[c];
            for (int b = 0; b < _count; b++)
            {
                if (_flat[b]) continue;
                double b0 = _coefficients[b, 0], b1 = _coefficients[b, 1], b2 = _coefficients[b, 2];
                double a1 = _coefficients[b, 3], a2 = _coefficients[b, 4];
                double z1 = _state[c, b, 0], z2 = _state[c, b, 1];
                for (int i = 0; i < frames; i++)
                {
                    double x = samples[i];
                    double y = b0 * x + z1;
                    z1 = b1 * x - a1 * y + z2;
                    z2 = b2 * x - a2 * y;
                    samples[i] = (float)y;
                }
                if (double.IsNaN(z1) || double.IsInfinity(z1)) z1 = z2 = 0;
                _state[c, b, 0] = z1;
                _state[c, b, 1] = z2;
            }
        }
    }
}

// ====================================================================== compressor + limiter

/// <summary>
/// Evens out loudness: quiet speech comes up, loud peaks are held back. One "amount" control moves the
/// threshold (-10 to -30 dB) and the ratio (2:1 to 6:1); make-up gain follows. Behind it sits a limiter:
/// nothing leaves louder than its ceiling. Channels are linked.
/// </summary>
internal sealed class Compressor
{
    //Smoothing coefficients (per sample): compressor attack 5 ms / release 150 ms, level detector 10 ms,
    //limiter attack within the look-ahead / release 80 ms.
    private readonly float _attack;
    private readonly float _release;
    private readonly float _detector;
    private readonly float _limiterAttack;
    private readonly float _limiterRelease;
    private readonly int _look;   // the limiter sees this many samples ahead (1.5 ms)
    //The look-ahead delay line per channel and its write position.
    private float[][] _delay = Array.Empty<float[]>();
    private int _delayAt;
    private float _power;         // smoothed loudness (mean square over about 10 ms)
    private float _reductionDb;   // smoothed gain reduction, dB (0 or negative)
    /// <summary>
    /// Limiter gain applied now (smoothed towards the held target).
    /// </summary>
    private float _limiterGain = 1f;
    private float[] _needed = Array.Empty<float>(); // what each sample inside the look-ahead needs
    private float _heldGain = 1f; // the lowest of those
    /// <summary>
    /// Samples until the sample that set <see cref="_heldGain"/> leaves the delay.
    /// </summary>
    private int _heldFor;

    /// <summary>Largest reduction (compressor plus limiter) during the last block, in dB, positive.</summary>
    public float LastReductionDb { get; private set; }

    /// <summary>
    /// Time constants for <paramref name="sampleRate"/>; the look-ahead is 1.5 ms (at least 4 samples).
    /// </summary>
    public Compressor(int sampleRate)
    {
        _attack = MathF.Exp(-1f / (0.005f * sampleRate));
        _release = MathF.Exp(-1f / (0.150f * sampleRate));
        _detector = MathF.Exp(-1f / (0.010f * sampleRate));
        _limiterRelease = MathF.Exp(-1f / (0.080f * sampleRate));
        _look = Math.Max(4, sampleRate * 15 / 10000);
        _limiterAttack = MathF.Exp(-5.5f / _look); // there (to 0.4 %) by the time the peak leaves the look-ahead
    }

    /// <summary>
    /// Forgets the loudness history and the delay line (used when the compressor is switched back on).
    /// </summary>
    public void Reset()
    {
        foreach (var line in _delay) Array.Clear(line);
        Array.Fill(_needed, 1f);
        _power = 0;
        _reductionDb = 0;
        _limiterGain = 1f;
        _heldGain = 1f;
        _heldFor = 0;
        LastReductionDb = 0;
    }

    /// <summary>
    /// The compressor listens to loudness (RMS over 10 ms), not to single peaks, so a sharp consonant does not
    /// make the whole voice duck. What that lets through is the limiter's job: it sees 1.5 ms ahead and has
    /// turned down smoothly by the time a peak arrives, instead of cutting its top off.
    /// </summary>
    public void Process(float[][] channels, int frames, float amount, float limiterDb)
    {
        float threshold = -10f - 20f * amount;
        float ratio = 2f + 4f * amount;
        const float knee = 6f;
        float slope = 1f - 1f / ratio;
        float makeup = -threshold * slope * 0.55f;
        float ceiling = MathF.Pow(10f, Math.Clamp(limiterDb, -12f, 0f) / 20f) * 0.999f;
        float lowest = 1f; // the smallest compressor x limiter gain in this block (before make-up), for the meter
        float makeupGain = MathF.Pow(10f, makeup / 20f);

        if (_delay.Length != channels.Length)
        {
            _delay = new float[channels.Length][];
            for (int c = 0; c < channels.Length; c++) _delay[c] = new float[_look];
            _needed = new float[_look];
            Array.Fill(_needed, 1f);
            _delayAt = 0;
        }

        for (int i = 0; i < frames; i++)
        {
            float peak = 0;
            for (int c = 0; c < channels.Length; c++) peak = MathF.Max(peak, MathF.Abs(channels[c][i]));
            _power = _detector * _power + (1 - _detector) * peak * peak;

            // "2 x": a steady tone then reads as its peak level, like the threshold expects.
            float level = 10f * MathF.Log10(2f * _power + 1e-12f);
            float over = level - threshold;
            float reduction;
            if (over <= -knee / 2) reduction = 0;
            else if (over >= knee / 2) reduction = -slope * over;
            else reduction = -slope * (over + knee / 2) * (over + knee / 2) / (2 * knee);

            float coefficient = reduction < _reductionDb ? _attack : _release;
            _reductionDb = coefficient * _reductionDb + (1 - coefficient) * reduction;
            float gain = MathF.Pow(10f, (_reductionDb + makeup) / 20f);

            // Limiter: what this sample will need once it comes out of the delay, kept for that long.
            float after = peak * gain;
            float needed = after > ceiling ? ceiling / after : 1f;
            if (needed <= _heldGain)
            {
                _heldGain = needed;
                _heldFor = _look + 1; // until this sample has left the delay
            }
            else if (--_heldFor <= 0)
            {
                // The sample that set the mark has left. A second, smaller peak may still be on its way
                // through the delay: the mark is the lowest of what is in there now.
                _heldGain = 1f;
                for (int k = 0; k < _look; k++)
                {
                    if (_needed[k] < _heldGain) _heldGain = _needed[k];
                }
                if (needed < _heldGain) _heldGain = needed; // the sample coming in now counts too
                _heldFor = 1; // look again as older samples leave, until a new low arrives
            }
            _limiterGain = _heldGain < _limiterGain
                ? _limiterAttack * _limiterGain + (1 - _limiterAttack) * _heldGain
                : _limiterRelease * _limiterGain + (1 - _limiterRelease) * _heldGain;
            float combined = gain / makeupGain * _limiterGain;
            if (combined < lowest) lowest = combined;

            for (int c = 0; c < channels.Length; c++)
            {
                var line = _delay[c];
                float value = line[_delayAt] * _limiterGain;
                line[_delayAt] = channels[c][i] * gain;
                channels[c][i] = value > ceiling ? ceiling : value < -ceiling ? -ceiling : value;
            }
            _needed[_delayAt] = needed; // in step with the delay line: same slot, same moment
            if (++_delayAt >= _look) _delayAt = 0;
        }
        LastReductionDb = MathF.Max(0f, -20f * MathF.Log10(lowest + 1e-6f)); // one logarithm per block
    }
}

// ====================================================================== small voice tools

/// <summary>
/// Rumble filter, noise gate, automatic gain and de-esser: the small helpers around the equalizer and the
/// compressor. Each keeps its own state between blocks; channels are treated alike and linked.
/// </summary>
internal sealed class VoiceTools
{
    /// <summary>
    /// Sample rate (for time constants and filter design).
    /// </summary>
    private readonly int _rate;
    private readonly int _channels;

    // rumble filter: two high-pass stages at 80 Hz (24 dB per octave)
    private readonly double[] _highPass = new double[5];
    private readonly double[,,] _highPassState;

    // de-esser: the band above 5 kHz is split off, turned down when it gets loud, and put back
    private readonly double[] _split = new double[5];
    private readonly double[,] _splitState;
    private float[][] _high;
    private float _sibilance;

    // gate
    private float _gateEnvelope;
    private float _gateGain = 1f;
    private int _gateHold;

    // automatic gain
    private float _agcPower;
    private float _agcGain = 1f;

    /// <summary>
    /// Designs the rumble filter (80 Hz) and the de-esser split (5 kHz, or less at low rates).
    /// </summary>
    public VoiceTools(int sampleRate, int channels)
    {
        _rate = sampleRate;
        _channels = channels;
        _highPassState = new double[channels, 2, 2];
        _splitState = new double[channels, 2];
        _high = new float[channels][];
        for (int c = 0; c < channels; c++) _high[c] = new float[4096];
        DesignHighPass(80, _highPass);
        DesignHighPass(Math.Min(5000, sampleRate * 0.3), _split);
    }

    /// <summary>
    /// RBJ high-pass biquad (Q 0.707) at <paramref name="frequency"/>, normalised: b0 b1 b2 a1 a2.
    /// </summary>
    private void DesignHighPass(double frequency, double[] target)
    {
        double w = 2 * Math.PI * frequency / _rate;
        double cos = Math.Cos(w), alpha = Math.Sin(w) / (2 * 0.7071);
        double a0 = 1 + alpha;
        target[0] = (1 + cos) / 2 / a0;
        target[1] = -(1 + cos) / a0;
        target[2] = (1 + cos) / 2 / a0;
        target[3] = -2 * cos / a0;
        target[4] = (1 - alpha) / a0;
    }

    /// <summary>
    /// Per-sample smoothing coefficient for a time constant of <paramref name="seconds"/>.
    /// </summary>
    private float Smooth(float seconds) => MathF.Exp(-1f / (seconds * _rate));

    /// <summary>
    /// Opens the gate fully and forgets its envelope.
    /// </summary>
    public void ResetGate()
    {
        _gateEnvelope = 0;
        _gateGain = 1f;
        _gateHold = 0;
    }

    /// <summary>
    /// Back to unity gain, level history forgotten.
    /// </summary>
    public void ResetAutoGain()
    {
        _agcPower = 0;
        _agcGain = 1f;
    }

    /// <summary>Removes rumble below about 80 Hz: desk bumps, handling noise, wind.</summary>
    public void HighPass(float[][] channels, int frames)
    {
        double b0 = _highPass[0], b1 = _highPass[1], b2 = _highPass[2], a1 = _highPass[3], a2 = _highPass[4];
        for (int c = 0; c < channels.Length; c++)
        {
            var samples = channels[c];
            for (int stage = 0; stage < 2; stage++)
            {
                double z1 = _highPassState[c, stage, 0], z2 = _highPassState[c, stage, 1];
                for (int i = 0; i < frames; i++)
                {
                    double x = samples[i];
                    double y = b0 * x + z1;
                    z1 = b1 * x - a1 * y + z2;
                    z2 = b2 * x - a2 * y;
                    samples[i] = (float)y;
                }
                if (double.IsNaN(z1) || double.IsInfinity(z1)) z1 = z2 = 0;
                _highPassState[c, stage, 0] = z1;
                _highPassState[c, stage, 1] = z2;
            }
        }
    }

    /// <summary>
    /// Turns the microphone down between sentences. It works as a downward expander (2.5 : 1): just under
    /// the threshold the sound is only a little quieter, further down it falls away, by 30 dB at most - so
    /// the room does not switch on and off behind the voice. It opens within a few milliseconds and waits
    /// 0.2 s after the last sound before it lets go.
    /// </summary>
    public void Gate(float[][] channels, int frames, float thresholdDb)
    {
        float threshold = Math.Clamp(thresholdDb, -70f, -10f);
        float envelopeRelease = Smooth(0.05f);
        float attack = Smooth(0.003f), release = Smooth(0.15f);
        int hold = _rate / 5;
        const float extra = 1.5f;   // 2.5 : 1 - every dB under the threshold costs another 1.5 dB
        const float deepest = -30f;
        float open = MathF.Pow(10f, threshold / 20f); // at or above this the gate is open: no logarithm needed

        for (int i = 0; i < frames; i++)
        {
            float peak = 0;
            for (int c = 0; c < channels.Length; c++) peak = MathF.Max(peak, MathF.Abs(channels[c][i]));
            _gateEnvelope = peak > _gateEnvelope ? peak : envelopeRelease * _gateEnvelope + (1 - envelopeRelease) * peak;

            float level = _gateEnvelope + 1e-6f;
            float target = 1f;
            if (level >= open) _gateHold = hold;
            else if (_gateHold > 0) _gateHold--;
            else target = MathF.Pow(10f, MathF.Max(deepest, -extra * (threshold - 20f * MathF.Log10(level))) / 20f);

            float coefficient = target > _gateGain ? attack : release;
            _gateGain = coefficient * _gateGain + (1 - coefficient) * target;
            for (int c = 0; c < channels.Length; c++) channels[c][i] *= _gateGain;
        }
    }

    /// <summary>
    /// Keeps the average loudness of speech near -20 dB when the distance to the phone changes: turns up
    /// slowly (seconds), down faster, between -6 and +18 dB, and only listens while someone is speaking.
    /// </summary>
    public void AutoGain(float[][] channels, int frames)
    {
        float measure = Smooth(0.3f);
        float up = Smooth(2.5f), down = Smooth(0.5f);
        const float target = 0.1f;        // -20 dB
        const float speech = 0.00316f;    // -50 dB: below this nobody is speaking

        for (int i = 0; i < frames; i++)
        {
            float power = 0;
            for (int c = 0; c < channels.Length; c++) power += channels[c][i] * channels[c][i];
            power /= channels.Length;
            _agcPower = measure * _agcPower + (1 - measure) * power;

            float level = MathF.Sqrt(_agcPower);
            if (level > speech)
            {
                float wanted = Math.Clamp(target / level, 0.5f, 8f);
                float coefficient = wanted > _agcGain ? up : down;
                _agcGain = coefficient * _agcGain + (1 - coefficient) * wanted;
            }
            for (int c = 0; c < channels.Length; c++) channels[c][i] *= _agcGain;
        }
    }

    /// <summary>
    /// Softens harsh "s" and "sh": when the band above 5 kHz gets louder than the threshold it is turned
    /// down (4:1); the rest of the voice is left alone. More amount = lower threshold.
    /// </summary>
    public void DeEss(float[][] channels, int frames, float amount)
    {
        if (_high[0].Length < frames)
            for (int c = 0; c < _channels; c++) _high[c] = new float[frames * 2];

        double b0 = _split[0], b1 = _split[1], b2 = _split[2], a1 = _split[3], a2 = _split[4];
        for (int c = 0; c < channels.Length; c++)
        {
            var samples = channels[c];
            var high = _high[c];
            double z1 = _splitState[c, 0], z2 = _splitState[c, 1];
            for (int i = 0; i < frames; i++)
            {
                double x = samples[i];
                double y = b0 * x + z1;
                z1 = b1 * x - a1 * y + z2;
                z2 = b2 * x - a2 * y;
                high[i] = (float)y;
            }
            if (double.IsNaN(z1) || double.IsInfinity(z1)) z1 = z2 = 0;
            _splitState[c, 0] = z1;
            _splitState[c, 1] = z2;
        }

        float threshold = MathF.Pow(10f, (-18f - 22f * amount) / 20f);
        float attack = Smooth(0.001f), release = Smooth(0.06f);
        for (int i = 0; i < frames; i++)
        {
            float peak = 0;
            for (int c = 0; c < channels.Length; c++) peak = MathF.Max(peak, MathF.Abs(_high[c][i]));
            float coefficient = peak > _sibilance ? attack : release;
            _sibilance = coefficient * _sibilance + (1 - coefficient) * peak;

            float gain = _sibilance > threshold ? MathF.Pow(threshold / _sibilance, 0.75f) : 1f;
            if (gain >= 1f) continue;
            for (int c = 0; c < channels.Length; c++)
            {
                float high = _high[c][i];
                channels[c][i] += high * (gain - 1f); // low part untouched, high part scaled
            }
        }
    }
}

// ====================================================================== PC playback as the echo reference

/// <summary>
/// Listens to what the PC is playing on its default output (WASAPI loopback) and keeps it as one continuous
/// mono timeline at the stream's sample rate (<see cref="ReferenceTimeline"/>). Echo cancellation compares
/// the phone's microphone with it: sound from the PC's speakers that the phone picked up is the echo.
///
/// Windows stops loopback capture while nothing plays. A silent stream is played on the same device for as
/// long as this listens, so the capture keeps running on the device's own clock and the timeline has no
/// holes and no steps; WebRTC's canceller, which matches sample by sample, needs that. If that stream cannot
/// be opened, the silences are filled in from the clock instead, as before.
/// </summary>
internal sealed class LoopbackReference : IDisposable
{
    /// <summary>
    /// The default playback device, opened once for both the capture and the silent stream.
    /// </summary>
    private readonly MMDevice _device;
    /// <summary>
    /// Loopback capture: what Windows mixes for that device.
    /// </summary>
    private readonly WasapiLoopbackCapture _capture;
    /// <summary>
    /// The silent stream that keeps the capture running (null if it could not be opened).
    /// </summary>
    private readonly WasapiOut? _keepAwake;
    //The stream's rate (the timeline's), and the playback's own rate, channels and bytes per sample.
    private readonly int _rate;
    private readonly int _sourceRate;
    private readonly int _sourceChannels;
    private readonly int _sourceBytes;
    //The timeline and the lock around it (the capture thread writes, the session thread reads).
    private readonly ReferenceTimeline _timeline;
    private readonly object _gate = new();
    /// <summary>
    /// When the previous capture block arrived (Stopwatch ticks), to detect pauses in it.
    /// </summary>
    private long _lastTicks;
    //Resampling state: position between source samples, and the last sample of the previous block.
    private double _position;
    private float _previous;
    //The block mixed to mono, and resampled (both reused, growing when needed).
    private float[] _mono = new float[4096];
    private float[] _resampled = new float[4096];
    private readonly double[]? _lowPass;          // only when the PC plays at a higher rate than the stream
    private readonly double[] _lowPassState = new double[4];

    /// <summary>
    /// Opens the default playback device, starts the capture and the silent stream. Throws when there is no
    /// playback device or its format is not 16-bit or 32-bit float.
    /// </summary>
    public LoopbackReference(int rate)
    {
        _rate = rate;
        _timeline = new ReferenceTimeline(rate);
        using (var enumerator = new MMDeviceEnumerator())
            _device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        try
        {
            _capture = new WasapiLoopbackCapture(_device);
        }
        catch
        {
            _device.Dispose();
            throw;
        }
        var format = _capture.WaveFormat;
        _sourceRate = format.SampleRate;
        _sourceChannels = Math.Max(1, format.Channels);
        _sourceBytes = format.BitsPerSample / 8;
        if (_sourceBytes != 4 && _sourceBytes != 2)
        {
            _capture.Dispose();
            _device.Dispose();
            throw new NotSupportedException($"playback format {format.BitsPerSample} bit");
        }
        if (_sourceRate > _rate)
        {
            // Highs the stream's rate cannot carry would fold down into the voice band when the rate is
            // reduced, and the echo search would look for sound that is not there: take them out first.
            double w = 2 * Math.PI * (0.45 * _rate) / _sourceRate;
            double cos = Math.Cos(w), alpha = Math.Sin(w) / (2 * 0.7071), a0 = 1 + alpha;
            _lowPass = new[] { (1 - cos) / 2 / a0, (1 - cos) / a0, (1 - cos) / 2 / a0, -2 * cos / a0, (1 - alpha) / a0 };
        }
        _capture.DataAvailable += OnData;
        _capture.RecordingStopped += (_, _) => Stopped = true;

        // Silence on the same device keeps Windows mixing, and so the loopback capture running, while the
        // PC is otherwise quiet. Nothing is heard.
        try
        {
            var keepAwake = new WasapiOut(_device, AudioClientShareMode.Shared, true, 100);
            try
            {
                keepAwake.Init(new Silence(format));
                keepAwake.Play();
                _keepAwake = keepAwake;
            }
            catch
            {
                keepAwake.Dispose();
                throw;
            }
        }
        catch (Exception e)
        {
            Log.Write("echo cancellation: no silent stream to keep the capture running (" + e.Message + "); filling pauses from the clock");
        }

        _capture.StartRecording();
        Log.Write($"echo cancellation: listening to the PC's playback ({_sourceRate} Hz, {_sourceChannels} ch)");
    }

    /// <summary>
    /// Windows ended the capture: the playback device it listened to was unplugged or another one became
    /// the default. The owner opens a new one on the device that plays now.
    /// </summary>
    public volatile bool Stopped;

    /// <summary>
    /// Capture thread: a block of what the PC played. Mixed to mono, low-passed and resampled to the stream's
    /// rate if needed, then appended to the timeline (after silence for any pause longer than 50 ms).
    /// </summary>
    private void OnData(object? sender, WaveInEventArgs e)
    {
        int frames = e.BytesRecorded / (_sourceBytes * _sourceChannels);
        if (frames <= 0) return;
        if (_mono.Length < frames) _mono = new float[frames * 2];

        // Down to mono, read straight from the buffer (32-bit float is what Windows mixes in).
        var bytes = e.Buffer.AsSpan(0, frames * _sourceBytes * _sourceChannels);
        int channels = _sourceChannels;
        float scale = 1f / channels;
        if (_sourceBytes == 4)
        {
            var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(bytes);
            for (int i = 0, o = 0; i < frames; i++, o += channels)
            {
                float sum = 0;
                for (int c = 0; c < channels; c++) sum += samples[o + c];
                _mono[i] = sum * scale;
            }
        }
        else
        {
            var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(bytes);
            for (int i = 0, o = 0; i < frames; i++, o += channels)
            {
                float sum = 0;
                for (int c = 0; c < channels; c++) sum += samples[o + c];
                _mono[i] = sum * scale / 32768f;
            }
        }
        if (_lowPass is { } k)
        {
            for (int stage = 0; stage < 2; stage++)
            {
                double z1 = _lowPassState[stage * 2], z2 = _lowPassState[stage * 2 + 1];
                for (int i = 0; i < frames; i++)
                {
                    double x = _mono[i];
                    double y = k[0] * x + z1;
                    z1 = k[1] * x - k[3] * y + z2;
                    z2 = k[2] * x - k[4] * y;
                    _mono[i] = (float)y;
                }
                if (double.IsNaN(z1) || double.IsInfinity(z1)) z1 = z2 = 0;
                _lowPassState[stage * 2] = z1;
                _lowPassState[stage * 2 + 1] = z2;
            }
        }

        // Linear resampling to the stream's rate; nothing to do when the rates match (the usual 48 kHz).
        float[] timeline = _mono;
        int produced = frames;
        if (_sourceRate != _rate)
        {
            double ratio = _sourceRate / (double)_rate;
            int needed = (int)(frames / ratio) + 4;
            if (_resampled.Length < needed) _resampled = new float[needed * 2];
            produced = 0;
            while (_position < frames)
            {
                double p = _position - 1;
                int index = (int)Math.Floor(p);
                float a = index < 0 ? _previous : _mono[index];
                float b = _mono[index + 1];
                _resampled[produced++] = a + (b - a) * (float)(p - index);
                _position += ratio;
            }
            _position -= frames;
            _previous = _mono[frames - 1];
            timeline = _resampled;
        }

        lock (_gate)
        {
            // Without the silent stream Windows sends nothing while the PC is silent: put the silence back
            // so the timeline keeps time. (With it, the gaps are never longer than a period.)
            long now = Stopwatch.GetTimestamp();
            if (_lastTicks != 0)
            {
                double gap = (now - _lastTicks) / (double)Stopwatch.Frequency - frames / (double)_sourceRate;
                if (gap > 0.05) _timeline.WriteSilence((long)(gap * _rate));
            }
            _lastTicks = now;
            _timeline.Write(timeline, produced);
        }
    }

    /// <summary>
    /// The stretch of the timeline that goes with the next <paramref name="count"/> samples of the phone's
    /// sound (see <see cref="ReferenceTimeline.Read"/>). Whatever is not there yet is zeros.
    /// </summary>
    public void Read(float[] target, int count)
    {
        lock (_gate) _timeline.Read(target, count, Stopwatch.GetTimestamp());
    }

    /// <summary>The phone's sound skipped this many samples (packets lost in a stall): skip them here too.</summary>
    public void Skip(long count)
    {
        lock (_gate) _timeline.Skip(count);
    }

    /// <summary>How often the reading position had to be moved (for the log).</summary>
    public int Jumps
    {
        get { lock (_gate) return _timeline.Jumps; }
    }

    /// <summary>
    /// Stops the capture and the silent stream and releases the device. Errors are ignored (the device may be gone).
    /// </summary>
    public void Dispose()
    {
        try
        {
            _capture.DataAvailable -= OnData;
            _capture.StopRecording();
        }
        catch
        {
        }
        try { _capture.Dispose(); } catch { }
        try { _keepAwake?.Stop(); } catch { }
        try { _keepAwake?.Dispose(); } catch { }
        try { _device.Dispose(); } catch { }
    }
}

/// <summary>Endless silence in the given format.</summary>
internal sealed class Silence : IWaveProvider
{
    /// <summary>
    /// Silence in <paramref name="format"/> (the device's own mix format, so Windows takes it as it is).
    /// </summary>
    public Silence(WaveFormat format) => WaveFormat = format;

    /// <summary>
    /// The format of the silence.
    /// </summary>
    public WaveFormat WaveFormat { get; }

    /// <summary>
    /// Fills the request with zeros; it never ends.
    /// </summary>
    public int Read(byte[] buffer, int offset, int count)
    {
        Array.Clear(buffer, offset, count);
        return count;
    }
}

/// <summary>
/// The PC's playback as one timeline, written as it is played and read in step with the phone's sound.
///
/// Every sample of the phone's sound moves the reading position on by exactly one sample, so the distance
/// between the playback and its echo stays fixed and the echo canceller can keep its match: no position is
/// snapped to "now" when the PC falls silent or starts playing again. Only three things move it otherwise:
///  - the phone's sound had a gap the PC cannot see in the numbering (muted, held during a call, lost):
///    the timeline is then well ahead of the reading position for a while, and the position jumps by the
///    gap once;
///  - packets were lost in a stall (<see cref="Skip"/>);
///  - the clocks of PC and phone drift apart: one sample now and then, too little to disturb the match.
/// Not thread-safe: the owner locks.
/// </summary>
internal sealed class ReferenceTimeline
{
    //Sample rate, and the ring: four seconds of playback.
    private readonly int _rate;
    private readonly float[] _ring;
    //Absolute positions (samples since the start): next sample to write, next sample to read; whether the
    //reading position has been set yet.
    private long _write;
    private long _read;
    private bool _synced;
    private int _target;              // samples the timeline should stay ahead of the reading position, at least
    //Most lead it may grow to (60 ms), slack before a one-sample correction (3 ms), lead that means a gap in
    //the phone's sound (150 ms).
    private readonly int _targetMax;
    private readonly int _tolerance;
    private readonly int _gapLimit;
    private readonly int _slipEvery;  // samples read between two one-sample corrections
    /// <summary>
    /// Samples read since the last one-sample correction.
    /// </summary>
    private long _slipCredit;
    /// <summary>
    /// When the previous block was read (Stopwatch ticks); 0 = start the watch afresh.
    /// </summary>
    private long _lastReadTicks;
    // The smallest lead over the last quarter second and the one before (a sliding half second).
    private long _startedTicks, _quarterTicks;
    private long _quarterMin = long.MaxValue, _previousMin = long.MaxValue;
    //Blocks read since the watch started; whether any of them ran past the written playback.
    private int _reads;
    private bool _underflow;

    /// <summary>
    /// A timeline for <paramref name="rate"/> samples per second; it starts 20 ms behind.
    /// </summary>
    public ReferenceTimeline(int rate)
    {
        _rate = rate;
        _ring = new float[rate * 4];
        _target = rate * 20 / 1000;
        _targetMax = rate * 60 / 1000;
        _tolerance = rate * 3 / 1000;
        _gapLimit = rate * 150 / 1000;
        _slipEvery = Math.Max(1, rate / 50); // at most 50 samples a second: 0.1 %, ten times typical drift
    }

    /// <summary>Times the reading position was set anew or jumped over a gap.</summary>
    public int Jumps { get; private set; }

    /// <summary>Samples the timeline is ahead of the reading position (negative: the reading ran ahead).</summary>
    public long Ahead => _write - _read;

    /// <summary>Samples it aims to stay ahead by (grows when the playback arrives in bigger steps).</summary>
    public int Target => _target;

    /// <summary>
    /// Appends played samples (capture thread).
    /// </summary>
    public void Write(float[] samples, int count)
    {
        for (int i = 0; i < count; i++) _ring[(_write + i) % _ring.Length] = samples[i];
        _write += count;
    }

    /// <summary>
    /// Appends silence for a pause in the capture.
    /// </summary>
    public void WriteSilence(long count)
    {
        if (count <= 0) return;
        if (count >= _ring.Length) Array.Clear(_ring);
        else for (long i = 0; i < count; i++) _ring[(_write + i) % _ring.Length] = 0;
        _write += count;
    }

    /// <summary>
    /// The phone's sound lost <paramref name="count"/> samples: move the reading position on by as much.
    /// </summary>
    public void Skip(long count)
    {
        if (!_synced || count <= 0) return;
        // Never past what has been played: a skip that overshoots is not the playback coming in bursts, so
        // it must not count as running short (that would raise the target for good).
        _read = Math.Max(_read, Math.Min(_read + count, _write - _target));
        _underflow = false;
        _lastReadTicks = 0; // a stall came before: the watch starts afresh with the next block
    }

    /// <param name="ticks">Now, in <see cref="Stopwatch"/> ticks (given, so tests can control time).</param>
    public void Read(float[] target, int count, long ticks)
    {
        if (!_synced)
        {
            if (_write < _target + count)
            {
                Array.Clear(target, 0, count);
                return;
            }
            Resync(count);
        }
        else if (_write - _read > _ring.Length - _rate / 2 || _read - _write > _rate / 10)
        {
            // Far behind (the ring would be overwritten) or far ahead: start again from here.
            Resync(count);
        }

        bool underflow = false;
        for (int i = 0; i < count; i++)
        {
            long p = _read + i;
            if (p < _write && p >= 0) target[i] = _ring[p % _ring.Length];
            else
            {
                target[i] = 0; // not played yet: a burst of the phone's sound came early
                underflow = true;
            }
        }
        _read += count;

        // A pause in the phone's sound (no reads for a quarter second) starts the watch afresh: what comes
        // after it is either the backlog of a stall (it catches up within moments) or sound after a gap
        // (it does not).
        if (_lastReadTicks == 0 || ticks - _lastReadTicks > Stopwatch.Frequency / 4) StartWatch(ticks);
        _lastReadTicks = ticks;
        if (ticks - _quarterTicks >= Stopwatch.Frequency / 4)
        {
            _previousMin = _quarterMin;
            _quarterMin = long.MaxValue;
            _quarterTicks = ticks;
        }
        _quarterMin = Math.Min(_quarterMin, _write - _read);
        _reads++;
        _underflow |= underflow;
        _slipCredit += count;

        if (ticks - _startedTicks < Stopwatch.Frequency * 3 / 10 || _reads < 8) return;
        long error = Math.Min(_quarterMin, _previousMin) - _target;
        if (error > _gapLimit)
        {
            _read += error; // the phone's sound had a gap: the echo now belongs that much later
            Jumps++;
            StartWatch(ticks);
            return;
        }
        if (_underflow && _target < _targetMax)
        {
            _target = Math.Min(_targetMax, _target + _rate * 5 / 1000); // the playback comes in bigger steps
            _underflow = false;
        }
        if (_slipCredit >= _slipEvery)
        {
            _slipCredit = 0;
            if (error > _tolerance) _read++;        // the phone's clock is slower than the PC's
            else if (error < -_tolerance) _read--;  // faster, or the margin grew
        }
    }

    /// <summary>
    /// Sets the reading position <see cref="_target"/> behind what has been played (start, or recovery).
    /// </summary>
    private void Resync(int count)
    {
        _read = _write - _target - count;
        _synced = true;
        Jumps++;
    }

    /// <summary>
    /// Starts a new observation window of the lead (after a pause in the phone's sound, or after a jump).
    /// </summary>
    private void StartWatch(long ticks)
    {
        _startedTicks = _quarterTicks = ticks;
        _quarterMin = _previousMin = long.MaxValue;
        _reads = 0;
        _underflow = false;
    }
}

// ====================================================================== spectral stage: echo + reverb

/// <summary>
/// Short-time spectrum processing shared by echo cancellation and reverb reduction.
///
/// Echo: the phone's microphone hears the PC's speakers a moment later (network delay plus the room). The
/// stage finds that delay by matching the onsets of both signals, learns per frequency band how loud the
/// echo arrives, and turns down the parts of the microphone spectrum the echo explains. With headphones
/// there is nothing to learn, so nothing is turned down.
///
/// Reverb: late reverberation is estimated as a decayed copy of the spectrum 50 ms earlier and subtracted,
/// which shortens the room's tail after each sound.
///
/// Adds one analysis window of delay (about 21 ms at 48 kHz).
/// </summary>
internal sealed class SpectralStage
{
    /// <summary>
    /// Frequency bands in which echo coupling is learned and onsets are matched.
    /// </summary>
    private const int Bands = 20;
    private const int History = 64;       // frames of PC playback kept: about 0.68 s at 48 kHz

    //Stream format and the analysis: window size, hop (half of it), frequency bins, the window, the FFT and the
    //band each bin belongs to.
    private readonly int _rate;
    private readonly int _channels;
    private readonly int _size;
    private readonly int _hop;
    private readonly int _bins;
    private readonly float[] _window;
    private readonly Fft _fft;
    private readonly int[] _bandOf;

    // per channel
    private readonly float[][] _input;
    //Per channel: second half of the previous output frame, samples waiting for a full hop, FFT arrays, and
    //the output queue (always one hop ahead, so every block can be answered in full).
    private readonly float[][] _overlap;
    private readonly float[][] _pending;
    private readonly float[][] _re;
    private readonly float[][] _im;
    private readonly float[][] _queue;
    private readonly int _queueSize;
    private int _queueRead, _queueCount;
    private int _pendingCount;
    private bool _idle = true;

    // echo
    //Echo: the playback's latest hop and frame, its spectrum, and a history of its power per bin and band,
    //its onsets per band and whether it was playing at all, in a ring of History frames.
    private readonly float[] _referenceHop;
    private readonly float[] _referenceInput;
    private readonly float[] _referenceRe;
    private readonly float[] _referenceIm;
    private readonly float[][] _referencePower;      // [History][bins]
    private readonly float[][] _referenceBandPower;  // [History][Bands]
    private readonly float[][] _referenceOnset;      // [History][Bands]
    private readonly bool[] _referenceActive;
    //Band levels of the previous frame (to find onsets), the microphone's band power, the match score per
    //candidate delay, the learned echo coupling per band and whether it is known yet.
    private readonly float[] _referenceBandLast = new float[Bands];
    private readonly float[] _microphoneBandLast = new float[Bands];
    private readonly float[] _microphoneBandPower = new float[Bands];
    private readonly float[] _match = new float[History];
    private readonly float[] _coupling = new float[Bands];
    private readonly bool[] _couplingKnown = new bool[Bands];
    //Position in the history ring; the echo delay found (frames, -1 = not yet); a new delay that must win
    //several times in a row before it is taken; counters for the log line.
    private int _head;
    private int _delay = -1;
    private int _candidate = -1, _candidateRuns;
    private long _suppressedFrames, _echoFrames;

    // reverb
    //Reverb: how far back the late reverberation is taken from (50 ms in frames), smoothed spectra of the
    //past frames, the current smoothed spectrum, and the reverb gains per bin (smoothed over time).
    private readonly int _reverbFrames;
    private readonly float[][] _smoothHistory;
    private readonly float[] _smooth;
    private readonly float[] _reverbGain;
    private int _reverbHead;

    //The microphone frame's power per bin, and the combined gain applied to it (echo and reverb).
    private readonly float[] _power;
    private readonly float[] _gain;

    /// <summary>
    /// Sizes everything for the rate: 1024-sample windows from 32 kHz up (21 ms at 48 kHz), 512 below; half-overlapping.
    /// </summary>
    public SpectralStage(int sampleRate, int channels)
    {
        _rate = sampleRate;
        _channels = channels;
        _size = sampleRate >= 32000 ? 1024 : 512;
        _hop = _size / 2;
        _bins = _size / 2 + 1;
        _fft = new Fft(_size);
        _window = new float[_size];
        for (int i = 0; i < _size; i++) _window[i] = MathF.Sin(MathF.PI * (i + 0.5f) / _size); // root-Hann: exact with 50 % overlap

        _input = Make(channels, _size);
        _overlap = Make(channels, _size);
        _pending = Make(channels, _hop);
        _re = Make(channels, _size);
        _im = Make(channels, _size);
        _queueSize = _size * 8;
        _queue = Make(channels, _queueSize);

        _referenceHop = new float[_hop];
        _referenceInput = new float[_size];
        _referenceRe = new float[_size];
        _referenceIm = new float[_size];
        _referencePower = Make(History, _bins);
        _referenceBandPower = Make(History, Bands);
        _referenceOnset = Make(History, Bands);
        _referenceActive = new bool[History];

        _reverbFrames = Math.Max(2, (int)MathF.Round(0.05f * sampleRate / _hop));
        _smoothHistory = Make(_reverbFrames + 1, _bins);
        _smooth = new float[_bins];
        _reverbGain = new float[_bins];
        Array.Fill(_reverbGain, 1f);
        _power = new float[_bins];
        _gain = new float[_bins];

        // Bands spaced evenly on a logarithmic scale between 120 Hz and 8 kHz (or just below half the rate).
        _bandOf = new int[_bins];
        double low = 120, high = Math.Min(8000, sampleRate * 0.45);
        for (int k = 0; k < _bins; k++)
        {
            double frequency = k * (double)sampleRate / _size;
            double position = Math.Log(Math.Max(frequency, low) / low) / Math.Log(high / low);
            _bandOf[k] = Math.Clamp((int)(position * Bands), 0, Bands - 1);
        }
    }

    /// <summary>
    /// A rows x columns jagged array.
    /// </summary>
    private static float[][] Make(int rows, int columns)
    {
        var result = new float[rows][];
        for (int i = 0; i < rows; i++) result[i] = new float[columns];
        return result;
    }

    /// <summary>
    /// Delay added: one analysis window.
    /// </summary>
    public int LatencyMs => _size * 1000 / _rate;

    /// <summary>Forgets everything, so switching the stage on later starts clean.</summary>
    public void Reset()
    {
        if (_idle) return;
        _idle = true;
        for (int c = 0; c < _channels; c++)
        {
            Array.Clear(_input[c]);
            Array.Clear(_overlap[c]);
        }
        _pendingCount = 0;
        _queueRead = _queueCount = 0;
        Array.Clear(_referenceInput);
        foreach (var row in _referencePower) Array.Clear(row);
        foreach (var row in _referenceBandPower) Array.Clear(row);
        foreach (var row in _referenceOnset) Array.Clear(row);
        Array.Clear(_referenceActive);
        Array.Clear(_match);
        Array.Clear(_couplingKnown);
        _delay = _candidate = -1;
        _candidateRuns = 0;
        foreach (var row in _smoothHistory) Array.Clear(row);
        Array.Clear(_smooth);
        Array.Fill(_reverbGain, 1f);
    }

    /// <summary>
    /// One line for the log: the echo delay found and how often the PC's playback was heard in the microphone.
    /// </summary>
    public string Describe()
    {
        string delay = _delay < 0 ? "not found yet" : $"about {_delay * _hop * 1000 / _rate + 20} ms";
        long share = _echoFrames == 0 ? 0 : _suppressedFrames * 100 / _echoFrames;
        _suppressedFrames = _echoFrames = 0;
        return $"echo delay {delay}, PC playback heard in {share}% of the frames with playback";
    }

    /// <summary>
    /// Processes a block in place: samples are gathered into hops; for each full hop a frame is analysed,
    /// turned down where echo or reverb explain it, and overlap-added into the output queue.
    /// </summary>
    public void Process(float[][] channels, int frames, LoopbackReference? reference, bool reverb, float reverbAmount)
    {
        if (_idle)
        {
            // Start with one hop of silence queued, so there is always enough output for the input given.
            _idle = false;
            _queueRead = 0;
            _queueCount = _hop;
            for (int c = 0; c < _channels; c++) Array.Clear(_queue[c], 0, _hop);
        }

        for (int i = 0; i < frames; i++)
        {
            for (int c = 0; c < _channels; c++) _pending[c][_pendingCount] = channels[c][i];
            if (++_pendingCount == _hop)
            {
                _pendingCount = 0;
                Frame(reference, reverb, reverbAmount);
            }
        }

        for (int i = 0; i < frames; i++)
        {
            if (_queueCount == 0)
            {
                for (int c = 0; c < _channels; c++) channels[c][i] = 0;
                continue;
            }
            for (int c = 0; c < _channels; c++) channels[c][i] = _queue[c][_queueRead];
            _queueRead = (_queueRead + 1) % _queueSize;
            _queueCount--;
        }
    }

    /// <summary>
    /// One frame for every channel: spectrum, gains (echo with the reference, reverb), back to time, overlap-add.
    /// </summary>
    private void Frame(LoopbackReference? reference, bool reverb, float reverbAmount)
    {
        // Analysis: slide the window by one hop and transform every channel.
        Array.Clear(_power);
        for (int c = 0; c < _channels; c++)
        {
            var input = _input[c];
            Array.Copy(input, _hop, input, 0, _size - _hop);
            Array.Copy(_pending[c], 0, input, _size - _hop, _hop);
            var re = _re[c];
            var im = _im[c];
            for (int i = 0; i < _size; i++)
            {
                re[i] = input[i] * _window[i];
                im[i] = 0;
            }
            _fft.Transform(re, im, inverse: false);
            for (int k = 0; k < _bins; k++) _power[k] += (re[k] * re[k] + im[k] * im[k]) / _channels;
        }

        Array.Fill(_gain, 1f);
        if (reference != null) EchoGains(reference);
        if (reverb) ReverbGains(reverbAmount);
        else Array.Fill(_reverbGain, 1f);

        // Synthesis: apply the gains (mirrored for the negative frequencies), transform back, overlap-add.
        for (int c = 0; c < _channels; c++)
        {
            var re = _re[c];
            var im = _im[c];
            for (int k = 0; k < _bins; k++)
            {
                float g = _gain[k];
                re[k] *= g;
                im[k] *= g;
                if (k > 0 && k < _size / 2)
                {
                    re[_size - k] *= g;
                    im[_size - k] *= g;
                }
            }
            _fft.Transform(re, im, inverse: true);

            var overlap = _overlap[c];
            for (int i = 0; i < _size; i++) overlap[i] += re[i] * _window[i];

            var queue = _queue[c];
            int write = (_queueRead + _queueCount) % _queueSize;
            for (int i = 0; i < _hop; i++) queue[(write + i) % _queueSize] = overlap[i];
            Array.Copy(overlap, _hop, overlap, 0, _size - _hop);
            Array.Clear(overlap, _size - _hop, _hop);
        }
        _queueCount = Math.Min(_queueCount + _hop, _queueSize);
    }

    /// <summary>
    /// Updates the echo model from the playback's next hop (delay search by onset matching, coupling per band)
    /// and turns the microphone's bins down by the predicted echo.
    /// </summary>
    private void EchoGains(LoopbackReference reference)
    {
        // The PC's playback for this hop, transformed the same way as the microphone.
        reference.Read(_referenceHop, _hop);
        Array.Copy(_referenceInput, _hop, _referenceInput, 0, _size - _hop);
        Array.Copy(_referenceHop, 0, _referenceInput, _size - _hop, _hop);
        float energy = 0;
        for (int i = 0; i < _hop; i++) energy += _referenceHop[i] * _referenceHop[i];
        for (int i = 0; i < _size; i++)
        {
            _referenceRe[i] = _referenceInput[i] * _window[i];
            _referenceIm[i] = 0;
        }
        _fft.Transform(_referenceRe, _referenceIm, inverse: false);

        _head = (_head + 1) % History;
        var power = _referencePower[_head];
        var bandPower = _referenceBandPower[_head];
        var onset = _referenceOnset[_head];
        Array.Clear(bandPower);
        Array.Clear(_microphoneBandPower);
        for (int k = 1; k < _bins; k++)
        {
            float p = _referenceRe[k] * _referenceRe[k] + _referenceIm[k] * _referenceIm[k];
            power[k] = p;
            bandPower[_bandOf[k]] += p;
            _microphoneBandPower[_bandOf[k]] += _power[k];
        }
        bool active = energy / _hop > 1e-7f; // louder than about -70 dB
        _referenceActive[_head] = active;

        // Onsets (how much each band just got louder) are what gets matched between the two signals.
        float microphoneOnsetTotal = 0;
        Span<float> microphoneOnset = stackalloc float[Bands];
        for (int b = 0; b < Bands; b++)
        {
            float level = MathF.Sqrt(bandPower[b]);
            onset[b] = MathF.Max(level - _referenceBandLast[b], 0);
            _referenceBandLast[b] = level;

            float microphone = MathF.Sqrt(_microphoneBandPower[b]);
            microphoneOnset[b] = MathF.Max(microphone - _microphoneBandLast[b], 0);
            _microphoneBandLast[b] = microphone;
            microphoneOnsetTotal += microphoneOnset[b];
        }

        // Delay search: for every possible delay, how well do the microphone's onsets follow the PC's?
        float best = 0, total = 0;
        int bestDelay = -1;
        for (int d = 0; d < History; d++)
        {
            var past = _referenceOnset[(_head - d + History) % History];
            float sum = 0;
            if (microphoneOnsetTotal > 0)
                for (int b = 0; b < Bands; b++) sum += microphoneOnset[b] * past[b];
            float value = _match[d] = _match[d] * 0.995f + sum;
            total += value;
            if (value > best)
            {
                best = value;
                bestDelay = d;
            }
        }
        float mean = total / History;
        if (bestDelay >= 0 && best > mean * 3f && best > 1e-9f)
        {
            if (bestDelay == _candidate) _candidateRuns++;
            else
            {
                _candidate = bestDelay;
                _candidateRuns = 1;
            }
            if (_candidateRuns >= 12 && _delay != bestDelay)
            {
                // A new delay (first lock, or the link's delay moved): learn the echo's loudness again.
                if (_delay < 0 || Math.Abs(_delay - bestDelay) > 2) Array.Clear(_couplingKnown);
                _delay = bestDelay;
            }
        }
        if (_delay < 0) return;

        int at = (_head - _delay + History) % History;
        if (!_referenceActive[at]) return;
        _echoFrames++;

        // How loud the echo arrives, per band: the smallest microphone-to-playback ratio seen while the PC
        // plays. Speech on top only makes the ratio larger, so the minimum is the echo alone.
        var pastBand = _referenceBandPower[at];
        float pastTotal = 0;
        for (int b = 0; b < Bands; b++) pastTotal += pastBand[b];
        for (int b = 0; b < Bands; b++)
        {
            if (pastBand[b] < pastTotal * 1e-3f || pastBand[b] <= 0) continue;
            float ratio = MathF.Min(_microphoneBandPower[b] / pastBand[b], 100f);
            if (!_couplingKnown[b])
            {
                _coupling[b] = ratio;
                _couplingKnown[b] = true;
            }
            else if (ratio < _coupling[b]) _coupling[b] = 0.8f * _coupling[b] + 0.2f * ratio;
            else _coupling[b] = MathF.Min(_coupling[b] * 1.003f, 100f);
        }

        // Turn down what the echo explains. Neighbouring frames are included because the delay wobbles.
        var before = _referencePower[(at - 1 + History) % History];
        var after = _delay >= 1 ? _referencePower[(at + 1) % History] : _referencePower[at];
        var center = _referencePower[at];
        bool any = false;
        for (int k = 1; k < _bins; k++)
        {
            int band = _bandOf[k];
            if (!_couplingKnown[band]) continue;
            float echo = MathF.Max(center[k], MathF.Max(before[k], after[k])) * _coupling[band];
            float g = 1f - 2f * echo / (_power[k] + 1e-12f);
            if (g < 0.1f) g = 0.1f;
            if (g < 0.7f) any = true;
            _gain[k] *= g;
        }
        if (any) _suppressedFrames++;
    }

    /// <summary>
    /// Turns bins down by the estimated late reverberation (a decayed copy of the spectrum 50 ms earlier).
    /// </summary>
    private void ReverbGains(float amount)
    {
        // Late reverberation = a decayed copy of the (smoothed) spectrum 50 ms ago, for a room with a
        // reverberation time of roughly 0.4 s.
        const float decay = 0.18f;
        float strength = 0.5f + 2.5f * amount;
        float floor = 1f - 0.75f * MathF.Min(1f, amount * 1.5f);

        var oldest = _smoothHistory[(_reverbHead + 1) % (_reverbFrames + 1)];
        _reverbHead = (_reverbHead + 1) % (_reverbFrames + 1);
        var newest = _smoothHistory[_reverbHead]; // same row as "oldest": read it before it is overwritten
        for (int k = 1; k < _bins; k++)
        {
            float late = decay * oldest[k];
            _smooth[k] = 0.6f * _smooth[k] + 0.4f * _power[k];
            float g = 1f - strength * late / (_power[k] + 1e-12f);
            if (g < floor) g = floor;
            g = 0.5f * _reverbGain[k] + 0.5f * g;
            _reverbGain[k] = g;
            _gain[k] *= g;
            newest[k] = _smooth[k];
        }
    }
}

/// <summary>Plain radix-2 FFT on separate real and imaginary arrays.</summary>
internal sealed class Fft
{
    //Transform size, bit-reversal table, and the twiddle factors.
    private readonly int _size;
    private readonly int[] _reverse;
    private readonly float[] _cos;
    private readonly float[] _sin;

    /// <summary>
    /// Prepares tables for a power-of-two <paramref name="size"/>.
    /// </summary>
    public Fft(int size)
    {
        _size = size;
        int bits = 0;
        while (1 << bits < size) bits++;
        _reverse = new int[size];
        for (int i = 0; i < size; i++)
        {
            int r = 0;
            for (int b = 0; b < bits; b++)
                if ((i & (1 << b)) != 0) r |= 1 << (bits - 1 - b);
            _reverse[i] = r;
        }
        _cos = new float[size / 2];
        _sin = new float[size / 2];
        for (int i = 0; i < size / 2; i++)
        {
            _cos[i] = (float)Math.Cos(2 * Math.PI * i / size);
            _sin[i] = (float)Math.Sin(2 * Math.PI * i / size);
        }
    }

    /// <summary>
    /// In-place transform of <paramref name="re"/> + i <paramref name="im"/>; the inverse is scaled by 1/size.
    /// </summary>
    public void Transform(float[] re, float[] im, bool inverse)
    {
        int n = _size;
        for (int i = 0; i < n; i++)
        {
            int j = _reverse[i];
            if (j <= i) continue;
            (re[i], re[j]) = (re[j], re[i]);
            (im[i], im[j]) = (im[j], im[i]);
        }
        for (int length = 2; length <= n; length <<= 1)
        {
            int half = length / 2;
            int step = n / length;
            for (int start = 0; start < n; start += length)
            {
                for (int k = 0, t = 0; k < half; k++, t += step)
                {
                    float wr = _cos[t];
                    float wi = inverse ? _sin[t] : -_sin[t];
                    int a = start + k, b = a + half;
                    float xr = re[b] * wr - im[b] * wi;
                    float xi = re[b] * wi + im[b] * wr;
                    re[b] = re[a] - xr;
                    im[b] = im[a] - xi;
                    re[a] += xr;
                    im[a] += xi;
                }
            }
        }
        if (!inverse) return;
        float scale = 1f / n;
        for (int i = 0; i < n; i++)
        {
            re[i] *= scale;
            im[i] *= scale;
        }
    }
}
