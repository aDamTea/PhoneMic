// PhoneMic for Windows - the engine: one phone connection from connecting to playing, without any window.
//
// The data path of one block of the phone's sound:
//   connection frame or UDP datagram -> decrypt -> AudioSequencer (order, holes) -> AudioDecoder (Opus/PCM,
//   loss concealment) -> AudioEffects.ProcessBefore (echo, reverb) -> noise suppression (RNNoise) ->
//   AudioEffects.ProcessAfter (volume, EQ, compressor...) -> AudioPlayer (jitter queue) -> virtual cable,
//   plus the "hear myself" monitor and the level meters.
// Beside it run the pinger (round trip, delay estimate, statistics every 2 s), the datagram keep-alive and
// the handling of control frames from the phone (mute, battery, volume, audio settings, calls).

using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using NAudio.CoreAudioApi;

namespace PhoneMic;

/// <summary>What the engine needs from the window. Everything here is read on the UI thread.</summary>
public interface IEngineHost
{
    /// <summary>Runs an action on the UI thread, later (never inline).</summary>
    void Post(Action action);

    //The connection settings chosen in the window: mode, playback device, paired Bluetooth device.
    ConnectionMode Mode { get; }
    OutputDevice? ChosenOutput { get; }
    string? BluetoothId { get; }

    /// <summary>The phone's address as typed or found (Wi-Fi), and the port.</summary>
    string Host { get; }
    string PortText { get; }

    /// <summary>Searches the network and fills in <see cref="Host"/> and <see cref="PortText"/>.</summary>
    Task<bool> FindPhoneAsync(bool quiet, bool sameOnly);
}

/// <summary>A snapshot of the link for the "Connection details" view, made every two seconds.</summary>
public sealed record LinkDiagnostics(
    ConnectionMode Mode, bool Datagrams, StreamFormat Format, int PhoneBitrate, int RoundTripMs, int DelayMs,
    double QueuedMs, double MarginMs, double LongestWaitMs, double RecentPacketLossPercent, double AudioLossPercent,
    long PacketsPatched, long PacketsInStalls, long SecondCopies, long PutBackInOrder);

/// <summary>
/// Everything about one phone connection, without any window: connecting and reconnecting, the handshake,
/// the sound from the connection and from datagrams, the playback device and the "hear myself" player,
/// effects, pings and statistics. The window gives commands and shows what the events and properties say.
///
/// Threads: the public methods are called on the UI thread, and the connect loop runs there between its
/// awaits. Events are raised on the UI thread too (from the sound threads through <see cref="IEngineHost.Post"/>),
/// except <see cref="Tap"/>, which the sound thread calls directly.
/// </summary>
public sealed class PhoneMicEngine
{
    //The shared settings (read live) and the window it reports to.
    private readonly Settings _settings;
    private readonly IEngineHost _host;

    /// <summary>
    /// An engine that is idle until <see cref="ConnectLoopAsync"/> is called.
    /// </summary>
    public PhoneMicEngine(Settings settings, IEngineHost host)
    {
        _settings = settings;
        _host = host;
    }

    // ------------------------------------------------------------------ state shown by the window

    //The whole connect loop (cancelled by Disconnect) and the current attempt within it.
    private CancellationTokenSource? _session;
    private CancellationTokenSource? _attempt;
    /// <summary>
    /// The open session's channel; null while not connected (that is what Connected means).
    /// </summary>
    private SecureChannel? _channel;
    /// <summary>
    /// The playback device is being exchanged: the session survives the old player's failure.
    /// </summary>
    private bool _switchOutput;
    private bool _askApproval;   // the phone turned every stored key down: ask its user once more
    private int _settleMs;       // wait this long before the next attempt (after waking up)
    //When the PC last woke from sleep (TickCount64) and the longest wait between blocks for the diagnostics.
    private long _wokeAt = -100000;
    private double _longestWaitMs;

    // "Hear myself": a second player on the default playback device, fed by the streaming thread.
    private readonly object _monitorGate = new();
    //The monitor player (under _monitorGate), whether it is wanted, and the session's format and device
    //(the monitor stays off when the session already plays on the default device).
    private AudioPlayer? _monitor;
    private bool _monitorWanted;
    private (int Rate, int Channels)? _sessionFormat;
    private string? _sessionOutputId;

    // The session's player. It can be exchanged while the phone stays connected (another playback device).
    private readonly object _playerGate = new();
    private AudioPlayer? _player;
    //About the session: its stream format and mode, whether sound comes as datagrams right now, whether it
    //goes into a virtual cable, and its effects chain.
    private StreamFormat? _sessionStream;
    private ConnectionMode _sessionMode;
    private volatile bool _sessionDatagrams;
    private volatile bool _sessionCable;
    private AudioEffects? _sessionEffects;

    /// <summary>The connect loop is running (connected, connecting or waiting to try again).</summary>
    public bool Running => _session != null;

    /// <summary>A phone is connected and streaming.</summary>
    public bool Connected => _channel != null;

    /// <summary>
    /// The phone's microphone is muted (as last reported by the phone).
    /// </summary>
    public volatile bool PhoneMuted;
    /// <summary>The phone paused the sound for a call on it.</summary>
    public volatile bool InCall;

    /// <summary>
    /// Push-to-talk is in charge (set by the window: the option is on and its shortcut is registered). The
    /// phone is then left unmuted and keeps sending; this PC silences the sound itself while the shortcut is
    /// not held, so pressing and releasing take effect at once instead of after a round trip to the phone.
    /// </summary>
    public bool PushToTalk
    {
        get => _pushToTalk;
        set
        {
            if (_pushToTalk == value) return;
            _pushToTalk = value;
            _talking = false;
            StateChanged?.Invoke();
        }
    }
    private volatile bool _pushToTalk;
    /// <summary>The push-to-talk shortcut is held.</summary>
    private volatile bool _talking;
    /// <summary>When the shortcut was let go (Environment.TickCount64), for the release tail.</summary>
    private long _releasedAt;

    /// <summary>
    /// Push-to-talk: the shortcut was pressed (true) or let go (false). The sound opens or closes with the next
    /// block. On release, what is still on its way from the phone (said before letting go) gets through first.
    /// </summary>
    public void SetTalking(bool talking)
    {
        if (_talking == talking) return;
        if (!talking) Interlocked.Exchange(ref _releasedAt, Environment.TickCount64);
        _talking = talking;
        StateChanged?.Invoke();
    }

    /// <summary>Push-to-talk holds the sound back right now (the shortcut is not held).</summary>
    public bool PushToTalkClosed => _pushToTalk && !_talking;

