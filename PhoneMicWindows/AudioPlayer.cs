// PhoneMic for Windows - playback of the phone's sound: the adaptive jitter queue and the WASAPI output.

using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace PhoneMic;

/// <summary>
/// Plays the incoming PCM into a Windows playback device (normally the virtual cable), keeping the delay
/// low and steady:
///
///  - a small safety margin (the "headroom") stays queued to bridge ordinary network jitter; it grows a
///    little when jitter empties the queue and shrinks back after a quiet while;
///  - audio beyond the margin is pure delay and is removed gently: blocks are played 1 to 4 % shorter, smoothly
///    re-drawn (no dropped samples); a queue that keeps running low gets blocks 1 % longer the same way,
///    which also evens out the small difference between the phone's clock and the PC's;
///  - after a stall (the link stood still, then everything arrives at once) the pile-up is jumped over in
///    one cross-faded step, so the delay is back to normal at once instead of staying high for seconds;
///  - running dry and resuming are faded, so a gap is a short dip, not a click.
/// </summary>
public sealed class AudioPlayer : IDisposable
{
    //The margin: its starting size for this connection and preset, and its size now (grown after gaps).
    private double _baseHeadroomMs;
    private double _headroomMs;
    private double _maxExtraMs = 60;         // how far the margin may grow above its base after gaps
    private double _resyncSlackMs;           // queue this far above the margin = a stall just ended

    //WASAPI output (shared mode, 10 ms buffer, event driven) reading from the queue; a device opened for this
    //player alone (the "hear myself" monitor) is released with it.
    private readonly WasapiOut _output;
    private readonly JitterQueue _queue;
    private readonly MMDevice? _ownedDevice;

    //Bookkeeping: underruns already reacted to, when the last one and the last shrink of the margin happened,
    //when the previous block arrived, and the longest wait since diagnostics last asked.
    private int _seenUnderruns;
    private long _lastUnderrun = Environment.TickCount64;
    private long _lastRelax = Environment.TickCount64;
    private long _lastPushTicks;
    private double _worstGapMs;

    /// <summary>Writes a log line for every wait of a quarter second or more (the main player only).</summary>
    public bool LogLongWaits { get; init; }

    //The 0.75 s observation window: smallest queue seen in it and when it started; frames still to be taken
    //out or put in; windows in a row with the queue nearly empty.
    private double _windowMin = double.MaxValue;
    private long _windowStart = Environment.TickCount64;
    private long _debtBytes;                 // above 0: too much queued, shorten; below 0: too little, lengthen
    private int _lowWindows;
    private readonly short[] _last;          // the frame before the current block, for smooth re-drawing
    /// <summary>
    /// Output of <see cref="Redraw"/>, reused.
    /// </summary>
    private byte[] _scratch = new byte[8192];

    /// <summary>
    /// Starts playing at once (silence until the first audio reaches the margin). <paramref name="hardLimitMs"/>
    /// long (Bluetooth) means bursts are expected: a much bigger pile-up is needed before one is jumped over.
    /// <paramref name="resyncSlackMs"/> overrides that size when above 0.
    /// </summary>
    public AudioPlayer(MMDevice device, int sampleRate, int channels, bool ownsDevice = false, double hardLimitMs = 300,
        double headroomMs = 20, double maxExtraMs = 60, double resyncSlackMs = -1)
    {
        _baseHeadroomMs = _headroomMs = headroomMs;
        _maxExtraMs = maxExtraMs;
        // Bluetooth (the long limit) delivers in big bursts by nature: those are played out, not jumped over.
        _resyncSlackMs = resyncSlackMs > 0 ? resyncSlackMs : hardLimitMs >= 600 ? 400 : 100;
        _ownedDevice = ownsDevice ? device : null;
        _last = new short[channels];
        _queue = new JitterQueue(new WaveFormat(sampleRate, 16, channels)) { StartMs = headroomMs };
        _output = new WasapiOut(device, AudioClientShareMode.Shared, true, 10);
        _output.PlaybackStopped += (_, e) => Fault = e.Exception ?? new InvalidOperationException("Playback stopped.");
        _output.Init(_queue);
        _output.Play();
    }

