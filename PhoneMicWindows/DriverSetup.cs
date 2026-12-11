// PhoneMic for Windows - installs and removes the bundled virtual audio cable driver (SetupAPI, pnputil).
//
// Installing a root-enumerated driver by hand takes the same steps as Microsoft's devcon sample:
//   1. read the driver's class from its INF;
//   2. create a device of that class with the driver's hardware id (ROOT\VirtualAudioDriver);
//   3. register it, then let Plug and Play install the driver from the INF onto it.
// Removing reverses it: remove the device, then delete the package from the driver store with pnputil.

using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace PhoneMic;

/// <summary>One signed driver package that travels inside PhoneMic.exe, unchanged.</summary>
/// <param name="Prefix">Resource name prefix of its files.</param>
/// <param name="HardwareId">Hardware id of the root device the driver is installed on.</param>
/// <param name="InfName">Its setup information file.</param>
/// <param name="InfMarkers">Texts that all appear in that file: how its copy in the driver store is recognised.</param>
//InstallArgument / RemoveArgument: the command-line arguments of the elevated run for this package.
public sealed record DriverPackage(string Prefix, string HardwareId, string InfName, string[] InfMarkers,
    string InstallArgument, string RemoveArgument);

/// <summary>
/// Installs the open-source virtual audio cable (Unitra.Mic.Driver, MIT) that gives other programs a
/// microphone. The Microsoft-signed driver files travel inside PhoneMic.exe, unchanged; there is no separate
/// installer. Installing and removing need administrator rights, so PhoneMic restarts itself elevated with
/// <see cref="InstallArgument"/> or <see cref="RemoveArgument"/> for just that step.
/// </summary>
public static class DriverSetup
{
    /// <summary>"Unitra Speaker" + "Unitra Microphone": what is played into the first is recorded from the second.</summary>
    private static readonly DriverPackage Cable = new("cable/", @"ROOT\VirtualAudioDriver", "VirtualAudioDriver.inf",
        new[] { "VIRTUALAUDIODRIVER_SA", "Unitra" }, "--install-cable", "--remove-cable");

    /// <summary>Appears in the names of both of its sound devices.</summary>
    public const string CableMarker = "Unitra";
    /// <summary>
    /// What other programs record from (shown in PhoneMic's hints).
    /// </summary>
    public const string CableMicrophoneName = "Unitra Microphone";

    //Arguments PhoneMic restarts itself with (elevated) to install or remove the driver.
    public static string InstallArgument => Cable.InstallArgument;
    public static string RemoveArgument => Cable.RemoveArgument;

    /// <summary>
    /// The package a helper argument belongs to, or null for any other argument.
    /// </summary>
    private static DriverPackage? ByArgument(string argument) =>
        argument == Cable.InstallArgument || argument == Cable.RemoveArgument ? Cable : null;

    /// <summary>True for the command-line arguments of the elevated one-step run.</summary>
    public static bool IsHelperArgument(string argument) => ByArgument(argument) != null;

    // ---------------------------------------------------------------- bundled files

    /// <summary>
    /// Names of the embedded resources that belong to <paramref name="package"/>.
    /// </summary>
    private static IEnumerable<string> BundledNames(DriverPackage package) =>
        Assembly.GetExecutingAssembly().GetManifestResourceNames().Where(n => n.StartsWith(package.Prefix));

    /// <summary>True when this build carries the driver files.</summary>
    public static bool HasBundled =>
        BundledNames(Cable).Any(n => n.EndsWith(Cable.InfName, StringComparison.OrdinalIgnoreCase));

    /// <summary>Unpacks the bundled files into a folder (only what is missing or different). Null if there are none.</summary>
    private static string? Extract(string folder, DriverPackage package) => ExtractFiles(package.Prefix, folder);

    /// <summary>
    /// Unpacks every bundled file whose resource name starts with the prefix (for example "adb/") into a
    /// folder, skipping files that are already there. Null if this build carries none.
    /// </summary>
    public static string? ExtractFiles(string prefix, string folder)
    {
        var names = Assembly.GetExecutingAssembly().GetManifestResourceNames().Where(n => n.StartsWith(prefix)).ToList();
        if (names.Count == 0) return null;
        Directory.CreateDirectory(folder);
        var assembly = Assembly.GetExecutingAssembly();
        foreach (var name in names)
        {
            using var source = assembly.GetManifestResourceStream(name);
            if (source == null) continue;
            string target = Path.Combine(folder, Path.GetFileName(name.Substring(prefix.Length)));
            try
            {
                var info = new FileInfo(target);
                if (info.Exists && info.Length == source.Length) continue;
                using var file = File.Create(target);
                source.CopyTo(file);
            }
            catch (IOException)
            {
                // Already there and in use: the existing copy is fine.
            }
        }
        return folder;
    }

