// PhoneMic for Windows - the floating mute indicator ("Mute indicator on top of other windows" in Settings).

using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace PhoneMic;

/// <summary>
/// A small pill that stays on top of other windows (games in borderless full screen included) and shows
/// whether the phone's microphone is live, muted or held for a call, with a dot that follows the level.
/// A click mutes or unmutes; it can be dragged anywhere; right-click hides it. It never takes the focus
/// away from the window being used. Built in code: it has no layout worth a XAML file.
/// </summary>
internal sealed class MuteOverlay : Window
{
    /// <summary>
    /// What the pill shows: not connected, microphone live, muted, held by a call on the phone, or held back
    /// by push-to-talk until its shortcut is pressed.
    /// </summary>
    public enum State { Off, Live, Muted, Call, Hold }

    //Dot colours: green live, red muted, orange call, grey not connected. Fixed (not themed): the pill floats
    //over any window, so it keeps the same look everywhere.
    private static readonly Brush LiveBrush = Frozen(Color.FromRgb(0x43, 0xA0, 0x47));
    private static readonly Brush MutedBrush = Frozen(Color.FromRgb(0xE5, 0x39, 0x35));
    private static readonly Brush CallBrush = Frozen(Color.FromRgb(0xFB, 0x8C, 0x00));
    private static readonly Brush OffBrush = Frozen(Color.FromRgb(0x9E, 0x9E, 0x9E));

    /// <summary>
    /// The coloured dot; <see cref="_dotScale"/> grows it with the voice level.
    /// </summary>
    private readonly Ellipse _dot;
    private readonly ScaleTransform _dotScale = new(1, 1);
    /// <summary>
    /// The state in words.
    /// </summary>
    private readonly TextBlock _text;
    /// <summary>
    /// "Hide" in the right-click menu (kept to follow language changes).
    /// </summary>
    private readonly MenuItem _hide;
    /// <summary>
    /// State shown; starts invalid so the first SetState always paints.
    /// </summary>
    private State _state = (State)(-1);
    /// <summary>
    /// The window that had the focus before the menu opened, to give it back.
    /// </summary>
    private IntPtr _previousForeground;

    /// <summary>The pill was clicked (not dragged).</summary>
    public event Action? Toggle;

    /// <summary>"Hide" was chosen in its menu.</summary>
    public event Action? HideAsked;

    /// <summary>It was dragged somewhere else (new top-left corner).</summary>
    public event Action<double, double>? Moved;

    /// <summary>
    /// Builds the pill. <paramref name="left"/> and <paramref name="top"/> are where it was left last time
    /// (NaN: never moved; it then sits at the bottom right of the main screen).
    /// </summary>
    public MuteOverlay(double left, double top)
    {
        Title = "PhoneMic";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        Cursor = Cursors.Hand;

        _dot = new Ellipse
        {
            Width = 10,
            Height = 10,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = _dotScale
        };
        _text = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(_dot);
        row.Children.Add(_text);
        Content = new Border
        {
            Background = Frozen(Color.FromArgb(0xD8, 0x20, 0x21, 0x24)),
            BorderBrush = Frozen(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(12, 6, 14, 6),
            Child = row
        };

        _hide = new MenuItem { Header = L.T("S_OverlayHide") };
        _hide.Click += (_, _) => HideAsked?.Invoke();
        ContextMenu = new ContextMenu();
        ContextMenu.Items.Add(_hide);
        // A window that never activates cannot hold an open menu on every Windows 11 setup: it would not
        // close on a click elsewhere. While the menu is open the pill may take the focus; afterwards it goes
        // back to the window that had it (the game).
        ContextMenu.Opened += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            _previousForeground = GetForegroundWindow();
            SetNoActivate(handle, false);
            SetForegroundWindow(handle);
        };
        ContextMenu.Closed += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            SetNoActivate(handle, true);
            // Only if the pill still has the focus (Esc, or "Hide"): a click on another window to close the
            // menu means that window is the one wanted now.
            if (_previousForeground != IntPtr.Zero && _previousForeground != handle && GetForegroundWindow() == handle)
                SetForegroundWindow(_previousForeground);
            _previousForeground = IntPtr.Zero;
        };

