// PhoneMic for Windows - the log file and everything PhoneMic remembers between launches.
//
//   Log           phonemic.log in %LOCALAPPDATA%\PhoneMic (written by a background thread, rotated at 512 KB)
//   AudioProfile  one saved set of the advanced audio settings (three slots)
//   AudioState    the advanced audio settings as JSON between PC and phone (AUDIO_SETTINGS frame)
//   KnownPhone    a phone this PC has connected to
//   Settings      settings.json: all choices, the known phones and the pairing keys (encrypted with DPAPI)

using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PhoneMic;

/// <summary>Small diagnostic log: %LOCALAPPDATA%\PhoneMic\phonemic.log</summary>
public static class Log
{
    /// <summary>
    /// %LOCALAPPDATA%\PhoneMic: the log, settings.json and the unpacked native helpers live here.
    /// </summary>
    public static readonly string Folder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PhoneMic");

    /// <summary>
    /// The log file; the writer thread is the only one that touches it (under <see cref="Gate"/>).
    /// </summary>
    private static readonly string FilePath = Path.Combine(Folder, "phonemic.log");
    private static readonly object Gate = new();

    // Lines are written by a worker thread: the thread that receives the phone's sound logs too, and a
    // file append can stall for a moment (antivirus scans, a busy disk), which would be heard as a gap.
    private static readonly BlockingCollection<string> Pending = new(new ConcurrentQueue<string>(), 20000);
    /// <summary>
    /// Lines queued and lines written so far: <see cref="Flush"/> waits for the second to reach the first.
    /// </summary>
    private static long _queued, _written;
    /// <summary>Set by <see cref="Close"/>: nothing more is written, so the folder can be deleted.</summary>
    private static volatile bool _closed;
    private static readonly Thread Writer = StartWriter();

    /// <summary>
    /// Starts the writer thread (once, on first use) and makes sure the queue is written out at exit.
    /// </summary>
    private static Thread StartWriter()
    {
        var thread = new Thread(WriteLoop) { IsBackground = true, Name = "PhoneMic log" };
        thread.Start();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush();
        return thread;
    }

    /// <summary>
    /// Adds a time-stamped line. Never blocks: the line is queued for the writer thread (and dropped if 20 000
    /// lines are already waiting, which only a broken disk would cause).
    /// </summary>
    public static void Write(string message)
    {
        if (_closed) return;
        _ = Writer; // started with the first line
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  {message}";
        if (Pending.TryAdd(line)) Interlocked.Increment(ref _queued); // a full queue drops the line
    }

    /// <summary>Waits (up to the time given) until every line so far is in the file: before exiting.</summary>
    public static void Flush(int timeoutMs = 2000)
    {
        long target = Interlocked.Read(ref _queued);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (Interlocked.Read(ref _written) < target && clock.ElapsedMilliseconds < timeoutMs) Thread.Sleep(5);
    }

    /// <summary>
    /// Writes out what is queued and stops logging for good: for uninstalling, before the log's folder is
    /// deleted (otherwise the writer could hold the file open, or make it again right after the delete).
    /// </summary>
    public static void Close()
    {
        Flush();
        _closed = true;
        lock (Gate) { } // a write already under way finishes first
    }

    /// <summary>
    /// The writer thread: takes lines as they come, up to 500 at a time, and appends them to the file.
    /// </summary>
    private static void WriteLoop()
    {
        var batch = new StringBuilder();
        foreach (var first in Pending.GetConsumingEnumerable())
        {
            batch.Clear();
            batch.Append(first).Append(Environment.NewLine);
            int count = 1;
            while (count < 500 && Pending.TryTake(out var more))
            {
                batch.Append(more).Append(Environment.NewLine);
                count++;
            }
            try
            {
                // After Close the lines are dropped: the folder is being deleted.
                lock (Gate) if (!_closed)
                {
                    Directory.CreateDirectory(Folder);
                    var info = new FileInfo(FilePath);
                    if (info.Exists && info.Length > 512 * 1024)
                    {
                        // The previous half megabyte stays as phonemic.log.1: the history of a problem is kept.
                        string older = FilePath + ".1";
                        if (File.Exists(older)) File.Delete(older);
                        File.Move(FilePath, older);
                    }
                    File.AppendAllText(FilePath, batch.ToString());
                }
            }
            catch
            {
                // Logging must never break the app.
            }
            Interlocked.Add(ref _written, count);
        }
    }
}