    /// <summary>Nothing of the phone's sound goes out: muted on the phone, or push-to-talk not held.</summary>
    public bool Muted => PhoneMuted || PushToTalkClosed;
    //The phone's battery in % (-1 unknown) and whether it is charging.
    public int Battery { get; private set; } = -1;
    public bool Charging { get; private set; }
    /// <summary>Less than 90 % of the sound arrived in the last ten seconds.</summary>
    public bool Unstable { get; private set; }
    //Estimated mouth-to-PC delay in ms, and the share of sound lost in the last ten seconds (-1 unknown).
    public int DelayMs { get; private set; } = -1;
    public double LossPercent { get; private set; } = -1;
    /// <summary>The phone's Opus bitrate right now (it follows the network); 0 = unknown or uncompressed.</summary>
    public int PhoneBitrate { get; private set; }
    /// <summary>
    /// The status line while connected ("" when not). Put together when asked, so it follows a change of
    /// language during the session.
    /// </summary>
    public string ConnectedText => _connectedFormat is { } shown
        ? L.F("S_Connected", (shown.Rate / 1000.0).ToString("0.#"), shown.Codec)
        : "";
    /// <summary>The connected phone's name ("" when not connected).</summary>
    public string PhoneName { get; private set; } = "";
    /// <summary>Sample rate and codec name for <see cref="ConnectedText"/>; null when not connected.</summary>
    private (int Rate, string Codec)? _connectedFormat;
    /// <summary>
    /// The latest "Connection details" snapshot (null when not connected).
    /// </summary>
    public LinkDiagnostics? Diagnostics { get; private set; }
    //The session's stream format and playback device id (null when not connected).
    public StreamFormat? Format => _sessionStream;
    public string? OutputId => _sessionOutputId;

    /// <summary>The sound goes into a virtual cable (other programs record it as a microphone).</summary>
    public bool IntoCable => _sessionCable;

    /// <summary>The volume slider in %, applied here to the sound (set by the window).</summary>
    public volatile int VolumePercent = 100;

    /// <summary>Every block of sound as it arrived, before any processing (the test recording). Sound thread.</summary>
    public Action<byte[], int, StreamFormat>? Tap;

    // ------------------------------------------------------------------ events (UI thread)

    //Status text for the window; the connect loop started or ended; a phone connected; it disconnected;
    //battery, mute, delay or call state changed (redraw); the level meters (left, right, compressor dB).
    public event Action<string>? StatusChanged;
    public event Action<bool>? RunningChanged;
    public event Action? SessionStarted;
    public event Action? SessionEnded;
    public event Action? StateChanged;
    public event Action<double, double, double>? Levels;
    /// <summary>The phone said whether it is muted, and whether that changed.</summary>
    public event Action<bool, bool>? MuteReported;
    /// <summary>The phone said its volume, in %.</summary>
    public event Action<int>? PhoneVolume;
    //The phone changed the advanced audio settings (JSON); it asked to load or save a profile (action, slot).
    public event Action<string>? RemoteAudioSettings;
    public event Action<int, int>? RemoteProfile;
    /// <summary>The sound moved to another playback device while connected.</summary>
    public event Action<string>? OutputChanged;

    /// <summary>
    /// Raises <see cref="StatusChanged"/> (called on the UI thread).
    /// </summary>
    private void Status(string text) => StatusChanged?.Invoke(text);

    /// <summary>
    /// Runs <paramref name="action"/> on the UI thread later.
    /// </summary>
    private void Post(Action action) => _host.Post(action);

    // ------------------------------------------------------------------ commands

    /// <summary>
    /// Ends the connect loop: the session closes and nothing is retried.
    /// </summary>
    public void Disconnect() => _session?.Cancel();

    /// <summary>The PC woke up from sleep: the connection and the playback stream may look alive and be dead.</summary>
    public void Wake()
    {
        if (_attempt == null || _session == null) return;
        Log.Write("woke up from sleep: connecting afresh");
        _wokeAt = Environment.TickCount64;
        // Wi-Fi needs a few seconds after waking to find its network again.
        _settleMs = _host.Mode is ConnectionMode.Wifi or ConnectionMode.WifiDirect ? 3000 : 1000;
        _switchOutput = true; // the "connect again at once" path
        try { _attempt.Cancel(); } catch { }
    }

    /// <summary>
    /// Another playback device was chosen: move the running session's sound there, or - when that cannot be
    /// done in place - connect again to it.
    /// </summary>
    public void ChangeOutput(OutputDevice chosen)
    {
        if (_channel == null || _attempt == null || chosen.Id == _sessionOutputId || SwapOutput(chosen)) return;
        _switchOutput = true;
        try { _attempt.Cancel(); } catch { }
    }

    /// <summary>"Hear myself" switched on or off.</summary>
    public void SetMonitor(bool wanted)
    {
        _monitorWanted = wanted;
        UpdateMonitor();
    }

    /// <summary>The default playback device changed: echo cancellation may have to listen elsewhere.</summary>
    public void RecheckEcho()
    {
        _sessionEffects?.RecheckReference();
        UpdateMonitor();
    }

    /// <summary>The latency preset changed: applies to the running session at once.</summary>
    public void ApplyLatency()
    {
        if (_sessionStream == null) return;
        lock (_playerGate) ApplyLatency(_player, _sessionMode, _sessionDatagrams);
    }

    /// <summary>Tells the phone the volume slider's new value (in %).</summary>
    public async Task SendVolumeAsync(int percent)
    {
        var channel = _channel;
        var session = _session;
        if (channel == null || session == null) return;
        try
        {
            await channel.SendAsync(Frame.Gain, new[] { (byte)(percent >> 8), (byte)percent }, session.Token);
        }
        catch (Exception ex)
        {
            Log.Write("volume failed: " + ex.Message);
        }
    }

    /// <summary>A virtual cable or mixer that other programs record from.</summary>
    public static bool IsCable(string name) =>
        name.Contains(DriverSetup.CableMarker, StringComparison.OrdinalIgnoreCase)
        || name.Contains("CABLE", StringComparison.OrdinalIgnoreCase)
        || name.Contains("VoiceMeeter", StringComparison.OrdinalIgnoreCase);

    /// <summary>Runs something once when a "using" scope ends.</summary>
    private sealed class Scope : IDisposable
    {
        /// <summary>
        /// The action, until it has run.
        /// </summary>
        private Action? _action;
        /// <summary>
        /// Runs <paramref name="action"/> when disposed.
        /// </summary>
        public Scope(Action action) => _action = action;

        /// <summary>
        /// Runs the action (once).
        /// </summary>
        public void Dispose()
        {
            var action = _action;
            _action = null;
            action?.Invoke();
        }
    }

    // ------------------------------------------------------------------ the session

