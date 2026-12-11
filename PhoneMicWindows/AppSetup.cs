// PhoneMic for Windows - per-user installation, update and removal (no administrator rights needed).
//
// What an installation consists of, all under the current user:
//   - PhoneMic.exe in the chosen folder (default %LOCALAPPDATA%\Programs\PhoneMic);
//   - optional shortcuts on the desktop and in the Start menu, optional start with Windows (Run key, --tray);
//   - an entry in Windows "Installed apps" (HKCU ...\Uninstall\PhoneMic) whose uninstall command is
//     "PhoneMic.exe --uninstall";
//   - optionally the virtual microphone driver (the only step that asks for administrator rights).

using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using NAudio.CoreAudioApi;

namespace PhoneMic;

/// <summary>What the person chose in the installer.</summary>
public sealed class SetupOptions
{
    /// <summary>
    /// Install folder.
    /// </summary>
    public string Folder = AppSetup.DefaultFolder;
    /// <summary>
    /// Shortcut on the desktop.
    /// </summary>
    public bool Desktop = true;
    /// <summary>
    /// Shortcut in the Start menu.
    /// </summary>
    public bool StartMenu = true;
    /// <summary>
    /// Start PhoneMic in the tray when Windows starts.
    /// </summary>
    public bool Startup;
    /// <summary>
    /// Install the virtual microphone driver too.
    /// </summary>
    public bool Driver;
}

/// <summary>
/// Installing and removing PhoneMic for the current user. There is no separate installer program:
/// PhoneMicSetup.exe is PhoneMic.exe under another name. Started under that name (or with --setup) it shows
/// the installer and copies itself into the chosen folder; started with --uninstall it shows the uninstaller.
/// </summary>
public static class AppSetup
{
    //Command-line arguments: run as installer; update without questions (used by build.bat and by an update
    //run from inside the app); run as uninstaller.
    public const string SetupArgument = "--setup";
    public const string SilentArgument = "--silent";
    public const string UninstallArgument = "--uninstall";

    //Registry locations (all under HKEY_CURRENT_USER): this app's "Installed apps" entry and the list it is
    //in, the per-user Run key for "start with Windows", and PhoneMic's own key.
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\PhoneMic";
    private const string UninstallRoot = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppKey = @"Software\PhoneMic";
    private const string ExeName = "PhoneMic.exe";