    /// <summary>Audio thrown away to keep latency bounded (diagnostics).</summary>
    public long DroppedBytes { get; private set; }

    /// <summary>Set when Windows stops playback underneath us (device unplugged or disabled).</summary>
    public Exception? Fault { get; private set; }

    /// <summary>
    /// Audio waiting in the queue right now, in ms.
    /// </summary>
    public double BufferedMs => _queue.QueuedMs;

    /// <summary>Smoothed queue length, for the delay estimate.</summary>
    public double AverageQueuedMs { get; private set; }

    /// <summary>Times the queue ran dry while audio was arriving (each one is a short gap).</summary>
    public int Underruns => _queue.Underruns;

    /// <summary>All audio handed to the player, in bytes.</summary>
    public long ReceivedBytes { get; private set; }

    /// <summary>Audio that was never played because a pile-up after a stall was jumped over, in bytes.</summary>
    public long JumpedBytes { get; private set; }

    /// <summary>Times a pile-up after a stall was jumped over.</summary>
    public int Resyncs { get; private set; }

    /// <summary>The safety margin currently kept in the queue, in ms.</summary>
    public double HeadroomMs => _headroomMs;

    /// <summary>
    /// The starting margin for the way the sound is arriving now: smaller as datagrams, back up when it
    /// returns to the connection. What the queue has learned on top of it is kept.
    /// </summary>
    public void SetBaseHeadroom(double milliseconds)
    {
        if (milliseconds == _baseHeadroomMs) return;
        _headroomMs = Math.Max(milliseconds, _headroomMs + (milliseconds - _baseHeadroomMs));
        _baseHeadroomMs = milliseconds;
        _queue.StartMs = _headroomMs;
    }

    /// <summary>
    /// A latency preset chosen while playing: the base margin, how far it may grow after gaps, and how big a
    /// pile-up must be before it is jumped over.
    /// </summary>
    public void SetLatency(double baseHeadroomMs, double maxExtraMs, double resyncSlackMs)
    {
        _maxExtraMs = maxExtraMs;
        _resyncSlackMs = resyncSlackMs;
        SetBaseHeadroom(baseHeadroomMs);
        _headroomMs = Math.Min(_headroomMs, _baseHeadroomMs + _maxExtraMs);
        _queue.StartMs = _headroomMs;
    }

    /// <summary>Longest wait between two arriving blocks since the last call, in ms (diagnostics).</summary>
    public double TakeWorstGapMs()
    {
        double value = _worstGapMs;
        _worstGapMs = 0;
        return value;
    }