    /// <summary>
    /// Connects and, when enabled, keeps reconnecting after a drop. A manual attempt that fails before
    /// ever connecting stops with the error; an automatic one (launch) keeps trying until the phone appears.
    /// Call on the UI thread; it runs there between its awaits, like the host's own code.
    /// </summary>
    public async Task ConnectLoopAsync(bool automatic)
    {
        if (_session != null) return;
        if (_host.ChosenOutput is null)
        {
            Status(L.T("S_SelectOutput"));
            return;
        }

        var session = new CancellationTokenSource();
        _session = session;
        RunningChanged?.Invoke(true);

        string final = L.T("S_Disconnected");
        bool everConnected = false;
        bool pairingRetried = false;
        int failures = 0;
        try
        {
            while (true)
            {
                bool retry;
                // One token per attempt: everything that belongs to this attempt (the ping loop too) stops
                // with it, and choosing another playback device can end just this attempt.
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
                _attempt = attempt;
                try
                {
                    // The device chosen now - it may have changed since the last attempt.
                    if (_host.ChosenOutput is not { } output)
                        throw new InvalidOperationException(L.T("S_SelectOutput"));
                    await RunSessionAsync(output, attempt.Token, () =>
                    {
                        everConnected = true;
                        failures = 0;
                    });
                    final = L.T("S_PhoneClosed");
                    retry = true;
                }
                catch (Exception) when (session.IsCancellationRequested)
                {
                    final = L.T("S_Disconnected");
                    break;
                }
                catch (Exception) when (_switchOutput)
                {
                    // Another playback device was chosen, or the PC woke up: connect again at once. After
                    // sleep Wi-Fi needs a few seconds to find its network again, so wait for that first.
                    _switchOutput = false;
                    EndSession();
                    int settle = _settleMs;
                    _settleMs = 0;
                    if (settle > 0)
                    {
                        Status(L.T("S_Connecting"));
                        try
                        {
                            await Task.Delay(settle, session.Token);
                        }
                        catch
                        {
                            final = L.T("S_Disconnected");
                            break;
                        }
                    }
                    continue;
                }
                catch (PairingResetException) when (!pairingRetried)
                {
                    pairingRetried = true; // the phone forgot us: ask for approval once more, right away
                    _askApproval = true;
                    continue;
                }
                catch (DeclinedException ex)
                {
                    final = ex.Message;
                    break;
                }
                catch (EndOfStreamException)
                {
                    final = L.T("S_PhoneClosed");
                    retry = true;
                }
                catch (Exception ex)
                {
                    Log.Write("session error: " + ex);
                    final = ex is PairingResetException ? L.T("S_Declined") : ex.Message;
                    // Problems the user has to fix (no adb, nothing selected…) are not retried after a manual press.
                    retry = automatic || ex is not InvalidOperationException;
                }
                finally
                {
                    _attempt = null;
                    try { attempt.Cancel(); } catch { }
                }

                EndSession();
                // Right after waking up the first tries may fail while the network comes back: they are
                // repeated for half a minute even when reconnecting is switched off.
                bool justWoke = Environment.TickCount64 - _wokeAt < 30000;
                if (!retry || !(_settings.Reconnect || justWoke) || !(automatic || everConnected)) break;

                Status(final + " " + L.T("S_Retrying"));
                try
                {
                    // 3 s at first, then slower (up to 20 s) so a phone that stays away is not polled hard.
                    failures++;
                    await Task.Delay(Math.Min(3000 + 2000 * (failures - 1), 20000), session.Token);
                }
                catch
                {
                    final = L.T("S_Disconnected");
                    break;
                }
            }
        }
        finally
        {
            Log.Write("connection ended: " + final);
            EndSession();
            _session = null;
            session.Dispose();
            RunningChanged?.Invoke(false);
            Status(final);
        }
    }

    /// <summary>Forgets the session that just ended; the host resets what it shows.</summary>
    private void EndSession()
    {
        _channel = null;
        PhoneMuted = false;
        InCall = false;
        _sessionEffects = null;
        _sessionStream = null;
        Battery = -1;
        Unstable = false;
        DelayMs = -1;
        LossPercent = -1;
        PhoneBitrate = 0;
        Diagnostics = null;
        _connectedFormat = null;
        PhoneName = "";
        _sessionFormat = null;
        _sessionOutputId = null;
        UpdateMonitor();
        SessionEnded?.Invoke();
    }

