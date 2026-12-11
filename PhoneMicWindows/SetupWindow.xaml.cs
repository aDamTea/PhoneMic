// PhoneMic for Windows - the installer / uninstaller window (layout in SetupWindow.xaml, work in AppSetup).

using System.ComponentModel;
using System.Diagnostics;
using System.Windows;

namespace PhoneMic;

/// <summary>The installer and the uninstaller: one window, two modes.</summary>
public partial class SetupWindow : Window
{
    /// <summary>
    /// True for the uninstaller (PhoneMic.exe --uninstall), false for the installer.
    /// </summary>
    private readonly bool _uninstall;
    /// <summary>
    /// A step is running: the window cannot be closed and the buttons are off.
    /// </summary>
    private bool _busy;
    /// <summary>
    /// Finished successfully: the main button now closes the window.
    /// </summary>
    private bool _done;
    /// <summary>
    /// Path of the installed PhoneMic.exe, started after closing when "Start PhoneMic" is ticked.
    /// </summary>
    private string? _installedExe;

    /// <summary>
    /// Fills the window for its mode: the uninstaller offers to remove the driver (when PhoneMic installed it)
    /// and the user's data; the installer starts from the previous install's choices (an update) or defaults.
    /// </summary>
    public SetupWindow(bool uninstall)
    {
        InitializeComponent();
        _uninstall = uninstall;

        if (uninstall)
        {
            InstallPanel.Visibility = Visibility.Collapsed;
            UninstallPanel.Visibility = Visibility.Visible;
            TitleText.Text = L.T("S_UnTitle");
            SubtitleText.Text = L.T("S_UnSubtitle");
            ActionBtn.Content = L.T("S_UnRemove");
            bool ownsDriver = AppSetup.OwnsDriver();
            RemoveDriverCheck.Visibility = ownsDriver ? Visibility.Visible : Visibility.Collapsed;
            RemoveDriverCheck.IsChecked = ownsDriver;
            return;
        }

        bool update = AppSetup.InstalledFolder() != null;
        var previous = AppSetup.PreviousOptions();
        TitleText.Text = L.T(update ? "S_SetupUpdateTitle" : "S_SetupTitle");
        SubtitleText.Text = L.T("S_SetupSubtitle");
        ActionBtn.Content = L.T(update ? "S_SetupUpdate" : "S_SetupInstall");
        FolderBox.Text = previous.Folder;
        DesktopCheck.IsChecked = previous.Desktop;
        StartMenuCheck.IsChecked = previous.StartMenu;
        StartupCheck.IsChecked = previous.Startup;
        LaunchCheck.IsChecked = true;

        // The driver is offered when this build carries it and Windows does not have it yet; it is pre-selected
        // unless another virtual cable (VB-CABLE, VoiceMeeter) already does the job.
        bool offerDriver = DriverSetup.HasBundled && !DriverSetup.DriverPresent();
        DriverCheck.Visibility = offerDriver ? Visibility.Visible : Visibility.Collapsed;
        DriverCheck.IsChecked = offerDriver && !AppSetup.HasVirtualCable();
    }

    /// <summary>
    /// Same frame and backdrop as the main window.
    /// </summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        Glass.Apply(this);
    }

    /// <summary>
    /// Lets the user pick the install folder.
    /// </summary>
    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = L.T("S_SetupFolder") };
        try
        {
            if (System.IO.Directory.Exists(FolderBox.Text)) dialog.InitialDirectory = FolderBox.Text;
        }
        catch
        {
        }
        if (dialog.ShowDialog(this) != true) return;

        // A general folder gets its own PhoneMic subfolder, so uninstalling never touches other files.
        string folder = dialog.FolderName;
        if (!System.IO.Path.GetFileName(folder.TrimEnd('\\', '/')).Equals("PhoneMic", StringComparison.OrdinalIgnoreCase))
            folder = System.IO.Path.Combine(folder, "PhoneMic");
        FolderBox.Text = folder;
    }

    /// <summary>
    /// Progress callback for AppSetup, which runs on a worker thread: moves the bar and shows the step's text.
    /// </summary>
    private void Report(int percent, string key) => Dispatcher.BeginInvoke(new Action(() =>
    {
        Progress.Value = percent;
        StatusText.Text = L.T(key);
    }));

    /// <summary>
    /// The main button: installs or uninstalls on a worker thread, then turns into "Finish"/"Close". On an error
    /// the message is shown and everything can be changed and tried again.
    /// </summary>
    private async void Action_Click(object sender, RoutedEventArgs e)
    {
        if (_done)
        {
            Close();
            return;
        }
        if (_busy) return;

        _busy = true;
        ActionBtn.IsEnabled = false;
        CancelBtn.IsEnabled = false;
        InstallPanel.IsEnabled = false;
        UninstallPanel.IsEnabled = false;
        Progress.Visibility = Visibility.Visible;
        StatusText.Visibility = Visibility.Visible;
        StatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "OnSurfaceVariant");

        try
        {
            if (_uninstall)
            {
                bool driver = RemoveDriverCheck.IsChecked == true;
                bool data = RemoveDataCheck.IsChecked == true;
                await Task.Run(() => AppSetup.Uninstall(driver, data, Report));
                await Task.Delay(150);
                StatusText.Text = L.T("S_UnDone");
            }
            else
            {
                var options = new SetupOptions
                {
                    Folder = FolderBox.Text,
                    Desktop = DesktopCheck.IsChecked == true,
                    StartMenu = StartMenuCheck.IsChecked == true,
                    Startup = StartupCheck.IsChecked == true,
                    Driver = DriverCheck.IsChecked == true
                };
                bool driverInstalled = false;
                _installedExe = await Task.Run(() => AppSetup.Install(options, Report, out driverInstalled));
                await Task.Delay(150);
                StatusText.Text = L.T(options.Driver && !driverInstalled ? "S_SetupDoneNoDriver" : "S_SetupDone");
            }

            _done = true;
            Progress.Value = 100;
            StatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "OnSurface");
            ActionBtn.Content = L.T(_uninstall ? "S_SetupClose" : "S_SetupFinish");
            ActionBtn.IsEnabled = true;
            CancelBtn.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            Log.Write("setup failed: " + ex);
            Progress.Visibility = Visibility.Collapsed;
            StatusText.Text = L.F("S_SetupError", ex.Message);
            StatusText.Foreground = System.Windows.Media.Brushes.IndianRed;
            ActionBtn.IsEnabled = true;
            CancelBtn.IsEnabled = true;
            InstallPanel.IsEnabled = true;
            UninstallPanel.IsEnabled = true;
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>
    /// Leaves without doing anything.
    /// </summary>
    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// Refuses to close in the middle of a step.
    /// </summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        if (_busy) e.Cancel = true; // let the running step finish
        base.OnClosing(e);
    }

    /// <summary>
    /// After closing: the uninstaller schedules the deletion of its own exe (it cannot delete itself while
    /// running); the installer starts the installed app if asked. Then the setup process ends.
    /// </summary>
    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        if (_done && _uninstall)
        {
            AppSetup.DeleteSelfLater();
        }
        else if (_done && _installedExe != null && LaunchCheck.IsChecked == true)
        {
            try
            {
                Process.Start(new ProcessStartInfo(_installedExe) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Log.Write("setup: could not start PhoneMic: " + ex.Message);
            }
        }
        Application.Current.Shutdown();
    }
}