/// <summary>A saved copy of all advanced audio settings.</summary>
public sealed class AudioProfile
{
    //The settings it holds, with the same meaning as in <see cref="Settings"/>.
    public bool EchoCancel { get; set; }
    public bool Dereverb { get; set; }
    public int DereverbAmount { get; set; }
    public bool Compressor { get; set; }
    public int CompressorAmount { get; set; }
    public int LimiterDb { get; set; }
    public bool Equalizer { get; set; }
    public EqBand[] EqBands { get; set; } = EqBand.Create();
    public int EqPreset { get; set; }
    public bool HighPass { get; set; }
    public bool Gate { get; set; }
    public int GateDb { get; set; }
    public bool AutoGain { get; set; }
    public bool DeEsser { get; set; }
    public int DeEsserAmount { get; set; }

    /// <summary>Noise suppression (RNNoise) and how much of it; null in profiles saved before it was part of them.</summary>
    public bool? NoiseSuppression { get; set; }
    public int? NoiseStrength { get; set; }

    /// <summary>
    /// A profile holding the current advanced audio settings.
    /// </summary>
    public static AudioProfile From(Settings s) => new()
    {
        EchoCancel = s.EchoCancel, Dereverb = s.Dereverb, DereverbAmount = s.DereverbAmount,
        Compressor = s.Compressor, CompressorAmount = s.CompressorAmount, LimiterDb = s.LimiterDb,
        Equalizer = s.Equalizer, EqBands = s.EqBands.Select(b => b.Copy()).ToArray(), EqPreset = s.EqPreset,
        HighPass = s.HighPass, Gate = s.Gate, GateDb = s.GateDb, AutoGain = s.AutoGain,
        DeEsser = s.DeEsser, DeEsserAmount = s.DeEsserAmount,
        NoiseSuppression = s.NoiseGate, NoiseStrength = s.NoiseStrength
    };

    /// <summary>
    /// Puts this profile's settings into <paramref name="s"/>; noise suppression only if the profile has it.
    /// </summary>
    public void ApplyTo(Settings s)
    {
        s.EchoCancel = EchoCancel; s.Dereverb = Dereverb; s.DereverbAmount = DereverbAmount;
        s.Compressor = Compressor; s.CompressorAmount = CompressorAmount; s.LimiterDb = LimiterDb;
        s.Equalizer = Equalizer; s.EqPreset = EqPreset;
        s.EqBands = EqBand.Valid(EqBands) ? EqBands.Select(b => b.Copy()).ToArray() : EqBand.Create();
        s.HighPass = HighPass; s.Gate = Gate; s.GateDb = GateDb; s.AutoGain = AutoGain;
        s.DeEsser = DeEsser; s.DeEsserAmount = DeEsserAmount;
        if (NoiseSuppression is { } suppression) s.NoiseGate = suppression;
        if (NoiseStrength is { } strength) s.NoiseStrength = Math.Clamp(strength, 0, 100);
    }
}

/// <summary>
/// The advanced audio settings as they travel between the PC and the phone (JSON), so both apps show and
/// change the same thing. The PC applies the effects; the phone is a second set of controls for them.
/// </summary>
public sealed class AudioState
{
    [JsonPropertyName("hp")] public bool HighPass { get; set; }
    [JsonPropertyName("gate")] public bool Gate { get; set; }
    [JsonPropertyName("gateDb")] public int GateDb { get; set; } = -45;
    [JsonPropertyName("agc")] public bool AutoGain { get; set; }
    [JsonPropertyName("eq")] public bool Equalizer { get; set; }
    [JsonPropertyName("eqF")] public double[]? EqFrequencies { get; set; }
    [JsonPropertyName("eqG")] public double[]? EqGains { get; set; }
    [JsonPropertyName("eqQ")] public double[]? EqWidths { get; set; }
    [JsonPropertyName("eqPreset")] public int EqPreset { get; set; }
    [JsonPropertyName("de")] public bool DeEsser { get; set; }
    [JsonPropertyName("deAmt")] public int DeEsserAmount { get; set; } = 50;
    [JsonPropertyName("comp")] public bool Compressor { get; set; }
    [JsonPropertyName("compAmt")] public int CompressorAmount { get; set; } = 50;
    [JsonPropertyName("lim")] public int LimiterDb { get; set; } = -1;
    [JsonPropertyName("echo")] public bool EchoCancel { get; set; }
    [JsonPropertyName("rev")] public bool Dereverb { get; set; }
    [JsonPropertyName("revAmt")] public int DereverbAmount { get; set; } = 40;
    [JsonPropertyName("profile")] public int Profile { get; set; }
    [JsonPropertyName("saved")] public bool[]? Saved { get; set; }

