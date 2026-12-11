// PhoneMic for Windows - WebRTC echo cancellation (AEC3) through the native PhoneMicAec.dll.

using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace PhoneMic;

/// <summary>
/// WebRTC's echo canceller (AEC3), from webrtc-audio-processing 2.1, through PhoneMicAec.dll - a small C
/// bridge built with it (source and build script in the native folder). The DLL travels inside
/// PhoneMic.exe and is unpacked next to the log on first use, into a folder named after its contents, so an
/// update never runs an older copy.
///
/// One instance handles one stream: exactly 10 ms per call, the PC's playback (mono) first, then the phone's
/// sound (interleaved, in place), as floats from -1 to 1.
/// </summary>
internal sealed class WebRtcAec : IDisposable
{
    /// <summary>
    /// Name the P/Invoke declarations use; resolved to the unpacked copy by the import resolver set in Available.
    /// </summary>
    private const string Library = "PhoneMicAec";
    /// <summary>
    /// Version of the C interface this code expects (pm_aec_version in native/aec_bridge.cpp).
    /// </summary>
    private const int InterfaceVersion = 1;

    //The C interface of native/aec_bridge.cpp: create an instance for a rate and channel count, its 10 ms frame
    //size, feed playback (render) and clean the phone's sound (capture), forget what was learned, free it.
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr pm_aec_create(int sampleRate, int channels);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int pm_aec_frame_size(IntPtr handle);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int pm_aec_render(IntPtr handle, float[] mono);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int pm_aec_capture(IntPtr handle, float[] interleaved, int delayMs);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void pm_aec_reset(IntPtr handle);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void pm_aec_destroy(IntPtr handle);

    /// <summary>
    /// Signature of pm_aec_version, called through a function pointer before the DLL is bound to the imports.
    /// </summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int VersionCall();

    //Loading happens once per process: whether it was tried, and the loaded library (zero if it failed).
    private static readonly object LoadGate = new();
    private static bool _loadTried;
    private static IntPtr _library;

    //Background load started by Preload, so the audio thread never waits for unpacking the DLL.
    private static readonly object PreloadGate = new();
    private static Task<bool>? _preloading;

    /// <summary>Starts unpacking and loading the DLL on a worker thread (once).</summary>
    public static void Preload()
    {
        lock (PreloadGate) _preloading ??= Task.Run(() => Available);
    }

    /// <summary>
    /// Without waiting: true or false once the DLL has been loaded or has failed, null while that is still
    /// going on (it is started if it was not). For the audio thread, which must not wait for disk work.
    /// </summary>
    public static bool? Ready
    {
        get
        {
            Preload();
            Task<bool>? loading;
            lock (PreloadGate) loading = _preloading;
            return loading is { IsCompleted: true } ? loading.Result : null;
        }
    }

    /// <summary>Unpacks and loads the DLL once. False when that is not possible (the reason is logged).</summary>
    public static bool Available
    {
        get
        {
            lock (LoadGate)
            {
                if (_loadTried) return _library != IntPtr.Zero;
                _loadTried = true;
                try
                {
                    var assembly = Assembly.GetExecutingAssembly();
                    using var source = assembly.GetManifestResourceStream("native/PhoneMicAec.dll")
                                       ?? throw new FileNotFoundException("this build carries no PhoneMicAec.dll");
                    using var memory = new MemoryStream();
                    source.CopyTo(memory);
                    byte[] bytes = memory.ToArray();
                    string hash = Convert.ToHexString(SHA256.HashData(bytes))[..12];
                    // Next to the log; where that cannot be written (a locked-down profile), in the temp folder.
                    string path;
                    try
                    {
                        path = Unpack(Path.Combine(Log.Folder, "native", hash), bytes);
                    }
                    catch (Exception first)
                    {
                        Log.Write("WebRTC echo canceller: cannot unpack next to the log (" + first.Message + "), using the temp folder");
                        path = Unpack(Path.Combine(Path.GetTempPath(), "PhoneMic", "native", hash), bytes);
                    }
                    var library = NativeLibrary.Load(path);
                    // The version is asked directly, before anything is bound to this copy: one that does not
                    // match is let go again.
                    int version;
                    try
                    {
                        var ask = Marshal.GetDelegateForFunctionPointer<VersionCall>(NativeLibrary.GetExport(library, "pm_aec_version"));
                        version = ask();
                    }
                    catch
                    {
                        NativeLibrary.Free(library);
                        throw;
                    }
                    if (version != InterfaceVersion)
                    {
                        NativeLibrary.Free(library);
                        throw new InvalidOperationException($"PhoneMicAec.dll speaks version {version}, not {InterfaceVersion}");
                    }
                    NativeLibrary.SetDllImportResolver(assembly, (name, _, _) => name == Library ? library : IntPtr.Zero);
                    _library = library;
                    Log.Write("WebRTC echo canceller loaded");
                }
                catch (Exception ex)
                {
                    _library = IntPtr.Zero;
                    Log.Write("WebRTC echo canceller unavailable: " + ex.Message);
                }
                return _library != IntPtr.Zero;
            }
        }
    }

