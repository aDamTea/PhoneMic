// PhoneMic for Windows - application entry point.
//
// One executable plays several roles, chosen by its file name and command line:
//   - PhoneMicSetup.exe / --setup   the installer (SetupWindow), --silent for an update without questions;
//   - --uninstall                   the uninstaller (the same window);
//   - a driver helper argument      the elevated one-step run that installs or removes the virtual microphone;
//   - anything else                 the app itself (MainWindow), --tray to start hidden in the tray.

using System.Windows;

namespace PhoneMic;

/// <summary>
/// The WPF application: global error handling, the single-instance rule and the choice of role at startup.
/// </summary>
public partial class App : Application
{
    /// <summary>
    /// Named event shared by all PhoneMic processes of this user: a second launch sets it, and the running
    /// instance shows its window instead of a second copy starting.
    /// </summary>
    private EventWaitHandle? _showSignal;

    /// <summary>
    /// Installs the handlers that apply to every window: click-to-select in text fields, and last-chance error
    /// reporting (logged, then shown) for crashes on any thread and for errors on the UI thread.
    /// </summary>
    public App()
    {
        // Clicking anywhere inside a text field (including its padding) focuses it and selects the text.
        EventManager.RegisterClassHandler(typeof(System.Windows.Controls.TextBox),
            UIElement.PreviewMouseLeftButtonDownEvent,
            new System.Windows.Input.MouseButtonEventHandler((sender, e) =>
            {
                if (sender is System.Windows.Controls.TextBox box && !box.IsKeyboardFocusWithin)
                {
                    box.Focus();
                    box.SelectAll();
                    e.Handled = true;
                }
            }));

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log.Write("FATAL: " + e.ExceptionObject);
            Log.Flush();
            MessageBox.Show("PhoneMic hit an unexpected error and has to close.\n\n" +
                            (e.ExceptionObject as Exception)?.Message,
                "PhoneMic", MessageBoxButton.OK, MessageBoxImage.Error);
        };
        DispatcherUnhandledException += (_, e) =>
        {
            Log.Write("UI ERROR: " + e.Exception);
            Log.Flush();
            e.Handled = true;
            bool started = _started; // not "the window is shown": started in the tray it never is
            MessageBox.Show("PhoneMic hit an unexpected error.\n\n" + e.Exception.Message,
                "PhoneMic", MessageBoxButton.OK, MessageBoxImage.Error);
            if (!started) Shutdown(1);
        };
    }

    /// <summary>
    /// True once the main window exists: an error on the UI thread before that point ends the app (nothing would
    /// be left to show), an error after it is reported and the app keeps running.
    /// </summary>
    private bool _started;

    /// <summary>
    /// Picks the role from the command line (see the file header), applies theme and language, and for the app
    /// role creates the main window and the thread that waits for "show yourself" from later launches.
    /// </summary>
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Elevated one-step run: install or remove the microphone driver, then leave.
        if (e.Args.Length > 0 && DriverSetup.IsHelperArgument(e.Args[0]))
        {
            int code = DriverSetup.RunHelper(e.Args[0]);
            Shutdown(code);
            return;
        }

        // Installer (PhoneMicSetup.exe or --setup) and uninstaller (--uninstall): the same program in another role.
        bool uninstall = e.Args.Any(a => a.Equals(AppSetup.UninstallArgument, StringComparison.OrdinalIgnoreCase));
        if (uninstall || AppSetup.IsSetupRun(e.Args))
        {
            var setupSettings = Settings.Load();
            Theme.Apply(Resources, setupSettings);
            L.Apply(Resources, setupSettings.Language);

            // Update without questions: same folder and shortcuts as before, then start the app.
            if (!uninstall && e.Args.Any(a => a.Equals(AppSetup.SilentArgument, StringComparison.OrdinalIgnoreCase)))
            {
                int code = 0;
                try
                {
                    string exe = AppSetup.Install(AppSetup.PreviousOptions(), (_, _) => { }, out _);
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    Log.Write("silent setup failed: " + ex);
                    code = 1;
                }
                Shutdown(code);
                return;
            }

            var setup = new SetupWindow(uninstall);
            MainWindow = setup;
            setup.Show();
            return;
        }

        // Single instance: a second launch just brings the running window back.
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "PhoneMic.ShowWindow", out bool first);
        if (!first)
        {
            _showSignal.Set();
            Shutdown();
            return;
        }

        bool startInTray = e.Args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));
        Log.Write($"---- start, version {typeof(App).Assembly.GetName().Version}{(startInTray ? " (tray)" : "")}");

        var settings = Settings.Load();
        Theme.Apply(Resources, settings);
        L.Apply(Resources, settings.Language);

        var window = new MainWindow();
        MainWindow = window;
        if (!startInTray) window.Show();
        window.RunStartupTasks();
        _started = true;

        var signal = _showSignal;
        new Thread(() =>
        {
            while (true)
            {
                signal.WaitOne();
                Dispatcher.BeginInvoke(new Action(window.ShowFromTray));
            }
        })
        {
            IsBackground = true
        }.Start();
    }
}