    /// <summary>Tells the phone that this PC applies the volume too (in full precision, before the limiter).</summary>
    [JsonPropertyName("pcGain")] public bool PcGain { get; set; } = true;

    /// <summary>
    /// The current advanced audio settings, as sent to the phone.
    /// </summary>
    public static AudioState From(Settings s) => new()
    {
        HighPass = s.HighPass, Gate = s.Gate, GateDb = s.GateDb, AutoGain = s.AutoGain,
        Equalizer = s.Equalizer,
        EqFrequencies = s.EqBands.Select(b => b.Frequency).ToArray(),
        EqGains = s.EqBands.Select(b => b.Gain).ToArray(),
        EqWidths = s.EqBands.Select(b => b.Width).ToArray(),
        EqPreset = s.EqPreset,
        DeEsser = s.DeEsser, DeEsserAmount = s.DeEsserAmount,
        Compressor = s.Compressor, CompressorAmount = s.CompressorAmount, LimiterDb = s.LimiterDb,
        EchoCancel = s.EchoCancel, Dereverb = s.Dereverb, DereverbAmount = s.DereverbAmount,
        Profile = s.ProfileIndex,
        Saved = s.Profiles.Select(p => p != null).ToArray()
    };

    /// <summary>Takes the phone's values over. Profiles themselves stay on the PC.</summary>
    public void ApplyTo(Settings s)
    {
        s.HighPass = HighPass; s.Gate = Gate; s.GateDb = Math.Clamp(GateDb, -60, -20); s.AutoGain = AutoGain;
        s.Equalizer = Equalizer; s.EqPreset = Math.Clamp(EqPreset, 0, 5);
        int count = EqBand.DefaultFrequencies.Length;
        if (EqFrequencies?.Length == count && EqGains?.Length == count && EqWidths?.Length == count)
        {
            var bands = new EqBand[count];
            for (int i = 0; i < count; i++)
            {
                bands[i] = new EqBand
                {
                    Frequency = Math.Clamp(EqFrequencies[i], 20, 20000),
                    Gain = Math.Clamp(EqGains[i], -12, 12),
                    Width = Math.Clamp(EqWidths[i], 0.3, 6)
                };
            }
            s.EqBands = bands;
        }
        s.DeEsser = DeEsser; s.DeEsserAmount = Math.Clamp(DeEsserAmount, 0, 100);
        s.Compressor = Compressor; s.CompressorAmount = Math.Clamp(CompressorAmount, 0, 100);
        s.LimiterDb = Math.Clamp(LimiterDb, -12, 0);
        s.EchoCancel = EchoCancel; s.Dereverb = Dereverb; s.DereverbAmount = Math.Clamp(DereverbAmount, 0, 100);
    }
}

/// <summary>A phone this PC has connected to.</summary>
public sealed class KnownPhone
{
    //Its id (sent in the OK frame), name (the phone's model), last address and port, which stored key is
    //its (see Settings.KeyTag) and when it was last connected.
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Address { get; set; } = "";
    public int Port { get; set; }
    public string KeyTag { get; set; } = "";
    public DateTime LastSeen { get; set; }

    /// <summary>
    /// What the list in Settings shows: name (or short id) and last address.
    /// </summary>
    public override string ToString() =>
        (Name.Length > 0 ? Name : "Phone " + Id[..Math.Min(6, Id.Length)]) + (Address.Length > 0 ? " — " + Address : "");
}

/// <summary>Everything the app remembers between launches.</summary>
public sealed class Settings
{
    //Connection mode (ConnectionMode as a number), phone address and port typed in the Wi-Fi fields.
    public int Mode { get; set; }
    public string Host { get; set; } = "";
    public int Port { get; set; } = 28282;

    /// <summary>The id of the phone last connected (it answers searches with it); empty = none yet.</summary>
    public string PhoneId { get; set; } = "";

    /// <summary>The phones this PC has connected to: name, last address, and which stored key is theirs.</summary>
    public List<KnownPhone> Phones { get; set; } = new();

