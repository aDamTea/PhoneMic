// PhoneMic for Windows - keeps Wi-Fi background scans from interrupting the sound (WLAN API).

using System.Runtime.InteropServices;

namespace PhoneMic;

/// <summary>
/// Asks Windows to keep this PC's Wi-Fi adapters in "media streaming mode" while the phone is connected over
/// Wi-Fi. Normally an adapter leaves its channel every so often to look for other networks; each of those
/// searches holds all traffic for 100 ms or more, which is heard as a gap or shows as delay. Streaming mode
/// postpones the searches. It ends when this object is disposed (or the program exits). A PC on a network
/// cable has no such adapter and nothing happens.
/// </summary>
internal sealed class WifiStreamingMode : IDisposable
{
    private const int MediaStreamingMode = 3; // wlan_intf_opcode_media_streaming_mode
    private const int InterfaceInfoSize = 532; // GUID (16) + description (256 UTF-16 chars) + state (4)

    //Native WLAN API (wlanapi.dll): a client handle, the list of adapters, and setting an adapter option.
    [DllImport("wlanapi.dll")]
    private static extern uint WlanOpenHandle(uint clientVersion, IntPtr reserved, out uint negotiatedVersion, out IntPtr handle);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanCloseHandle(IntPtr handle, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanEnumInterfaces(IntPtr handle, IntPtr reserved, out IntPtr list);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanSetInterface(IntPtr handle, ref Guid adapter, int opCode, uint dataSize, ref int data, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    private static extern void WlanFreeMemory(IntPtr memory);

    /// <summary>
    /// WLAN client handle; the setting lasts while it is open. Zero once disposed.
    /// </summary>
    private IntPtr _handle;
    /// <summary>
    /// Adapters that accepted streaming mode (switched back off on dispose).
    /// </summary>
    private readonly List<Guid> _adapters = new();

    /// <summary>
    /// Wraps an open WLAN client handle; see <see cref="Start"/>.
    /// </summary>
    private WifiStreamingMode(IntPtr handle) => _handle = handle;

    /// <summary>
    /// Turns streaming mode on for every Wi-Fi adapter. Null when the PC has no Wi-Fi (or Windows refuses);
    /// that is fine. The WLAN_INTERFACE_INFO_LIST it reads is a count, an index, then fixed-size entries
    /// that each start with the adapter's GUID.
    /// </summary>
    public static WifiStreamingMode? Start()
    {
        try
        {
            if (WlanOpenHandle(2, IntPtr.Zero, out _, out IntPtr handle) != 0) return null;
            var mode = new WifiStreamingMode(handle);
            if (WlanEnumInterfaces(handle, IntPtr.Zero, out IntPtr list) == 0)
            {
                try
                {
                    int count = Marshal.ReadInt32(list);
                    for (int i = 0; i < count && i < 16; i++)
                    {
                        var adapter = Marshal.PtrToStructure<Guid>(list + 8 + i * InterfaceInfoSize);
                        int on = 1;
                        if (WlanSetInterface(handle, ref adapter, MediaStreamingMode, sizeof(int), ref on, IntPtr.Zero) == 0)
                            mode._adapters.Add(adapter);
                    }
                }
                finally
                {
                    WlanFreeMemory(list);
                }
            }
            if (mode._adapters.Count == 0)
            {
                mode.Dispose();
                return null;
            }
            Log.Write($"Wi-Fi streaming mode on for {mode._adapters.Count} adapter(s)");
            return mode;
        }
        catch (Exception ex)
        {
            Log.Write("Wi-Fi streaming mode unavailable: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Switches streaming mode off again on every adapter and closes the handle. Safe to call twice.
    /// </summary>
    public void Dispose()
    {
        var handle = _handle;
        _handle = IntPtr.Zero;
        if (handle == IntPtr.Zero) return;
        try
        {
            foreach (var adapter in _adapters)
            {
                var copy = adapter;
                int off = 0;
                WlanSetInterface(handle, ref copy, MediaStreamingMode, sizeof(int), ref off, IntPtr.Zero);
            }
            WlanCloseHandle(handle, IntPtr.Zero);
        }
        catch
        {
        }
    }
}