    /// <summary>
    /// One session from connecting to the end of the connection:
    ///  1. open the connection (searching again once if the phone's Wi-Fi address changed);
    ///  2. handshake: key exchange, pairing or key proof, the sound format;
    ///  3. open the player, effects and noise suppression; send the phone this PC's audio settings;
    ///  4. run, side by side: the receive loop (frames from the connection), the datagram receiver, the
    ///     "still here" packets that keep datagrams coming, the 2-second pinger with the statistics, and the
    ///     flush task that releases packets held for reordering;
    ///  5. when any of them ends or <paramref name="ct"/> is cancelled, close the connection, wait for all of
    ///     them, and only then free the player and the filters.
    /// Errors (no phone, refused, connection lost) are thrown to the connect loop, which shows them and decides
    /// whether to try again.
    /// <paramref name="onConnected"/> runs once the sound is flowing.
    /// </summary>
    private async Task RunSessionAsync(OutputDevice? output, CancellationToken ct, Action onConnected)
    {
        var mode = _host.Mode;
        var bluetoothId = _host.BluetoothId;

        if (mode != ConnectionMode.Bluetooth)
        {
            if (!int.TryParse(_host.PortText.Trim(), out int port) || port < 1024 || port > 65535)
                throw new InvalidOperationException(L.T("S_PortInvalid"));
            Transports.TcpPort = port;
        }
        if (mode == ConnectionMode.Wifi && string.IsNullOrWhiteSpace(_host.Host))
        {
            if (!await _host.FindPhoneAsync(quiet: false, sameOnly: false)) throw new InvalidOperationException(L.T("S_NoPhoneFound"));
            if (int.TryParse(_host.PortText.Trim(), out int found)) Transports.TcpPort = found;
        }
        var host = _host.Host;

        Status(L.T("S_Connecting"));
        Log.Write($"connecting: {mode} {(mode == ConnectionMode.Wifi ? host : "")}");
        MicConnection opened;
        try
        {
            opened = await Transports.OpenAsync(mode, host, bluetoothId, ct);
        }
        catch (Exception ex) when (mode == ConnectionMode.Wifi && !ct.IsCancellationRequested &&
                                   ex is TimeoutException or System.Net.Sockets.SocketException)
        {
            // The phone may have a new address (DHCP): search again and retry once if it moved.
            if (!await _host.FindPhoneAsync(quiet: true, sameOnly: true) || _host.Host.Trim() == host.Trim()) throw;
            host = _host.Host;
            if (int.TryParse(_host.PortText.Trim(), out int moved)) Transports.TcpPort = moved;
            Log.Write("phone moved to " + host);
            opened = await Transports.OpenAsync(mode, host, bluetoothId, ct);
        }
        using var connection = opened;
        // Closing the connection unblocks any read that ignores the token.
        using var closeOnCancel = ct.Register(connection.Dispose);

        bool askAgain = _askApproval;
        _askApproval = false;
        var (channel, format, phone) = await Handshake.RunAsync(connection, _settings, askAgain, Status, ct);
        using var channelScope = channel;
        if (phone.Id.Length > 0) _settings.PhoneId = phone.Id; // saved with the rest once streaming starts
        _settings.RememberPhone(phone, mode == ConnectionMode.Wifi ? _host.Host.Trim() : null, Transports.TcpPort);

        var firstPlayer = output == null ? null : OpenPlayer(output.Id, format, mode, datagrams: false);
        lock (_playerGate) _player = firstPlayer;
        using var playerScope = new Scope(() =>
        {
            AudioPlayer? last;
            lock (_playerGate)
            {
                last = _player;
                _player = null;
            }
            last?.Dispose();
        });
        var decoder = new AudioDecoder(format);
        var suppressors = NoiseFilters.Create(format);
        using var suppressorScope = new Scope(() =>
        {
            foreach (var filter in suppressors)
            {
                try { filter.Dispose(); } catch { }
            }
        });
        using var effects = new AudioEffects(_settings, format.SampleRate, format.Channels) { OutputDeviceId = output?.Id };
        _sessionEffects = effects;

        string codecName = format.Codec == Frame.CodecOpus ? "Opus" : "PCM";
        Log.Write($"streaming: {format.SampleRate} Hz, {format.Channels} ch, {codecName} -> {output?.Name}");

        // Everything started for this session stops through this token, and is waited for before the
        // things declared above (player, filters, effects) are taken away.
        using WifiStreamingMode? steadyWifi = (mode is ConnectionMode.Wifi or ConnectionMode.WifiDirect)
            ? WifiStreamingMode.Start()
            : null;
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var live = ending.Token;
        UdpClient? udp = null;
        Task datagramTask = Task.CompletedTask, pingTask = Task.CompletedTask, helloTask = Task.CompletedTask,
            flushTask = Task.CompletedTask;
        try
        {
            _channel = channel;
            _sessionMode = mode;
            _sessionStream = format;
            _sessionDatagrams = false;
            // The phone gets this PC's audio settings before anything else, so that it never applies its own
            // effects to sound this PC is going to process as well.
            await channel.SendAsync(Frame.AudioSettings,
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(AudioState.From(_settings)), ct);
            PhoneMuted = false;
            InCall = false;
            _connectedFormat = (format.SampleRate, codecName);
            PhoneName = phone.Name;
            _sessionFormat = (format.SampleRate, format.Channels);
            _sessionOutputId = output?.Id;
            _sessionCable = output != null && IsCable(output.Name);
            UpdateMonitor();
            SessionStarted?.Invoke();
            onConnected();
            _talking = false; // push-to-talk starts silent (closed here, with the phone left unmuted)
            StateChanged?.Invoke();

            _settings.Mode = (int)mode;
            _settings.Port = Transports.TcpPort;
            _settings.Host = mode == ConnectionMode.Wifi ? host.Trim() : _settings.Host;
            _settings.Save();

            var link = new LinkStats();
            var linkClock = Stopwatch.StartNew();
            var audioGate = new object(); // one block of sound at a time, whichever way it arrived
            var sequencer = new AudioSequencer(); // each block played once, in order (guarded by audioGate)
            Exception? playerFault = null;

            // Over Wi-Fi, compressed sound may travel as single packets beside the connection. A packet lost
            // on the way then costs 10 ms that are patched over, instead of holding back everything behind it
            // until it has been sent again. The phone answers with the port it listens on.
            var remote = connection.Remote;
            if (format.Codec == Frame.CodecOpus && remote != null && !IPAddress.IsLoopback(remote.Address)
                && (mode is ConnectionMode.Wifi or ConnectionMode.WifiDirect))
            {
                try
                {
                    udp = new UdpClient(new IPEndPoint(connection.Local?.Address ?? IPAddress.Any, 0));
                    await channel.SendAsync(Frame.Udp, Array.Empty<byte>(), ct);
                    Log.Write("datagrams: offered to the phone, listening on " + udp.Client.LocalEndPoint);
                }
                catch (System.Net.Sockets.SocketException ex)
                {
                    udp = null;
                    Log.Write("no datagram socket: " + ex.Message);
                }
            }

            // Every 2 s: time the link with a ping, estimate the total delay, show it and tell the phone.
            var lossHistory = new Queue<(long Received, long Lost)>();
            pingTask = Task.Run(async () =>
            {
                long reportedAccepted = 0, reportedMissing = 0;
                try
                {
                    while (!live.IsCancellationRequested)
                    {
                        long pingAt = linkClock.ElapsedMilliseconds;
                        Interlocked.Exchange(ref link.PingSentAt, pingAt);
                        await channel.SendAsync(Frame.Ping, BitConverter.GetBytes(pingAt), live);
                        await Task.Delay(2000, live);

                        // Four pings without an answer: the phone is gone without saying so (out of range,
                        // Wi-Fi off). Windows would take minutes to notice; give up now and connect again.
                        if (linkClock.ElapsedMilliseconds - Interlocked.Read(ref link.LastPongAt) > 8000)
                        {
                            Log.Write("no answer from the phone for 8 s: closing the connection");
                            link.Dead = true;
                            connection.Dispose();
                            return;
                        }

                        AudioPlayer? current;
                        lock (_playerGate) current = _player;
                        // A playback device that stopped is noticed here as well - while muted no sound
                        // passes through that would run into it.
                        if (current?.Fault is { } silentFault)
                        {
                            playerFault ??= silentFault;
                            connection.Dispose();
                            return;
                        }
                        int estimate = EstimateDelay(format, current?.AverageQueuedMs ?? 0, link.RoundTripMs, _sessionCable) + effects.LatencyMs;
                        effects.EchoDelayHintMs = EchoDelayHint(format, link.RoundTripMs);
                        await channel.SendAsync(Frame.Delay, new[] { (byte)(estimate >> 8), (byte)estimate }, live);

                        // Packets missing in short holes over the last round - the kind spare copies can fill.
                        // The phone follows it with its bitrate and its spare copies. Nothing is said while
                        // nothing arrives (muted, a call): that is not a loss.
                        long accepted, missing, totalShort, totalStalls, totalRepeats, totalReordered;
                        lock (audioGate)
                        {
                            accepted = sequencer.Accepted;
                            missing = sequencer.MissingInShortHoles;
                            totalShort = sequencer.MissingInShortHoles;
                            totalStalls = sequencer.MissingInStalls;
                            totalRepeats = sequencer.Repeats;
                            totalReordered = sequencer.Reordered;
                        }
                        long expected = (accepted - reportedAccepted) + (missing - reportedMissing);
                        double recentLoss = -1;
                        if (expected > 0)
                        {
                            int permille = (int)Math.Clamp((missing - reportedMissing) * 1000 / expected, 0, 1000);
                            recentLoss = permille / 10.0;
                            await channel.SendAsync(Frame.Link, new[] { (byte)(permille >> 8), (byte)permille }, live);
                        }
                        reportedAccepted = accepted;
                        reportedMissing = missing;

                        // Loss over the last five rounds (ten seconds): sound that never arrived, or came so
                        // late that it was jumped over.
                        long received = Interlocked.Read(ref link.Received), lost = Interlocked.Read(ref link.Lost);
                        lossHistory.Enqueue((received, lost));
                        while (lossHistory.Count > 6) lossHistory.Dequeue();
                        var (firstReceived, firstLost) = lossHistory.Peek();
                        double loss = received > firstReceived
                            ? Math.Clamp((lost - firstLost) * 100.0 / (received - firstReceived), 0, 100)
                            : 0;
                        var details = new LinkDiagnostics(
                            mode, link.Datagrams, format, PhoneBitrate, link.RoundTripMs, estimate,
                            current?.BufferedMs ?? 0, current?.HeadroomMs ?? 0, _longestWaitMs, recentLoss,
                            current == null ? -1 : loss, totalShort, totalStalls, totalRepeats, totalReordered);
                        Post(() =>
                        {
                            if (_channel != channel) return;
                            DelayMs = estimate;
                            LossPercent = current == null ? -1 : loss;
                            Diagnostics = details;
                            StateChanged?.Invoke();
                        });
                    }
                }
                catch
                {
                    // Sending failed although nobody asked to stop: the connection is broken. Closing it
                    // makes the receive loop notice at once, too.
                    if (!live.IsCancellationRequested)
                    {
                        link.Dead = true;
                        connection.Dispose();
                    }
                }
            });

            int bytesPerSecond = format.SampleRate * 2 * format.Channels;
            var meterClock = Stopwatch.StartNew();
            var statsClock = Stopwatch.StartNew();
            long statsBytes = 0, statsDropped = 0, statsLost = 0, statsPatched = 0;
            int statsUnderruns = 0, statsResyncs = 0;
            int peak = 0, peakRight = 0;
            bool stereo = format.Channels == 2;
            bool suppressing = false;
            AudioPlayer? counted = null, statsPlayer = null;
            long countedJumps = 0;
            long statsShortHoles = 0, statsStalls = 0, statsRepeats = 0, statsReordered = 0;
            string? lastEcho = null;
            long lastEchoAt = 0;
            float talkGain = PushToTalkClosed ? 0f : 1f; // push-to-talk's gain now, 0..1, moved in 5 ms ramps
            float talkStep = 1f / Math.Max(1, format.SampleRate / 200);

            // Push-to-talk: silence the block while the shortcut is not held, with a 5 ms ramp at each change
            // so there is no click. After release, sound keeps coming for about the time it takes to arrive
            // from the phone (half the ping plus a little): that much was still on its way when the key went up.
            void ApplyPushToTalk(byte[] pcm, int count)
            {
                bool closed = false;
                if (_pushToTalk && !_talking)
                {
                    long tail = Math.Clamp(link.RoundTripMs / 2 + 40, 40, 250);
                    closed = Environment.TickCount64 - Interlocked.Read(ref _releasedAt) >= tail;
                }
                float target = closed ? 0f : 1f;
                if (talkGain == target)
                {
                    if (closed) Array.Clear(pcm, 0, count);
                    return;
                }
                int channels = format.Channels;
                for (int i = 0; i + 2 * channels <= count; i += 2 * channels)
                {
                    talkGain = target > talkGain ? Math.Min(target, talkGain + talkStep) : Math.Max(target, talkGain - talkStep);
                    for (int c = 0; c < channels; c++)
                    {
                        int at = i + 2 * c;
                        short sample = (short)(BitConverter.ToInt16(pcm, at) * talkGain);
                        pcm[at] = (byte)sample;
                        pcm[at + 1] = (byte)(sample >> 8);
                    }
                }
            }

            // What one block of sound goes through. Callers hold audioGate.
            void Deliver(byte[] pcm, int count)
            {
                if (count <= 0) return;
                statsBytes += count;
                Interlocked.Add(ref link.Received, count);
                Tap?.Invoke(pcm, count, format); // the test recording: as it came, before any processing
                effects.ProcessBefore(pcm, count); // echo cancellation, reverb reduction
                bool suppress = _settings.NoiseGate;
                if (suppress)
                {
                    for (int c = 0; c < suppressors.Length; c++)
                    {
                        suppressors[c].Strength = _settings.NoiseStrength / 100f;
                        suppressors[c].Process(pcm, count, 2 * c, 2 * suppressors.Length);
                    }
                }
                else if (suppressing)
                {
                    // Switched off: what is still inside is old sound and must not come out later.
                    foreach (var filter in suppressors) filter.Reset();
                }
                suppressing = suppress;
                // The phone sends its sound as recorded; the volume is applied here, ahead of the limiter.
                effects.Gain = link.GainKnown ? VolumePercent / 100f : 1f;
                effects.ProcessAfter(pcm, count);  // volume, gate, equalizer, compressor and friends
                ApplyPushToTalk(pcm, count);       // after the effects, so their state runs on undisturbed

                AudioPlayer? player;
                lock (_playerGate)
                {
                    player = _player;
                    if (player != null)
                    {
                        if (player.Fault is { } fault) playerFault ??= fault;
                        else player.Push(pcm, 0, count);
                        if (!ReferenceEquals(player, counted))
                        {
                            counted = player;
                            countedJumps = 0;
                        }
                        long jumps = player.JumpedBytes;
                        Interlocked.Add(ref link.Lost, jumps - countedJumps);
                        countedJumps = jumps;
                    }
                }
                lock (_monitorGate) _monitor?.Push(pcm, 0, count);

                for (int i = 0; i + 1 < count; i += 2)
                {
                    int sample = Math.Abs((int)BitConverter.ToInt16(pcm, i));
                    if (stereo && (i & 2) != 0)
                    {
                        if (sample > peakRight) peakRight = sample; // odd samples are the right channel
                    }
                    else if (sample > peak) peak = sample;
                }
                if (meterClock.ElapsedMilliseconds >= 60)
                {
                    double level = peak / 32768.0, levelRight = peakRight / 32768.0;
                    double reduction = effects.ReductionDb;
                    peak = 0;
                    peakRight = 0;
                    meterClock.Restart();
                    Post(() => Levels?.Invoke(level, levelRight, reduction));
                }

                if (statsClock.ElapsedMilliseconds >= 10000)
                {
                    if (!ReferenceEquals(player, statsPlayer))
                    {
                        statsPlayer = player; // another playback device: its counters start at zero
                        statsDropped = 0;
                        statsUnderruns = 0;
                        statsResyncs = 0;
                    }
                    double seconds = statsClock.Elapsed.TotalSeconds;
                    _longestWaitMs = player?.TakeWorstGapMs() ?? 0;
                    long dropped = player?.DroppedBytes ?? 0;
                    int underruns = player?.Underruns ?? 0;
                    long lost = Interlocked.Read(ref link.Lost);
                    Log.Write($"stats: received {statsBytes / seconds / bytesPerSecond:P0} of real time, " +
                              $"trimmed {(dropped - statsDropped) * 1000.0 / bytesPerSecond:0} ms, " +
                              $"lost {(lost - statsLost) * 1000.0 / bytesPerSecond:0} ms, " +
                              $"patched {(link.Patched - statsPatched) * 1000.0 / bytesPerSecond:0} ms, " +
                              $"queued {(player?.BufferedMs ?? 0):0} ms, " +
                              $"gaps {underruns - statsUnderruns}, margin {(player?.HeadroomMs ?? 0):0} ms, " +
                              $"jumps {(player?.Resyncs ?? 0) - statsResyncs}, longest wait {_longestWaitMs:0} ms, " +
                              $"ping {link.RoundTripMs} ms, packets missing {sequencer.MissingInShortHoles - statsShortHoles}" +
                              $" (+{sequencer.MissingInStalls - statsStalls} in stalls), second copies {sequencer.Repeats - statsRepeats}" +
                              $", put back in order {sequencer.Reordered - statsReordered}" +
                              (link.Datagrams ? ", datagrams"
                                  : link.PhoneUdp != null ? ", datagrams not arriving"
                                  : udp != null ? ", the phone did not take up datagrams (older app?)" : ""));
                    statsResyncs = player?.Resyncs ?? 0;
                    statsUnderruns = underruns;
                    statsLost = lost;
                    statsPatched = link.Patched;
                    statsShortHoles = sequencer.MissingInShortHoles;
                    statsStalls = sequencer.MissingInStalls;
                    statsRepeats = sequencer.Repeats;
                    statsReordered = sequencer.Reordered;
                    // What echo cancellation found out: when it changes, at most once a minute.
                    if (effects.Describe() is { } echoInfo && echoInfo != lastEcho
                        && Environment.TickCount64 - lastEchoAt >= 60000)
                    {
                        Log.Write("echo cancellation: " + echoInfo);
                        lastEcho = echoInfo;
                        lastEchoAt = Environment.TickCount64;
                    }
                    // Less than 90 % of the audio arriving (while not muted) means the link cannot keep up.
                    bool unstable = !PhoneMuted && !InCall && !link.MutedInWindow && VolumePercent > 0
                                    && !link.SilentInWindow && statsBytes / seconds / bytesPerSecond < 0.9;
                    link.SilentInWindow = false;
                    link.MutedInWindow = false;
                    Post(() =>
                    {
                        if (_channel != channel) return;
                        Unstable = unstable;
                        StateChanged?.Invoke();
                    });
                    statsBytes = 0;
                    statsDropped = dropped;
                    statsClock.Restart();
                }
            }

            // One block of sound, whichever way it came. Played once and in order; a short hole before it is
            // patched over (the last missing packet from the spare copy this one may carry), a longer one is a
            // stall the queue deals with. It counts as sound that should have come, and as lost.
            var readyPackets = new List<SequencedPacket>(); // guarded by audioGate
            void Arrive(long number, byte[] sound, int offset, int length, bool datagram)
            {
                lock (audioGate)
                {
                    long now = Environment.TickCount64;
                    if (datagram)
                    {
                        link.LastDatagramAt = now;
                        if (!link.Datagrams)
                        {
                            link.Datagrams = true;
                            _sessionDatagrams = true;
                            Log.Write("the sound now arrives as datagrams");
                            lock (_playerGate) ApplyLatency(_player, mode, datagrams: true);
                        }
                    }
                    else if (link.Datagrams && now - link.LastDatagramAt >= 500)
                    {
                        link.Datagrams = false;
                        _sessionDatagrams = false;
                        Log.Write("the sound is back on the connection");
                        lock (_playerGate) ApplyLatency(_player, mode, datagrams: false);
                    }
                    readyPackets.Clear();
                    sequencer.Offer(number, sound, offset, length, now, readyPackets);
                    PlayReady();
                }
            }

            // Plays what the sequencer let through. A short hole before a packet is patched over (the last
            // missing packet from the spare copy this one may carry), a longer one is a stall the queue deals
            // with; it counts as sound that should have come, and as lost. Callers hold audioGate.
            void PlayReady()
            {
                foreach (var packet in readyPackets)
                {
                    long missing = packet.MissingBefore;
                    if (missing > 0)
                    {
                        long bytes = Math.Min(missing, 50) * decoder.FrameBytes;
                        if (missing <= AudioSequencer.MaxPatched)
                        {
                            // One or two in a row cannot be heard; more can, a little.
                            if (missing <= 2) link.Patched += bytes;
                            else Interlocked.Add(ref link.Lost, bytes);
                            for (long n = 0; n < missing; n++)
                            {
                                var (patch, patchCount) = decoder.Conceal(
                                    n == missing - 1 ? packet.Data : null, packet.Offset, packet.Length);
                                Deliver(patch, patchCount);
                            }
                        }
                        else
                        {
                            Interlocked.Add(ref link.Lost, bytes);
                            Interlocked.Add(ref link.Received, bytes);
                            // That sound will never come: the echo canceller's playback timeline moves on
                            // past it, so what comes next still lines up with its echo.
                            effects.SkipReference(missing * decoder.FrameBytes / (2 * format.Channels));
                        }
                    }
                    var (pcm, count) = decoder.Decode(packet.Data, packet.Offset, packet.Length);
                    Deliver(pcm, count);
                }
                readyPackets.Clear();
            }

            if (udp != null)
            {
                var socket = udp;
                var cipher = channel.Datagrams;

                // "Still here": lets the phone know where to send, keeps the way through the firewall open,
                // and reports how many packets have come through so the phone can tell whether they do. Four
                // times a second while they flow: the phone notices within a second when they stop arriving.
                helloTask = Task.Run(async () =>
                {
                    try
                    {
                        long counter = 0;
                        var seen = new byte[4];
                        while (!live.IsCancellationRequested)
                        {
                            if (link.PhoneUdp is { } target)
                            {
                                int count = Volatile.Read(ref link.DatagramCount);
                                seen[0] = (byte)(count >> 24);
                                seen[1] = (byte)(count >> 16);
                                seen[2] = (byte)(count >> 8);
                                seen[3] = (byte)count;
                                var hello = cipher.Seal(DatagramCipher.FromPc, counter++, Frame.UdpHello, seen);
                                try
                                {
                                    await socket.SendAsync(hello, target, live);
                                }
                                catch (System.Net.Sockets.SocketException)
                                {
                                    // The network is away for a moment; the next round tries again.
                                }
                            }
                            await Task.Delay(link.Datagrams ? 250 : 100, live);
                        }
                    }
                    catch
                    {
                        // The session ended.
                    }
                });

                // Early packets wait a moment for a late one (see AudioSequencer); when none comes, they are let
                // through here.
                flushTask = Task.Run(async () =>
                {
                    try
                    {
                        while (!live.IsCancellationRequested)
                        {
                            await Task.Delay(5, live);
                            lock (audioGate)
                            {
                                if (!sequencer.Holding) continue;
                                try
                                {
                                    readyPackets.Clear();
                                    sequencer.Expire(Environment.TickCount64, readyPackets);
                                    PlayReady();
                                }
                                catch (Exception ex)
                                {
                                    readyPackets.Clear();
                                    Log.Write("datagram audio: " + ex.Message);
                                }
                            }
                        }
                    }
                    catch
                    {
                        // The session ended.
                    }
                });

                datagramTask = Task.Run(async () =>
                {
                    while (!live.IsCancellationRequested)
                    {
                        System.Net.Sockets.UdpReceiveResult packet;
                        try
                        {
                            packet = await socket.ReceiveAsync(live);
                        }
                        catch (System.Net.Sockets.SocketException) when (!live.IsCancellationRequested)
                        {
                            // Windows reports "nobody listens there" for an earlier packet this way.
                            try { await Task.Delay(50, live); } catch { break; }
                            continue;
                        }
                        catch
                        {
                            break;
                        }

                        var sound = packet.Buffer; // opened where it lies: the sequencer keeps this array
                        if (!cipher.TryOpenInPlace(DatagramCipher.FromPhone, sound, out long number, out byte type,
                                out int soundAt, out int soundLength))
                            continue;
                        if (type != Frame.Audio || soundLength == 0) continue;
                        // Counted on arrival, second copies included: it tells the phone that datagrams get here.
                        Interlocked.Increment(ref link.DatagramCount);
                        try
                        {
                            Arrive(number, sound, soundAt, soundLength, datagram: true);
                        }
                        catch (Exception ex)
                        {
                            Log.Write("datagram audio: " + ex.Message);
                        }
                        if (playerFault != null)
                        {
                            connection.Dispose(); // ends the receive loop below, which reports the fault
                            break;
                        }
                    }
                });
            }

            try
            {
                await Task.Run(async () =>
                {
                    while (true)
                    {
                        var (type, payload) = await channel.ReceiveAsync(live);
                        if (VolumePercent == 0) link.SilentInWindow = true;
                        if (type == Frame.Mute && payload.Length > 0)
                        {
                            bool muted = payload[0] != 0;
                            link.MutedInWindow = true;
                            Post(() =>
                            {
                                if (_channel != channel) return;
                                bool changed = PhoneMuted != muted;
                                if (changed) Log.Write(muted ? "phone: muted" : "phone: unmuted");
                                PhoneMuted = muted;
                                MuteReported?.Invoke(muted, changed);
                                StateChanged?.Invoke();
                            });
                            continue;
                        }
                        if (type == Frame.Status && payload.Length >= 4)
                        {
                            int battery = payload[0] <= 100 ? payload[0] : -1;
                            bool charging = payload[1] != 0;
                            int percent = (payload[2] << 8) | payload[3];
                            // Since protocol 3: the Opus bitrate the phone uses right now (0 = uncompressed).
                            int bitrate = payload.Length >= 8
                                ? (payload[4] << 24) | (payload[5] << 16) | (payload[6] << 8) | payload[7]
                                : 0;
                            Post(() =>
                            {
                                if (_channel != channel) return;
                                Battery = battery;
                                Charging = charging;
                                PhoneBitrate = bitrate;
                                link.GainKnown = true;
                                PhoneVolume?.Invoke(percent);
                                StateChanged?.Invoke();
                            });
                            continue;
                        }
                        if (type == Frame.AudioSettings)
                        {
                            string json = System.Text.Encoding.UTF8.GetString(payload);
                            Post(() => RemoteAudioSettings?.Invoke(json));
                            continue;
                        }
                        if (type == Frame.Profile && payload.Length >= 2)
                        {
                            int operation = payload[0], slot = payload[1];
                            Post(() => RemoteProfile?.Invoke(operation, slot));
                            continue;
                        }
                        if (type == Frame.Pong && payload.Length >= 8)
                        {
                            // Only the reply to the latest ping counts.
                            Interlocked.Exchange(ref link.LastPongAt, linkClock.ElapsedMilliseconds);
                            long sentAt = Interlocked.Read(ref link.PingSentAt);
                            if (BitConverter.ToInt64(payload, 0) == sentAt)
                                link.RoundTripMs = (int)Math.Min(linkClock.ElapsedMilliseconds - sentAt, 5000);
                            continue;
                        }
                        if (type == Frame.Call && payload.Length > 0)
                        {
                            bool calling = payload[0] != 0;
                            link.MutedInWindow = true;
                            Log.Write(calling ? "the phone is in a call: the sound is paused" : "the call on the phone has ended");
                            Post(() =>
                            {
                                if (_channel != channel) return;
                                InCall = calling;
                                StateChanged?.Invoke();
                            });
                            continue;
                        }
                        if (type == Frame.Udp && payload.Length >= 2 && remote != null)
                        {
                            link.PhoneUdp = new IPEndPoint(remote.Address, (payload[0] << 8) | payload[1]);
                            Log.Write("datagrams: the phone listens on " + link.PhoneUdp);
                            continue;
                        }
                        // Sound on the connection: its sequence number (8 bytes), then the sound.
                        if (type != Frame.Audio || payload.Length <= 8) continue;
                        long sequence = 0;
                        for (int b = 0; b < 8; b++) sequence = (sequence << 8) | payload[b];
                        Arrive(sequence, payload, 8, payload.Length - 8, datagram: false);
                        if (playerFault is { } stopped)
                            throw new IOException("The playback device stopped: " + stopped.Message);
                    }
                }, live);
            }
            catch (Exception) when (playerFault is { } stopped && !ct.IsCancellationRequested)
            {
                throw new IOException("The playback device stopped: " + stopped.Message);
            }
            catch (Exception) when (link.Dead && !ct.IsCancellationRequested)
            {
                throw new EndOfStreamException(); // "the phone closed the connection": connect again
            }
        }
        finally
        {
            try { ending.Cancel(); } catch { }
            try { udp?.Dispose(); } catch { }
            // Closing the connection now also frees a send that ignores the token (Bluetooth), so the tasks
            // below end; they are waited for before the player, filters and effects are taken away.
            try { connection.Dispose(); } catch { }
            try { await datagramTask; } catch { }
            try { await pingTask; } catch { }
            try { await helloTask; } catch { }
            try { await flushTask; } catch { }
        }
    }