    /// <summary>A short, harmless reference to a pairing key (the key itself stays in the protected list).</summary>
    public static string KeyTag(string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.Trim())))[..12];

    /// <summary>Notes a phone that just connected (by its id) with its name, address and key.</summary>
    public void RememberPhone(PhoneInfo phone, string? address, int port)
    {
        if (phone.Id.Length == 0) return;
        Phones ??= new List<KnownPhone>();
        var known = Phones.FirstOrDefault(p => p.Id == phone.Id);
        if (known == null)
        {
            known = new KnownPhone { Id = phone.Id };
            Phones.Add(known);
        }
        if (phone.Name.Length > 0) known.Name = phone.Name;
        if (!string.IsNullOrEmpty(address)) known.Address = address;
        known.Port = port;
        known.KeyTag = phone.KeyTag;
        known.LastSeen = DateTime.Now;
        // As many as there are keys, newest first.
        Phones = Phones.OrderByDescending(p => p.LastSeen).Take(8).ToList();
    }

    /// <summary>Forgets one phone: its entry and its key. It has to be allowed on the phone again.</summary>
    public void ForgetPhone(string id)
    {
        var known = Phones.FirstOrDefault(p => p.Id == id);
        if (known == null) return;
        Phones.Remove(known);
        PairKey = string.Join('\n', PairKeys().Where(k => KeyTag(k) != known.KeyTag));
        if (PhoneId == id) PhoneId = "";
    }

    /// <summary>Delay or steadiness of the playback queue: 0 = low delay, 1 = balanced, 2 = steady (see LatencyPresets).</summary>
    public int LatencyPreset { get; set; } = 1;

    /// <summary>Secret handed over by the phone once the user allowed this PC there (kept in memory only).</summary>
    public string PairKey = ""; // a field, so the serializer leaves it out; one key per line, newest first

    /// <summary>The keys of every phone that allowed this PC.</summary>
    public string[] PairKeys() => PairKey.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Adds a phone's key (at most eight are kept; the ones used longest ago go first).</summary>
    public void RememberPairKey(string key)
    {
        key = key.Trim();
        if (key.Length == 0) return;
        PairKey = string.Join('\n', new[] { key }.Concat(PairKeys().Where(k => k != key)).Take(8));
    }

    /// <summary>The pairing key as stored on disk: encrypted by Windows for the current user (DPAPI).</summary>
    public string PairKeyProtected { get; set; } = "";

    /// <summary>Plain-text key written by older versions; read once, then removed.</summary>
    [JsonPropertyName("PairKey")]
    public string LegacyPairKey { get; set; } = "";

    //Theme: 0 like Windows, 1 light, 2 dark. Palette: 0 Windows accent colour, 1-7 presets (Theme.Palettes),
    //8 own hue.
    public int Theme { get; set; }
    public int Palette { get; set; }

    /// <summary>Appearance fine-tuning: own hue (0-360), colour intensity, background tint, corner roundness.</summary>
    public double CustomHue { get; set; } = 265;
    public double Vividness { get; set; } = 1.0;
    public double SurfaceTint { get; set; } = 1.0;
    public double Roundness { get; set; } = 1.0;
    public bool TrueBlack { get; set; }

    /// <summary>Matte glass window (Windows 11): the desktop shows through, blurred.</summary>
    public bool Glass { get; set; } = true;

    /// <summary>Advanced audio settings (see AudioEffects).</summary>
    public bool EchoCancel { get; set; }

    /// <summary>Echo cancellation by WebRTC's AEC3 (PhoneMicAec.dll); off = the built-in spectral one.</summary>
    public bool EchoWebRtc { get; set; } = true;
    //Reverb reduction and how much; the compressor and how much (0-100).
    public bool Dereverb { get; set; }
    public int DereverbAmount { get; set; } = 40;
    public bool Compressor { get; set; }
    public int CompressorAmount { get; set; } = 50;
    /// <summary>Loudest level the compressor's limiter lets through, in dB (-12 to 0).</summary>
    public int LimiterDb { get; set; } = -1;
    //Equalizer on, its six points, and the preset last chosen (0 = own curve).
    public bool Equalizer { get; set; }
    public EqBand[] EqBands { get; set; } = EqBand.Create();
    public int EqPreset { get; set; }
    //High-pass filter (cuts rumble below 80 Hz) and the noise gate.
    public bool HighPass { get; set; }
    public bool Gate { get; set; }

    /// <summary>Level in dB above which the gate opens (-60 to -20).</summary>
    public int GateDb { get; set; } = -45;
    //Automatic level, the de-esser and how much.
    public bool AutoGain { get; set; }
    public bool DeEsser { get; set; }
    public int DeEsserAmount { get; set; } = 50;

    /// <summary>Three saved audio set-ups (call, recording, streaming); null = nothing saved in that slot.</summary>
    public AudioProfile?[] Profiles { get; set; } = new AudioProfile?[3];
    /// <summary>
    /// Profile slot selected last (0-2).
    /// </summary>
    public int ProfileIndex { get; set; }

    /// <summary>0 = same as Windows, 1 = English, 2 = Russian.</summary>
    public int Language { get; set; }

    /// <summary>The playback device chosen by hand (Windows device id); empty = pick the virtual cable.</summary>
    public string OutputDeviceId { get; set; } = "";

    //"Hear myself"; noise suppression (RNNoise; the old name is kept for existing settings files); connect when
    //PhoneMic starts; reconnect after a drop; the window's close button hides to the tray; the one-time tray
    //hint was shown.
    public bool Monitor { get; set; }
    public bool NoiseGate { get; set; }
    public bool AutoConnect { get; set; }
    public bool Reconnect { get; set; } = true;
    public bool CloseToTray { get; set; } = true;
    public bool TrayHintShown { get; set; }
    /// <summary>How much of the noise suppression's result is used, in % (the rest is the untouched sound).</summary>
    public int NoiseStrength { get; set; } = 100;

    /// <summary>The Windows mute of the virtual microphone and the phone's mute follow each other.</summary>
    public bool FollowWindowsMute { get; set; } = true;

    /// <summary>A short sound on the speakers when the shortcut mutes or unmutes.</summary>
    public bool MuteSound { get; set; } = true;

    /// <summary>The small mute indicator on top of other windows, and where it was left (null: not moved yet).</summary>
    public bool ShowOverlay { get; set; }
    public double? OverlayLeft { get; set; }
    public double? OverlayTop { get; set; }

    /// <summary>
    /// The mute shortcut is on.
    /// </summary>
    public bool Hotkey { get; set; }

    /// <summary>Mute shortcut: modifier mask (Alt 1, Ctrl 2, Shift 4, Win 8) and virtual key code; 0 = not set.</summary>
    public int HotkeyModifiers { get; set; }
    public int HotkeyKey { get; set; }

    /// <summary>Hold the shortcut to talk; the phone is muted the rest of the time.</summary>
    public bool PushToTalk { get; set; }

    /// <summary>PhoneMic installed the virtual cable driver itself, so it may also remove it.</summary>
    public bool CableByPhoneMic { get; set; }

    /// <summary>
    /// settings.json; the save before is kept as settings.json.bak. <see cref="SaveGate"/>: one writer at a time.
    /// </summary>
    private static string FilePath => Path.Combine(Log.Folder, "settings.json");
    private static readonly object SaveGate = new();

    /// <summary>
    /// Reads the settings (falling back to the backup copy if the file is damaged) and decrypts the pairing
    /// keys. Defaults when there is nothing readable.
    /// </summary>
    public static Settings Load()
    {
        try
        {
            // The file itself, or - if it is missing or damaged - the copy kept from the save before.
            Settings? settings = null;
            foreach (var path in new[] { FilePath, FilePath + ".bak" })
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    var candidate = File.ReadAllText(path);
                    if (candidate.TrimStart().StartsWith('{')) settings = JsonSerializer.Deserialize<Settings>(candidate);
                    if (settings != null) break;
                }
                catch
                {
                }
            }
            if (settings != null)
            {
                settings.PairKey = settings.LegacyPairKey;
                if (settings.PairKeyProtected.Length > 0)
                {
                    try
                    {
                        var plain = ProtectedData.Unprotect(
                            Convert.FromBase64String(settings.PairKeyProtected), null, DataProtectionScope.CurrentUser);
                        settings.PairKey = Encoding.UTF8.GetString(plain);
                    }
                    catch
                    {
                        // Copied from another PC or user: the phone will simply ask for approval again.
                    }
                }
                return settings;
            }
        }
        catch
        {
        }
        return new Settings();
    }

    /// <summary>
    /// Writes the settings, pairing keys encrypted for this Windows user. Errors are ignored: settings are a
    /// convenience and must never stop the app.
    /// </summary>
    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Log.Folder);
            LegacyPairKey = "";
            PairKeyProtected = PairKey.Length == 0
                ? ""
                : Convert.ToBase64String(ProtectedData.Protect(
                    Encoding.UTF8.GetBytes(PairKey), null, DataProtectionScope.CurrentUser));
            // Written beside the file and swapped in whole, one writer at a time: a crash or a kill in the
            // middle (the updater closes the app) can no longer leave an empty file and lose everything.
            lock (SaveGate)
            {
                string fresh = FilePath + ".tmp";
                File.WriteAllText(fresh, JsonSerializer.Serialize(this));
                if (File.Exists(FilePath)) File.Replace(fresh, FilePath, FilePath + ".bak");
                else File.Move(fresh, FilePath);
            }
        }
        catch
        {
        }
    }
}
