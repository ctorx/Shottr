using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Shottr.Core;
using Shottr.Interop;

namespace Shottr.Capture;

/// <summary>
/// Runs one scrolling capture of a screen area. The user scrolls the content themselves, or
/// presses Auto-scroll and lets Shottr turn the mouse wheel. Shottr grabs the area as it
/// changes and stitches the frames into one tall image.
/// </summary>
internal sealed class ScrollCaptureSession
{
    /// <summary>The tallest image a scrolling capture builds. Taller bitmaps strain memory and the GPU.</summary>
    public const int MaxImageHeight = 15000;

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(80);

    private readonly Int32Rect _area;
    private readonly ScrollStitcher _stitcher;
    private readonly DispatcherTimer _poll;
    private readonly HotkeyManager _keys = new();
    private readonly FrameWindow _frame;
    private readonly ControlBar _bar;

    private bool _auto;
    private bool _ended;
    private string? _notice;

    /// <summary>Raised with the stitched image when the user finishes. Not raised on cancel.</summary>
    public event Action<BitmapSource>? Completed;

    /// <summary>Raised when the session ends, whether it finished or was cancelled.</summary>
    public event Action? Ended;

    public ScrollCaptureSession(Int32Rect area)
    {
        _area = area;
        _stitcher = new ScrollStitcher(area.Width, area.Height, MaxImageHeight);
        _poll = new DispatcherTimer(DispatcherPriority.Background) { Interval = PollInterval };
        _poll.Tick += (_, _) => PollFrame();
        _frame = new FrameWindow(area);
        _bar = new ControlBar(area);
        _bar.AutoClicked += () => _ = RunAutoScrollAsync();
        _bar.DoneClicked += Finish;
        _bar.CancelClicked += Cancel;
    }

    public void Start()
    {
        _keys.Register(new Hotkey(ModifierKeys.None, Key.Escape), Cancel);
        _keys.Register(new Hotkey(ModifierKeys.None, Key.Enter), Finish);
        _frame.Show();
        _bar.Show();

        // Give the region overlay a moment to leave the screen before the first grab.
        var delay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        delay.Tick += (_, _) =>
        {
            delay.Stop();
            if (_ended)
                return;
            _stitcher.Add(Grab());
            UpdateStatus();
            _poll.Start();
        };
        delay.Start();
    }

    // ---- Manual scrolling -------------------------------------------------------------------

    private uint[] Grab() => ScreenCapture.CapturePixels(_area);

    private void PollFrame()
    {
        if (_ended || _auto)
            return;
        StitchOutcome outcome = _stitcher.Add(Grab());
        if (outcome == StitchOutcome.NoMatch)
            _notice = "Lost track of the content. Scroll back up a little, then scroll more slowly.";
        else if (outcome == StitchOutcome.Appended)
            _notice = null;
        UpdateStatus();
        if (outcome == StitchOutcome.LimitReached)
            Finish();
    }

    // ---- Automatic scrolling ----------------------------------------------------------------

    private async Task RunAutoScrollAsync()
    {
        try
        {
            await AutoScrollAsync();
        }
        catch (Exception ex)
        {
            // Nothing awaits this task, so a failure must be reported here or it is lost.
            _auto = false;
            if (_ended)
                return;
            _notice = "Auto-scroll failed: " + ex.Message;
            _bar.SetAuto(false);
            UpdateStatus();
        }
    }