    /// <summary>Shared between the pinger and the receive loop of one session.</summary>
    private sealed class LinkStats
    {
        //The current ping: when it was sent (session clock), and the round trip it measured (-1 unknown).
        public long PingSentAt;
        public volatile int RoundTripMs = -1;
        public long LastPongAt;                // on the session's clock; the phone answers every ping
        public volatile bool Dead;             // no answer for too long: the connection was given up
        // Set by the receive loop, read and cleared by the statistics every ten seconds: the phone was muted
        // or in a call, or the volume was at 0 % (nothing is sent then), so missing sound is not a bad link.
        public volatile bool MutedInWindow, SilentInWindow;

        public long Received;                  // bytes of sound played or patched over
        public long Lost;                      // bytes that never arrived or came too late to play
        public volatile bool GainKnown;        // the phone has told its volume
        public volatile IPEndPoint? PhoneUdp;  // where the phone listens for "still here" packets
        public volatile bool Datagrams;        // sound is arriving as single packets right now
        /// <summary>
        /// When the last datagram arrived (TickCount64): when sound comes on the connection and no datagram has
        /// come for 0.5 s, the sound counts as being on the connection again (larger queue margin).
        /// </summary>
        public long LastDatagramAt;
        public long Patched;                   // bytes of short holes filled in by the decoder
        /// <summary>
        /// Datagrams received (reported to the phone in the "still here" packets).
        /// </summary>
        public int DatagramCount;
    }