    // ---------------------------------------------------------------- state

    /// <summary>True when the package's device exists on this PC (installed by PhoneMic or by someone else).</summary>
    public static bool DriverPresent()
    {
        var package = Cable;
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\ROOT");
            if (root == null) return false;
            foreach (var className in root.GetSubKeyNames())
            {
                using var group = root.OpenSubKey(className);
                if (group == null) continue;
                foreach (var name in group.GetSubKeyNames())
                {
                    using var device = group.OpenSubKey(name);
                    if (device?.GetValue("HardwareID") is string[] ids &&
                        ids.Any(id => id.Equals(package.HardwareId, StringComparison.OrdinalIgnoreCase)))
                        return true;
                }
            }
        }
        catch (Exception e)
        {
            Log.Write("driver check failed: " + e.Message);
        }
        return false;
    }

    /// <summary>Runs PhoneMic again as administrator for one step; Windows shows its permission prompt.</summary>
    public static int RunElevated(string argument)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!, argument)
        {
            UseShellExecute = true,
            Verb = "runas"
        };
        using var process = Process.Start(info);
        if (process == null) return -1;
        process.WaitForExit();
        return process.ExitCode;
    }

    // ---------------------------------------------------------------- elevated work

    /// <summary>Entry point of the elevated helper run. Returns the process exit code (0 = done).</summary>
    public static int RunHelper(string argument)
    {
        try
        {
            var package = ByArgument(argument);
            if (package == null) return 2;
            return argument == package.InstallArgument ? Install(package) : Remove(package);
        }
        catch (Exception e)
        {
            Log.Write("driver helper failed: " + e);
            return 1;
        }
    }

    /// <summary>
    /// Installs the driver (elevated). Exit codes: 0 done or already there, 3 no bundled driver, 10 a SetupAPI
    /// step failed (the Windows error is logged).
    /// </summary>
    private static int Install(DriverPackage package)
    {
        string HardwareId = package.HardwareId, InfName = package.InfName;
        if (DriverPresent())
        {
            Log.Write($"driver install: {HardwareId} already exists, nothing to do");
            return 0;
        }

        // Unpack into a folder only administrators can write to, and install from there.
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp",
            "PhoneMic-" + Guid.NewGuid().ToString("N"));
        try
        {
            if (Extract(folder, package) == null || !File.Exists(Path.Combine(folder, InfName)))
            {
                Log.Write("driver install: this build has no bundled driver");
                return 3;
            }
            string inf = Path.Combine(folder, InfName);

            var className = new StringBuilder(64);
            if (!SetupDiGetINFClass(inf, out Guid classGuid, className, className.Capacity, out _))
                return Fail("reading the driver class");

            IntPtr set = SetupDiCreateDeviceInfoList(ref classGuid, IntPtr.Zero);
            if (set == InvalidHandle) return Fail("creating the device list");
            try
            {
                var data = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                if (!SetupDiCreateDeviceInfo(set, className.ToString(), ref classGuid, null, IntPtr.Zero,
                        DICD_GENERATE_ID, ref data))
                    return Fail("creating the device");

                byte[] ids = Encoding.Unicode.GetBytes(HardwareId + "\0\0");
                if (!SetupDiSetDeviceRegistryProperty(set, ref data, SPDRP_HARDWAREID, ids, (uint)ids.Length))
                    return Fail("naming the device");

                if (!SetupDiCallClassInstaller(DIF_REGISTERDEVICE, set, ref data))
                    return Fail("registering the device");

                if (!UpdateDriverForPlugAndPlayDevices(IntPtr.Zero, HardwareId, inf, INSTALLFLAG_FORCE, out bool reboot))
                {
                    int code = Fail("installing the driver");
                    SetupDiCallClassInstaller(DIF_REMOVE, set, ref data); // do not leave a dead device behind
                    return code;
                }
                Log.Write($"driver install: {HardwareId} done{(reboot ? " (Windows asks for a restart)" : "")}");
                return 0;
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(set);
            }
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch { }
        }
    }

    /// <summary>
    /// Logs which step failed with Windows' error code, and returns the helper's failure exit code.
    /// </summary>
    private static int Fail(string step)
    {
        int error = Marshal.GetLastWin32Error();
        Log.Write($"driver install: {step} failed, Windows error 0x{error:X8}");
        return 10;
    }

    /// <summary>
    /// Removes every device with the driver's hardware id, then every copy of the package in the driver store
    /// (recognised by the markers in its INF). Always returns 0: what could not be removed is logged.
    /// </summary>
    private static int Remove(DriverPackage package)
    {
        string HardwareId = package.HardwareId;
        // 1. The device.
        int removed = 0;
        IntPtr set = SetupDiGetClassDevs(IntPtr.Zero, "ROOT", IntPtr.Zero, DIGCF_ALLCLASSES | DIGCF_PRESENT);
        if (set != InvalidHandle)
        {
            try
            {
                var buffer = new byte[2048];
                for (uint i = 0; ; i++)
                {
                    var data = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                    if (!SetupDiEnumDeviceInfo(set, i, ref data)) break;
                    if (!SetupDiGetDeviceRegistryProperty(set, ref data, SPDRP_HARDWAREID, out _, buffer,
                            (uint)buffer.Length, out uint size))
                        continue;
                    var ids = Encoding.Unicode.GetString(buffer, 0, (int)Math.Min(size, (uint)buffer.Length))
                        .Split('\0', StringSplitOptions.RemoveEmptyEntries);
                    if (!ids.Any(id => id.Equals(HardwareId, StringComparison.OrdinalIgnoreCase))) continue;
                    if (SetupDiCallClassInstaller(DIF_REMOVE, set, ref data)) removed++;
                    else Fail("removing the device");
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(set);
            }
        }

        // 2. The driver package in the Windows driver store.
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string pnputil = Path.Combine(Environment.SystemDirectory, "pnputil.exe");
        int packages = 0;
        foreach (var inf in Directory.GetFiles(Path.Combine(windows, "INF"), "oem*.inf"))
        {
            try
            {
                string text = File.ReadAllText(inf);
                if (!package.InfMarkers.All(m => text.Contains(m, StringComparison.OrdinalIgnoreCase))) continue;
                var info = new ProcessStartInfo(pnputil, $"/delete-driver {Path.GetFileName(inf)} /uninstall /force")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var process = Process.Start(info);
                process?.WaitForExit(60000);
                Log.Write($"driver removal: {Path.GetFileName(inf)} -> exit {process?.ExitCode}");
                packages++;
            }
            catch (Exception e)
            {
                Log.Write("driver removal: " + e.Message);
            }
        }
        Log.Write($"driver removal: {removed} device(s), {packages} package(s)");
        return 0;
    }

    // ---------------------------------------------------------------- Windows setup API

    //SetupAPI constants (setupapi.h, newdev.h): INVALID_HANDLE_VALUE; DICD_GENERATE_ID (make a unique
    //instance id); SPDRP_HARDWAREID (the hardware id property); DIF_REMOVE / DIF_REGISTERDEVICE (class
    //installer requests); INSTALLFLAG_FORCE (install even over a newer driver); DIGCF_PRESENT /
    //DIGCF_ALLCLASSES (which devices to list).
    private static readonly IntPtr InvalidHandle = new(-1);
    private const uint DICD_GENERATE_ID = 1;
    private const uint SPDRP_HARDWAREID = 1;
    private const uint DIF_REMOVE = 0x05;
    private const uint DIF_REGISTERDEVICE = 0x19;
    private const uint INSTALLFLAG_FORCE = 1;
    private const uint DIGCF_PRESENT = 2;
    private const uint DIGCF_ALLCLASSES = 4;

    /// <summary>
    /// One device in a SetupAPI device information set (layout as in setupapi.h).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    //SetupAPI and newdev.dll functions used above; see the Windows SDK documentation of each.
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetINFClass(string infName, out Guid classGuid, StringBuilder className,
        int classNameSize, out int requiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid classGuid, IntPtr parent);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiCreateDeviceInfo(IntPtr set, string deviceName, ref Guid classGuid,
        string? description, IntPtr parent, uint flags, ref SP_DEVINFO_DATA data);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiSetDeviceRegistryProperty(IntPtr set, ref SP_DEVINFO_DATA data, uint property,
        byte[] buffer, uint size);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceRegistryProperty(IntPtr set, ref SP_DEVINFO_DATA data, uint property,
        out uint type, byte[] buffer, uint size, out uint requiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiCallClassInstaller(uint function, IntPtr set, ref SP_DEVINFO_DATA data);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(IntPtr classGuid, string? enumerator, IntPtr parent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref SP_DEVINFO_DATA data);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UpdateDriverForPlugAndPlayDevices(IntPtr window, string hardwareId, string infPath,
        uint flags, out bool rebootRequired);
}