    /// <summary>
    /// Adds one block of 16-bit PCM from the phone. This is where the queue is steered: the margin grows after
    /// underruns and shrinks when unused, blocks are redrawn slightly shorter or longer to correct the queue
    /// length, and a pile-up after a stall is jumped over (see the class summary).
    /// </summary>
    public void Push(byte[] data, int offset, int count)
    {
        int frame = _queue.WaveFormat.BlockAlign;
        ReceivedBytes += count;
        double queued = _queue.QueuedMs;
        AverageQueuedMs = AverageQueuedMs <= 0 ? queued : AverageQueuedMs * 0.95 + queued * 0.05;

        long ticks = Stopwatch.GetTimestamp();
        double gapMs = _lastPushTicks == 0 ? 0 : (ticks - _lastPushTicks) * 1000.0 / Stopwatch.Frequency;
        _lastPushTicks = ticks;
        if (gapMs > _worstGapMs && gapMs < 5000) _worstGapMs = gapMs;
        // Each longer wait gets its own line, so it can be matched with what happened at that moment.
        if (LogLongWaits && gapMs >= 250 && gapMs < 5000) Log.Write($"sound: nothing came for {gapMs:0} ms");
        long now = Environment.TickCount64;

        int underruns = _queue.Underruns;
        if (underruns != _seenUnderruns)
        {
            _seenUnderruns = underruns;
            // Ordinary jitter emptied the queue: keep a little more from now on. A long stall is different -
            // no sensible margin bridges it, so the margin stays and the pile-up is jumped over below.
            if (gapMs < 70) _headroomMs = Math.Min(_baseHeadroomMs + _maxExtraMs, _headroomMs + 10);
            _queue.StartMs = _headroomMs;
            _lastUnderrun = _lastRelax = now;
            _debtBytes = 0;
            _windowMin = double.MaxValue;
            _windowStart = now;
        }
        else if (now - _lastUnderrun >= 30000 && now - _lastRelax >= 30000 && _headroomMs > _baseHeadroomMs)
        {
            _headroomMs = Math.Max(_baseHeadroomMs, _headroomMs - 5);
            _queue.StartMs = _headroomMs;
            _lastRelax = now;
        }

        // Every 0.75 s: whatever stayed in the queue above the margin the whole time was never needed. And a
        // queue that stays nearly empty for four rounds is being played faster than it is filled.
        if (queued < _windowMin) _windowMin = queued;
        if (now - _windowStart >= 750)
        {
            double excessMs = _windowMin - _headroomMs;
            if (excessMs > 8)
            {
                long bytes = (long)(excessMs * _queue.WaveFormat.AverageBytesPerSecond / 1000.0);
                _debtBytes = bytes - bytes % frame;
                _lowWindows = 0;
            }
            else if (_windowMin < _headroomMs * 0.25 && ++_lowWindows >= 4)
            {
                long bytes = (long)(5 * _queue.WaveFormat.AverageBytesPerSecond / 1000.0);
                _debtBytes = -(bytes - bytes % frame);
                _lowWindows = 0;
            }
            else
            {
                if (_windowMin >= _headroomMs * 0.25) _lowWindows = 0;
                _debtBytes = 0;
            }
            _windowMin = double.MaxValue;
            _windowStart = now;
        }

        int frames = count / frame;
        int change = 0; // frames to leave out (above 0) or to add (below 0) in this block
        if (_debtBytes != 0 && frames >= 16)
        {
            // A little too much is taken back unnoticeably (1 %); a lot - what a stall left behind - is pure
            // delay and goes faster (up to 4 %, a few seconds instead of ten or more).
            long owed = Math.Abs(_debtBytes) / frame;
            double owedMs = owed * 1000.0 / _queue.WaveFormat.SampleRate;
            double share = _debtBytes < 0 ? 0.01 : owedMs > 60 ? 0.04 : owedMs > 20 ? 0.025 : 0.01;
            change = (int)Math.Min(Math.Max(1, (int)(frames * share)), owed) * Math.Sign(_debtBytes);
            if (change == 0) _debtBytes = 0;
        }
        if (change == 0)
        {
            _queue.Write(data, offset, count);
        }
        else
        {
            int produced = Redraw(data, offset, frames, frames - change);
            _queue.Write(_scratch, 0, produced);
            _debtBytes -= (long)change * frame;
            if (change > 0) DroppedBytes += (long)change * frame;
        }
        if (frames > 0)
        {
            int lastFrame = offset + (frames - 1) * frame;
            for (int c = 0; c < _last.Length; c++) _last[c] = BitConverter.ToInt16(data, lastFrame + 2 * c);
        }

        // A stall just ended and its backlog arrived at once: jump to the newest audio.
        if (_queue.QueuedMs > _headroomMs + _resyncSlackMs)
        {
            int cut = _queue.SkipTo(_headroomMs + 25);
            if (cut > 0)
            {
                DroppedBytes += cut;
                JumpedBytes += cut;
                Resyncs++;
                _debtBytes = 0;
                _windowMin = double.MaxValue;
                _windowStart = now;
            }
        }
    }

