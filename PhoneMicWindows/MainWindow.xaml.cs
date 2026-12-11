// PhoneMic for Windows - the main window's behaviour (its layout is MainWindow.xaml).
//
// Sections, in file order: window, tray and mute shortcut; playback device changes; connection mode and
// search; what the engine reports (status, mute, levels, details); volume; Settings page and appearance;
// the virtual microphone card and driver install; window fitting; advanced audio settings and profiles (kept
// in step with the phone); the "Try it" test loop; behaviour switches and known phones; QR quick connect;
// lists of playback and Bluetooth devices.

using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using IPEndPoint = System.Net.IPEndPoint;

namespace PhoneMic;

/// <summary>
/// A playback device in the "Play into" list: its name and Windows' endpoint id.
/// </summary>
public sealed record OutputDevice(string Name, string Id)
{
    /// <summary>
    /// Shown in the list by name.
    /// </summary>
    public override string ToString() => Name;
}

/// <summary>
/// The main window: connection controls, the virtual microphone card, the level meters and status, the
/// Settings page and the advanced audio settings. The connection itself lives in <see cref="PhoneMicEngine"/>;
/// this window gives it commands, answers its questions (<see cref="IEngineHost"/>) and shows its events.
/// </summary>
public partial class MainWindow : Window, IEngineHost
{
    //Per-user "start with Windows" key; the id of the global mute shortcut; window messages handled in
    //WindowHook (the shortcut, and the start and end of moving or sizing the window).
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const int HotkeyId = 0x504D; // "PM"
    private const int WmHotkey = 0x0312;
    private const int WmEnterSizeMove = 0x0231;
    private const int WmExitSizeMove = 0x0232;

    /// <summary>
    /// Everything the app remembers (shared with the engine; saved on change).
    /// </summary>
    private readonly Settings _settings = Settings.Load();
    /// <summary>
    /// True once the constructor has filled the controls: change handlers ignore the events fired while loading.
    /// </summary>
    private readonly bool _ready;
    private readonly PhoneMicEngine _engine; // the connection and the sound; this window only shows it
    /// <summary>
    /// The app is really closing (not just hiding to the tray).
    /// </summary>
    private bool _exiting;
    /// <summary>
    /// The mute shortcut is registered with Windows right now.
    /// </summary>
    private bool _hotkeyRegistered;
    /// <summary>
    /// The tray icon (Windows Forms: WPF has none).
    /// </summary>
    private System.Windows.Forms.NotifyIcon? _tray;

    // Playback devices appearing/disappearing
    private MMDeviceEnumerator? _deviceEvents;
    //Core Audio device notifications, and the timer that gathers a burst of them into one refresh.
    private DeviceListener? _deviceListener;
    private DispatcherTimer? _deviceTimer;

    // Phone state shown under the status line
    private bool _settingVolume;
    /// <summary>
    /// Mute state last shown (null: nothing yet), so the mute sound and the icon change only on real changes.
    /// </summary>
    private (bool Muted, bool PhoneMuted, bool InCall)? _shownMute;
    private WindowsMicMute? _micMute;   // the virtual microphone's mute in Windows, kept in step with the phone
    private long _phoneMuteSyncFrom;    // the phone's own reports reach Windows only from then on

    // Shortcut capture and push-to-talk
    private bool _capturingHotkey;
    /// <summary>
    /// Push-to-talk: polls whether the shortcut is still held.
    /// </summary>
    private DispatcherTimer? _pttTimer;

    private long _hotkeyAt;      // when the mute shortcut was last used, for the mute sound

    /// <summary>
    /// Builds the window: loads the settings into the controls, creates the engine, the tray icon, the device
    /// notifications and the mute shortcut.
    /// </summary>
    public MainWindow()
    {
        // Before the controls: some of their events fire while they are being created.
        _engine = new PhoneMicEngine(_settings, this);
        InitializeComponent();
        _engine.StatusChanged += SetStatus;
        _engine.RunningChanged += OnRunningChanged;
        _engine.SessionStarted += OnSessionStarted;
        _engine.SessionEnded += OnSessionEnded;
        _engine.StateChanged += OnEngineState;
        _engine.Levels += OnLevels;
        _engine.MuteReported += OnMuteReported;
        _engine.PhoneVolume += OnPhoneVolume;
        _engine.RemoteAudioSettings += ApplyRemoteAudio;
        _engine.RemoteProfile += RemoteProfile;
        _engine.OutputChanged += _ => AttachMicMute();
        _engine.Tap = (pcm, count, format) =>
        {
            if (_takeState == 1) CaptureTake(pcm, count, format);
        };
        HostBox.Text = _settings.Host;
        PortBox.Text = (_settings.Port is >= 1024 and <= 65535 ? _settings.Port : Transports.DefaultTcpPort).ToString();
        ModeBox.SelectedIndex = Math.Max(0, Array.IndexOf(ModeOrder, (ConnectionMode)Math.Clamp(_settings.Mode, 0, 3)));

        ThemeBox.SelectedIndex = Math.Clamp(_settings.Theme, 0, 2);
        PaletteBox.Items.Add(new ListBoxItem
        {
            Background = new SolidColorBrush(Theme.AccentSwatch()),
            ToolTip = "Windows"
        });
        foreach (var (name, hue) in Theme.Palettes)
            PaletteBox.Items.Add(new ListBoxItem { Background = new SolidColorBrush(Theme.Swatch(hue)), ToolTip = name });
        PaletteBox.Items.Add(new ListBoxItem
        {
            // "Your own colour": a rainbow swatch, driven by the hue slider
            Background = new LinearGradientBrush(new GradientStopCollection
            {
                new GradientStop(Colors.Red, 0), new GradientStop(Colors.Yellow, 0.25),
                new GradientStop(Colors.Lime, 0.5), new GradientStop(Colors.Blue, 0.75),
                new GradientStop(Colors.Magenta, 1)
            }, 45),
            ToolTip = L.T("S_CustomColour")
        });
        PaletteBox.SelectedIndex = Math.Clamp(_settings.Palette, 0, Theme.CustomPalette);
        HueSlider.Value = Math.Clamp(_settings.CustomHue, 0, 359);
        VividSlider.Value = Math.Clamp(_settings.Vividness * 100, 0, 160);
        TintSlider.Value = Math.Clamp(_settings.SurfaceTint * 100, 0, 250);
        RoundSlider.Value = Math.Clamp(_settings.Roundness * 100, 0, 300);
        BlackCheck.IsChecked = _settings.TrueBlack;
        GlassCheck.IsChecked = _settings.Glass;
        GlassCheck.Visibility = Glass.Supported ? Visibility.Visible : Visibility.Collapsed;
        LanguageBox.SelectedIndex = _settings.Language is 1 or 2 ? _settings.Language : 0;
        LatencyBox.SelectedIndex = Math.Clamp(_settings.LatencyPreset, 0, 2);

        MonitorCheck.IsChecked = _settings.Monitor;
        _engine.SetMonitor(_settings.Monitor);
        AutoConnectCheck.IsChecked = _settings.AutoConnect;
        ReconnectCheck.IsChecked = _settings.Reconnect;
        TrayCheck.IsChecked = _settings.CloseToTray;
        HotkeyCheck.IsChecked = _settings.Hotkey;
        GateCheck.IsChecked = _settings.NoiseGate;
        NoiseSlider.Value = Math.Clamp(_settings.NoiseStrength, 0, 100);
        NoiseText.Text = L.F("S_NoiseStrength", (int)NoiseSlider.Value);
        NoiseSlider.IsEnabled = _settings.NoiseGate;
        PttCheck.IsChecked = _settings.PushToTalk;
        MuteSoundCheck.IsChecked = _settings.MuteSound;
        OverlayCheck.IsChecked = _settings.ShowOverlay;
        WinMuteCheck.IsChecked = _settings.FollowWindowsMute;
        LoadKnownPhones();
        // "Connection details" and "Advanced audio settings" start closed every time; opened, they stay
        // open until PhoneMic is closed (not saved).
        ShowDetails(false);
        HotkeyBtn.Content = HotkeyButtonText();
        MuteBtn.ToolTip = MuteTip(false);
        StartupCheck.IsChecked = IsInStartup();
        // About: this build's version and the .NET it runs on (worth quoting when something goes wrong).
        AboutVersion.Text = $"PhoneMic {typeof(App).Assembly.GetName().Version?.ToString(3)} · .NET {Environment.Version}";

        LoadOutputDevices();
        UpdateHint();
        UpdateInfo();
        CreateTrayIcon();
        WatchPlaybackDevices();
        new WindowInteropHelper(this).EnsureHandle(); // needed for the hotkey even when starting in the tray
        LoadAudioSettings();
        _ready = true;
        UpdateRemoveButton();
        UpdateOverlay();

        // Open exactly as tall as the main page needs, then let the user resize freely.
        MaxHeight = SystemParameters.WorkArea.Height;
        Loaded += (_, _) =>
        {
            Height = ActualHeight;
            SizeToContent = SizeToContent.Manual;
            MaxHeight = double.PositiveInfinity;
        };
    }

    /// <summary>Called once by App after the window exists (shown or hidden in the tray).</summary>
    public async void RunStartupTasks()
    {
        try
        {
            var sinceLaunch = DateTime.Now - Process.GetCurrentProcess().StartTime;
            Log.Write($"ready {sinceLaunch.TotalMilliseconds:0} ms after launch");
            if (_settings.AutoConnect)
            {
                await _engine.ConnectLoopAsync(automatic: true);
            }
            else if (Mode == ConnectionMode.Wifi && string.IsNullOrWhiteSpace(HostBox.Text))
            {
                await FindPhoneAsync(quiet: true);
            }
        }
        catch (Exception ex)
        {
            Log.Write("startup: " + ex);
        }
    }

    /// <summary>Order of the connection tiles on screen.</summary>
    private static readonly ConnectionMode[] ModeOrder =
        { ConnectionMode.Wifi, ConnectionMode.Usb, ConnectionMode.Bluetooth, ConnectionMode.WifiDirect };

    /// <summary>
    /// The connection mode chosen in the mode bar.
    /// </summary>
    private ConnectionMode Mode => ModeOrder[Math.Clamp(ModeBox.SelectedIndex, 0, ModeOrder.Length - 1)];

    /// <summary>
    /// Shows <paramref name="text"/> in the status line (the full text also as its tooltip).
    /// </summary>
    private void SetStatus(string text)
    {
        StatusText.Text = text;
        StatusText.ToolTip = text; // the full message, in case it is longer than the space reserved for it
    }

    // ------------------------------------------------------------------ window, tray, hotkey

