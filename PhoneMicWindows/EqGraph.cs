// PhoneMic for Windows - the drawn equalizer curve with draggable points (Advanced audio settings).

using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace PhoneMic;

/// <summary>
/// The equalizer as a picture: the curve that will be applied, with one handle per point.
/// Drag a handle sideways to move its frequency and up or down for boost or cut; the mouse wheel over a
/// handle makes its bump wider or narrower; a double click sets it back to 0 dB.
/// </summary>
public sealed class EqGraph : FrameworkElement
{
    //Axes: 20 Hz to 20 kHz on a logarithmic scale left to right; +-15 dB top to bottom. Points can go to
    //+-12 dB. The curve is computed for 48 kHz, the rate the phone's sound plays at.
    private const double LowFrequency = 20, HighFrequency = 20000;
    private const double Scale = 15;      // dB at the top and bottom edge
    private const double MaxGain = 12;
    private const int Rate = 48000;

    /// <summary>
    /// The six points being shown and edited.
    /// </summary>
    private EqBand[] _bands = EqBand.Create();
    /// <summary>
    /// Point being dragged (-1: none) and point under the mouse (-1: none, drawn larger when hovered).
    /// </summary>
    private int _drag = -1;
    private int _hover = -1;

    /// <summary>Raised while a handle moves (false) and once when the change is finished (true).</summary>
    public event Action<bool>? Changed;

    /// <summary>
    /// A control that draws itself; it never takes the keyboard focus.
    /// </summary>
    public EqGraph()
    {
        Focusable = false;
        ClipToBounds = true;
        Cursor = Cursors.Hand;
        IsEnabledChanged += (_, _) => InvalidateVisual();
    }

    /// <summary>The curve shown. Setting it copies the points; reading gives a fresh copy.</summary>
    public EqBand[] Bands
    {
        get => _bands.Select(b => b.Copy()).ToArray();
        set
        {
            _bands = EqBand.Valid(value) ? value.Select(b => b.Copy()).ToArray() : EqBand.Create();
            InvalidateVisual();
        }
    }

    /// <summary>
    /// Horizontal position of a frequency (log scale).
    /// </summary>
    private double X(double frequency) =>
        Math.Log(frequency / LowFrequency) / Math.Log(HighFrequency / LowFrequency) * ActualWidth;

    /// <summary>
    /// Frequency at a horizontal position (the inverse of <see cref="X"/>).
    /// </summary>
    private double FrequencyAt(double x) =>
        LowFrequency * Math.Pow(HighFrequency / LowFrequency, Math.Clamp(x / Math.Max(ActualWidth, 1), 0, 1));

    /// <summary>
    /// Vertical position of a gain in dB (0 dB in the middle).
    /// </summary>
    private double Y(double db) => ActualHeight / 2 - db / Scale * (ActualHeight / 2);

    /// <summary>
    /// Gain in dB at a vertical position (the inverse of <see cref="Y"/>).
    /// </summary>
    private double GainAt(double y) => (ActualHeight / 2 - y) / (ActualHeight / 2) * Scale;

    /// <summary>
    /// A theme brush, or <paramref name="fallback"/> outside a themed window (the designer).
    /// </summary>
    private Brush Find(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

    /// <summary>
    /// Draws the grid, the response curve of all points together (filled towards 0 dB), the handles and,
    /// while dragging, the dragged point's frequency and gain.
    /// </summary>
    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, height = ActualHeight;
        if (width < 20 || height < 20) return;

        var accent = Find("Primary", Brushes.MediumPurple);
        var muted = Find("OnSurfaceVariant", Brushes.Gray);
        var line = Find("Stroke", Brushes.Gray);
        var back = Find("SurfaceContainerHigh", Brushes.Transparent);
        var knob = Find("Flyout", Brushes.White);
        double radius = (TryFindResource("RadiusControl") as CornerRadius?)?.TopLeft ?? 4;
        if (!IsEnabled) accent = muted;

        dc.DrawRoundedRectangle(back, new Pen(line, 1), new Rect(0.5, 0.5, width - 1, height - 1), radius, radius);

        // Grid: 100 Hz, 1 kHz, 10 kHz; 0 dB and ±6, ±12 dB.
        var thin = new Pen(line, 1);
        double dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var face = new Typeface("Segoe UI");
        foreach (var (frequency, label) in new[] { (100.0, "100"), (1000.0, "1k"), (10000.0, "10k") })
        {
            double x = Math.Round(X(frequency)) + 0.5;
            dc.DrawLine(thin, new Point(x, 1), new Point(x, height - 1));
            var text = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, 10, muted, dip);
            dc.DrawText(text, new Point(x + 4, height - text.Height - 2));
        }
        foreach (double db in new[] { -12.0, -6, 6, 12 })
        {
            double y = Math.Round(Y(db)) + 0.5;
            dc.DrawLine(thin, new Point(1, y), new Point(width - 1, y));
        }
        double zero = Math.Round(Y(0)) + 0.5;
        dc.DrawLine(new Pen(muted, 1), new Point(1, zero), new Point(width - 1, zero));
        var top = new FormattedText("+12 dB", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, 10, muted, dip);
        dc.DrawText(top, new Point(5, Y(12) - top.Height - 1));

