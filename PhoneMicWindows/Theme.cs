// PhoneMic for Windows - colour theme: one hue turned into a full light or dark Material You style palette.
//
// Every colour is a resource (Primary, Surface, OnSurface...) that App.xaml and the windows use through
// {DynamicResource}, so applying the theme again recolours everything that is open.

using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace PhoneMic;

/// <summary>
/// Material You style colours: a tonal palette generated from one hue (the Windows accent colour or a
/// preset), in light or dark.
/// </summary>
public static class Theme
{
    /// <summary>Preset palettes. Index 0 in settings means "Windows accent colour".</summary>
    public static readonly (string Name, double Hue)[] Palettes =
    {
        ("Purple", 270), ("Blue", 220), ("Teal", 178), ("Green", 135), ("Orange", 28), ("Pink", 330), ("Red", 4)
    };

    /// <summary>
    /// True while the dark palette is in use (chosen, or following the Windows app mode).
    /// </summary>
    public static bool IsDark { get; private set; }
    /// <summary>
    /// The window background colour (with its alpha), also used to paint the title bar without glass.
    /// </summary>
    public static Color Surface { get; private set; }

    /// <summary>True when the window shows the matte glass backdrop and surfaces are painted translucent.</summary>
    public static bool Glass { get; private set; }

    /// <summary>Index of the "custom colour" entry in the palette picker.</summary>
    public static int CustomPalette => Palettes.Length + 1;

    /// <summary>Applies colours and corner radii from the user's appearance settings.</summary>
    public static void Apply(ResourceDictionary resources, Settings settings)
    {
        IsDark = settings.Theme switch { 1 => false, 2 => true, _ => ReadIsDark() };
        double hue = settings.Palette == CustomPalette ? Math.Clamp(settings.CustomHue, 0, 359.9)
            : settings.Palette >= 1 && settings.Palette <= Palettes.Length ? Palettes[settings.Palette - 1].Hue
            : AccentHue();
        double vivid = Math.Clamp(settings.Vividness, 0, 1.6);   // accent colours
        double tint = Math.Clamp(settings.SurfaceTint, 0, 2.5);  // backgrounds and text
        bool black = IsDark && settings.TrueBlack;

        // Matte glass: the window and its cards let part of the blurred backdrop through. Text, accents and
        // pop-up lists stay solid.
        Glass = settings.Glass && PhoneMic.Glass.Supported;
        byte window = Glass ? (byte)(IsDark ? 150 : 165) : (byte)255;
        byte card = Glass ? (byte)(IsDark ? 120 : 150) : (byte)255;
        byte field = Glass ? (byte)(IsDark ? 140 : 170) : (byte)255;

        //Stores one frozen brush: the theme hue at the given saturation and lightness. Accent roles scale the
        //saturation with "Colour intensity", surfaces and text with the background tint setting.
        void Set(string key, double saturation, double lightness, bool accent, byte alpha = 255)
        {
            var color = FromHsl(hue, Math.Clamp(saturation * (accent ? vivid : tint), 0, 1), lightness);
            color.A = alpha;
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            resources[key] = brush;
            if (key == "Surface") Surface = color;
        }

        if (!IsDark)
        {
            Set("Primary", 0.48, 0.42, true);
            Set("OnPrimary", 1.00, 1.00, true);
            Set("PrimaryContainer", 0.80, 0.90, true);
            Set("OnPrimaryContainer", 0.65, 0.16, true);
            Set("SecondaryContainer", 0.40, 0.89, true);
            Set("OnSecondaryContainer", 0.35, 0.16, true);
            Set("Surface", 0.45, 0.98, false, window);
            Set("SurfaceContainer", 0.35, 0.945, false, card);
            Set("SurfaceContainerHigh", 0.30, 0.915, false, field);
            Set("Flyout", 0.30, 0.94, false);       // pop-up lists and menus: always solid
            Set("OnSurface", 0.15, 0.11, false);
            Set("OnSurfaceVariant", 0.10, 0.30, false);
            Set("Outline", 0.08, 0.48, false);
            Set("OutlineVariant", 0.18, 0.80, false);
            Set("Hover", 0.15, 0.11, false, 20);
            Set("Stroke", 0.15, 0.11, false, 26);   // hairline edge of cards and controls
        }
        else
        {
            Set("Primary", 0.75, 0.80, true);
            Set("OnPrimary", 0.60, 0.19, true);
            Set("PrimaryContainer", 0.48, 0.30, true);
            Set("OnPrimaryContainer", 0.80, 0.90, true);
            Set("SecondaryContainer", 0.22, 0.27, true);
            Set("OnSecondaryContainer", 0.40, 0.90, true);
            Set("Surface", 0.14, black ? 0.0 : 0.07, false, window);
            Set("SurfaceContainer", 0.13, black ? 0.06 : 0.115, false, card);
            Set("SurfaceContainerHigh", 0.12, black ? 0.11 : 0.16, false, field);
            Set("Flyout", 0.12, black ? 0.11 : 0.16, false);
            Set("OnSurface", 0.18, 0.90, false);
            Set("OnSurfaceVariant", 0.10, 0.78, false);
            Set("Outline", 0.07, 0.58, false);
            Set("OutlineVariant", 0.08, 0.30, false);
            Set("Hover", 0.18, 0.90, false, 24);
            Set("Stroke", 0.18, 0.90, false, 22);
        }

        // Corner roundness: 0 = square, 1 = Fluent (8 px cards, 4 px controls), 3 = the round Material look
        double round = Math.Clamp(settings.Roundness, 0, 3);
        resources["RadiusCard"] = new CornerRadius(8 * round);
        resources["RadiusControl"] = new CornerRadius(4 * round);
        resources["RadiusButton"] = new CornerRadius(Math.Min(18, 4 * round * (round > 1 ? round : 1)));
    }

    /// <summary>Colour shown on the palette picker for a hue.</summary>
    public static Color Swatch(double hue) => FromHsl(hue, 0.55, 0.55);

    /// <summary>
    /// Colour shown on the palette picker for the "Windows accent colour" entry.
    /// </summary>
    public static Color AccentSwatch() => Swatch(AccentHue());

    /// <summary>
    /// Whether Windows apps are set to dark mode (Settings > Personalisation > Colours).
    /// </summary>
    private static bool ReadIsDark()
    {
        try
        {
            var value = Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1);
            return value is int light && light == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Hue (0-360) of the Windows accent colour; purple when the accent is grey.</summary>
    private static double AccentHue()
    {
        const double fallback = 265;
        try
        {
            var c = SystemParameters.WindowGlassColor;
            double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
            double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
            double delta = max - min;
            if (delta < 0.08) return fallback;
            double hue;
            if (max == r) hue = 60 * (((g - b) / delta) % 6);
            else if (max == g) hue = 60 * ((b - r) / delta + 2);
            else hue = 60 * ((r - g) / delta + 4);
            return hue < 0 ? hue + 360 : hue;
        }
        catch
        {
            return fallback;
        }
    }

    /// <summary>
    /// Converts hue (0-360), saturation and lightness (0-1) to an opaque RGB colour.
    /// </summary>
    private static Color FromHsl(double h, double s, double l)
    {
        double c = (1 - Math.Abs(2 * l - 1)) * s;
        double x = c * (1 - Math.Abs(h / 60 % 2 - 1));
        double m = l - c / 2;
        (double r, double g, double b) = h switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x)
        };
        byte Channel(double v) => (byte)Math.Round(Math.Clamp(v + m, 0, 1) * 255);
        return Color.FromRgb(Channel(r), Channel(g), Channel(b));
    }
}