    //Win32: register and unregister a system-wide keyboard shortcut for this window.
    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    /// <summary>
    /// Once the window has a handle: backdrop, the message hook for the shortcut, and the mute shortcut itself.
    /// </summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyTitleBar();
        HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WindowHook);
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        UpdateHotkey();
    }

    /// <summary>
    /// After sleep the connection and the playback stream may look alive and be dead. Waking up starts the
    /// current attempt afresh instead of waiting for that to show.
    /// </summary>
    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume) return;
        Dispatcher.BeginInvoke(new Action(_engine.Wake));
    }

    /// <summary>
    /// Window messages: the global mute shortcut, and the start and end of a move or resize (the window does not
    /// refit itself while being dragged).
    /// </summary>
    private IntPtr WindowHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            OnHotkey();
            handled = true;
        }
        else if (message == WmEnterSizeMove)
        {
            _dragging = true; // the window's size is in the user's hands for now
        }
        else if (message == WmExitSizeMove)
        {
            // Fit only if the content changed during the drag (text wrapped, columns switched). A height
            // the user chose by dragging, or a mere move, is left alone.
            _dragging = false;
            if (_fitDeferred)
            {
                _fitDeferred = false;
                QueueFit();
            }
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// Registers the mute shortcut as set in Settings (or removes it), and shows it on its button.
    /// </summary>
    private void UpdateHotkey()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        if (_hotkeyRegistered)
        {
            UnregisterHotKey(hwnd, HotkeyId);
            _hotkeyRegistered = false;
        }
        if (_settings.Hotkey && !_capturingHotkey && _settings.HotkeyKey > 0)
        {
            // 0x4000 = MOD_NOREPEAT is not used: push-to-talk ignores repeats itself.
            _hotkeyRegistered = RegisterHotKey(hwnd, HotkeyId, (uint)_settings.HotkeyModifiers, (uint)_settings.HotkeyKey);
            if (!_hotkeyRegistered) Log.Write($"shortcut {HotkeyText()} could not be registered: another program uses it");
        }
        // Push-to-talk holds the sound back only while its shortcut works: otherwise nobody could ever talk.
        _engine.PushToTalk = _settings.PushToTalk && _hotkeyRegistered;
        if (!_engine.PushToTalk)
        {
            // Switched off while the key was held: no "muted" cue later on release, the sound stays open.
            _pttTimer?.Stop();
            _pttTimer = null;
        }
        if (_engine.Connected) ShowMuteState();
    }

    /// <summary>
    /// Win32: whether a key is down right now (push-to-talk checks the shortcut is still held).
    /// </summary>
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    /// <summary>Tooltip of the mute button; names the shortcut only when one is set and switched on.</summary>
    private string MuteTip(bool muted) =>
        _settings.Hotkey && _settings.HotkeyKey > 0
            ? L.F(muted ? "S_Unmute" : "S_Mute", HotkeyText())
            : L.T(muted ? "S_UnmutePlain" : "S_MutePlain");

    /// <summary>
    /// The shortcut in words for its button ("Ctrl + Alt + M"), or the prompt to set one.
    /// </summary>
    private string HotkeyButtonText() =>
        _settings.HotkeyKey > 0 ? L.F("S_HotkeyChange", HotkeyText()) : L.T("S_HotkeySet");

    /// <summary>The mute shortcut as text, e.g. "Ctrl+Alt+M".</summary>
    private string HotkeyText()
    {
        var parts = new List<string>();
        var modifiers = (ModifierKeys)_settings.HotkeyModifiers;
        if (modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(KeyInterop.KeyFromVirtualKey(_settings.HotkeyKey).ToString());
        return string.Join("+", parts);
    }

    /// <summary>
    /// The shortcut was pressed: toggles the mute, or with push-to-talk unmutes while it is held.
    /// </summary>
    private void OnHotkey()
    {
        _hotkeyAt = Environment.TickCount64;
        if (!_settings.PushToTalk)
        {
            ToggleMute();
            return;
        }
        if (_pttTimer != null) return; // key repeat while held

        // Push to talk: the sound opens here at once and closes as soon as the key is released (all on this
        // PC, no round trip to the phone). The cue plays here too, as the phone reports no change.
        _engine.SetTalking(true);
        if (PushToTalkCueWanted()) PlayCue(false);
        _pttTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
        _pttTimer.Tick += (_, _) =>
        {
            if ((GetAsyncKeyState(_settings.HotkeyKey) & 0x8000) != 0) return;
            _pttTimer?.Stop();
            _pttTimer = null;
            _hotkeyAt = Environment.TickCount64;
            _engine.SetTalking(false);
            if (PushToTalkCueWanted()) PlayCue(true);
        };
        _pttTimer.Start();
    }

    /// <summary>
    /// Push-to-talk's cue only means something while the phone's sound flows: connected, not muted on the
    /// phone, no call on it.
    /// </summary>
    private bool PushToTalkCueWanted() =>
        _settings.MuteSound && _engine.Connected && !_engine.PhoneMuted && !_engine.InCall;

    /// <summary>Leaves "press the new shortcut" mode without changing anything.</summary>
    private void CancelHotkeyCapture()
    {
        if (!_capturingHotkey) return;
        _capturingHotkey = false;
        UpdateHotkey();
        HotkeyBtn.Content = HotkeyButtonText();
    }

    /// <summary>
    /// Leaving the window ends "press the new shortcut" mode.
    /// </summary>
    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        CancelHotkeyCapture(); // otherwise the next shortcut pressed much later would be swallowed
    }

    /// <summary>
    /// A click anywhere ends "press the new shortcut" mode too.
    /// </summary>
    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseDown(e);
        if (_capturingHotkey && !HotkeyBtn.IsMouseOver) CancelHotkeyCapture();
    }

    /// <summary>
    /// The shortcut button: waits for the next key combination.
    /// </summary>
    private void HotkeyBtn_Click(object sender, RoutedEventArgs e)
    {
        _capturingHotkey = true;
        UpdateHotkey(); // release the old shortcut so it can be pressed again
        HotkeyBtn.Content = L.T("S_HotkeyPress");
    }

    /// <summary>
    /// While waiting for a shortcut: takes the combination pressed - a key with Ctrl, Alt, Shift or Win, or an
    /// F key alone; Esc cancels.
    /// </summary>
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (!_capturingHotkey)
        {
            base.OnPreviewKeyDown(e);
            return;
        }

        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift
            or Key.LWin or Key.RWin) return; // wait for the main key

        var modifiers = Keyboard.Modifiers;
        bool functionKey = key >= Key.F1 && key <= Key.F24;
        if (key != Key.Escape && (modifiers != ModifierKeys.None || functionKey))
        {
            _settings.HotkeyModifiers = (int)modifiers;
            _settings.HotkeyKey = KeyInterop.VirtualKeyFromKey(key);
            _settings.Save();
        }
        _capturingHotkey = false;
        UpdateHotkey();
        HotkeyBtn.Content = HotkeyButtonText();
        MuteBtn.ToolTip = MuteTip(_engine.PhoneMuted);
    }

    // ------------------------------------------------------------------ playback device changes

    /// <summary>
    /// Forwards every Core Audio device change (added, removed, default changed...) to one callback; it runs on
    /// a Windows audio thread.
    /// </summary>
    private sealed class DeviceListener : IMMNotificationClient
    {
        /// <summary>
        /// Called for every change.
        /// </summary>
        private readonly Action _changed;
        /// <summary>
        /// A listener calling <paramref name="changed"/>.
        /// </summary>
        public DeviceListener(Action changed) => _changed = changed;
        public void OnDeviceStateChanged(string deviceId, DeviceState newState) => _changed();
        public void OnDeviceAdded(string pwstrDeviceId) => _changed();
        public void OnDeviceRemoved(string deviceId) => _changed();
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId) => _changed();
        /// <summary>
        /// Property changes (names, formats) are too frequent and too minor to refresh for.
        /// </summary>
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
        {
        }
    }

    /// <summary>Refreshes the device list by itself when headphones, speakers or the cable driver come and go.</summary>
    private void WatchPlaybackDevices()
    {
        try
        {
            _deviceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
            _deviceTimer.Tick += (_, _) =>
            {
                _deviceTimer?.Stop();
                LoadOutputDevices();
                _engine.RecheckEcho(); // the default device may have changed: the monitor and echo cancellation follow
            };
            // Windows reports several events per change, from its own thread: collect them into one refresh.
            _deviceListener = new DeviceListener(() => Dispatcher.BeginInvoke(new Action(() =>
            {
                _deviceTimer?.Stop();
                _deviceTimer?.Start();
            })));
            _deviceEvents = new MMDeviceEnumerator();
            _deviceEvents.RegisterEndpointNotificationCallback(_deviceListener);
        }
        catch (Exception ex)
        {
            Log.Write("device watcher failed: " + ex);
        }
    }


    /// <summary>Makes the title bar follow the app theme (dark mode + surface colour on Windows 11).</summary>
    private void ApplyTitleBar() => Glass.Apply(this);

    /// <summary>
    /// The tray icon: left click opens the window, right click its menu; badged copies of the icon are made
    /// for the live and muted states.
    /// </summary>
    private void CreateTrayIcon()
    {
        try
        {
            var path = Environment.ProcessPath;
            _tray = new System.Windows.Forms.NotifyIcon
            {
                Icon = path != null ? System.Drawing.Icon.ExtractAssociatedIcon(path) : System.Drawing.SystemIcons.Application,
                Text = "PhoneMic",
                Visible = true
            };
            _tray.MouseClick += (_, e) =>
            {
                if (e.Button == System.Windows.Forms.MouseButtons.Left) ShowFromTray();
                else if (e.Button == System.Windows.Forms.MouseButtons.Right) ShowTrayMenu();
            };
            if (_tray.Icon is { } plain)
            {
                _trayIdle = plain;
                _trayLive = Badged(plain, System.Drawing.Color.FromArgb(0x2E, 0x9E, 0x44));
                _trayMuted = Badged(plain, System.Drawing.Color.FromArgb(0xE5, 0x39, 0x35));
            }
        }
        catch (Exception ex)
        {
            Log.Write("tray icon failed: " + ex);
        }
    }

    /// <summary>
    /// Win32: bring a window to the front (needed so the tray menu closes when clicking elsewhere).
    /// </summary>
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    /// <summary>
    /// Win32: frees an icon handle made by GetHicon.
    /// </summary>
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    // The tray icon tells the microphone's state at a glance: plain = not connected, green dot = live,
    // red dot = muted.
    private System.Drawing.Icon? _trayIdle, _trayLive, _trayMuted;

    /// <summary>
    /// The app icon with a coloured dot in its corner (the tray shows the state at a glance).
    /// </summary>
    private static System.Drawing.Icon Badged(System.Drawing.Icon source, System.Drawing.Color dot)
    {
        using var bitmap = new System.Drawing.Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var canvas = System.Drawing.Graphics.FromImage(bitmap))
        {
            canvas.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var sized = new System.Drawing.Icon(source, 32, 32);
            canvas.DrawIcon(sized, new System.Drawing.Rectangle(0, 0, 32, 32));
            using var rim = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(0x20, 0x20, 0x20));
            using var fill = new System.Drawing.SolidBrush(dot);
            canvas.FillEllipse(rim, 16, 16, 16, 16);
            canvas.FillEllipse(fill, 18, 18, 12, 12);
        }
        IntPtr handle = bitmap.GetHicon();
        try
        {
            using var borrowed = System.Drawing.Icon.FromHandle(handle);
            return (System.Drawing.Icon)borrowed.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    /// <summary>
    /// Tray icon and tooltip for the state: not connected, live, muted, or a call on the phone.
    /// </summary>
    private void UpdateTrayIcon()
    {
        if (_tray == null) return;
        var icon = !_engine.Connected ? _trayIdle : _engine.Muted || _engine.InCall ? _trayMuted : _trayLive;
        if (icon != null && !ReferenceEquals(_tray.Icon, icon)) _tray.Icon = icon;
    }

    /// <summary>
    /// Two short notes on the PC's speakers - rising for "live", falling for "muted" - so the shortcut can be
    /// trusted without looking, in a full-screen game too. Never played into the device the phone's sound
    /// goes to: that would put the notes into the microphone.
    /// </summary>
    private void PlayCue(bool muted)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            if (device.ID == _engine.OutputId || IsCable(device.FriendlyName))
            {
                device.Dispose();
                return;
            }

            const int rate = 48000, note = rate * 70 / 1000, fade = rate * 6 / 1000;
            var pcm = new byte[note * 2 * 4];
            double first = muted ? 880 : 660, second = muted ? 660 : 880;
            for (int n = 0; n < note * 2; n++)
            {
                int inNote = n % note;
                double envelope = Math.Min(1.0, Math.Min(inNote, note - 1 - inNote) / (double)fade);
                double value = Math.Sin(2 * Math.PI * (n < note ? first : second) * inNote / rate) * envelope * 0.12;
                short sample = (short)(value * short.MaxValue);
                for (int c = 0; c < 2; c++)
                {
                    pcm[n * 4 + c * 2] = (byte)sample;
                    pcm[n * 4 + c * 2 + 1] = (byte)(sample >> 8);
                }
            }

            var source = new NAudio.Wave.RawSourceWaveStream(new MemoryStream(pcm), new NAudio.Wave.WaveFormat(rate, 16, 2));
            var output = new NAudio.Wave.WasapiOut(device, AudioClientShareMode.Shared, true, 50);
            output.PlaybackStopped += (_, _) =>
            {
                output.Dispose();
                source.Dispose();
                device.Dispose();
            };
            output.Init(source);
            output.Play();
        }
        catch (Exception ex)
        {
            Log.Write("mute sound failed: " + ex.Message);
        }
    }

    /// <summary>Tray right-click menu, drawn by WPF so it matches the app theme.</summary>
    private void ShowTrayMenu()
    {
        var menu = new ContextMenu { Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };

        MenuItem Item(string text, Action action)
        {
            var item = new MenuItem { Header = text };
            item.Click += (_, _) => action();
            return item;
        }

        menu.Items.Add(Item(L.T("S_TrayOpen"), ShowFromTray));
        if (_engine.Connected) menu.Items.Add(Item(MuteTip(_engine.PhoneMuted), ToggleMute));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item(L.T("S_TrayExit"), ExitApp));

        // Without this the menu would stay open when the user clicks somewhere else.
        SetForegroundWindow(new WindowInteropHelper(this).Handle);
        menu.IsOpen = true;
    }

    // ------------------------------------------------------------------ adaptive layout

    /// <summary>
    /// Layout in use: one column (narrow window) or two; null before the first layout.
    /// </summary>
    private bool? _narrow;

    /// <summary>
    /// Re-checks the column layout whenever the window's size changes.
    /// </summary>
    private void Window_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateLayoutMode();

    /// <summary>Two columns when the window is wide, a single scrolling column when it is narrow.</summary>
    private void UpdateLayoutMode()
    {
        bool narrow = ActualWidth < 700;
        if (_narrow == narrow) return;
        _narrow = narrow;
        ArrangeColumns(MainCols, MainRight, narrow);
        ArrangeColumns(SettingsCols, SettingsRight, narrow);
        ArrangeColumns(AdvancedCols, AdvancedRight, narrow);
    }

    /// <summary>
    /// Puts <paramref name="second"/> beside the first column, or below it when narrow.
    /// </summary>
    private static void ArrangeColumns(Grid grid, FrameworkElement second, bool narrow)
    {
        grid.ColumnDefinitions[1].Width = new GridLength(narrow ? 0 : 14);
        grid.ColumnDefinitions[2].Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        Grid.SetColumn(second, narrow ? 0 : 2);
        Grid.SetRow(second, narrow ? 1 : 0);
        second.Margin = new Thickness(0, narrow ? 12 : 0, 0, 0);
    }

    /// <summary>
    /// Shows the window again (from the tray, or when PhoneMic is started a second time).
    /// </summary>
    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>
    /// Really exits (tray menu "Exit").
    /// </summary>
    private void ExitApp()
    {
        _exiting = true;
        Close();
    }

    /// <summary>
    /// The close button hides to the tray when that is set (with a one-time hint); really closing stops the
    /// test loop, the mute link, the overlay and the connection, and removes the shortcut and the tray icon.
    /// </summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exiting && _settings.CloseToTray && _tray != null)
        {
            e.Cancel = true;
            Hide();
            if (!_settings.TrayHintShown)
            {
                _settings.TrayHintShown = true;
                _settings.Save();
                try { _tray.ShowBalloonTip(4000, "PhoneMic", L.T("S_TrayHint"), System.Windows.Forms.ToolTipIcon.Info); } catch { }
            }
            return;
        }

        base.OnClosing(e);
        try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
        if (_takeState != 0) EndTake();
        DetachMicMute(); // unhook the Windows audio callback before shutting down
        _overlay?.Close();
        _overlay = null;
        _engine.Disconnect();
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (_hotkeyRegistered) UnregisterHotKey(hwnd, HotkeyId);
        }
        catch
        {
        }
        if (_tray != null)
        {
            _tray.Visible = false;
            _tray.Dispose();
            _tray = null;
        }
        try
        {
            if (_deviceEvents != null && _deviceListener != null)
                _deviceEvents.UnregisterEndpointNotificationCallback(_deviceListener);
            _deviceEvents?.Dispose();
        }
        catch
        {
        }
        Application.Current.Shutdown();
    }

    // ------------------------------------------------------------------ main page events

    /// <summary>
    /// Another connection mode: show its fields and hint, list paired Bluetooth devices when needed.
    /// </summary>
    private async void ModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (WifiPanel == null || BtPanel == null || HintText == null) return;

        WifiPanel.Visibility = Mode == ConnectionMode.Wifi ? Visibility.Visible : Visibility.Collapsed;
        BtPanel.Visibility = Mode == ConnectionMode.Bluetooth ? Visibility.Visible : Visibility.Collapsed;
        UpdateHint();

        try
        {
            if (Mode == ConnectionMode.Bluetooth && BtBox.Items.Count == 0) await LoadBluetoothAsync();
        }
        catch (Exception ex)
        {
            Log.Write("mode change: " + ex);
        }
    }

    /// <summary>
    /// The hint under the mode bar for the chosen mode.
    /// </summary>
    private void UpdateHint()
    {
        HintText.Text = L.T(Mode switch
        {
            ConnectionMode.Wifi => "S_HintWifi",
            ConnectionMode.Usb => "S_HintUsb",
            ConnectionMode.WifiDirect => "S_HintDirect",
            _ => "S_HintBt"
        });
    }

    /// <summary>
    /// "Find phone": searches the network and fills in the address.
    /// </summary>
    private async void Find_Click(object sender, RoutedEventArgs e) => await FindPhoneAsync(quiet: false);

    /// <param name="sameOnly">
    /// Looking for the phone that moved to another address: when this PC knows that phone's id, take no other
    /// phone (another one would be asked for approval in its place).
    /// </param>

    /// <summary>Looks for a phone on the local network and fills in its address. Returns true when found.</summary>
    private async Task<bool> FindPhoneAsync(bool quiet, bool sameOnly = false)
    {
        FindBtn.IsEnabled = false;
        try
        {
            if (!quiet) SetStatus(L.T("S_Looking"));
            var phones = await Transports.DiscoverAsync(CancellationToken.None);
            Log.Write($"discovery: {phones.Count} phone(s)");
            if (phones.Count > 0)
            {
                // The phone connected before (by its id), else the one at the address already typed, else the
                // first that answered.
                string known = _settings.PhoneId;
                int index = known.Length > 0 ? phones.FindIndex(p => p.Id == known) : -1;
                if (index < 0 && sameOnly && known.Length > 0) return false;
                if (index < 0) index = phones.FindIndex(p => p.Address == HostBox.Text.Trim());
                if (index < 0) index = 0;
                if (!quiet && phones.Count > 1)
                {
                    // Searched by hand and several phones answered: let the user choose.
                    int chosen = await PickPhoneAsync(phones, index);
                    if (chosen < 0)
                    {
                        SetStatus(L.T("S_PickNone"));
                        return false;
                    }
                    index = chosen;
                }
                var pick = phones[index];
                if (phones.Count > 1)
                    Log.Write($"discovery: {phones.Count} phones answered, chose {pick.Address} ({pick.Name})");
                HostBox.Text = pick.Address;
                PortBox.Text = pick.Port.ToString();
                if (!quiet) SetStatus(L.F("S_Found", pick.Name, pick.Address));
                return true;
            }
            if (!quiet) SetStatus(L.T("S_NoPhone"));
            return false;
        }
        catch (Exception ex)
        {
            Log.Write("discovery failed: " + ex);
            if (!quiet) SetStatus(ex.Message);
            return false;
        }
        finally
        {
            FindBtn.IsEnabled = true;
        }
    }

    /// <summary>
    /// Lists the paired Bluetooth devices again.
    /// </summary>
    private async void BtRefresh_Click(object sender, RoutedEventArgs e) => await LoadBluetoothAsync();

    /// <summary>
    /// Lists the playback devices again.
    /// </summary>
    private void OutRefresh_Click(object sender, RoutedEventArgs e) => LoadOutputDevices();

    /// <summary>
    /// Opens VB-CABLE's download page (the alternative when the bundled driver is missing or failed).
    /// </summary>
    private void GetCable_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://vb-audio.com/Cable/") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message);
        }
    }

    /// <summary>
    /// "Hear myself" switched: saved, and the monitor player started or stopped.
    /// </summary>
    private void Monitor_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _settings.Monitor = MonitorCheck.IsChecked == true;
        _settings.Save();
        _engine.SetMonitor(_settings.Monitor);
    }

    /// <summary>
    /// About: opens the folder with phonemic.log and the settings in Explorer.
    /// </summary>
    private void OpenLogFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Log.Flush(500); // the latest lines in the file before anyone reads it
            Directory.CreateDirectory(Log.Folder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Log.Folder}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Write("opening the log folder: " + ex.Message);
        }
    }

    /// <summary>
    /// The mute button.
    /// </summary>
    private void Mute_Click(object sender, RoutedEventArgs e) => ToggleMute();

    /// <summary>
    /// Mutes or unmutes the phone (the phone confirms, and the display follows its answer).
    /// </summary>
    private void ToggleMute() => _engine.SetMute(!_engine.PhoneMuted);

    // ------------------------------------------------------------------ what the engine reports

    /// <summary>
    /// The connect loop started or ended: the connect button changes, and the mode bar locks while it runs.
    /// </summary>
    private void OnRunningChanged(bool running)
    {
        ConnectBtn.Content = L.T(running ? "S_Disconnect" : "S_Connect");
        ConnectBtn.Style = (Style)FindResource(running ? "HeroButtonOn" : "HeroButton");
        ConnectBtn.Tag = FindResource(running ? "IconStop" : "IconMic");
        ModeBox.IsEnabled = !running;
    }

    /// <summary>
    /// A phone connected: mute and volume become usable, meters for its channel count, the Windows microphone
    /// mute is followed, and the known phones and diagnostics are refreshed.
    /// </summary>
    private void OnSessionStarted()
    {
        int channels = _engine.Format?.Channels ?? 1;
        MuteBtn.IsEnabled = true;
        VolumeSlider.IsEnabled = true;
        LevelRight.Visibility = channels == 2 ? Visibility.Visible : Visibility.Collapsed;
        Level.Height = channels == 2 ? 9 : 14;
        ShowMuteState();
        AttachMicMute();
        LoadKnownPhones();
        ShowDiagnostics();
    }

    /// <summary>The session ended: everything it showed goes back to "not connected".</summary>
    private void OnSessionEnded()
    {
        _shownMute = null;
        UpdateTrayIcon();
        MuteBtn.IsEnabled = false;
        MuteBtn.Tag = FindResource("IconMic");
        MuteBtn.Style = (Style)FindResource("TonalButton");
        MuteBtn.Content = L.T("S_MuteShort");
        MuteBtn.ToolTip = MuteTip(false);
        VolumeSlider.IsEnabled = false;
        ShowDelay(-1);
        ShowLoss(-1);
        _pttTimer?.Stop();
        _pttTimer = null;
        UpdateInfo();
        Level.Value = 0;
        LevelRight.Value = 0;
        ReductionBar.Value = 0;
        if (_takeState == 1) EndTake(); // a test recording cannot finish without the phone
        _lastSentVolume = -1;
        LevelRight.Visibility = Visibility.Collapsed;
        Level.Height = 14;
        if (_tray != null) _tray.Text = "PhoneMic";
        DetachMicMute();
        UpdateOverlay();
        ShowDiagnostics();
    }

    /// <summary>Mute, call, battery, delay, loss or the link details changed.</summary>
    private void OnEngineState()
    {
        if (!_engine.Connected) return;
        if (_shownMute != (_engine.Muted, _engine.PhoneMuted, _engine.InCall)) ShowMuteState();
        if (_engine.Muted || _engine.InCall)
        {
            Level.Value = 0;
            LevelRight.Value = 0;
        }
        ShowDelay(_engine.DelayMs);
        ShowLoss(_engine.LossPercent);
        UpdateInfo();
        ShowDiagnostics();
    }

    /// <summary>
    /// Level meters (and the overlay's dot) as the engine reports them; they rest while muted or in a call.
    /// </summary>
    private void OnLevels(double level, double levelRight, double reduction)
    {
        if (_engine.Muted || _engine.InCall) return;
        Level.Value = level;
        LevelRight.Value = levelRight;
        _overlay?.SetLevel(Math.Max(level, levelRight));
        // While the test loop plays, the meter follows it too: that is what is being tuned.
        ReductionBar.Value = Math.Max(reduction, _takeLoop?.ReductionDb ?? 0);
    }

    /// <summary>
    /// The phone reported its mute: plays the mute sound if the shortcut just caused the change, and mirrors the
    /// state to the Windows microphone mute.
    /// </summary>
    private void OnMuteReported(bool muted, bool changed)
    {
        if (changed && _settings.MuteSound && Environment.TickCount64 - _hotkeyAt < 1500) PlayCue(muted);
        // Shown in Windows as well. Right after connecting, the phone's first report may still say "not
        // muted" while it is following a microphone muted in Windows: that one does not count.
        if (_micMute != null && Environment.TickCount64 >= _phoneMuteSyncFrom) _micMute.Muted = muted;
    }

    // ------------------------------------------------------------------ the Windows microphone mute

    /// <summary>Starts following the mute of the virtual microphone the phone is played into (if wanted).</summary>
    private void AttachMicMute()
    {
        DetachMicMute();
        if (!_settings.FollowWindowsMute || !_engine.Connected || _engine.OutputId is not { } output) return;
        if (!_engine.IntoCable) return; // ordinary speakers: their sound card's microphone is a real one
        var mute = WindowsMicMute.Attach(output, muted => Dispatcher.BeginInvoke(new Action(() => OnWindowsMute(muted))));
        if (mute == null) return;
        _micMute = mute;
        Log.Write("following the Windows mute of " + mute.Name);
        if (mute.Muted)
        {
            // Muted in Windows already: the phone follows, and its first reports do not undo that.
            _phoneMuteSyncFrom = Environment.TickCount64 + 2000;
            _engine.SetMute(true);
        }
        else
        {
            _phoneMuteSyncFrom = 0;
            if (_engine.PhoneMuted) mute.Muted = true;
        }
    }

    /// <summary>
    /// Stops following the Windows microphone mute (session ended, or the setting switched off).
    /// </summary>
    private void DetachMicMute()
    {
        _micMute?.Dispose();
        _micMute = null;
    }

    /// <summary>The virtual microphone was muted or unmuted in Windows.</summary>
    private void OnWindowsMute(bool muted)
    {
        // Only the microphone's state now counts: a notification queued before a quick second change (mute,
        // then unmute) is stale, and acting on it would send the phone back to the first state.
        if (_micMute == null || !_engine.Connected || muted != _micMute.Muted || muted == _engine.PhoneMuted) return;
        Log.Write(muted ? "muted in Windows: muting the phone" : "unmuted in Windows: unmuting the phone");
        _engine.SetMute(muted);
    }

    // ------------------------------------------------------------------ connection details

    /// <summary>
    /// Opens or closes "Connection details".
    /// </summary>
    private void Details_Click(object sender, MouseButtonEventArgs e) =>
        ShowDetails(DetailsText.Visibility != Visibility.Visible);

    /// <summary>
    /// Shows or hides "Connection details" and fills it from the engine's latest diagnostics.
    /// </summary>
    private void ShowDetails(bool open)
    {
        DetailsText.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        DetailsArrow.RenderTransform = new RotateTransform(open ? 180 : 0);
        ShowDiagnostics();
        QueueFit();
    }

    /// <summary>What the link is doing: the way the sound travels, delays, the queue, losses and repairs.</summary>
    private void ShowDiagnostics()
    {
        if (DetailsText.Visibility != Visibility.Visible) return;
        if (!_engine.Connected || _engine.Diagnostics is not { } d || _engine.Format is not { } format)
        {
            DetailsText.Text = L.T("S_DetailsIdle");
            return;
        }
        string way = d.Mode switch
        {
            ConnectionMode.Wifi => L.T(d.Datagrams ? "S_DetailsWifiDatagrams" : "S_DetailsWifiConnection"),
            ConnectionMode.WifiDirect => "Wi-Fi Direct" + (d.Datagrams ? " (UDP)" : ""),
            ConnectionMode.Usb => "USB",
            _ => "Bluetooth"
        };
        string sound = L.F("S_DetailsSound", format.Codec == Frame.CodecOpus ? "Opus" : "PCM",
            (format.SampleRate / 1000.0).ToString("0.#"), L.T(format.Channels == 2 ? "S_Stereo" : "S_Mono"));
        if (_engine.PhoneBitrate > 0) sound += L.F("S_DetailsBitrate", _engine.PhoneBitrate / 1000);
        string Percent(double value) => value < 0 ? "—" : value.ToString("0.0") + " %";
        DetailsText.Text = L.F("S_DetailsBody", way, sound,
            d.RoundTripMs < 0 ? "—" : d.RoundTripMs.ToString(), d.DelayMs,
            d.QueuedMs, d.MarginMs, d.LongestWaitMs,
            Percent(d.RecentPacketLossPercent), Percent(d.AudioLossPercent),
            d.PacketsPatched, d.PacketsInStalls, d.PutBackInOrder, d.SecondCopies);
    }

    /// <summary>
    /// The phone reported its volume: the slider follows, unless the user moved it a moment ago.
    /// </summary>
    private void OnPhoneVolume(int percent)
    {
        // While the slider is being dragged (and just after) the phone's answer is old news.
        if (VolumeSlider.IsMouseCaptureWithin || Environment.TickCount64 - _volumeTouched <= 500) return;
        _settingVolume = true;
        VolumeSlider.Value = Math.Clamp(percent, 0, 300);
        _settingVolume = false;
        _lastSentVolume = percent;
    }

    // ------------------------------------------------------------------ IEngineHost

    void IEngineHost.Post(Action action) => Dispatcher.BeginInvoke(action);
    ConnectionMode IEngineHost.Mode => Mode;
    OutputDevice? IEngineHost.ChosenOutput => OutBox.SelectedItem as OutputDevice;
    string? IEngineHost.BluetoothId => (BtBox.SelectedItem as BluetoothPhone)?.Id;
    string IEngineHost.Host => HostBox.Text;
    string IEngineHost.PortText => PortBox.Text;
    Task<bool> IEngineHost.FindPhoneAsync(bool quiet, bool sameOnly) => FindPhoneAsync(quiet, sameOnly);

    // ------------------------------------------------------------------ the mute indicator on top

    /// <summary>
    /// The mute indicator window, while it is switched on.
    /// </summary>
    private MuteOverlay? _overlay;

    /// <summary>Opens, closes or refreshes the indicator to match the setting and the engine.</summary>
    private void UpdateOverlay()
    {
        if (!_settings.ShowOverlay)
        {
            _overlay?.Close();
            _overlay = null;
            return;
        }
        if (_overlay == null)
        {
            var overlay = new MuteOverlay(_settings.OverlayLeft ?? double.NaN, _settings.OverlayTop ?? double.NaN);
            overlay.Toggle += () =>
            {
                // While push-to-talk holds the sound back (and the phone is not muted), a click would mute the
                // phone behind a "Muted" that is already shown: the shortcut is the way to talk, so do nothing.
                if (_engine.Connected && !(_engine.PushToTalkClosed && !_engine.PhoneMuted)) ToggleMute();
            };
            overlay.HideAsked += () =>
            {
                _settings.ShowOverlay = false;
                OverlayCheck.IsChecked = false; // only the box: Behaviour_Changed sees no change, so close and save here
                UpdateOverlay();
                _settings.Save();
            };
            overlay.Moved += (left, top) =>
            {
                _settings.OverlayLeft = left;
                _settings.OverlayTop = top;
                _settings.Save();
            };
            overlay.Closed += (_, _) =>
            {
                if (ReferenceEquals(_overlay, overlay)) _overlay = null;
            };
            _overlay = overlay;
            overlay.Show();
        }
        _overlay.SetState(!_engine.Connected ? MuteOverlay.State.Off
            : _engine.InCall ? MuteOverlay.State.Call
            : _engine.PhoneMuted ? MuteOverlay.State.Muted
            : _engine.PushToTalkClosed ? MuteOverlay.State.Hold
            : MuteOverlay.State.Live);
    }

    /// <summary>
    /// Mute button, status line, tray icon and overlay for the current mute and call state.
    /// </summary>
    private void ShowMuteState()
    {
        // The button is the phone's mute; the status line, tray and overlay show whether sound goes out, which
        // push-to-talk decides too.
        bool muted = _engine.PhoneMuted, inCall = _engine.InCall;
        _shownMute = (_engine.Muted, muted, inCall);
        string connectedText = _engine.Connected ? _engine.ConnectedText : L.T("S_Disconnected");
        MuteBtn.Tag = FindResource(muted ? "IconMicOff" : "IconMic");
        MuteBtn.Style = (Style)FindResource(muted ? "FilledButton" : "TonalButton");
        MuteBtn.Content = L.T(muted ? "S_UnmuteShort" : "S_MuteShort");
        MuteBtn.ToolTip = MuteTip(_engine.PhoneMuted);
        // A call on the phone outranks the mute: the phone sends nothing until it is over.
        string state = inCall ? L.T("S_PhoneInCall") : muted ? L.T("S_ConnectedMuted")
            : _engine.PushToTalkClosed ? L.F("S_PttHold", HotkeyText()) : "";
        SetStatus(state.Length > 0 ? state : connectedText);
        UpdateTrayIcon();
        UpdateOverlay();
        if (_tray != null)
        {
            var tip = state.Length > 0 ? "PhoneMic — " + state : "PhoneMic";
            _tray.Text = tip.Length > 60 ? tip[..60] : tip; // Windows rejects longer tray tooltips
        }
    }

    //Volume last sent to the phone, and when the slider was last touched (the phone's reports wait for it).
    private int _lastSentVolume = -1;
    private long _volumeTouched;

    /// <summary>
    /// The volume slider (5 % steps): applied here at once and sent to the phone on every new step.
    /// </summary>
    private async void Volume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (VolumeText == null) return;
        int percent = (int)Math.Round(e.NewValue / 5) * 5;
        VolumeText.Text = percent + " %";
        _engine.VolumePercent = percent;
        if (percent == 0)
        {
            // Nothing arrives at 0 %: the meters must not keep their last value.
            Level.Value = 0;
            LevelRight.Value = 0;
            ReductionBar.Value = 0;
        }
        if (_settingVolume || !_engine.Connected) return; // the phone told us, or not connected
        _volumeTouched = Environment.TickCount64;
        if (percent == _lastSentVolume) return; // the same 5 % step: nothing new to say
        _lastSentVolume = percent;
        await _engine.SendVolumeAsync(percent);
    }

    /// <summary>Delay pill: green up to 150 ms, orange up to 250 ms, red above; neutral when unknown.</summary>
    private void ShowDelay(int milliseconds)
    {
        if (milliseconds < 0)
        {
            DelayText.Text = "—";
            DelayPill.SetResourceReference(Border.BackgroundProperty, "SurfaceContainerHigh");
            DelayText.SetResourceReference(TextBlock.ForegroundProperty, "OnSurface");
            return;
        }
        DelayText.Text = milliseconds + " " + L.T("S_Ms");
        DelayPill.Background = milliseconds <= 150 ? PillGreen : milliseconds <= 250 ? PillOrange : StatusRed;
        DelayText.Foreground = Brushes.White;
    }

    /// <summary>
    /// Loss pill: the share of the last ten seconds of audio that was not played because it arrived too late
    /// (skipped after a stall). Green under 0.5 %, orange under 3 %, red above; neutral when unknown.
    /// </summary>
    private void ShowLoss(double percent)
    {
        if (percent < 0)
        {
            LossText.Text = "—";
            LossPill.SetResourceReference(Border.BackgroundProperty, "SurfaceContainerHigh");
            LossText.SetResourceReference(TextBlock.ForegroundProperty, "OnSurface");
            return;
        }
        LossText.Text = (percent >= 10 ? percent.ToString("0") : percent.ToString("0.0")) + " %";
        LossPill.Background = percent < 0.5 ? PillGreen : percent < 3 ? PillOrange : StatusRed;
        LossText.Foreground = Brushes.White;
    }

    /// <summary>Battery bar (coloured by charge) and the connection quality warning.</summary>
    // Status colours, made once (frozen brushes can be shared and cost nothing to reuse).
    private static readonly Brush PillGreen = Frozen(0x2E, 0x9E, 0x44);
    private static readonly Brush PillOrange = Frozen(0xF5, 0x7C, 0x00);
    private static readonly Brush StatusRed = Frozen(0xE5, 0x39, 0x35);
    private static readonly Brush BatteryOrange = Frozen(0xFB, 0x8C, 0x00);
    private static readonly Brush BatteryGreen = Frozen(0x43, 0xA0, 0x47);

    /// <summary>
    /// A frozen brush of one colour.
    /// </summary>
    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// Battery display and the "unstable connection" note from the engine's state.
    /// </summary>
    private void UpdateInfo()
    {
        bool known = _engine.Connected && _engine.Battery >= 0;
        int battery = _engine.Battery;
        BatteryBar.Value = known ? battery : 0;
        BatteryBar.Foreground = !known ? Brushes.Transparent
            : battery <= 15 ? StatusRed : battery <= 40 ? BatteryOrange : BatteryGreen;
        BatteryText.Text = known ? L.F("S_Battery", battery) : L.T("S_BatteryTip") + " —";
        ChargingIcon.Visibility = known && _engine.Charging ? Visibility.Visible : Visibility.Collapsed;
        InfoText.Text = _engine.Connected && _engine.Unstable ? L.T("S_Unstable") : "";
        InfoText.Visibility = InfoText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Connect / Disconnect: starts the engine's connect loop with the choices on screen, or ends it.
    /// </summary>
    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (_engine.Running)
        {
            _engine.Disconnect();
            return;
        }
        await _engine.ConnectLoopAsync(automatic: false);
    }

    // ------------------------------------------------------------------ connection

    /// <summary>The playback device was changed by hand: remember it, and move a running session over.</summary>
    private void OutBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _loadingOutputs || OutBox.SelectedItem is not OutputDevice chosen) return;
        _settings.OutputDeviceId = chosen.Id;
        _settings.Save();
        UpdateMicCard();
        _engine.ChangeOutput(chosen); // moves the sound over, or connects again to the new device
    }

    // ------------------------------------------------------------------ settings page

    /// <summary>
    /// Shows the Settings page.
    /// </summary>
    private void OpenSettings_Click(object sender, RoutedEventArgs e)
    {
        SettingsNote.Text = "";
        MainPage.Visibility = Visibility.Collapsed;
        SettingsPage.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Back to the main page.
    /// </summary>
    private void CloseSettings_Click(object sender, RoutedEventArgs e)
    {
        SettingsPage.Visibility = Visibility.Collapsed;
        MainPage.Visibility = Visibility.Visible;
        QueueFit();
    }

    /// <summary>
    /// Theme or palette chosen: saved and applied at once.
    /// </summary>
    private void Appearance_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || ThemeBox.SelectedIndex < 0 || PaletteBox.SelectedIndex < 0) return;
        _settings.Theme = ThemeBox.SelectedIndex;
        _settings.Palette = PaletteBox.SelectedIndex;
        ApplyLook();
    }

    /// <summary>Moving the hue slider switches to "your own colour".</summary>
    private void Hue_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready) return;
        _settings.CustomHue = e.NewValue;
        _settings.Palette = Theme.CustomPalette;
        if (PaletteBox.SelectedIndex != Theme.CustomPalette) PaletteBox.SelectedIndex = Theme.CustomPalette; // re-enters Appearance_Changed
        else ApplyLook();
    }

    /// <summary>
    /// Colour intensity, background tint or roundness moved: saved and applied.
    /// </summary>
    private void Look_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready) return;
        _settings.Vividness = VividSlider.Value / 100;
        _settings.SurfaceTint = TintSlider.Value / 100;
        _settings.Roundness = RoundSlider.Value / 100;
        ApplyLook();
    }

    /// <summary>
    /// True black or matte glass switched: saved and applied.
    /// </summary>
    private void Black_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _settings.TrueBlack = BlackCheck.IsChecked == true;
        _settings.Glass = GlassCheck.IsChecked == true;
        ApplyLook();
    }

    /// <summary>
    /// Re-applies the theme to every resource and the window frame.
    /// </summary>
    private void ApplyLook()
    {
        _settings.Save();
        Theme.Apply(Application.Current.Resources, _settings);
        ApplyTitleBar();
        EqView.InvalidateVisual(); // it draws with the theme colours
    }

    /// <summary>
    /// Another language: every text changes at once (open windows included).
    /// </summary>
    private void Language_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || LanguageBox.SelectedIndex < 0) return;
        _settings.Language = LanguageBox.SelectedIndex;
        _settings.Save();
        L.Apply(Application.Current.Resources, _settings.Language);
        UpdateHint();
        LoadOutputDevices();
        HotkeyBtn.Content = HotkeyButtonText();
        // Texts put together in code do not follow the language by themselves.
        NoiseText.Text = L.F("S_NoiseStrength", _settings.NoiseStrength);
        ShowAudioState();
        ShowProfileNote();
        ListenBtn.Content = L.T(_takeState == 1 ? "S_ListenRecording" : _takeState == 2 ? "S_ListenPlaying" : "S_Listen");
        MuteBtn.ToolTip = MuteTip(_engine.PhoneMuted);
        UpdateInfo();
        MuteBtn.Content = L.T(_engine.PhoneMuted ? "S_UnmuteShort" : "S_MuteShort");
        LoadKnownPhones();
        ShowDiagnostics();
        if (!_engine.Running) SetStatus(L.T("S_Disconnected"));
        else if (_engine.Connected) ShowMuteState();
        ConnectBtn.Content = L.T(_engine.Running ? "S_Disconnect" : "S_Connect");
        if (PaletteBox.Items[Theme.CustomPalette] is ListBoxItem custom) custom.ToolTip = L.T("S_CustomColour");
        _overlay?.RefreshText();
    }

    //The virtual cable as found: whether there is one, the name of its recording side, and an install running.
    private bool _cablePresent;
    private string _cableMicName = "";
    private bool _cableInstalling;

    /// <summary>A virtual cable or mixer that other programs record from (see PhoneMicEngine.IsCable).</summary>
    private static bool IsCable(string name) => PhoneMicEngine.IsCable(name);

    /// <summary>
    /// "Virtual microphone" card on the main page: which microphone to choose in other programs, or the
    /// install step when this PC has no virtual cable yet.
    /// </summary>
    private void UpdateMicCard()
    {
        // The cable driver that comes with PhoneMic is the first choice; VB-CABLE's download page is the
        // way out for a build without it, or when its install failed.
        bool bundled = DriverSetup.HasBundled;
        CableInstallBtn.Visibility = !_cablePresent && bundled ? Visibility.Visible : Visibility.Collapsed;
        CableInstallBtn.IsEnabled = !_cableInstalling;
        CableBtn.Visibility = !_cablePresent && (!bundled || _cableInstallFailed) ? Visibility.Visible : Visibility.Collapsed;
        // With speakers or headphones chosen the phone is only heard, it is no microphone for other programs.
        bool intoCable = OutBox.SelectedItem is not OutputDevice chosen || IsCable(chosen.Name);
        CableText.Text = _cablePresent && !intoCable
                ? L.F("S_CableOther", _cableMicName, ((OutputDevice)OutBox.SelectedItem).Name)
            : _cablePresent ? L.F("S_CableReady", _cableMicName)
            : _cableInstalling ? L.T("S_CableInstalling")
            : _cableInstallFailed ? L.F("S_CableInstallFailed", _cableInstallCode) + L.T("S_CableMissing")
            : L.T(bundled ? "S_CableInstallHint" : "S_CableMissing");
        QueueFit();
    }

    //Fitting the window to its content: a fit is queued; the window is being moved or sized by hand (no
    //fitting meanwhile); a fit was skipped for that and is done when the drag ends.
    private bool _fitQueued;
    private bool _dragging;
    private bool _fitDeferred;

    /// <summary>The usable area of the screen this window is on, in WPF units.</summary>
    private Rect CurrentWorkArea()
    {
        try
        {
            var screen = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle).WorkingArea;
            var dpi = VisualTreeHelper.GetDpi(this);
            return new Rect(screen.Left / dpi.DpiScaleX, screen.Top / dpi.DpiScaleY,
                screen.Width / dpi.DpiScaleX, screen.Height / dpi.DpiScaleY);
        }
        catch
        {
            return SystemParameters.WorkArea;
        }
    }

    /// <summary>Fits the window to the main page once the pending layout work is done (asked many times, done once).</summary>
    private void QueueFit()
    {
        if (_fitQueued) return;
        _fitQueued = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _fitQueued = false;
            GrowToFit();
        }), DispatcherPriority.Loaded);
    }

    /// <summary>The main page got taller or shorter (a card opened or closed, a hint appeared, text wrapped).</summary>
    private void MainStack_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.HeightChanged) QueueFit();
    }

    /// <summary>
    /// Makes the window exactly as tall as the main page: taller when content was added, shorter when it
    /// went away. Only a page taller than the screen scrolls.
    /// </summary>
    private void GrowToFit()
    {
        if (!IsLoaded || WindowState != WindowState.Normal || SettingsPage.Visibility == Visibility.Visible) return;
        if (_dragging)
        {
            _fitDeferred = true; // fitted when the border is let go
            return;
        }
        var area = CurrentWorkArea();
        double before = ActualHeight;
        MaxHeight = area.Height;
        SizeToContent = SizeToContent.Height;
        UpdateLayout();
        double fitted = ActualHeight;
        SizeToContent = SizeToContent.Manual;
        MaxHeight = double.PositiveInfinity;
        Height = fitted;
        if (Math.Abs(fitted - before) < 1) return;
        if (Top + Height > area.Bottom) Top = Math.Max(area.Top, area.Bottom - Height);
    }

    //The bundled driver failed to install, and the helper's exit code (shown, with VB-CABLE as the way out).
    private bool _cableInstallFailed;
    private int _cableInstallCode;

    /// <summary>Installs the virtual cable driver that comes with PhoneMic (Windows asks for permission once).</summary>
    private async void CableInstall_Click(object sender, RoutedEventArgs e)
    {
        if (_cableInstalling) return;
        _cableInstalling = true;
        _cableInstallFailed = false;
        UpdateMicCard();
        int code = -1;
        try
        {
            code = await Task.Run(() => DriverSetup.RunElevated(DriverSetup.InstallArgument));
            Log.Write($"virtual cable install exit {code}");
            if (code == 0)
            {
                _settings.CableByPhoneMic = true;
                _settings.Save();
                // Windows needs a moment to create the two sound devices.
                for (int i = 0; i < 10 && !_cablePresent; i++)
                {
                    await Task.Delay(700);
                    LoadOutputDevices(preferCable: true);
                }
            }
            else
            {
                _cableInstallFailed = true;
                _cableInstallCode = code;
            }
        }
        catch (Exception ex)
        {
            Log.Write("virtual cable install did not run: " + ex.Message); // permission refused
        }
        finally
        {
            _cableInstalling = false;
            UpdateMicCard();
            UpdateRemoveButton();
        }
    }

    /// <summary>Removes the virtual cable driver PhoneMic installed (Windows asks for permission).</summary>
    private async void CableRemove_Click(object sender, RoutedEventArgs e)
    {
        CableRemoveBtn.IsEnabled = false;
        try
        {
            int code = await Task.Run(() => DriverSetup.RunElevated(DriverSetup.RemoveArgument));
            Log.Write($"virtual cable removal exit {code}");
            if (code == 0)
            {
                _settings.CableByPhoneMic = false;
                _settings.Save();
                SettingsNote.Text = L.T("S_DriverRemoved");
                await Task.Delay(1000);
                LoadOutputDevices();
            }
        }
        catch (Exception ex)
        {
            Log.Write("virtual cable removal did not run: " + ex.Message); // permission refused
        }
        finally
        {
            CableRemoveBtn.IsEnabled = true;
            UpdateRemoveButton();
        }
    }

    /// <summary>The remove button exists only for a cable driver PhoneMic installed itself: another program may rely on its own copy.</summary>
    private void UpdateRemoveButton()
    {
        CableRemoveBtn.Visibility = _settings.CableByPhoneMic && DriverSetup.DriverPresent()
            ? Visibility.Visible : Visibility.Collapsed;
    }

    // ------------------------------------------------------------------ advanced audio settings

    //The audio controls are being filled from the settings (their change events are ignored); they have been
    //filled at least once.
    private bool _loadingAudio;
    private bool _audioUiReady;

    /// <summary>Puts the advanced audio settings on screen (at start, and after loading a profile).</summary>
    private void LoadAudioSettings()
    {
        _loadingAudio = true;
        HighPassCheck.IsChecked = _settings.HighPass;
        NoiseGateCheck.IsChecked = _settings.Gate;
        GateSlider.Value = Math.Clamp(_settings.GateDb, -60, -20);
        AutoGainCheck.IsChecked = _settings.AutoGain;
        DeEsserCheck.IsChecked = _settings.DeEsser;
        DeEsserSlider.Value = Math.Clamp(_settings.DeEsserAmount, 0, 100);
        EchoCheck.IsChecked = _settings.EchoCancel;
        EchoWebRtcCheck.IsChecked = _settings.EchoWebRtc;
        ReverbCheck.IsChecked = _settings.Dereverb;
        ReverbSlider.Value = Math.Clamp(_settings.DereverbAmount, 0, 100);
        CompressorCheck.IsChecked = _settings.Compressor;
        CompressorSlider.Value = Math.Clamp(_settings.CompressorAmount, 0, 100);
        LimiterSlider.Value = Math.Clamp(_settings.LimiterDb, -12, 0);
        EqCheck.IsChecked = _settings.Equalizer;
        if (!EqBand.Valid(_settings.EqBands)) _settings.EqBands = EqBand.Create();
        EqView.Bands = _settings.EqBands;
        EqPresetBox.SelectedIndex = Math.Clamp(_settings.EqPreset, 0, 5);
        // Noise suppression is part of the profiles too.
        GateCheck.IsChecked = _settings.NoiseGate;
        NoiseSlider.Value = Math.Clamp(_settings.NoiseStrength, 0, 100);
        NoiseSlider.IsEnabled = _settings.NoiseGate;
        if (!_audioUiReady)
        {
            _audioUiReady = true;
            EqView.Changed += EqView_Changed;
            if (_settings.Profiles == null || _settings.Profiles.Length != 3) _settings.Profiles = new AudioProfile?[3];
            ShowAdvanced(false);
        }
        ProfileBox.SelectedIndex = Math.Clamp(_settings.ProfileIndex, 0, 2);
        _loadingAudio = false;
        ShowAudioState();
        ShowProfileNote();
    }

    /// <summary>Controls are live only while their switch is on.</summary>
    private void ShowAudioState()
    {
        ReverbSlider.IsEnabled = ReverbCheck.IsChecked == true;
        EchoWebRtcCheck.IsEnabled = EchoCheck.IsChecked == true;
        GateSlider.IsEnabled = NoiseGateCheck.IsChecked == true;
        GateText.Text = L.F("S_GateLevel", (int)Math.Round(GateSlider.Value));
        DeEsserSlider.IsEnabled = DeEsserCheck.IsChecked == true;
        bool compressor = CompressorCheck.IsChecked == true;
        CompressorSlider.IsEnabled = compressor;
        LimiterSlider.IsEnabled = compressor;
        LimiterText.Text = L.F("S_Limiter", (int)Math.Round(LimiterSlider.Value));
        ReductionText.Text = L.T("S_Reduction");
        if (!compressor) ReductionBar.Value = 0;
        bool equalizer = EqCheck.IsChecked == true;
        EqView.IsEnabled = equalizer;
        EqView.Opacity = equalizer ? 1 : 0.55;
        EqPresetBox.IsEnabled = equalizer;
    }

    /// <summary>
    /// Opens or closes "Advanced audio settings".
    /// </summary>
    private void ShowAdvanced(bool open)
    {
        AdvancedCols.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        AdvancedArrow.RenderTransform = new RotateTransform(open ? 180 : 0);
        QueueFit();
    }

    /// <summary>
    /// Clicking the section's title opens or closes it.
    /// </summary>
    private void Advanced_Click(object sender, MouseButtonEventArgs e) =>
        ShowAdvanced(AdvancedCols.Visibility != Visibility.Visible);

    /// <summary>
    /// Any audio switch: read all of them into the settings, save, and send them to the phone.
    /// </summary>
    private void Audio_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready || _loadingAudio) return;
        _settings.HighPass = HighPassCheck.IsChecked == true;
        _settings.Gate = NoiseGateCheck.IsChecked == true;
        _settings.AutoGain = AutoGainCheck.IsChecked == true;
        _settings.DeEsser = DeEsserCheck.IsChecked == true;
        _settings.EchoCancel = EchoCheck.IsChecked == true;
        _settings.EchoWebRtc = EchoWebRtcCheck.IsChecked == true;
        _settings.Dereverb = ReverbCheck.IsChecked == true;
        _settings.Compressor = CompressorCheck.IsChecked == true;
        _settings.Equalizer = EqCheck.IsChecked == true;
        _settings.Save();
        ShowAudioState();
        QueueAudioState();
    }

    /// <summary>
    /// Any audio slider (amounts, gate level, limiter): the same, plus the value shown beside it.
    /// </summary>
    private void AudioAmount_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready || _loadingAudio) return;
        _settings.GateDb = (int)Math.Round(GateSlider.Value);
        GateText.Text = L.F("S_GateLevel", _settings.GateDb);
        _settings.DeEsserAmount = (int)Math.Round(DeEsserSlider.Value);
        _settings.DereverbAmount = (int)Math.Round(ReverbSlider.Value);
        _settings.CompressorAmount = (int)Math.Round(CompressorSlider.Value);
        _settings.LimiterDb = (int)Math.Round(LimiterSlider.Value);
        LimiterText.Text = L.F("S_Limiter", _settings.LimiterDb);
        _settings.Save();
        QueueAudioState();
    }

    /// <summary>A handle moved on the equalizer picture. The streaming thread gets a new array each time.</summary>
    private void EqView_Changed(bool finished)
    {
        _settings.EqBands = EqView.Bands;
        if (!finished) return;
        _loadingAudio = true;
        EqPresetBox.SelectedIndex = 0; // now a curve of your own
        _loadingAudio = false;
        _settings.EqPreset = 0;
        _settings.Save();
        QueueAudioState();
    }

    /// <summary>
    /// An equalizer preset: its curve goes into the graph and the settings.
    /// </summary>
    private void EqPreset_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _loadingAudio || EqPresetBox.SelectedIndex <= 0) return;
        _settings.EqPreset = EqPresetBox.SelectedIndex;
        EqView.Bands = EqBand.Preset(_settings.EqPreset);
        _settings.EqBands = EqView.Bands;
        _settings.Save();
        QueueAudioState();
    }

    /// <summary>
    /// Flattens the equalizer curve.
    /// </summary>
    private void EqReset_Click(object sender, RoutedEventArgs e)
    {
        EqView.Bands = EqBand.Create();
        _settings.EqBands = EqView.Bands;
        _loadingAudio = true;
        EqPresetBox.SelectedIndex = 0;
        _loadingAudio = false;
        _settings.EqPreset = 0;
        _settings.Save();
        QueueAudioState();
    }

    // ---- profiles: three slots holding a whole audio set-up each

    /// <summary>
    /// The note under the profile list: saved or empty slot.
    /// </summary>
    private void ShowProfileNote()
    {
        int index = Math.Clamp(ProfileBox.SelectedIndex, 0, 2);
        ProfileNote.Text = L.T(_settings.Profiles[index] == null ? "S_ProfileEmpty" : "S_ProfileSaved");
    }

    /// <summary>
    /// A profile slot chosen: its settings are loaded if it has any.
    /// </summary>
    private void Profile_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _loadingAudio || ProfileBox.SelectedIndex < 0) return;
        _settings.ProfileIndex = ProfileBox.SelectedIndex;
        // Choosing a slot that holds something loads it; an empty slot just waits for "Save".
        _settings.Profiles[_settings.ProfileIndex]?.ApplyTo(_settings);
        _settings.Save();
        LoadAudioSettings();
        QueueAudioState();
    }

    /// <summary>
    /// Saves the current advanced settings into the chosen slot.
    /// </summary>
    private void ProfileSave_Click(object sender, RoutedEventArgs e)
    {
        int index = Math.Clamp(ProfileBox.SelectedIndex, 0, 2);
        _settings.Profiles[index] = AudioProfile.From(_settings);
        _settings.ProfileIndex = index;
        _settings.Save();
        ShowProfileNote();
        QueueAudioState();
    }

    // ---- the same settings on the phone: every change goes across, whichever side made it

    /// <summary>
    /// Waits 150 ms after the last change before sending the settings to the phone.
    /// </summary>
    private DispatcherTimer? _audioStateTimer;

    /// <summary>Sends the settings to the phone shortly, so a dragged slider becomes one message, not fifty.</summary>
    private void QueueAudioState()
    {
        if (!_engine.Connected) return;
        if (_audioStateTimer == null)
        {
            _audioStateTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            _audioStateTimer.Tick += (_, _) =>
            {
                _audioStateTimer!.Stop();
                _engine.SendAudioSettings();
            };
        }
        _audioStateTimer.Stop();
        _audioStateTimer.Start();
    }

    /// <summary>The phone changed something: take it over and show it, without sending it back.</summary>
    private void ApplyRemoteAudio(string json)
    {
        try
        {
            var state = System.Text.Json.JsonSerializer.Deserialize<AudioState>(json);
            if (state == null) return;
            state.ApplyTo(_settings);
            _settings.Save();
            LoadAudioSettings();
        }
        catch (Exception ex)
        {
            Log.Write("audio settings from the phone: " + ex.Message);
        }
    }

    /// <summary>A profile button on the phone: 1 = load that profile, 2 = save the current settings into it.</summary>
    private void RemoteProfile(int operation, int index)
    {
        index = Math.Clamp(index, 0, 2);
        _settings.ProfileIndex = index;
        if (operation == 2) _settings.Profiles[index] = AudioProfile.From(_settings);
        else _settings.Profiles[index]?.ApplyTo(_settings);
        _settings.Save();
        LoadAudioSettings();
        _engine.SendAudioSettings(); // the phone shows what the PC ended up with
    }

    // ---- "listen to the result": five seconds of the processed microphone, played back on the PC's speakers

    //The test recording ("Try it"): the buffer and how much of it is filled (the sound thread writes, under
    //_takeGate), the state, its format, and while playing: the output, the loop, the device and the meter.
    private readonly object _takeGate = new();
    private byte[]? _take;
    private int _takeFill;
    private int _takeState;            // 0 idle, 1 recording, 2 playing
    private int _takeRate, _takeChannels;
    private NAudio.Wave.WasapiOut? _takeOutput;
    private TakeLoop? _takeLoop;
    private MMDevice? _takeDevice;
    private DispatcherTimer? _takeMeter;

    /// <summary>
    /// Where the test loop is played: the default playback device - unless that is the virtual cable or the
    /// device the phone's sound goes to (it would be silent here and loop into the microphone); then the
    /// first real one. Null when there is none.
    /// </summary>
    private MMDevice? ListeningDevice()
    {
        using var enumerator = new MMDeviceEnumerator();
        bool Unfit(MMDevice device) => device.ID == _engine.OutputId || IsCable(device.FriendlyName);
        try
        {
            var standard = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            if (!Unfit(standard)) return standard;
            standard.Dispose();
        }
        catch
        {
            // No default device at all: look through the list.
        }
        MMDevice? found = null;
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            if (found == null && !Unfit(device)) found = device;
            else device.Dispose();
        }
        return found;
    }
    /// <summary>
    /// Ends the 5-second recording.
    /// </summary>
    private DispatcherTimer? _takeTimer;

    /// <summary>
    /// "Try it": records 5 s of the phone's sound (connected only), then plays it in a loop; pressed again, stops.
    /// </summary>
    private void Listen_Click(object sender, RoutedEventArgs e)
    {
        if (_takeState == 2)
        {
            EndTake(); // playing in a loop: the button stops it
            return;
        }
        if (!_engine.Connected)
        {
            SetStatus(L.T("S_ListenConnect"));
            return;
        }
        lock (_takeGate)
        {
            if (_takeState != 0) return;
            _take = null;
            _takeFill = 0;
            _takeState = 1;
        }
        ListenBtn.IsEnabled = false;
        ListenBtn.Content = L.T("S_ListenRecording");

        // Muted, or the volume at 0 %: no audio arrives and the five seconds never fill. After eight seconds
        // play what there is, or give up.
        _takeTimer?.Stop();
        _takeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _takeTimer.Tick += (_, _) =>
        {
            _takeTimer?.Stop();
            bool anything;
            lock (_takeGate)
            {
                if (_takeState != 1) return;
                anything = _take != null && _takeFill > 0;
                if (anything) _takeState = 2;
            }
            if (anything) PlayTake();
            else EndTake();
        };
        _takeTimer.Start();
    }

    /// <summary>Called by the streaming thread with every block, as it arrived, while a take is being recorded.</summary>
    private void CaptureTake(byte[] pcm, int count, StreamFormat format)
    {
        lock (_takeGate)
        {
            if (_takeState != 1) return;
            if (_take == null)
            {
                _takeRate = format.SampleRate;
                _takeChannels = format.Channels;
                _take = new byte[format.SampleRate * format.Channels * 2 * 5];
            }
            int n = Math.Min(count, _take.Length - _takeFill);
            Buffer.BlockCopy(pcm, 0, _take, _takeFill, n);
            _takeFill += n;
            if (_takeFill < _take.Length) return;
            _takeState = 2;
        }
        Dispatcher.BeginInvoke(new Action(PlayTake));
    }

    /// <summary>
    /// Recording done: plays it in a loop through the current settings on a device where it can be heard.
    /// </summary>
    private void PlayTake()
    {
        // The recording may have been dropped meanwhile (the session ended and EndTake ran first).
        byte[] take;
        int fill;
        lock (_takeGate)
        {
            if (_takeState != 2 || _take == null) return;
            take = _take;
            fill = _takeFill;
        }
        try
        {
            ListenBtn.Content = L.T("S_ListenPlaying");
            ListenBtn.IsEnabled = true; // now it is the stop button
            _takeTimer?.Stop();
            // The take plays round and round through the current settings: change them and hear it.
            var loop = new TakeLoop(take, fill, _takeRate, _takeChannels, _settings, () => _engine.VolumePercent / 100f);
            _takeLoop = loop;
            var device = ListeningDevice();
            if (device == null)
            {
                SetStatus(L.T("S_ListenNoSpeakers"));
                loop.Dispose();
                _takeLoop = null;
                EndTake();
                return;
            }
            _takeDevice = device;
            var output = new NAudio.Wave.WasapiOut(device, AudioClientShareMode.Shared, true, 60);
            _takeOutput = output;
            output.Init(loop);
            // Only while this is still the loop that is playing: a stop that arrives late must not end
            // a recording started right after.
            output.PlaybackStopped += (_, _) => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (ReferenceEquals(_takeOutput, output)) EndTake();
            }));
            // With the phone muted or away no sound passes to move the meter: the loop moves it then.
            _takeMeter?.Stop();
            _takeMeter = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            _takeMeter.Tick += (_, _) =>
            {
                if (!_engine.Connected || _engine.Muted || _engine.InCall || _engine.VolumePercent == 0)
                    ReductionBar.Value = _takeLoop?.ReductionDb ?? 0;
            };
            _takeMeter.Start();
            output.Play();
        }
        catch (Exception ex)
        {
            Log.Write("listen: " + ex.Message);
            EndTake();
        }
    }

    /// <summary>
    /// Stops recording or playing and frees the output.
    /// </summary>
    private void EndTake()
    {
        _takeTimer?.Stop();
        try { _takeOutput?.Dispose(); } catch { }
        _takeOutput = null;
        if (_takeMeter != null)
        {
            _takeMeter.Stop();
            _takeMeter = null;
            if (!_engine.Connected || _engine.Muted || _engine.InCall) ReductionBar.Value = 0;
        }
        try { _takeLoop?.Dispose(); } catch { }
        _takeLoop = null;
        try { _takeDevice?.Dispose(); } catch { }
        _takeDevice = null;
        lock (_takeGate)
        {
            _takeState = 0;
            _take = null;
        }
        ListenBtn.IsEnabled = true;
        ListenBtn.Content = L.T("S_Listen");
    }

    /// <summary>
    /// The noise suppression strength slider: shown, saved and used at once.
    /// </summary>
    private void NoiseStrength_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready) return;
        NoiseText.Text = L.F("S_NoiseStrength", (int)Math.Round(NoiseSlider.Value));
        if (_loadingAudio) return; // a profile being loaded; it saves the settings itself
        _settings.NoiseStrength = (int)Math.Round(NoiseSlider.Value);
        NoiseText.Text = L.F("S_NoiseStrength", _settings.NoiseStrength);
        _settings.Save();
    }

    /// <summary>Delay or steadiness: applies to the running session at once.</summary>
    private void Latency_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || LatencyBox.SelectedIndex < 0) return;
        _settings.LatencyPreset = LatencyBox.SelectedIndex;
        _settings.Save();
        _engine.ApplyLatency();
        Log.Write("latency preset: " + _settings.LatencyPreset);
    }

    /// <summary>
    /// Any switch in the "Behaviour" card: saved and acted on (start with Windows, the shortcut, the overlay,
    /// following the Windows microphone mute...).
    /// </summary>
    private void Behaviour_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready || _loadingAudio) return; // a profile being loaded sets the switches itself
        _settings.AutoConnect = AutoConnectCheck.IsChecked == true;
        _settings.Reconnect = ReconnectCheck.IsChecked == true;
        _settings.CloseToTray = TrayCheck.IsChecked == true;
        _settings.Hotkey = HotkeyCheck.IsChecked == true;
        _settings.NoiseGate = GateCheck.IsChecked == true;
        NoiseSlider.IsEnabled = _settings.NoiseGate;
        _settings.PushToTalk = PttCheck.IsChecked == true;
        _settings.MuteSound = MuteSoundCheck.IsChecked == true;
        if (_settings.ShowOverlay != (OverlayCheck.IsChecked == true))
        {
            _settings.ShowOverlay = OverlayCheck.IsChecked == true;
            UpdateOverlay();
        }
        bool followMute = WinMuteCheck.IsChecked == true;
        if (followMute != _settings.FollowWindowsMute)
        {
            _settings.FollowWindowsMute = followMute;
            AttachMicMute();
        }
        _settings.Save();
        UpdateHotkey();
        MuteBtn.ToolTip = MuteTip(_engine.PhoneMuted);
        if (ReferenceEquals(sender, StartupCheck)) SetStartup(StartupCheck.IsChecked == true);
    }

    // ------------------------------------------------------------------ known phones

    /// <summary>
    /// Fills the known phones list in Settings, the preferred phone selected.
    /// </summary>
    private void LoadKnownPhones()
    {
        var phones = (_settings.Phones ?? new List<KnownPhone>()).ToList();
        PhonesBox.ItemsSource = phones;
        int preferred = phones.FindIndex(p => p.Id == _settings.PhoneId);
        PhonesBox.SelectedIndex = phones.Count > 0 ? Math.Max(0, preferred) : -1;
        PhonesBox.Visibility = phones.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ForgetOneBtn.Visibility = PhonesBox.Visibility;
        UseOneBtn.Visibility = PhonesBox.Visibility;
        ShowPhoneNote();
    }

    private void ShowPhoneNote()
    {
        if (PhonesBox.SelectedItem is not KnownPhone phone)
        {
            PhonesNote.Text = L.T("S_NoPhones");
            return;
        }
        PhonesNote.Text = L.F("S_LastSeen", phone.LastSeen) +
                          (phone.Id.Length > 0 && phone.Id == _settings.PhoneId ? " · " + L.T("S_PhonePreferred") : "");
    }

    /// <summary>"Connect to this phone": it becomes the preferred one and is connected to over Wi-Fi now.</summary>
    private async void UseOne_Click(object sender, RoutedEventArgs e)
    {
        if (PhonesBox.SelectedItem is not KnownPhone phone) return;
        Log.Write($"known phones: connecting to {phone.Name} ({phone.Address})");
        _settings.PhoneId = phone.Id;
        ShowPhoneNote();
        CloseSettings_Click(sender, e); // back to the main page, where the connection's progress shows
        try
        {
            await ConnectWifiAsync(phone.Address, phone.Port, phone.Id);
        }
        catch (Exception ex)
        {
            Log.Write("known phones: " + ex.Message);
            SetStatus(ex.Message);
        }
    }

    /// <summary>
    /// Another phone selected in the list: its note follows.
    /// </summary>
    private void PhonesBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowPhoneNote();

    /// <summary>
    /// Forgets the selected phone (its key too: it has to be allowed on the phone again).
    /// </summary>
    private void ForgetOne_Click(object sender, RoutedEventArgs e)
    {
        if (PhonesBox.SelectedItem is not KnownPhone phone) return;
        _settings.ForgetPhone(phone.Id);
        _settings.Save();
        LoadKnownPhones();
        SettingsNote.Text = L.F("S_ForgottenOne", phone.Name.Length > 0 ? phone.Name : phone.Id);
    }

    /// <summary>More than one phone answered a search started by hand: the user picks one (-1: none).</summary>
    private Task<int> PickPhoneAsync(List<(string Address, string Name, int Port, string Id)> phones, int preselected)
    {
        var picked = new TaskCompletionSource<int>();
        var menu = new ContextMenu
        {
            PlacementTarget = FindBtn,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };
        for (int i = 0; i < phones.Count; i++)
        {
            int index = i;
            var (address, name, _, id) = phones[i];
            var known = _settings.Phones?.FirstOrDefault(p => id.Length > 0 && p.Id == id);
            if (known != null && known.Name.Length > 0) name = known.Name;
            var item = new MenuItem { Header = name + " — " + address, IsChecked = i == preselected };
            item.Click += (_, _) => picked.TrySetResult(index);
            menu.Items.Add(item);
        }
        menu.Closed += (_, _) => picked.TrySetResult(-1);
        menu.IsOpen = true;
        return picked.Task;
    }

    // ------------------------------------------------------------------ quick connect by QR code

    /// <summary>
    /// Quick connect: shows a QR code with this PC's addresses and a one-time token, waits for the phone's
    /// announcement, then connects to it over Wi-Fi.
    /// </summary>
    private async void Qr_Click(object sender, RoutedEventArgs e)
    {
        var addresses = QrAnnounce.LocalAddresses();
        if (addresses.Count == 0)
        {
            SetStatus(L.T("S_QrNoNetwork"));
            return;
        }
        (string Address, int Port, string Id, string Name) phone;
        // The socket and the window live only while waiting for the phone: connecting afterwards can take
        // the whole session, and nothing should stay open for it.
        try
        {
            using var listener = QrAnnounce.Open();
            int port = ((IPEndPoint)listener.Client.LocalEndPoint!).Port;
            string token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
            var window = new QrWindow(this, QrAnnounce.Payload(addresses, port, token));
            using var waiting = new CancellationTokenSource();
            window.Closed += (_, _) =>
            {
                try { waiting.Cancel(); } catch (ObjectDisposedException) { }
            };
            window.Show();
            Log.Write($"QR code shown: {string.Join(", ", addresses)}, port {port}");
            try
            {
                phone = await QrAnnounce.WaitAsync(listener, token, waiting.Token);
            }
            finally
            {
                if (window.IsVisible) window.Close();
            }
        }
        catch (OperationCanceledException)
        {
            return; // closed without a phone
        }
        catch (Exception ex)
        {
            Log.Write("QR code: " + ex.Message);
            SetStatus(ex.Message);
            return;
        }

        Log.Write($"QR code: {phone.Name} announced itself at {phone.Address}:{phone.Port}");
        SetStatus(L.F("S_Found", phone.Name, phone.Address));
        await ConnectWifiAsync(phone.Address, phone.Port, phone.Id);
    }

    /// <summary>
    /// Connects over Wi-Fi to one particular phone (ending a session with another one first). Its id makes it
    /// the phone searches prefer, so it is found again if its address has changed.
    /// </summary>
    private async Task ConnectWifiAsync(string address, int port, string id)
    {
        if (_engine.Running) _engine.Disconnect();
        ModeBox.SelectedIndex = Array.IndexOf(ModeOrder, ConnectionMode.Wifi);
        // Always replaced, also by nothing: an address left from another phone must not be used for this one.
        HostBox.Text = address;
        if (port > 0) PortBox.Text = port.ToString();
        if (id.Length > 0)
        {
            _settings.PhoneId = id;
            _settings.Save();
        }
        // Wait for an ending session to wind down before connecting anew.
        for (int i = 0; i < 50 && _engine.Running; i++) await Task.Delay(100);
        if (address.Length == 0 && id.Length > 0)
        {
            // A phone only ever connected by USB or Bluetooth has no address yet: search for this one phone
            // (by its id), and take no other.
            SetStatus(L.T("S_Looking"));
            if (!await FindPhoneAsync(quiet: true, sameOnly: true))
            {
                SetStatus(L.T("S_NoPhoneFound"));
                return;
            }
        }
        if (!_engine.Running) await _engine.ConnectLoopAsync(automatic: false);
    }

    /// <summary>
    /// Forgets every phone and key.
    /// </summary>
    private void ForgetPhone_Click(object sender, RoutedEventArgs e)
    {
        _settings.PairKey = "";
        _settings.PhoneId = "";
        _settings.Phones?.Clear();
        LoadKnownPhones();
        _settings.Save();
        SettingsNote.Text = L.T("S_Forgotten");
    }

    /// <summary>
    /// True when PhoneMic is set to start with Windows.
    /// </summary>
    private static bool IsInStartup()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue("PhoneMic") != null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Adds or removes the per-user "run at sign-in" entry for this app.</summary>
    private static void SetStartup(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key == null) return;
            var path = Environment.ProcessPath;
            if (enabled && path != null) key.SetValue("PhoneMic", $"\"{path}\" --tray");
            else key.DeleteValue("PhoneMic", throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            Log.Write("startup entry: " + ex);
        }
    }

    // ------------------------------------------------------------------ device lists

    /// <summary>
    /// The playback list is being filled (its change event is ignored meanwhile).
    /// </summary>
    private bool _loadingOutputs;

    /// <summary>
    /// Lists the active playback devices and selects one: the virtual cable when <paramref name="preferCable"/>
    /// (just installed), else the one selected or saved before, else a virtual cable, else the first.
    /// </summary>
    private void LoadOutputDevices(bool preferCable = false)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var devices = enumerator
                .EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                .Select(d =>
                {
                    using (d) return new OutputDevice(d.FriendlyName, d.ID);
                })
                .ToList();
            var previous = (OutBox.SelectedItem as OutputDevice)?.Id ?? _settings.OutputDeviceId;
            _loadingOutputs = true;
            OutBox.ItemsSource = devices;

            var cable = devices.FirstOrDefault(d => d.Name.Contains(DriverSetup.CableMarker, StringComparison.OrdinalIgnoreCase))
                        ?? devices.FirstOrDefault(d => d.Name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase))
                        ?? devices.FirstOrDefault(d => d.Name.Contains("VoiceMeeter", StringComparison.OrdinalIgnoreCase));
            Log.Write($"outputs: {devices.Count}, virtual cable: {(cable != null ? cable.Name : "none")}");

            OutBox.SelectedItem = (preferCable ? cable : null)
                                  ?? devices.FirstOrDefault(d => d.Id == previous) ?? cable ?? devices.FirstOrDefault();
            _loadingOutputs = false;
            if (preferCable && OutBox.SelectedItem is OutputDevice picked)
            {
                _settings.OutputDeviceId = picked.Id; // the cable PhoneMic just installed becomes the choice
                _settings.Save();
            }
            _cablePresent = cable != null;
            // The recording end that goes with the cable's playback end.
            _cableMicName = cable == null ? ""
                : cable.Name.Contains(DriverSetup.CableMarker, StringComparison.OrdinalIgnoreCase) ? DriverSetup.CableMicrophoneName
                : cable.Name.Contains("VoiceMeeter", StringComparison.OrdinalIgnoreCase) ? "VoiceMeeter Output"
                : "CABLE Output";
            UpdateMicCard();
        }
        catch (Exception ex)
        {
            _loadingOutputs = false;
            Log.Write("outputs failed: " + ex);
            CableText.Text = ex.Message;
        }
    }

    /// <summary>
    /// Lists the paired Bluetooth devices for the Bluetooth mode.
    /// </summary>
    private async Task LoadBluetoothAsync()
    {
        try
        {
            var phones = await Transports.ListPairedBluetoothAsync();
            BtBox.ItemsSource = phones;
            if (phones.Count > 0) BtBox.SelectedIndex = 0;
            else SetStatus(L.T("S_NoPairedBt"));
        }
        catch (Exception ex)
        {
            Log.Write("bluetooth list failed: " + ex);
            SetStatus(L.F("S_BtUnavailable", ex.Message));
        }
    }
}