    /// <summary>
    /// Rough mouth-to-PC delay in milliseconds. The queue and the network are measured; the stages the PC
    /// cannot see (phone capture, encoder, Windows playback, virtual cable) are typical fixed values.
    /// </summary>
    private int EstimateDelay(StreamFormat format, double queuedMs, int roundTripMs, bool cable)
    {
        bool opus = format.Codec == Frame.CodecOpus;
        // Phone capture: the block being filled (5 ms by cable, 10 ms Opus, 20 ms Opus over Bluetooth) plus
        // about 10 ms inside Android.
        double total = opus ? (_sessionMode == ConnectionMode.Bluetooth ? 30 : 20)
            : _sessionMode == ConnectionMode.Usb ? 15 : 20;
        total += opus ? 8 : 0;                                       // Opus encoder (look-ahead and work)
        total += Math.Max(roundTripMs, 0) / 2.0;                     // network, one way
        total += queuedMs;                                           // PC playback queue
        if (_settings.NoiseGate) total += format.SampleRate == 48000 ? 5 : 8; // noise suppression
        total += 15;                                                 // Windows playback
        if (cable) total += 15;                                      // virtual cable
        return (int)Math.Clamp(Math.Round(total), 0, 9999);
    }

    /// <summary>
    /// Rough delay from the PC playing a sound to its echo in the phone's sound arriving here, minus the
    /// 20 ms the echo canceller's playback timeline is read behind: Windows' output, the phone's capture and
    /// encoder, the network one way. 0 = unknown yet.
    /// </summary>
    private int EchoDelayHint(StreamFormat format, int roundTripMs)
    {
        if (roundTripMs < 0) return 0;
        bool opus = format.Codec == Frame.CodecOpus;
        double total = 15;                                                        // Windows playback
        total += opus ? (_sessionMode == ConnectionMode.Bluetooth ? 30 : 20) : 20; // phone capture
        total += opus ? 8 : 0;                                                    // Opus encoder
        total += roundTripMs / 2.0;                                               // network, one way
        total -= 20;                                                              // timeline read behind
        return (int)Math.Clamp(Math.Round(total), 1, 2000);
    }

