// PhoneMic for Windows - window frame and backdrop (dark title bar, Windows 11 acrylic "glass").

using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace PhoneMic;

/// <summary>
/// Matte glass: on Windows 11 the window gets the system's acrylic backdrop (the desktop behind it, blurred
/// and dimmed), and the theme paints its surfaces half-transparent on top of it. Older Windows versions, or
/// the switch in Settings turned off, give the plain solid window.
/// </summary>
public static class Glass
{
    /// <summary>The backdrop exists from Windows 11 22H2 on.</summary>
    public static bool Supported => Environment.OSVersion.Version.Build >= 22621;

    /// <summary>
    /// MARGINS for DwmExtendFrameIntoClientArea: how far the frame (and so the backdrop) reaches into the
    /// window; -1 on every side means "the whole window".
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Margins
    {
        public int Left, Right, Top, Bottom;
    }

    /// <summary>
    /// Sets one DWM window attribute (dark mode, caption colour, backdrop type) for a top-level window.
    /// </summary>
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>
    /// Lets the system frame, and with it the backdrop material, extend into the window's own area.
    /// </summary>
    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);

    //DWMWA_USE_IMMERSIVE_DARK_MODE: dark title bar and frame. DWMWA_CAPTION_COLOR: title bar colour.
    //DWMWA_SYSTEMBACKDROP_TYPE: 1 none, 2 mica, 3 acrylic, 4 tabbed.
    private const int UseDarkMode = 20;
    private const int CaptionColor = 35;
    private const int BackdropType = 38;

    /// <summary>Makes the window's frame and backdrop follow the theme. Call once the window has a handle, and after every theme change.</summary>
    public static void Apply(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            int dark = Theme.IsDark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, UseDarkMode, ref dark, sizeof(int));

            var target = HwndSource.FromHwnd(hwnd)?.CompositionTarget;
            if (Theme.Glass)
            {
                // Let the backdrop show wherever the window does not paint something opaque.
                if (target != null) target.BackgroundColor = Colors.Transparent;
                var whole = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                DwmExtendFrameIntoClientArea(hwnd, ref whole);
                int acrylic = 3;
                DwmSetWindowAttribute(hwnd, BackdropType, ref acrylic, sizeof(int));
                int automatic = unchecked((int)0xFFFFFFFF); // title bar: the backdrop too
                DwmSetWindowAttribute(hwnd, CaptionColor, ref automatic, sizeof(int));
            }
            else
            {
                var c = Theme.Surface;
                if (target != null) target.BackgroundColor = Color.FromRgb(c.R, c.G, c.B);
                var none = new Margins();
                DwmExtendFrameIntoClientArea(hwnd, ref none);
                int off = 1;
                DwmSetWindowAttribute(hwnd, BackdropType, ref off, sizeof(int));
                int caption = c.R | (c.G << 8) | (c.B << 16);
                DwmSetWindowAttribute(hwnd, CaptionColor, ref caption, sizeof(int));
            }
        }
        catch
        {
            // Older Windows: keep the default frame.
        }
    }
}
