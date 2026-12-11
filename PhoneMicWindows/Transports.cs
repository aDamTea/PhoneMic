// PhoneMic for Windows - the ways to reach the phone, and finding it.
//
//   Wi-Fi / Wi-Fi Direct  TCP to the phone's port (default 28282); found by UDP broadcast and multicast on
//                         28283, by mDNS / DNS-SD (_phonemic._tcp), or announced through a QR code
//   USB                   adb forward tcp:<free port> -> tcp:28282 on the phone, then TCP on localhost
//   Bluetooth             RFCOMM to the phone's PhoneMic service (its UUID below), Windows' WinRT API
//
// Every way ends in a MicConnection: a byte stream in each direction. Everything after that (handshake,
// encryption, frames) is the same for all of them; see Protocol.cs and PhoneMicEngine.cs.

using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Enumeration;
using Windows.Networking.Sockets;

namespace PhoneMic;

/// <summary>
/// How the PC reaches the phone (stored in the settings as a number, so the values must not change).
/// </summary>
public enum ConnectionMode { Wifi = 0, Usb = 1, WifiDirect = 2, Bluetooth = 3 }

/// <summary>
/// A paired Bluetooth device as listed in the Bluetooth tab: its name and Windows' device id.
/// </summary>
public sealed record BluetoothPhone(string Name, string Id)
{
    /// <summary>
    /// Shown in the list by name.
    /// </summary>
    public override string ToString() => Name;
}

/// <summary>An open byte stream from the phone plus everything that must be closed with it.</summary>
public sealed class MicConnection : IDisposable
{
    /// <summary>
    /// Objects that live as long as the connection (sockets, clients, the Bluetooth device).
    /// </summary>
    private readonly IDisposable[] _owned;
    /// <summary>Data from the phone.</summary>
    public Stream Stream { get; }

    /// <summary>Data to the phone (same object as <see cref="Stream"/> for TCP).</summary>
    public Stream Output { get; }

    /// <summary>First 4 bytes from the phone, when they were already read while probing (USB).</summary>
    public byte[]? Header { get; set; }

    /// <summary>Runs once when the connection is closed (USB: removes the port forward).</summary>
    public Action? Cleanup { get; set; }

    /// <summary>The phone's and this PC's network addresses, for a TCP connection (null for Bluetooth).</summary>
    public IPEndPoint? Remote { get; init; }
    /// <summary>
    /// This PC's end (the address the phone sees when it is asked to send datagrams back).
    /// </summary>
    public IPEndPoint? Local { get; init; }

    /// <summary>
    /// A connection from its two streams and what has to be closed with them.
    /// </summary>
    public MicConnection(Stream stream, Stream output, params IDisposable[] owned)
    {
        Stream = stream;
        Output = output;
        _owned = owned;
    }

    /// <summary>
    /// Closes the streams and everything owned, then runs <see cref="Cleanup"/> once. Never throws.
    /// </summary>
    public void Dispose()
    {
        try { Stream.Dispose(); } catch { }
        try { Output.Dispose(); } catch { }
        foreach (var item in _owned)
        {
            try { item.Dispose(); } catch { }
        }
        var cleanup = Cleanup;
        Cleanup = null;
        try { cleanup?.Invoke(); } catch { }
    }
}

/// <summary>
/// Opening connections in every mode, and searching for phones.
/// </summary>
public static class Transports
{
    /// <summary>
    /// Port the phone listens on unless changed in its settings.
    /// </summary>
    public const int DefaultTcpPort = 28282;

    /// <summary>Port PhoneMic listens on, on the phone (changeable in its advanced settings).</summary>
    public static int TcpPort { get; set; } = DefaultTcpPort;
    /// <summary>
    /// Port the phone answers searches on ("PHONEMIC_DISCOVER" / "PHONEMIC_HERE").
    /// </summary>
    public const int UdpPort = 28283;
    /// <summary>
    /// The phone's address when it hosts a Wi-Fi Direct group (Android always gives the group owner this one).
    /// </summary>
    public const string WifiDirectOwnerAddress = "192.168.49.1";
    /// <summary>
    /// The UUID of the phone's PhoneMic RFCOMM service (the same constant is in the Android app).
    /// </summary>
    public static readonly Guid BluetoothServiceId = new("b6f3c1a2-7d4e-4f8a-9c21-5e0a1d2b3c4d");