    /// <summary>Writes the DLL into <paramref name="folder"/> unless an identical copy is there already.</summary>
    private static string Unpack(string folder, byte[] bytes)
    {
        string path = Path.Combine(folder, "PhoneMicAec.dll");
        if (File.Exists(path) && new FileInfo(path).Length == bytes.Length) return path;
        Directory.CreateDirectory(folder);
        string fresh = path + "." + Environment.ProcessId + ".tmp";
        File.WriteAllBytes(fresh, bytes);
        try
        {
            File.Move(fresh, path, overwrite: true);
        }
        catch (IOException) when (File.Exists(path) && new FileInfo(path).Length == bytes.Length)
        {
            File.Delete(fresh); // another PhoneMic (or the tests) put it there meanwhile and has it loaded
        }
        return path;
    }

    /// <summary>
    /// Native instance; zero once disposed.
    /// </summary>
    private IntPtr _handle;

    /// <summary>
    /// Wraps a created native instance.
    /// </summary>
    private WebRtcAec(IntPtr handle, int channels)
    {
        _handle = handle;
        Channels = channels;
        FrameSize = pm_aec_frame_size(handle);
    }

    /// <summary>Null when the DLL cannot be used or the stream's layout is not supported.</summary>
    public static WebRtcAec? TryCreate(int sampleRate, int channels)
    {
        if (!Available) return null;
        try
        {
            var handle = pm_aec_create(sampleRate, channels);
            if (handle == IntPtr.Zero)
            {
                Log.Write($"WebRTC echo canceller: {sampleRate} Hz, {channels} ch not supported");
                return null;
            }
            var aec = new WebRtcAec(handle, channels);
            if (aec.FrameSize <= 0)
            {
                aec.Dispose();
                return null;
            }
            return aec;
        }
        catch (Exception ex)
        {
            Log.Write("WebRTC echo canceller: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Channels of the phone's sound this instance cleans.
    /// </summary>
    public int Channels { get; }

    /// <summary>Samples per channel in 10 ms.</summary>
    public int FrameSize { get; }

    /// <summary>10 ms of the PC's playback, mono (<see cref="FrameSize"/> values).</summary>
    public void Render(float[] mono) => pm_aec_render(_handle, mono);

    /// <summary>
    /// 10 ms of the phone's sound, interleaved (<see cref="FrameSize"/> × channels values), cleaned in place.
    /// <paramref name="delayHintMs"/>: rough echo delay to start from after a reset; 0 or less = none.
    /// </summary>
    public void Capture(float[] interleaved, int delayHintMs = 0) =>
        pm_aec_capture(_handle, interleaved, delayHintMs > 0 ? Math.Min(delayHintMs, 2000) : -1);

    /// <summary>Forgets the echo path it has learned.</summary>
    public void Reset() => pm_aec_reset(_handle);

    /// <summary>
    /// Frees the native instance (safe to call twice).
    /// </summary>
    public void Dispose()
    {
        var handle = _handle;
        _handle = IntPtr.Zero;
        if (handle != IntPtr.Zero) pm_aec_destroy(handle);
    }
}

/// <summary>
/// The phone's sound through <see cref="WebRtcAec"/>, in step with the PC's playback: for every 10 ms of the
/// phone's sound, the next 10 ms of the playback timeline (<see cref="LoopbackReference"/>) is given first.
/// AEC3 finds the echo's delay itself (from the phone's capture and the network: some 100 to 300 ms, up to
/// about 1.8 s with the DLL's longer delay search) and follows its slow changes. Blocks that are not 10 ms long
/// are gathered; any part left over waits for the next block, which delays the sound by at most one block's
/// length.
/// </summary>
internal sealed class WebRtcEchoStage : IDisposable
{
    /// <summary>
    /// The canceller this stage feeds.
    /// </summary>
    private readonly WebRtcAec _aec;
    private readonly int _channels;
    private readonly int _frame;          // samples per channel in 10 ms
    private readonly float[] _reference;  // 10 ms of playback, mono
    private readonly float[] _block;      // 10 ms of the phone's sound, interleaved
    private float[] _input;               // interleaved, waiting for a whole 10 ms
    private int _inputFill;
    private float[] _output;              // interleaved, cleaned, waiting to be handed back
    private int _outputFill;
    private double _energyIn, _energyOut; // since the last Describe

    /// <summary>
    /// Sizes the buffers for 10 ms frames; the gathering buffers grow when a longer block arrives.
    /// </summary>
    private WebRtcEchoStage(WebRtcAec aec)
    {
        _aec = aec;
        _channels = aec.Channels;
        _frame = aec.FrameSize;
        _reference = new float[_frame];
        _block = new float[_frame * _channels];
        _input = new float[_frame * _channels * 4];
        _output = new float[_frame * _channels * 4];
    }

    /// <summary>
    /// A stage for the stream's layout, or null when WebRTC cannot be used (the caller falls back).
    /// </summary>
    public static WebRtcEchoStage? TryCreate(int sampleRate, int channels) =>
        WebRtcAec.TryCreate(sampleRate, channels) is { } aec ? new WebRtcEchoStage(aec) : null;

    /// <summary>Delay this stage adds, for the delay estimate: the filter banks inside, about 10 ms.</summary>
    public int LatencyMs => 10;

    /// <summary>Cleans <paramref name="frames"/> frames of <paramref name="work"/> (one array per channel) in place.</summary>
    public void Process(float[][] work, int frames, LoopbackReference? reference, int delayHintMs = 0)
    {
        // In: append, interleaved.
        int needed = _inputFill + frames * _channels;
        if (_input.Length < needed) Array.Resize(ref _input, needed * 2);
        for (int i = 0; i < frames; i++)
            for (int c = 0; c < _channels; c++)
                _input[_inputFill + i * _channels + c] = work[c][i];
        _inputFill = needed;

        // Every whole 10 ms: the matching playback first, then the phone's sound.
        int blockLength = _block.Length;
        int used = 0;
        while (_inputFill - used >= blockLength)
        {
            if (reference != null) reference.Read(_reference, _frame);
            else Array.Clear(_reference);
            _aec.Render(_reference);
            Array.Copy(_input, used, _block, 0, blockLength);
            for (int i = 0; i < blockLength; i++) _energyIn += (double)_block[i] * _block[i];
            _aec.Capture(_block, delayHintMs);
            for (int i = 0; i < blockLength; i++) _energyOut += (double)_block[i] * _block[i];
            if (_output.Length < _outputFill + blockLength) Array.Resize(ref _output, (_outputFill + blockLength) * 2);
            Array.Copy(_block, 0, _output, _outputFill, blockLength);
            _outputFill += blockLength;
            used += blockLength;
        }
        if (used > 0)
        {
            Array.Copy(_input, used, _input, 0, _inputFill - used);
            _inputFill -= used;
        }

        // Out: as much as was asked for; only at the very start can there be less (then silence first).
        int wanted = frames * _channels;
        int missing = Math.Max(0, wanted - _outputFill);
        for (int i = 0; i < frames; i++)
        {
            for (int c = 0; c < _channels; c++)
            {
                int at = i * _channels + c - missing;
                work[c][i] = at >= 0 ? _output[at] : 0f;
            }
        }
        int handed = wanted - missing;
        Array.Copy(_output, handed, _output, 0, _outputFill - handed);
        _outputFill -= handed;
    }

    /// <summary>Starts afresh (switched off and on, or the playback device changed).</summary>
    public void Reset()
    {
        _aec.Reset();
        _inputFill = 0;
        _outputFill = 0;
        _energyIn = _energyOut = 0;
    }

    /// <summary>
    /// One line for the log: how much quieter the sound came out since it was last asked (a few seconds).
    /// While only the PC's sound reaches the phone this is the echo removed; while you talk it stays near
    /// 0 dB, as it should.
    /// (AEC3's own metrics do not give the whole echo delay or a usable ERLE through this API.)
    /// </summary>
    public string Describe()
    {
        double input = _energyIn, output = _energyOut;
        _energyIn = _energyOut = 0;
        if (input < 1e-6) return "WebRTC (AEC3): no sound lately";
        double lowered = 10 * Math.Log10(input / Math.Max(output, 1e-12));
        return $"WebRTC (AEC3): sound lowered by {lowered:0} dB lately";
    }

    /// <summary>
    /// Frees the native canceller.
    /// </summary>
    public void Dispose() => _aec.Dispose();
}