    /// <summary>
    /// Draws a block again with a few frames fewer or more: the same curve (first frame to last), sampled at
    /// slightly different points through a cubic that follows it. Unlike leaving frames out, this has no steps.
    /// Returns the bytes written to the scratch buffer.
    /// </summary>
    private int Redraw(byte[] data, int offset, int frames, int wanted)
    {
        int channels = _last.Length, frame = channels * 2;
        if (_scratch.Length < wanted * frame) _scratch = new byte[wanted * frame * 2];
        double step = wanted > 1 ? (frames - 1.0) / (wanted - 1.0) : 0;
        for (int k = 0; k < wanted; k++)
        {
            double position = k * step;
            int i = Math.Min((int)position, frames - 1);
            float t = (float)(position - i);
            for (int c = 0; c < channels; c++)
            {
                float y0 = i > 0 ? BitConverter.ToInt16(data, offset + (i - 1) * frame + 2 * c) : _last[c];
                float y1 = BitConverter.ToInt16(data, offset + i * frame + 2 * c);
                float y2 = BitConverter.ToInt16(data, offset + Math.Min(i + 1, frames - 1) * frame + 2 * c);
                float y3 = BitConverter.ToInt16(data, offset + Math.Min(i + 2, frames - 1) * frame + 2 * c);
                float a = -0.5f * y0 + 1.5f * y1 - 1.5f * y2 + 0.5f * y3;
                float b = y0 - 2.5f * y1 + 2f * y2 - 0.5f * y3;
                float d = -0.5f * y0 + 0.5f * y2;
                int value = (int)MathF.Round(((a * t + b) * t + d) * t + y1);
                value = Math.Clamp(value, short.MinValue, short.MaxValue);
                int at = k * frame + 2 * c;
                _scratch[at] = (byte)value;
                _scratch[at + 1] = (byte)(value >> 8);
            }
        }
        return wanted * frame;
    }

    /// <summary>
    /// Stops playback and releases the device if this player opened it.
    /// </summary>
    public void Dispose()
    {
        try { _output.Stop(); } catch { }
        _output.Dispose();
        try { _ownedDevice?.Dispose(); } catch { }
    }
}

/// <summary>
/// The playback queue (16 bit PCM). Besides storing audio it can jump over part of itself with a short
/// cross-fade, and it fades out when it runs dry and in again when audio returns.
/// </summary>
internal sealed class JitterQueue : IWaveProvider
{
    /// <summary>
    /// Two seconds of audio in a ring; everything below is guarded by <see cref="_gate"/>.
    /// </summary>
    private readonly byte[] _ring;
    private readonly object _gate = new();
    private readonly int _frame;
    private readonly int _channels;
    //Length of fades and cross-fades (4 ms), and the queue's bytes per millisecond.
    private readonly int _fadeBytes;   // 4 ms
    private readonly double _bytesPerMs;
    //Ring position of the next byte to play, and bytes stored from there.
    private int _read;
    private int _fill;
    private int _skip;                 // bytes to jump over at the next read
    //Fade the next audio in (after silence); waiting for the start cushion (at the start or after running
    //dry); the cushion size in bytes; when audio last arrived; how often the queue ran dry.
    private bool _fadeIn = true;
    private bool _starving = true;
    private int _startBytes;
    private long _lastWrite;
    private int _underruns;

    /// <summary>
    /// A queue for 16-bit PCM in <paramref name="format"/>, two seconds long.
    /// </summary>
    public JitterQueue(WaveFormat format)
    {
        WaveFormat = format;
        _frame = format.BlockAlign;
        _channels = format.Channels;
        _bytesPerMs = format.AverageBytesPerSecond / 1000.0;
        _fadeBytes = format.SampleRate * 4 / 1000 * _frame;
        _ring = new byte[format.AverageBytesPerSecond * 2]; // two seconds
    }