    /// <summary>
    /// Opens a connection to the phone in <paramref name="mode"/>: <paramref name="host"/> is the address for
    /// Wi-Fi, <paramref name="bluetoothId"/> the paired device for Bluetooth. Throws with a message for the user
    /// when it cannot be done.
    /// </summary>
    public static async Task<MicConnection> OpenAsync(ConnectionMode mode, string host, string? bluetoothId, CancellationToken ct)
    {
        switch (mode)
        {
            case ConnectionMode.Wifi:
                if (string.IsNullOrWhiteSpace(host))
                    throw new InvalidOperationException(L.T("S_NoPhoneFound"));
                return await OpenTcpAsync(host.Trim(), TcpPort, ct);

            case ConnectionMode.Usb:
                return await OpenUsbAsync(ct);

            case ConnectionMode.WifiDirect:
                return await OpenTcpAsync(WifiDirectOwnerAddress, TcpPort, ct);

            case ConnectionMode.Bluetooth:
                if (bluetoothId == null)
                    throw new InvalidOperationException(L.T("S_BtPick"));
                return await OpenBluetoothAsync(bluetoothId, ct);

            default:
                throw new ArgumentOutOfRangeException(nameof(mode));
        }
    }

    // ------------------------------------------------------------------ TCP

    /// <summary>
    /// TCP connection with Nagle off (small frames go out at once) and a 6-second limit for connecting.
    /// </summary>
    private static async Task<MicConnection> OpenTcpAsync(string host, int port, CancellationToken ct)
    {
        var client = new TcpClient { NoDelay = true };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            await client.ConnectAsync(host, port, timeout.Token);
            var stream = client.GetStream();
            return new MicConnection(stream, stream, client)
            {
                Remote = Plain(client.Client.RemoteEndPoint as IPEndPoint),
                Local = Plain(client.Client.LocalEndPoint as IPEndPoint)
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            client.Dispose();
            throw new TimeoutException(L.F("S_Timeout", host));
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>An IPv4 address that Windows reports in its IPv6 spelling, as plain IPv4 again.</summary>
    private static IPEndPoint? Plain(IPEndPoint? end) =>
        end != null && end.Address.IsIPv4MappedToIPv6 ? new IPEndPoint(end.Address.MapToIPv4(), end.Port) : end;

    /// <summary>Group the phone also listens on: some networks drop broadcasts but pass multicast.</summary>
    public static readonly IPAddress DiscoveryGroup = IPAddress.Parse("239.255.42.99");

    /// <summary>
    /// Asks on every local network (broadcast and multicast) and returns the phones that answer, each with its
    /// own id (empty from older phones) so the one connected before can be told apart from others.
    /// </summary>
    public static async Task<List<(string Address, string Name, int Port, string Id)>> DiscoverAsync(CancellationToken ct)
    {
        var found = new Dictionary<string, (string Name, int Port, string Id)>();
        var probe = Encoding.UTF8.GetBytes("PHONEMIC_DISCOVER");
        var tasks = new List<Task>();

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var local = unicast.Address;
                IPAddress? subnetBroadcast = null;
                try
                {
                    byte[] address = local.GetAddressBytes(), mask = unicast.IPv4Mask.GetAddressBytes();
                    if (address.Length == 4 && mask.Length == 4 && mask.Any(b => b != 0))
                    {
                        for (int i = 0; i < 4; i++) address[i] |= (byte)~mask[i];
                        subnetBroadcast = new IPAddress(address);
                    }
                }
                catch
                {
                }
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        using var udp = new UdpClient(new IPEndPoint(local, 0)) { EnableBroadcast = true };
                        await udp.SendAsync(probe, probe.Length, new IPEndPoint(IPAddress.Broadcast, UdpPort));
                        // The all-ones address is often swallowed when virtual adapters (WSL, Hyper-V, VPN)
                        // exist, so ask this adapter's own network as well.
                        if (subnetBroadcast != null)
                            await udp.SendAsync(probe, probe.Length, new IPEndPoint(subnetBroadcast, UdpPort));
                        try
                        {
                            udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface,
                                local.GetAddressBytes());
                            await udp.SendAsync(probe, probe.Length, new IPEndPoint(DiscoveryGroup, UdpPort));
                        }
                        catch
                        {
                            // An adapter without multicast: the broadcasts above are enough.
                        }
                        using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        window.CancelAfter(1500);
                        while (true)
                        {
                            var reply = await udp.ReceiveAsync(window.Token);
                            var text = Encoding.UTF8.GetString(reply.Buffer);
                            if (!text.StartsWith("PHONEMIC_HERE:")) continue;
                            // "PHONEMIC_HERE:<port>:<id>:<model>", the id being 16 hex digits
                            // (older phones: "PHONEMIC_HERE:<port>:<model>" or "PHONEMIC_HERE:<model>")
                            var payload = text["PHONEMIC_HERE:".Length..];
                            int port = DefaultTcpPort;
                            string id = "";
                            int split = payload.IndexOf(':');
                            if (split > 0 && int.TryParse(payload[..split], out int parsed))
                            {
                                port = parsed;
                                payload = payload[(split + 1)..];
                            }
                            if (payload.Length > 17 && payload[16] == ':' && payload[..16].All(Uri.IsHexDigit))
                            {
                                id = payload[..16];
                                payload = payload[17..];
                            }
                            lock (found) found[reply.RemoteEndPoint.Address.ToString()] = (payload, port, id);
                        }
                    }
                    catch
                    {
                        // Timeout, or an interface that cannot broadcast.
                    }
                }, ct));
            }
        }

        // The phone also announces itself by mDNS / DNS-SD, which some networks pass when they drop broadcasts.
        var named = DiscoverDnssdAsync(ct);
        await Task.WhenAll(tasks);
        foreach (var (address, name, port, id) in await named)
        {
            lock (found)
            {
                if (!found.TryGetValue(address, out var known) || known.Id.Length == 0) found[address] = (name, port, id);
            }
        }
        return found.Select(pair => (pair.Key, pair.Value.Name, pair.Value.Port, pair.Value.Id)).ToList();
    }

    /// <summary>The service type the phone registers (NsdManager on Android).</summary>
    public const string DnssdService = "_phonemic._tcp";

    /// <summary>
    /// Looks for phones announced by mDNS / DNS-SD for two seconds, through Windows' own discovery
    /// (association endpoint services of the DNS-SD protocol).
    /// </summary>
    private static async Task<List<(string Address, string Name, int Port, string Id)>> DiscoverDnssdAsync(CancellationToken ct)
    {
        // Windows often reports a service first without its address or TXT record and fills them in
        // with Updated, so every answer is kept and read once the search ends.
        var seen = new Dictionary<string, DeviceInformation>();
        DeviceWatcher? watcher = null;
        try
        {
            string query = "System.Devices.AepService.ProtocolId:={4526e8c1-8aac-4153-9b16-55e86ada0e54} AND " +
                           "System.Devices.Dnssd.Domain:=\"local\" AND " +
                           $"System.Devices.Dnssd.ServiceName:=\"{DnssdService}\"";
            string[] properties =
            {
                "System.Devices.IpAddress", "System.Devices.Dnssd.PortNumber",
                "System.Devices.Dnssd.TextAttributes", "System.Devices.Dnssd.InstanceName"
            };
            watcher = DeviceInformation.CreateWatcher(query, properties, DeviceInformationKind.AssociationEndpointService);
            watcher.Added += (_, info) =>
            {
                lock (seen) seen[info.Id] = info;
            };
            watcher.Updated += (_, update) =>
            {
                try
                {
                    lock (seen)
                        if (seen.TryGetValue(update.Id, out var info)) info.Update(update);
                }
                catch (Exception ex)
                {
                    Log.Write("mDNS update: " + ex.Message);
                }
            };
            watcher.Removed += (_, update) =>
            {
                lock (seen) seen.Remove(update.Id);
            };
            watcher.Start();
            try
            {
                await Task.Delay(2000, ct);
            }
            catch (OperationCanceledException)
            {
            }
        }
        catch (Exception ex)
        {
            Log.Write("mDNS search: " + ex.Message);
        }
        finally
        {
            try
            {
                if (watcher != null && watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                    watcher.Stop();
            }
            catch
            {
            }
        }
        var found = new List<(string Address, string Name, int Port, string Id)>();
        lock (seen)
        {
            foreach (var info in seen.Values)
            {
                try
                {
                    var phone = ReadDnssd(info);
                    if (phone != null) found.Add(phone.Value);
                }
                catch (Exception ex)
                {
                    Log.Write("mDNS answer: " + ex.Message);
                }
            }
        }
        return found;
    }

    /// <summary>
    /// One DNS-SD answer as (IPv4 address, name, port, id): the id and model come from the TXT record. Null
    /// while Windows has not resolved an address yet.
    /// </summary>
    private static (string Address, string Name, int Port, string Id)? ReadDnssd(DeviceInformation info)
    {
        string? address = null;
        if (info.Properties.TryGetValue("System.Devices.IpAddress", out object? ips) && ips is string[] list)
            address = list.FirstOrDefault(ip => IPAddress.TryParse(ip, out var parsed) && parsed.AddressFamily == AddressFamily.InterNetwork);
        if (address == null) return null;
        int port = DefaultTcpPort;
        if (info.Properties.TryGetValue("System.Devices.Dnssd.PortNumber", out object? number) && number != null)
            port = Convert.ToInt32(number);
        string id = "", name = info.Name;
        if (info.Properties.TryGetValue("System.Devices.Dnssd.TextAttributes", out object? text) && text is string[] attributes)
        {
            foreach (var attribute in attributes)
            {
                if (attribute.StartsWith("id=")) id = attribute[3..];
                else if (attribute.StartsWith("model=")) name = attribute[6..];
            }
        }
        return (address, name, port, id);
    }

    // ------------------------------------------------------------------ USB

    /// <summary>
    /// Finds adb.exe: an Android SDK on this PC (environment variables, the default SDK folder, next to PhoneMic,
    /// the PATH), else the copy bundled inside PhoneMic.exe, unpacked to %LOCALAPPDATA%\PhoneMic\adb.
    /// </summary>
    private static string? FindAdb()
    {
        var candidates = new List<string>();
        foreach (var variable in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
        {
            var root = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrEmpty(root)) candidates.Add(Path.Combine(root, "platform-tools", "adb.exe"));
        }
        candidates.Add(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Android", "Sdk", "platform-tools", "adb.exe"));
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "adb.exe"));

        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try { candidates.Add(Path.Combine(folder.Trim(), "adb.exe")); } catch { }
        }
        var found = candidates.FirstOrDefault(File.Exists);
        if (found != null) return found;

        // No Android tools on this PC: use the copy that travels inside PhoneMic.exe.
        try
        {
            var folder = DriverSetup.ExtractFiles("adb/", Path.Combine(Log.Folder, "adb"));
            if (folder != null && File.Exists(Path.Combine(folder, "adb.exe"))) return Path.Combine(folder, "adb.exe");
        }
        catch (Exception e)
        {
            Log.Write("unpacking adb failed: " + e.Message);
        }
        return null;
    }

    /// <summary>
    /// adb's background server was started by this process already.
    /// </summary>
    private static bool _adbServerStarted;

    /// <summary>Removes one "adb forward" without waiting for it or caring about the outcome.</summary>
    private static void RemoveForward(string adb, string serial, int localPort)
    {
        try
        {
            var info = new ProcessStartInfo(adb, $"-s {serial} forward --remove tcp:{localPort}")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            Process.Start(info)?.Dispose();
        }
        catch
        {
        }
    }

    /// <summary>
    /// Starts adb's background server on its own, without capturing its output. If the first captured
    /// command had to start it, the server would keep the output pipes open and that command would never
    /// seem to finish.
    /// </summary>
    private static async Task EnsureAdbServerAsync(string adb, CancellationToken ct)
    {
        if (_adbServerStarted) return;
        try
        {
            var info = new ProcessStartInfo(adb, "start-server") { UseShellExecute = false, CreateNoWindow = true };
            using var process = Process.Start(info);
            if (process != null)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                await process.WaitForExitAsync(timeout.Token);
            }
            _adbServerStarted = true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log.Write("adb start-server: " + ex.Message);
        }
    }

    /// <summary>
    /// Runs one adb command and returns its output; throws if it fails or takes more than 8 seconds.
    /// </summary>
    private static async Task<string> RunAdbAsync(string adb, string arguments, CancellationToken outer)
    {
        // No adb command PhoneMic uses should take long: give up after 8 s instead of waiting for ever.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(outer);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        var ct = limit.Token;
        var info = new ProcessStartInfo(adb, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start adb.");
        string output, error;
        try
        {
            var errorTask = process.StandardError.ReadToEndAsync(ct);
            var outputTask = process.StandardOutput.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            output = await outputTask;
            error = (await errorTask).Trim();
        }
        catch (OperationCanceledException) when (!outer.IsCancellationRequested)
        {
            try { process.Kill(); } catch { }
            _adbServerStarted = false; // a server that does not answer is started again next time
            throw new InvalidOperationException("adb: no answer (" + arguments + ")");
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException("adb: " + (error.Length > 0 ? error : output.Trim()));
        return output;
    }

    /// <summary>
    /// Tries every device adb can see (real phones before emulators) and returns the first one
    /// on which PhoneMic answers.
    /// </summary>
    private static async Task<MicConnection> OpenUsbAsync(CancellationToken ct)
    {
        var adb = FindAdb() ?? throw new InvalidOperationException(L.T("S_AdbMissing"));

        await EnsureAdbServerAsync(adb, ct);
        var listing = await RunAdbAsync(adb, "devices", ct);
        var rows = listing.Split('\n').Skip(1)
            .Select(line => line.Trim().Split('\t'))
            .Where(parts => parts.Length == 2)
            .ToList();
        var serials = rows.Where(parts => parts[1] == "device").Select(parts => parts[0])
            .OrderBy(serial => serial.StartsWith("emulator-") ? 1 : 0)
            .ToList();

        if (serials.Count == 0)
        {
            throw new InvalidOperationException(
                L.T(rows.Any(parts => parts[1] == "unauthorized") ? "S_UsbUnauthorized" : "S_UsbNone"));
        }

        int index = 0;
        foreach (var serial in serials)
        {
            int localPort = 28300 + index++;
            try
            {
                // adb picks a free port and prints it; a fixed one could be taken by another program or
                // left over from a run that ended badly. Older adb versions print nothing: then the fixed one.
                try
                {
                    string printed = await RunAdbAsync(adb, $"-s {serial} forward tcp:0 tcp:{TcpPort}", ct);
                    if (int.TryParse(printed.Trim(), out int free) && free is > 0 and < 65536) localPort = free;
                    else await RunAdbAsync(adb, $"-s {serial} forward tcp:{localPort} tcp:{TcpPort}", ct);
                }
                catch (InvalidOperationException) when (!ct.IsCancellationRequested)
                {
                    await RunAdbAsync(adb, $"-s {serial} forward tcp:{localPort} tcp:{TcpPort}", ct);
                }
                MicConnection? connection = null;
                try
                {
                    connection = await OpenTcpAsync("127.0.0.1", localPort, ct);
                    // adb accepts the connection even when the app is not running; the phone's hello proves it is.
                    var header = new byte[4];
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(3));
                    await connection.Stream.ReadExactlyAsync(header, timeout.Token);
                    connection.Header = header;
                    // Take the port forward away again when this connection ends.
                    connection.Cleanup = () => RemoveForward(adb, serial, localPort);
                    Log.Write("usb: connected through " + serial);
                    return connection;
                }
                catch
                {
                    connection?.Dispose();
                    RemoveForward(adb, serial, localPort);
                    throw;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Log.Write($"usb: {serial} did not answer ({ex.Message})");
            }
        }

        ct.ThrowIfCancellationRequested();
        throw new InvalidOperationException(L.T("S_UsbNotStarted"));
    }

    // ------------------------------------------------------------------ Bluetooth

    /// <summary>
    /// The Bluetooth devices paired with this PC (any kind: the user picks the phone).
    /// </summary>
    public static async Task<List<BluetoothPhone>> ListPairedBluetoothAsync()
    {
        var selector = BluetoothDevice.GetDeviceSelectorFromPairingState(true);
        var devices = await DeviceInformation.FindAllAsync(selector);
        return devices.Select(d => new BluetoothPhone(d.Name, d.Id)).ToList();
    }

    /// <summary>
    /// Connects to the PhoneMic RFCOMM service on the paired device: looks the service up fresh (not from the
    /// cache, the phone's channel can change) and opens an encrypted socket to it.
    /// </summary>
    private static async Task<MicConnection> OpenBluetoothAsync(string deviceId, CancellationToken ct)
    {
        var device = await BluetoothDevice.FromIdAsync(deviceId).AsTask(ct)
                     ?? throw new InvalidOperationException(L.T("S_BtPick"));
        try
        {
            var result = await device
                .GetRfcommServicesForIdAsync(RfcommServiceId.FromUuid(BluetoothServiceId), BluetoothCacheMode.Uncached)
                .AsTask(ct);
            if (result.Services.Count == 0)
                throw new InvalidOperationException(L.T("S_BtNotFound"));

            var service = result.Services[0];
            var socket = new StreamSocket();
            try
            {
                // Ask Windows to favour latency over throughput on this link.
                try { socket.Control.QualityOfService = SocketQualityOfService.LowLatency; } catch { }
                try { socket.Control.NoDelay = true; } catch { }
                await socket.ConnectAsync(service.ConnectionHostName, service.ConnectionServiceName,
                    SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication).AsTask(ct);
                // Buffer size 0: hand data over as soon as it arrives.
                return new MicConnection(
                    socket.InputStream.AsStreamForRead(0), socket.OutputStream.AsStreamForWrite(0), socket, device);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }
}

/// <summary>
/// Quick connect by QR code: the PC shows a code with its addresses, a port it listens on and a one-time
/// token; the phone scans it and announces itself there with one small datagram. That works on networks
/// that drop broadcasts and multicast, where searching cannot.
/// </summary>
public static class QrAnnounce
{
    /// <summary>
    /// Start of the phone's announcement datagram: PHONEMIC_ANNOUNCE:token:port:id:model.
    /// </summary>
    private const string Prefix = "PHONEMIC_ANNOUNCE:";

    /// <summary>A socket on any free port, on every network of this PC.</summary>
    public static UdpClient Open() => new(new IPEndPoint(IPAddress.Any, 0));

    /// <summary>This PC's IPv4 addresses on networks that lead somewhere (a gateway), the most likely first.</summary>
    public static List<string> LocalAddresses()
    {
        var withGateway = new List<string>();
        var others = new List<string>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            var properties = nic.GetIPProperties();
            bool gateway = properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork
                                                               && !g.Address.Equals(IPAddress.Any));
            foreach (var unicast in properties.UnicastAddresses)
            {
                var address = unicast.Address;
                if (address.AddressFamily != AddressFamily.InterNetwork) continue;
                var bytes = address.GetAddressBytes();
                if (bytes[0] == 169 && bytes[1] == 254) continue; // no network behind it
                (gateway ? withGateway : others).Add(address.ToString());
            }
        }
        return withGateway.Concat(others).Distinct().Take(4).ToList();
    }

    /// <summary>What goes into the QR code.</summary>
    public static string Payload(IEnumerable<string> addresses, int port, string token) =>
        $"phonemic://pc?h={string.Join(",", addresses)}&p={port}&t={token}";

    /// <summary>Waits for the phone's announcement with the right token; answers it so the phone stops sending.</summary>
    public static async Task<(string Address, int Port, string Id, string Name)> WaitAsync(
        UdpClient udp, string token, CancellationToken ct)
    {
        while (true)
        {
            var packet = await udp.ReceiveAsync(ct);
            var text = Encoding.UTF8.GetString(packet.Buffer);
            if (!text.StartsWith(Prefix)) continue;
            // PHONEMIC_ANNOUNCE:<token>:<port>:<id>:<model>
            var parts = text[Prefix.Length..].Split(':', 4);
            if (parts.Length < 4 || parts[0] != token || !int.TryParse(parts[1], out int port)) continue;
            try
            {
                var answer = Encoding.UTF8.GetBytes("PHONEMIC_ANNOUNCED:" + token);
                await udp.SendAsync(answer, answer.Length, packet.RemoteEndPoint);
            }
            catch (SocketException)
            {
            }
            return (packet.RemoteEndPoint.Address.ToString(), port, parts[2], parts[3]);
        }
    }
}
