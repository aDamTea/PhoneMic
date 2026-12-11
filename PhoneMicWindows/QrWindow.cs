// PhoneMic for Windows - the quick-connect QR code window.

using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using QRCoder;

namespace PhoneMic;

/// <summary>
/// Shows the quick-connect QR code. The phone scans it (Wi-Fi tab, "Scan the PC's code") and announces
/// itself; the window closes by itself then. Built in code: it is small and has no layout of its own.
/// </summary>
internal sealed class QrWindow : Window
{
    /// <summary>
    /// Builds the window around a QR code of <paramref name="payload"/> (a phonemic://pc link with this PC's
    /// addresses, port and one-time token; see MainWindow.Qr_Click).
    /// </summary>
    public QrWindow(Window owner, string payload)
    {
        Owner = owner;
        Title = "PhoneMic";
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "Surface");
        SetResourceReference(ForegroundProperty, "OnSurface");

        byte[] png;
        using (var generator = new QRCodeGenerator())
        using (var data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M))
            png = new PngByteQRCode(data).GetGraphic(8);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = new MemoryStream(png);
        bitmap.EndInit();
        bitmap.Freeze();

        var panel = new StackPanel { Margin = new Thickness(24), Width = 300 };
        panel.Children.Add(new TextBlock
        {
            Text = L.T("S_QrTitle"),
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 12)
        });
        // Black on white whatever the theme: scanners read that best.
        panel.Children.Add(new Border
        {
            Background = System.Windows.Media.Brushes.White,
            Padding = new Thickness(8),
            CornerRadius = new CornerRadius(8),
            Child = new Image { Source = bitmap, Width = 260, Height = 260, Stretch = System.Windows.Media.Stretch.Uniform }
        });
        var hint = new TextBlock { Text = L.T("S_QrHint"), Margin = new Thickness(0, 12, 0, 0) };
        hint.SetResourceReference(StyleProperty, "Hint");
        panel.Children.Add(hint);
        var close = new Button { Content = L.T("S_Close"), Margin = new Thickness(0, 16, 0, 0), Height = 36 };
        close.SetResourceReference(StyleProperty, "TonalButton");
        close.Click += (_, _) => Close();
        panel.Children.Add(close);
        Content = panel;
    }

    /// <summary>
    /// Gives the window the same translucent Windows 11 backdrop as the main window, where available.
    /// </summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        try { Glass.Apply(this); } catch { }
    }
}
