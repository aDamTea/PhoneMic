// PhoneMic for Windows - the 5-second test recording ("Try it") played in a loop through the effects.

using NAudio.Wave;

namespace PhoneMic;

/// <summary>
/// Plays a short recording of the microphone round and round, running it through the sound settings while
/// it plays. The recording is the sound as it came from the phone, before any processing - so moving a
/// slider or an equalizer point is heard at once, on the same words, without speaking again.
/// Echo cancellation is left out here: it would listen to this very playback.
/// </summary>
internal sealed class TakeLoop : IWaveProvider, IDisposable
{
    /// <summary>
    /// The recording: 16-bit little-endian PCM, interleaved, as it came from the phone.
    /// </summary>
    private readonly byte[] _raw;
    /// <summary>
    /// Bytes of <see cref="_raw"/> in use, cut to whole frames.
    /// </summary>
    private readonly int _length;
    private readonly Settings _settings;
    private readonly AudioEffects _effects;
    /// <summary>
    /// Noise suppression, one filter per channel, the same engine a live session uses.
    /// </summary>
    private readonly INoiseFilter[] _filters;
    /// <summary>
    /// Reads the volume slider each block, so moving it is heard at once.
    /// </summary>
    private readonly Func<float> _volume;
    /// <summary>
    /// The 10 ms being played: effects run on whole blocks, like on the live stream.
    /// </summary>
    private readonly byte[] _block;
    /// <summary>
    /// Read position in the recording (wraps to the start). _blockAt/_blockFill: position in the current block.
    /// </summary>
    private int _at;
    private int _blockAt;
    private int _blockFill;
    /// <summary>
    /// Whether noise suppression ran on the previous block (to clear it when it is switched off).
    /// </summary>
    private bool _suppressing;

    /// <summary>
    /// Prepares the loop. <paramref name="raw"/> is modified in place: 5 ms fade-in and fade-out at its ends.
    /// </summary>
    public TakeLoop(byte[] raw, int length, int sampleRate, int channels, Settings settings, Func<float> volume)
    {
        WaveFormat = new WaveFormat(sampleRate, 16, channels);
        int frame = channels * 2;
        _raw = raw;
        _length = Math.Max(frame, length - length % frame);
        _settings = settings;
        _volume = volume;
        _effects = new AudioEffects(settings, sampleRate, channels) { AllowEcho = false };
        _filters = NoiseFilters.Create(new StreamFormat(Frame.CodecPcm, sampleRate, channels));
        _block = new byte[sampleRate / 100 * frame]; // 10 ms at a time, like the live sound

        // A soft start and end, so the place where the loop joins is not a click.
        int fade = Math.Min(sampleRate / 200, _length / frame / 2);
        for (int i = 0; i < fade; i++)
        {
            float gain = i / (float)fade;
            for (int b = 0; b < frame; b += 2)
            {
                Scale(i * frame + b, gain);
                Scale(_length - (i + 1) * frame + b, gain);
            }
        }
    }

    /// <summary>
    /// Multiplies one 16-bit sample of the recording, in place.
    /// </summary>
    private void Scale(int at, float gain)
    {
        int value = (int)((short)(_raw[at] | (_raw[at + 1] << 8)) * gain);
        _raw[at] = (byte)value;
        _raw[at + 1] = (byte)(value >> 8);
    }

    /// <summary>
    /// 16-bit PCM at the stream's rate and channel count (NAudio plays it as it is).
    /// </summary>
    public WaveFormat WaveFormat { get; }

    /// <summary>How many dB the compressor and limiter are holding the loop back right now.</summary>
    public float ReductionDb => _effects.ReductionDb;

    /// <summary>
    /// NAudio asks for the next <paramref name="count"/> bytes: the loop never ends, so it always delivers them
    /// all, processing a new 10 ms block through the effects whenever the previous one is used up.
    /// </summary>
    public int Read(byte[] buffer, int offset, int count)
    {
        int done = 0;
        while (done < count)
        {
            if (_blockAt == _blockFill)
            {
                int n = Math.Min(_block.Length, _length - _at);
                Buffer.BlockCopy(_raw, _at, _block, 0, n);
                _at += n;
                if (_at >= _length) _at = 0;

                _effects.ProcessBefore(_block, n);
                bool suppress = _settings.NoiseGate;
                if (suppress)
                {
                    for (int c = 0; c < _filters.Length; c++)
                    {
                        _filters[c].Strength = _settings.NoiseStrength / 100f;
                        _filters[c].Process(_block, n, 2 * c, 2 * _filters.Length);
                    }
                }
                else if (_suppressing)
                {
                    // Switched off: what is still inside is old sound (as in a live session).
                    foreach (var filter in _filters) filter.Reset();
                }
                _suppressing = suppress;
                _effects.Gain = _volume();
                _effects.ProcessAfter(_block, n);
                _blockAt = 0;
                _blockFill = n;
            }
            int take = Math.Min(count - done, _blockFill - _blockAt);
            Buffer.BlockCopy(_block, _blockAt, buffer, offset + done, take);
            _blockAt += take;
            done += take;
        }
        return count;
    }

    /// <summary>
    /// Frees the effects and the noise filters (RNNoise holds native memory).
    /// </summary>
    public void Dispose()
    {
        _effects.Dispose();
        foreach (var filter in _filters)
        {
            try { filter.Dispose(); } catch { }
        }
    }
}