        WindowStartupLocation = WindowStartupLocation.Manual;
        Loaded += (_, _) => Place(left, top);
        SetState(State.Off);
    }

    /// <summary>
    /// A frozen (shareable, unchangeable) brush.
    /// </summary>
    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>Back on screen if the saved place is off every monitor (or there is none: bottom right).</summary>
    private void Place(double left, double top)
    {
        var area = SystemParameters.WorkArea;
        double virtualLeft = SystemParameters.VirtualScreenLeft, virtualTop = SystemParameters.VirtualScreenTop;
        double virtualRight = virtualLeft + SystemParameters.VirtualScreenWidth;
        double virtualBottom = virtualTop + SystemParameters.VirtualScreenHeight;
        bool usable = !double.IsNaN(left) && !double.IsNaN(top) &&
                      left >= virtualLeft && top >= virtualTop &&
                      left + ActualWidth <= virtualRight && top + ActualHeight <= virtualBottom;
        Left = usable ? left : area.Right - ActualWidth - 24;
        Top = usable ? top : area.Bottom - ActualHeight - 24;
    }

    /// <summary>
    /// Shows <paramref name="state"/>: dot colour and text. The dot only follows the level while live.
    /// </summary>
    public void SetState(State state)
    {
        if (state == _state) return;
        _state = state;
        ShowText();
        _dot.Fill = state switch
        {
            State.Live => LiveBrush,
            State.Muted or State.Hold => MutedBrush,
            State.Call => CallBrush,
            _ => OffBrush
        };
        if (state != State.Live) SetLevel(0);
    }

    /// <summary>The language changed: the texts set here follow.</summary>
    public void RefreshText()
    {
        ShowText();
        _hide.Header = L.T("S_OverlayHide");
    }

    /// <summary>
    /// Puts the text for the current state, in the current language.
    /// </summary>
    private void ShowText() =>
        _text.Text = L.T(_state switch
        {
            State.Live => "S_OverlayLive",
            State.Muted => "S_OverlayMuted",
            State.Call => "S_OverlayCall",
            State.Hold => "S_OverlayHold",
            _ => "S_OverlayOff"
        });

    /// <summary>Level from 0 to 1 (the main meter's scale): the dot grows with it.</summary>
    public void SetLevel(double level)
    {
        double scale = _state == State.Live ? 1 + Math.Clamp(level, 0, 1) * 0.8 : 1;
        _dotScale.ScaleX = _dotScale.ScaleY = scale;
    }

    /// <summary>
    /// Once the window exists: extended styles that keep it from taking the focus and out of Alt+Tab.
    /// </summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Never activated by a click (the game keeps the keyboard), and not listed in Alt+Tab.
        var handle = new WindowInteropHelper(this).Handle;
        long style = GetWindowLongPtr(handle, ExStyle).ToInt64();
        SetWindowLongPtr(handle, ExStyle, new IntPtr(style | NoActivate | ToolWindow));
    }

    /// <summary>
    /// Adds or removes WS_EX_NOACTIVATE (the menu needs the window to be activatable while it is open).
    /// </summary>
    private static void SetNoActivate(IntPtr handle, bool on)
    {
        if (handle == IntPtr.Zero) return;
        long style = GetWindowLongPtr(handle, ExStyle).ToInt64();
        style = on ? style | NoActivate : style & ~NoActivate;
        SetWindowLongPtr(handle, ExStyle, new IntPtr(style));
    }

    /// <summary>
    /// Left button: drags the pill (DragMove returns when the button is released). If it hardly moved, it was a
    /// click and toggles the mute; otherwise the new place is reported for saving.
    /// </summary>
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        double left = Left, top = Top;
        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            return;
        }
        if (Math.Abs(Left - left) < 3 && Math.Abs(Top - top) < 3)
        {
            Left = left;
            Top = top;
            Toggle?.Invoke();
        }
        else
        {
            Moved?.Invoke(Left, Top);
        }
    }

    //GWL_EXSTYLE, and the extended styles used: WS_EX_NOACTIVATE (clicks do not activate the window) and
    //WS_EX_TOOLWINDOW (no taskbar button, not in Alt+Tab).
    private const int ExStyle = -20;
    private const long NoActivate = 0x08000000, ToolWindow = 0x00000080;

    //Win32: read and write a window's extended style; find and set the foreground window.
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);
}