    private async Task AutoScrollAsync()
    {
        if (_auto || _ended || _stitcher.AcceptedFrames == 0)
            return;
        _auto = true;
        _notice = null;
        _bar.SetAuto(true);
        UpdateStatus();

        Native.GetCursorPos(out Native.POINT cursorBefore);
        var target = new Native.POINT { X = _area.X + _area.Width / 2, Y = _area.Y + _area.Height / 2 };
        // The wheel goes to the window under the cursor. Bringing that window forward first helps
        // apps that only scroll while they are active.
        IntPtr window = Native.GetAncestor(Native.WindowFromPoint(target), Native.GA_ROOT);
        if (window != IntPtr.Zero)
            Native.SetForegroundWindow(window);

        int notches = 1;
        int unchanged = 0, misses = 0;
        bool reachedEnd = false, userMoved = false;
        while (!_ended)
        {
            Native.SetCursorPos(target.X, target.Y);
            Native.SendWheel(-notches);
            uint[] frame = await WaitForStableFrameAsync();
            if (_ended)
                break;
            if (UserMovedMouse(target))
            {
                userMoved = true;
                _notice = "Auto-scroll stopped because the mouse moved. Scroll yourself, or press Auto-scroll again.";
                break;
            }

            StitchOutcome outcome = _stitcher.Add(frame);
            UpdateStatus();
            if (outcome == StitchOutcome.Appended)
            {
                unchanged = 0;
                misses = 0;
                // Aim to move about half the area per step, so neighboring frames overlap well.
                double pixelsPerNotch = Math.Max(1.0, _stitcher.LastShift / (double)notches);
                notches = Math.Clamp((int)(_area.Height * 0.5 / pixelsPerNotch), 1, 10);
            }
            else if (outcome == StitchOutcome.Unchanged)
            {
                // Content that loads as it scrolls can take a moment, so check twice before stopping.
                if (++unchanged >= 3)
                {
                    reachedEnd = true;
                    break;
                }
                await Task.Delay(250);
            }
            else if (outcome == StitchOutcome.NoMatch)
            {
                // The step jumped past the overlap. Scroll partway back and take smaller steps.
                if (++misses > 4)
                {
                    _notice = "Auto-scroll could not follow this content. Try scrolling yourself.";
                    break;
                }
                Native.SetCursorPos(target.X, target.Y);
                Native.SendWheel(Math.Max(1, notches / 2));
                notches = Math.Max(1, notches / 2);
                await WaitForStableFrameAsync();
            }
            else if (outcome == StitchOutcome.LimitReached)
            {
                reachedEnd = true;
                break;
            }
        }

        _auto = false;
        if (!userMoved)
            Native.SetCursorPos(cursorBefore.X, cursorBefore.Y);
        if (_ended)
            return;
        if (reachedEnd && _stitcher.AcceptedFrames == 1)
        {
            // Nothing moved at all, so finishing would only return the first frame.
            reachedEnd = false;
            _notice = "This area did not scroll. Scroll it yourself, or press Done to keep a single frame.";
        }
        if (reachedEnd)
        {
            Finish();
            return;
        }
        _bar.SetAuto(false);
        UpdateStatus();
    }

    /// <summary>Waits for scrolling animations to finish, then returns the settled frame.</summary>
    private async Task<uint[]> WaitForStableFrameAsync()
    {
        await Task.Delay(120);
        uint[] last = Grab();
        for (int i = 0; i < 15 && !_ended; i++)
        {
            await Task.Delay(60);
            uint[] next = Grab();
            if (next.AsSpan().SequenceEqual(last))
                return next;
            last = next;
        }
        return last;
    }

    private static bool UserMovedMouse(Native.POINT expected)
    {
        Native.GetCursorPos(out Native.POINT now);
        return Math.Abs(now.X - expected.X) > 3 || Math.Abs(now.Y - expected.Y) > 3;
    }

    // ---- Ending -----------------------------------------------------------------------------

    /// <summary>Stops capturing and hands the stitched image to <see cref="Completed"/>.</summary>
    public void Finish()
    {
        if (_ended)
            return;
        End();
        uint[] pixels = _stitcher.Compose(out int height);
        if (height > 0)
            Completed?.Invoke(ScreenCapture.FromPixels(pixels, _stitcher.FrameWidth, height));
    }

    /// <summary>Stops capturing and throws the frames away.</summary>
    public void Cancel()
    {
        if (_ended)
            return;
        End();
    }

    private void End()
    {
        _ended = true;
        _poll.Stop();
        _keys.Dispose();
        _frame.Close();
        _bar.Close();
        Ended?.Invoke();
    }

    private void UpdateStatus()
    {
        string size = $"{_stitcher.FrameWidth} × {_stitcher.ImageHeight} px";
        string text = _notice
            ?? (_auto
                ? $"Scrolling…  {size}"
                : $"Scroll down to capture, or press Auto-scroll.  {size}");
        _bar.SetStatus(text);
    }

    // ---- Windows ----------------------------------------------------------------------------