        // The curve, filled towards the 0 dB line.
        var curve = new StreamGeometry();
        var area = new StreamGeometry();
        using (var c = curve.Open())
        using (var a = area.Open())
        {
            a.BeginFigure(new Point(0, zero), true, true);
            var filters = Equalizer.Coefficients(Rate, _bands); // once per drawing, not per column
            for (double x = 0; x <= width; x += 2)
            {
                double db = Math.Clamp(Equalizer.ResponseDb(filters, Rate, FrequencyAt(x)), -Scale, Scale);
                var point = new Point(x, Y(db));
                if (x == 0) c.BeginFigure(point, false, false);
                else c.LineTo(point, true, true);
                a.LineTo(point, true, false);
            }
            a.LineTo(new Point(width, zero), true, false);
        }
        curve.Freeze();
        area.Freeze();
        dc.PushOpacity(0.18);
        dc.DrawGeometry(accent, null, area);
        dc.Pop();
        dc.DrawGeometry(null, new Pen(accent, 2) { LineJoin = PenLineJoin.Round }, curve);

        // Handles sit on their own gain, which is where the hand put them.
        for (int i = 0; i < _bands.Length; i++)
        {
            var center = new Point(X(_bands[i].Frequency), Y(_bands[i].Gain));
            bool active = i == _drag || i == _hover;
            dc.DrawEllipse(knob, new Pen(accent, 2), center, active ? 8 : 6.5, active ? 8 : 6.5);
            dc.DrawEllipse(accent, null, center, active ? 3.5 : 2.5, active ? 3.5 : 2.5);
        }

        // While a handle is held: what it is set to.
        int shown = _drag >= 0 ? _drag : _hover;
        if (shown >= 0)
        {
            var band = _bands[shown];
            string frequency = band.Frequency >= 1000 ? (band.Frequency / 1000).ToString("0.#", CultureInfo.InvariantCulture) + " kHz"
                : band.Frequency.ToString("0", CultureInfo.InvariantCulture) + " Hz";
            string gain = (band.Gain > 0 ? "+" : "") + band.Gain.ToString("0.#", CultureInfo.InvariantCulture) + " dB";
            var text = new FormattedText(frequency + "   " + gain, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                face, 11, Find("OnSurface", Brushes.Black), dip);
            dc.DrawText(text, new Point(width - text.Width - 8, 5));
        }
    }

    /// <summary>
    /// Index of the handle within 16 px of <paramref name="point"/> (the closest), or -1.
    /// </summary>
    private int HandleAt(Point point)
    {
        int best = -1;
        double bestDistance = 16 * 16;
        for (int i = 0; i < _bands.Length; i++)
        {
            double dx = X(_bands[i].Frequency) - point.X, dy = Y(_bands[i].Gain) - point.Y;
            double distance = dx * dx + dy * dy;
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = i;
            }
        }
        return best;
    }

    /// <summary>
    /// Moves point <paramref name="index"/> to the mouse position, within its neighbours and the gain limits.
    /// </summary>
    private void MoveTo(int index, Point point)
    {
        // Points keep their order: a handle stops a little before its neighbours.
        double low = index > 0 ? _bands[index - 1].Frequency * 1.15 : 30;
        double high = index < _bands.Length - 1 ? _bands[index + 1].Frequency / 1.15 : 16000;
        var band = _bands[index];
        band.Frequency = Math.Round(Math.Clamp(FrequencyAt(point.X), low, Math.Max(low, high)));
        double gain = Math.Clamp(GainAt(point.Y), -MaxGain, MaxGain);
        band.Gain = Math.Abs(gain) < 0.4 ? 0 : Math.Round(gain * 2) / 2; // half-dB steps, snapping to flat
        InvalidateVisual();
    }

    /// <summary>
    /// Press on a handle: starts dragging it (the mouse is captured); a double click flattens it to 0 dB.
    /// </summary>
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (!IsEnabled) return;
        int index = HandleAt(e.GetPosition(this));
        if (index < 0) return;
        if (e.ClickCount == 2)
        {
            _bands[index].Gain = 0;
            InvalidateVisual();
            Changed?.Invoke(true);
            return;
        }
        _drag = index;
        CaptureMouse();
        e.Handled = true;
    }

    /// <summary>
    /// Drags the held point, or updates which handle is highlighted under the mouse.
    /// </summary>
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var point = e.GetPosition(this);
        if (_drag >= 0)
        {
            MoveTo(_drag, point);
            Changed?.Invoke(false);
            return;
        }
        int hover = IsEnabled ? HandleAt(point) : -1;
        if (hover != _hover)
        {
            _hover = hover;
            InvalidateVisual();
        }
    }

    /// <summary>
    /// Release: the drag ends and the change is reported as finished (saved, sent to the phone).
    /// </summary>
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_drag < 0) return;
        _drag = -1;
        ReleaseMouseCapture();
        InvalidateVisual();
        Changed?.Invoke(true);
    }

    /// <summary>
    /// The mouse was taken away in the middle of a drag (Alt+Tab, a system prompt): the drag is over, and
    /// what was changed so far counts - otherwise the point would follow the mouse later with no button held.
    /// </summary>
    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_drag < 0) return;
        _drag = -1;
        InvalidateVisual();
        Changed?.Invoke(true);
    }

    /// <summary>
    /// The mouse left the graph: no handle is highlighted any more.
    /// </summary>
    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover < 0 || _drag >= 0) return;
        _hover = -1;
        InvalidateVisual();
    }

    /// <summary>
    /// Wheel over a handle: makes its bump wider or narrower (width in octaves, 0.3 to 6).
    /// </summary>
    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (!IsEnabled) return;
        int index = _drag >= 0 ? _drag : HandleAt(e.GetPosition(this));
        if (index < 0) return; // not over a handle: let the page scroll
        var band = _bands[index];
        band.Width = Math.Clamp(band.Width * Math.Pow(1.2, e.Delta / 120.0), 0.3, 6);
        InvalidateVisual();
        Changed?.Invoke(true);
        e.Handled = true;
    }
}