    /// <summary>
    /// The PCM format played (NAudio reads it to set up the output).
    /// </summary>
    public WaveFormat WaveFormat { get; }

    /// <summary>
    /// Times the queue ran dry while audio was still arriving (read from another thread).
    /// </summary>
    public int Underruns => Volatile.Read(ref _underruns);

    /// <summary>
    /// How much audio must be waiting before playback starts, and before it resumes after running dry.
    /// Without this cushion the queue would sit at zero and every late block would be heard.
    /// </summary>
    public double StartMs
    {
        set { lock (_gate) { int bytes = (int)(value * _bytesPerMs); _startBytes = bytes - bytes % _frame; } }
    }

    /// <summary>
    /// Audio waiting, in ms, not counting what is already marked to be jumped over.
    /// </summary>
    public double QueuedMs
    {
        get { lock (_gate) return (_fill - _skip) / _bytesPerMs; }
    }

    /// <summary>
    /// Stores audio at the end of the queue. When the queue is full (two seconds), the oldest audio is dropped.
    /// </summary>
    public void Write(byte[] data, int offset, int count)
    {
        lock (_gate)
        {
            _lastWrite = Environment.TickCount64;
            if (count > _ring.Length) return;
            int free = _ring.Length - _fill;
            if (count > free)
            {
                // Completely full (two seconds): the oldest audio makes room.
                int drop = count - free;
                drop += (_frame - drop % _frame) % _frame;
                _read = (_read + drop) % _ring.Length;
                _fill -= drop;
                _skip = Math.Max(0, _skip - drop);
            }
            int at = (_read + _fill) % _ring.Length;
            int first = Math.Min(count, _ring.Length - at);
            Buffer.BlockCopy(data, offset, _ring, at, first);
            if (count > first) Buffer.BlockCopy(data, offset + first, _ring, 0, count - first);
            _fill += count;
        }
    }

    /// <summary>Marks everything except the newest <paramref name="keepMs"/> to be jumped over. Returns the bytes cut.</summary>
    public int SkipTo(double keepMs)
    {
        lock (_gate)
        {
            int keep = (int)(keepMs * _bytesPerMs);
            keep -= keep % _frame;
            int excess = _fill - _skip - keep;
            excess -= excess % _frame;
            if (excess <= 0) return 0;
            _skip += excess;
            return excess;
        }
    }

    /// <summary>
    /// One 16-bit sample at a ring position (wrapping, also between its two bytes).
    /// </summary>
    private short SampleAt(int position)
    {
        position %= _ring.Length;
        int next = position + 1 == _ring.Length ? 0 : position + 1;
        return (short)(_ring[position] | (_ring[next] << 8));
    }

    /// <summary>
    /// Fades <paramref name="bytes"/> of 16-bit audio in (<paramref name="up"/>) or out, linearly.
    /// </summary>
    private static void Ramp(byte[] buffer, int offset, int bytes, int frame, bool up)
    {
        int frames = bytes / frame;
        for (int i = 0; i < frames; i++)
        {
            float gain = up ? (i + 1f) / (frames + 1f) : 1f - (i + 1f) / (frames + 1f);
            for (int b = 0; b < frame; b += 2)
            {
                int at = offset + i * frame + b;
                int value = (int)((short)(buffer[at] | (buffer[at + 1] << 8)) * gain);
                buffer[at] = (byte)value;
                buffer[at + 1] = (byte)(value >> 8);
            }
        }
    }