    /// <summary>Places a window at an exact rectangle in physical pixels and keeps it there.</summary>
    private static void PlaceInPixels(Window window, Int32Rect rect)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        HwndSource.FromHwnd(hwnd)?.AddHook(IgnoreDpiChanges);
        Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, rect.X, rect.Y, rect.Width, rect.Height, Native.SWP_NOACTIVATE);
    }

    private static IntPtr IgnoreDpiChanges(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // These windows are sized in physical pixels and must not be rescaled by Windows.
        if (msg == Native.WM_DPICHANGED)
            handled = true;
        return IntPtr.Zero;
    }

    /// <summary>
    /// A click-through border drawn just outside the capture area. It is excluded from
    /// screenshots, so it never shows up in the frames.
    /// </summary>
    private sealed class FrameWindow : Window
    {
        private const int Thickness = 3;

        public FrameWindow(Int32Rect area)
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            var border = new Border { BorderBrush = (Brush)Application.Current.FindResource("BrandFillBrush") };
            Content = border;

            SourceInitialized += (_, _) =>
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                Native.MakeCaptureOverlay(hwnd, clickThrough: true);
                PlaceInPixels(this, new Int32Rect(area.X - Thickness, area.Y - Thickness,
                    area.Width + Thickness * 2, area.Height + Thickness * 2));
                double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
                border.BorderThickness = new Thickness(Thickness / scale);
            };
        }
    }

    /// <summary>
    /// The small toolbar shown next to the capture area. It never takes focus, so the window
    /// being captured stays active while the user clicks its buttons.
    /// </summary>
    private sealed class ControlBar : Window
    {
        private readonly Int32Rect _area;
        private readonly TextBlock _status;
        private readonly Button _autoButton;

        public event Action? AutoClicked;
        public event Action? DoneClicked;
        public event Action? CancelClicked;

        public ControlBar(Int32Rect area)
        {
            _area = area;
            Title = "Shottr scrolling capture";
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.WidthAndHeight;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            // Start off screen. Position() moves the bar into place once its size is known.
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -10000;
            Top = -10000;
            SetResourceReference(BackgroundProperty, "SolidBackgroundFillColorBaseBrush");

            _status = new TextBlock
            {
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 16, 0),
                MinWidth = 220,
                MaxWidth = 420,
                TextWrapping = TextWrapping.Wrap,
            };
            _status.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");

            _autoButton = new Button { Content = "Auto-scroll", Margin = new Thickness(0, 0, 8, 0), MinWidth = 96 };
            _autoButton.Click += (_, _) => AutoClicked?.Invoke();
            var done = new Button { Content = "Done", Margin = new Thickness(0, 0, 8, 0), MinWidth = 80, ToolTip = "Enter" };
            done.SetResourceReference(StyleProperty, "AccentButtonStyle");
            done.Click += (_, _) => DoneClicked?.Invoke();
            var cancel = new Button { Content = "Cancel", MinWidth = 80, ToolTip = "Esc" };
            cancel.Click += (_, _) => CancelClicked?.Invoke();

            var row = new DockPanel { LastChildFill = true };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            buttons.Children.Add(_autoButton);
            buttons.Children.Add(done);
            buttons.Children.Add(cancel);
            DockPanel.SetDock(buttons, Dock.Right);
            row.Children.Add(buttons);
            row.Children.Add(_status);

            var frame = new Border { Padding = new Thickness(12, 10, 12, 10), BorderThickness = new Thickness(1), Child = row };
            frame.SetResourceReference(Border.BorderBrushProperty, "SurfaceStrokeColorDefaultBrush");
            Content = frame;

            SourceInitialized += (_, _) =>
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                Native.MakeCaptureOverlay(hwnd, clickThrough: false);
                Native.SetDarkTitleBar(hwnd, ThemeHelper.IsDarkMode);
            };
            Loaded += (_, _) => Position();
        }

        public void SetStatus(string text) => _status.Text = text;

        public void SetAuto(bool running)
        {
            _autoButton.IsEnabled = !running;
            _autoButton.Content = running ? "Scrolling…" : "Auto-scroll";
        }

        /// <summary>Puts the bar below the area, or above it, or inside its bottom edge when neither fits.</summary>
        private void Position()
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            Native.GetWindowRect(hwnd, out Native.RECT r);
            int w = r.Width, h = r.Height, gap = 10;

            var center = new Native.POINT { X = _area.X + _area.Width / 2, Y = _area.Y + _area.Height / 2 };
            IntPtr mon = Native.MonitorFromPoint(center, Native.MONITOR_DEFAULTTONEAREST);
            var info = new Native.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFO>() };
            Native.RECT work = Native.GetMonitorInfo(mon, ref info)
                ? info.rcWork
                : new Native.RECT { Left = _area.X, Top = _area.Y, Right = _area.X + _area.Width, Bottom = _area.Y + _area.Height };

            int x = Math.Clamp(_area.X + (_area.Width - w) / 2, work.Left, Math.Max(work.Left, work.Right - w));
            int y = _area.Y + _area.Height + gap;
            if (y + h > work.Bottom)
                y = _area.Y - gap - h;
            if (y < work.Top)
                y = Math.Min(work.Bottom, _area.Y + _area.Height) - gap - h;
            Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, x, y, 0, 0, Native.SWP_NOACTIVATE | SWP_NOSIZE);
        }

        private const uint SWP_NOSIZE = 0x0001;
    }
}