    /// <summary>
    /// The playback queue's margins for the way the sound arrives and the chosen latency preset: a cable is
    /// steady, Wi-Fi less so, Bluetooth bursty (see <see cref="LatencyPresets"/>).
    /// </summary>
    private void ApplyLatency(AudioPlayer? player, ConnectionMode mode, bool datagrams)
    {
        if (player == null) return;
        var (headroom, extra, slack) = LatencyPresets.For(_settings.LatencyPreset, mode, datagrams);
        player.SetLatency(headroom, extra, slack);
    }

    /// <summary>
    /// A player on <paramref name="deviceId"/> with the queue settings for the mode and the latency preset.
    /// </summary>
    private AudioPlayer OpenPlayer(string deviceId, StreamFormat format, ConnectionMode mode, bool datagrams)
    {
        using var enumerator = new MMDeviceEnumerator();
        var device = enumerator.GetDevice(deviceId);
        try
        {
            // Bluetooth delivers in bursts: give it a longer queue so bursts are played out, not thrown away.
            var (headroom, extra, slack) = LatencyPresets.For(_settings.LatencyPreset, mode, datagrams);
            return new AudioPlayer(device, format.SampleRate, format.Channels, ownsDevice: true,
                hardLimitMs: mode == ConnectionMode.Bluetooth ? 700 : 300, headroomMs: headroom,
                maxExtraMs: extra, resyncSlackMs: slack) { LogLongWaits = true };
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    /// <summary>Moves the running session's sound to another playback device; the phone stays connected.</summary>
    public bool SwapOutput(OutputDevice chosen)
    {
        if (_sessionStream is not { } format) return false;
        try
        {
            var fresh = OpenPlayer(chosen.Id, format, _sessionMode, _sessionDatagrams);
            AudioPlayer? old;
            lock (_playerGate)
            {
                old = _player;
                _player = fresh;
            }
            old?.Dispose();
            _sessionOutputId = chosen.Id;
            _sessionCable = IsCable(chosen.Name);
            if (_sessionEffects is { } effects)
            {
                effects.OutputDeviceId = chosen.Id;
                effects.RecheckReference();
            }
            UpdateMonitor();
            OutputChanged?.Invoke(chosen.Id);
            Log.Write("playback moved to " + chosen.Name);
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("moving playback failed: " + ex.Message);
            return false;
        }
    }

    /// <summary>Starts or stops the "hear myself" player to match the switch and the current session.</summary>
    private void UpdateMonitorPlayer()
    {
        // Opening and closing a playback stream takes a moment; the thread that receives the sound takes
        // the same lock for every block, so that work happens outside it and only the swap inside.
        bool wanted = _monitorWanted;
        AudioPlayer? fresh = null;
        if (wanted && _sessionFormat is { } format)
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                if (device.ID == _sessionOutputId)
                    device.Dispose(); // the phone is already playing through this device
                else
                    fresh = new AudioPlayer(device, format.Rate, format.Channels, ownsDevice: true);
            }
            catch (Exception ex)
            {
                Log.Write("monitor failed: " + ex);
            }
        }
        AudioPlayer? old;
        lock (_monitorGate)
        {
            old = _monitor;
            _monitor = fresh;
        }
        old?.Dispose();
    }