    /// <summary>
    /// WASAPI's playback thread asks for the next <paramref name="count"/> bytes. Always delivers them: queued
    /// audio (cross-fading over a marked jump, fading in after silence), then silence with a fade-out if the
    /// queue runs dry.
    /// </summary>
    public int Read(byte[] buffer, int offset, int count)
    {
        count -= count % _frame;
        lock (_gate)
        {
            // Dry (or not started yet): stay silent until the cushion is there again.
            if (_starving && _fill - _skip < _startBytes)
            {
                Array.Clear(buffer, offset, count);
                return count;
            }

            int produced = 0;

            if (_skip > 0)
            {
                // Cross-fade from the audio at the read position into the audio "_skip" bytes later.
                int fade = Math.Min(_fadeBytes, Math.Min(count, _fill - _skip));
                fade -= fade % _frame;
                int frames = fade / _frame;
                for (int i = 0; i < frames; i++)
                {
                    float t = (i + 1f) / (frames + 1f);
                    for (int b = 0; b < _frame; b += 2)
                    {
                        int from = SampleAt(_read + i * _frame + b);
                        int to = SampleAt(_read + _skip + i * _frame + b);
                        int value = (int)(from + (to - from) * t);
                        buffer[offset + i * _frame + b] = (byte)value;
                        buffer[offset + i * _frame + b + 1] = (byte)(value >> 8);
                    }
                }
                _read = (_read + _skip + fade) % _ring.Length;
                _fill -= _skip + fade;
                _skip = 0;
                produced = fade;
            }

            int take = Math.Min(count - produced, _fill);
            take -= take % _frame;
            if (take > 0)
            {
                int first = Math.Min(take, _ring.Length - _read);
                Buffer.BlockCopy(_ring, _read, buffer, offset + produced, first);
                if (take > first) Buffer.BlockCopy(_ring, 0, buffer, offset + produced + first, take - first);
                _read = (_read + take) % _ring.Length;
                _fill -= take;
                produced += take;
            }

            if (_fadeIn && produced > 0)
            {
                Ramp(buffer, offset, Math.Min(_fadeBytes, produced), _frame, up: true);
                _fadeIn = false;
            }

            if (produced < count)
            {
                // Ran dry in the middle of this read: let the last bit fade out, and the next audio fade in.
                // (A read that merely empties the queue is normal and must not be touched.)
                if (produced > 0)
                {
                    int tail = Math.Min(_fadeBytes, produced);
                    Ramp(buffer, offset + produced - tail, tail, _frame, up: false);
                }
                _fadeIn = true;
                Array.Clear(buffer, offset + produced, count - produced);
                // It counts as a gap only while the phone is sending (not while muted), and once per gap.
                if (!_starving && Environment.TickCount64 - _lastWrite < 150) Interlocked.Increment(ref _underruns);
                _starving = true;
            }
            else
            {
                _starving = false;
            }
            return count;
        }
    }
}

/// <summary>
/// "Delay or steadiness": three settings for the playback queue. Low keeps the least sound waiting and lets
/// more gaps through on a busy network; Steady waits longer and rides out longer stalls without a gap.
/// </summary>
public static class LatencyPresets
{
    //Preset numbers as stored in the settings.
    public const int Low = 0;
    public const int Balanced = 1;
    public const int Steady = 2;

    /// <summary>Base margin, how far it may grow after gaps, and the pile-up that is jumped over (all in ms).</summary>
    public static (double Headroom, double MaxExtra, double Slack) For(int preset, ConnectionMode mode, bool datagrams)
    {
        bool bluetooth = mode == ConnectionMode.Bluetooth;
        double Pick(double usb, double bt, double asDatagrams, double onConnection) =>
            mode == ConnectionMode.Usb ? usb : bluetooth ? bt : datagrams ? asDatagrams : onConnection;
        return preset switch
        {
            Low => (Pick(10, 60, 15, 25), 30.0, bluetooth ? 300.0 : 75.0),
            Steady => (Pick(30, 150, 50, 80), 120.0, bluetooth ? 600.0 : 200.0),
            _ => (Pick(15, 80, 25, 40), 60.0, bluetooth ? 400.0 : 100.0)
        };
    }
}