    /// <summary>
    /// Default install folder: %LOCALAPPDATA%\Programs\PhoneMic, like other per-user apps.
    /// </summary>
    public static string DefaultFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "PhoneMic");

    //Where the two shortcuts go.
    private static string DesktopLink => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "PhoneMic.lnk");

    private static string StartMenuLink => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Programs), "PhoneMic.lnk");

    /// <summary>True when this run is the installer: the file is named PhoneMicSetup*.exe or --setup was given.</summary>
    public static bool IsSetupRun(string[] args)
    {
        if (args.Any(a => a.Equals(SetupArgument, StringComparison.OrdinalIgnoreCase))) return true;
        string name = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "");
        return name.StartsWith("PhoneMicSetup", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Where PhoneMic is installed now, or null.</summary>
    public static string? InstalledFolder()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKey);
            if (key?.GetValue("InstallLocation") is string folder && folder.Length > 0) return folder;
        }
        catch
        {
        }
        // Installed by the earlier .msi installer.
        return File.Exists(Path.Combine(DefaultFolder, ExeName)) ? DefaultFolder : null;
    }

    /// <summary>
    /// True when PhoneMic is set to start with Windows (its value exists in the Run key).
    /// </summary>
    public static bool StartsWithWindows()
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

    /// <summary>The choices of the previous installation, for an update without questions.</summary>
    public static SetupOptions PreviousOptions()
    {
        var options = new SetupOptions { Folder = InstalledFolder() ?? DefaultFolder, Startup = StartsWithWindows() };
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AppKey);
            if (key?.GetValue("DesktopShortcut") is int desktop) options.Desktop = desktop != 0;
            if (key?.GetValue("StartMenuShortcut") is int menu) options.StartMenu = menu != 0;
        }
        catch
        {
        }
        return options;
    }

    /// <summary>True when Windows already has a virtual cable PhoneMic can play into.</summary>
    public static bool HasVirtualCable()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                {
                    string name = device.FriendlyName;
                    if (name.Contains(DriverSetup.CableMarker, StringComparison.OrdinalIgnoreCase)
                        || name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("VoiceMeeter", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
        }
        catch
        {
        }
        return false;
    }

    // ---------------------------------------------------------------- install

    /// <summary>Installs or updates. Returns the installed exe; <paramref name="driverInstalled"/> tells how the driver step went.</summary>
    public static string Install(SetupOptions options, Action<int, string> progress, out bool driverInstalled)
    {
        driverInstalled = false;
        string folder = Path.GetFullPath(options.Folder.Trim().Trim('"'));
        string target = Path.Combine(folder, ExeName);
        string source = Environment.ProcessPath ?? throw new InvalidOperationException("Unknown program path.");

        progress(5, "S_SetupStepClose");
        CloseRunningApp();
        RemoveMsiInstall();

        progress(20, "S_SetupStepCopy");
        Directory.CreateDirectory(folder);
        if (!string.Equals(Path.GetFullPath(source), target, StringComparison.OrdinalIgnoreCase))
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    File.Copy(source, target, overwrite: true);
                    break;
                }
                catch (IOException) when (attempt < 10)
                {
                    Thread.Sleep(500); // the old copy is still closing
                }
            }
        }

        // Moved to another folder: the old copy goes away.
        string? previous = InstalledFolder();
        if (previous != null && !string.Equals(Path.GetFullPath(previous), folder, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                File.Delete(Path.Combine(previous, ExeName));
                if (!Directory.EnumerateFileSystemEntries(previous).Any()) Directory.Delete(previous);
            }
            catch
            {
            }
        }

        progress(60, "S_SetupStepShortcuts");
        SetShortcut(DesktopLink, options.Desktop, target, folder);
        SetShortcut(StartMenuLink, options.StartMenu, target, folder);

        using (var key = Registry.CurrentUser.CreateSubKey(UninstallKey))
        {
            key.SetValue("DisplayName", "PhoneMic");
            key.SetValue("DisplayVersion", typeof(AppSetup).Assembly.GetName().Version?.ToString(3) ?? "1.0.0");
            key.SetValue("Publisher", "PhoneMic");
            key.SetValue("DisplayIcon", target);
            key.SetValue("InstallLocation", folder);
            key.SetValue("UninstallString", $"\"{target}\" {UninstallArgument}");
            key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
            key.SetValue("EstimatedSize", (int)(new FileInfo(target).Length / 1024), RegistryValueKind.DWord);
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
        using (var key = Registry.CurrentUser.CreateSubKey(AppKey))
        {
            key.SetValue("Installed", 1, RegistryValueKind.DWord);
            key.SetValue("DesktopShortcut", options.Desktop ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue("StartMenuShortcut", options.StartMenu ? 1 : 0, RegistryValueKind.DWord);
        }
        using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (options.Startup) key.SetValue("PhoneMic", $"\"{target}\" --tray");
            else key.DeleteValue("PhoneMic", throwOnMissingValue: false);
        }

        if (options.Driver)
        {
            progress(75, "S_SetupStepDriver");
            try
            {
                int code = DriverSetup.RunElevated(DriverSetup.InstallArgument);
                Log.Write($"setup: virtual cable install exit {code}");
                if (code == 0)
                {
                    driverInstalled = true;
                    var settings = Settings.Load();
                    settings.CableByPhoneMic = true;
                    settings.Save();
                }
            }
            catch (Exception e)
            {
                Log.Write("setup: the driver install did not run: " + e.Message); // permission refused
            }
        }

        progress(100, "S_SetupDone");
        Log.Write($"setup: installed to {folder}");
        return target;
    }

    /// <summary>Stops every running PhoneMic except this process, so its file can be replaced or removed.</summary>
    private static void CloseRunningApp()
    {
        int self = Environment.ProcessId;
        foreach (var process in Process.GetProcessesByName("PhoneMic"))
        {
            try
            {
                if (process.Id == self) continue;
                process.Kill();
                process.WaitForExit(5000);
            }
            catch
            {
            }
            finally
            {
                process.Dispose();
            }
        }
    }

    /// <summary>Removes an installation made by the earlier .msi installer (same user, no prompt).</summary>
    private static void RemoveMsiInstall()
    {
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(UninstallRoot);
            if (root == null) return;
            foreach (var name in root.GetSubKeyNames())
            {
                if (!name.StartsWith('{')) continue;
                using var key = root.OpenSubKey(name);
                if (key?.GetValue("DisplayName") as string != "PhoneMic") continue;
                if (key.GetValue("WindowsInstaller") is not int flag || flag != 1) continue;
                var info = new ProcessStartInfo("msiexec.exe", $"/x {name} /qn /norestart")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var process = Process.Start(info);
                process?.WaitForExit(120000);
                Log.Write($"setup: removed the old installer's copy {name}, exit {process?.ExitCode}");
            }
        }
        catch (Exception e)
        {
            Log.Write("setup: old installer check failed: " + e.Message);
        }
    }

    /// <summary>
    /// Creates or deletes one shortcut (.lnk), through the Windows Script Host shell object. Failures are only
    /// logged: a missing shortcut must not fail the installation.
    /// </summary>
    private static void SetShortcut(string link, bool wanted, string target, string folder)
    {
        try
        {
            if (!wanted)
            {
                File.Delete(link);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(link)!);
            var type = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("No WScript.Shell.");
            dynamic shell = Activator.CreateInstance(type)!;
            dynamic shortcut = shell.CreateShortcut(link);
            shortcut.TargetPath = target;
            shortcut.WorkingDirectory = folder;
            shortcut.Description = "PhoneMic";
            shortcut.IconLocation = target + ",0";
            shortcut.Save();
        }
        catch (Exception e)
        {
            Log.Write($"setup: shortcut {link}: {e.Message}");
        }
    }

    // ---------------------------------------------------------------- uninstall

    /// <summary>True when PhoneMic installed the virtual cable driver and it is still there.</summary>
    public static bool OwnsDriver()
    {
        try
        {
            return Settings.Load().CableByPhoneMic && DriverSetup.DriverPresent();
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Removes the installation: closes the running app, optionally removes the driver (elevated) and the
    /// user's settings and log, then the shortcuts, the Run value and the "Installed apps" entry. The exe itself
    /// is deleted after this process ends (<see cref="DeleteSelfLater"/>). <paramref name="progress"/> gets a
    /// percentage and the key of the step's text.
    /// </summary>
    public static void Uninstall(bool removeDriver, bool removeData, Action<int, string> progress)
    {
        progress(5, "S_SetupStepClose");
        CloseRunningApp();

        if (removeDriver)
        {
            progress(20, "S_UnStepDriver");
            try
            {
                int code = DriverSetup.RunElevated(DriverSetup.RemoveArgument);
                Log.Write($"uninstall: virtual cable removal exit {code}");
                if (code == 0)
                {
                    var settings = Settings.Load();
                    settings.CableByPhoneMic = false;
                    settings.Save();
                }
            }
            catch (Exception e)
            {
                Log.Write("uninstall: the driver removal did not run: " + e.Message); // permission refused
            }
        }

        progress(60, "S_UnStepFiles");
        try { File.Delete(DesktopLink); } catch { }
        try { File.Delete(StartMenuLink); } catch { }
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            key?.DeleteValue("PhoneMic", throwOnMissingValue: false);
        }
        catch
        {
        }
        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false); } catch { }
        try { Registry.CurrentUser.DeleteSubKeyTree(AppKey, throwOnMissingSubKey: false); } catch { }

        if (removeData)
        {
            // PhoneMic's own copy of adb may still be running as a background server and would lock its files.
            foreach (var process in Process.GetProcessesByName("adb"))
            {
                try
                {
                    string? path = process.MainModule?.FileName;
                    if (path != null && path.StartsWith(Log.Folder, StringComparison.OrdinalIgnoreCase))
                    {
                        process.Kill();
                        process.WaitForExit(3000);
                    }
                }
                catch
                {
                }
                finally
                {
                    process.Dispose();
                }
            }
            Log.Close();
            try { Directory.Delete(Log.Folder, recursive: true); } catch { }
        }
        else
        {
            Log.Write("uninstall: done");
        }
        progress(100, "S_UnDone");
    }

    /// <summary>
    /// A running program cannot delete its own file: a hidden command waits until this process is gone, then
    /// deletes PhoneMic.exe and its folder (the folder only if nothing else is in it).
    /// </summary>
    public static void DeleteSelfLater()
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (exe == null || !Path.GetFileName(exe).Equals(ExeName, StringComparison.OrdinalIgnoreCase)) return;
            string folder = Path.GetDirectoryName(exe)!;
            string command = $"/c \"ping 127.0.0.1 -n 4 >nul & del /f /q \"{exe}\" & rmdir \"{folder}\"\"";
            Process.Start(new ProcessStartInfo("cmd.exe", command)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetTempPath()
            });
        }
        catch
        {
        }
    }
}