    //The chain of monitor changes (each runs after the previous one), and its lock.
    private Task _monitorWork = Task.CompletedTask;
    private readonly object _monitorWorkGate = new();

    /// <summary>
    /// Starts or stops the "hear myself" player, and tells echo cancellation whether it plays. Done on a
    /// worker thread, one change after the other, so the window does not hang while Windows opens or
    /// closes the stream.
    /// </summary>
    public void UpdateMonitor()
    {
        lock (_monitorWorkGate)
            _monitorWork = _monitorWork.ContinueWith(_ => UpdateMonitorNow(), TaskScheduler.Default);
    }

    /// <summary>
    /// Worker thread: starts or stops the monitor player and tells the effects whether it plays.
    /// </summary>
    private void UpdateMonitorNow()
    {
        try
        {
            // The monitor plays the voice on the speakers: echo cancellation must not take it for echo, so it
            // stops before the monitor starts, and comes back only once the monitor has stopped.
            if (_monitorWanted && _sessionEffects is { } early) early.MonitorOn = true;
            UpdateMonitorPlayer();
            bool playing;
            lock (_monitorGate) playing = _monitor != null;
            if (_sessionEffects is { } effects) effects.MonitorOn = playing;
        }
        catch (Exception ex)
        {
            Log.Write("monitor: " + ex.Message);
        }
    }

    /// <summary>Asks the phone to mute or unmute; the phone answers with its new state.</summary>
    public async void SetMute(bool muted)
    {
        var channel = _channel;
        var session = _session;
        if (channel == null || session == null) return;
        try
        {
            await channel.SendAsync(Frame.Mute, new[] { (byte)(muted ? 1 : 0) }, session.Token);
        }
        catch (Exception ex)
        {
            Log.Write("mute failed: " + ex.Message);
        }
    }

    /// <summary>Sends this PC's audio settings to the phone (it shows and changes the same ones).</summary>
    public void SendAudioSettings()
    {
        var channel = _channel;
        var session = _session;
        if (channel == null || session == null) return;
        byte[] payload = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(AudioState.From(_settings));
        _ = SendQuietly(channel, Frame.AudioSettings, payload, session.Token);
    }

    /// <summary>
    /// Sends a frame in the background; a failure is only logged (the session notices a dead link by itself).
    /// </summary>
    private static async Task SendQuietly(SecureChannel channel, byte type, byte[] payload, CancellationToken ct)
    {
        try
        {
            await channel.SendAsync(type, payload, ct);
        }
        catch (Exception ex)
        {
            Log.Write("sending the audio settings failed: " + ex.Message);
        }
    }
}
