using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using RevitFlux.Core.Session;

namespace RevitFlux.Plugin.UI;

/// <summary>What the status panel can ask of the add-in. Called on the panel's thread.</summary>
public interface IStatusActions
{
    void ToggleService();
    void OpenSettings();
}

/// <summary>
/// Small floating panel: whether RevitFlux listens, what Revit is doing for the assistant now,
/// and the last calls. It runs on its own thread (see <see cref="StatusPanelHost"/>) so it keeps
/// moving while a tool holds Revit's thread. It stays above Revit only while Revit is in front,
/// and hides while Revit is minimized.
/// </summary>
public partial class StatusPanel : Window
{
    private readonly ActivityLog _log;
    private readonly IStatusActions _actions;
    private readonly IntPtr _revitWindow;
    private readonly DispatcherTimer _clock;
    private readonly DispatcherTimer _follow;
    private bool _running;
    private int _port;
    private bool _collapsed;
    private bool _placed;
    private bool _userHidden;
    private bool _animating;
    private bool _pulsing;

    public StatusPanel(ActivityLog log, IStatusActions actions, IntPtr revitWindow, bool dark)
    {
        _log = log;
        _actions = actions;
        _revitWindow = revitWindow;
        InitializeComponent();
        Theme.Apply(this, dark);
        BrandImage.Source = IconFactory.CreateBrand(18);

        _clock = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _clock.Tick += (_, _) => Render(recent: false);
        _follow = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(400) };
        _follow.Tick += (_, _) => FollowRevit();

        _log.Changed += OnLogChanged;
        SourceInitialized += (_, _) => RoundCorners();
        Loaded += (_, _) => { Place(); _follow.Start(); };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) HidePanel(); };
        Render();
    }

    /// <summary>Shows the panel again after the user hid it.</summary>
    public void ShowPanel()
    {
        _userHidden = false;
        if (!IsVisible) Show();
        FollowRevit();
    }

    public void SetService(bool running, int port)
    {
        _running = running;
        _port = port;
        Render();
    }

    public void Shutdown()
    {
        _log.Changed -= OnLogChanged;
        _clock.Stop();
        _follow.Stop();
        Close();
    }

    private void OnLogChanged() => Dispatcher.BeginInvoke(new Action(() => Render()));

    /// <param name="recent">Rebuild the recent list too; the clock only moves the timers.</param>
    private void Render(bool recent = true)
    {
        var snapshot = _log.Snapshot();
        var now = DateTime.UtcNow;
        var current = snapshot.Active.FirstOrDefault(a => a.State == ActivityState.Running)
                      ?? snapshot.Active.FirstOrDefault();

        // Connection.
        StateDot.Fill = Brush(_running ? "SuccessText" : "TextDisabled");
        StateText.Text = !_running ? "Off"
            : current != null && _collapsed ? current.Title
            : "Listening";
        StateDetail.Text = !_running ? "The assistant cannot reach Revit"
            : current != null && _collapsed ? Duration(current.Elapsed(now))
            : $"Port {_port} · local only";
        SwitchButton.Content = _running ? "Turn off" : "Turn on";
        AutomationPropertiesHelper.SetName(SwitchButton, _running ? "Turn RevitFlux off" : "Turn RevitFlux on");
        Pulse(_running);

        // Now.
        var busy = current != null;
        if (busy)
        {
            var background = current!.State == ActivityState.Background;
            NowGlyph.Text = background ? "" : "";
            NowGlyph.Foreground = Brush("Accent");
            NowTitle.Text = current.Title;
            NowElapsed.Text = Duration(current.Elapsed(now));
            var waiting = snapshot.Active.Count - 1;
            NowDetail.Text = (background ? $"Running in the background as job {current.JobId}" : "Revit is working on it")
                             + (waiting > 0 ? $" · {waiting} more waiting" : "");
        }
        else
        {
            NowGlyph.Text = _running ? "" : "";
            NowGlyph.Foreground = Brush(_running ? "SuccessText" : "TextSecondary");
            NowTitle.Text = _running ? "Ready" : "Not running";
            NowElapsed.Text = "";
            NowDetail.Text = _running ? "Waiting for the assistant" : "Turn on to let the assistant work in this model";
        }
        Busy(busy && current!.State == ActivityState.Running);
        if (busy) { if (!_clock.IsEnabled) _clock.Start(); }
        else _clock.Stop();

        if (!recent) return;

        // Recent.
        Totals.Text = snapshot.Calls == 0 ? ""
            : $"{snapshot.Calls} call{(snapshot.Calls == 1 ? "" : "s")}"
              + (snapshot.Warnings > 0 ? $" · {snapshot.Warnings} warning{(snapshot.Warnings == 1 ? "" : "s")}" : "")
              + (snapshot.Errors > 0 ? $" · {snapshot.Errors} failed" : "");
        EmptyText.Visibility = snapshot.Recent.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RecentList.ItemsSource = snapshot.Recent.Select(Row).ToList();
        // The list keeps the last few calls: say so once it no longer holds all of them.
        var finished = snapshot.Calls - snapshot.Active.Count;
        Footer.Text = finished > snapshot.Recent.Count ? $"Last {snapshot.Recent.Count} of {finished}" : "";
    }

    private FrameworkElement Row(ActivityItem item)
    {
        var (glyph, brush, state) = item.State switch
        {
            ActivityState.Failed => ("", "ErrorText", "Failed"),
            ActivityState.Warning => ("", "WarningText", "Warning"),
            ActivityState.Background => ("", "Accent", "Background"),
            ActivityState.Running => ("", "Accent", "Running"),
            _ => ("", "SuccessText", "Done")
        };
        var grid = new Grid { Margin = new Thickness(12, 4, 12, 4) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new TextBlock
        {
            Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 14,
            Foreground = Brush(brush), Margin = new Thickness(0, 2, 10, 0), VerticalAlignment = VerticalAlignment.Top
        };
        var text = new StackPanel();
        text.Children.Add(new TextBlock
        {
            Text = item.Title, FontSize = 13, Foreground = Brush("TextPrimary"), TextTrimming = TextTrimming.CharacterEllipsis
        });
        if (!string.IsNullOrEmpty(item.Summary))
        {
            text.Children.Add(new TextBlock
            {
                Text = item.Summary, FontSize = 12, TextWrapping = TextWrapping.Wrap, MaxHeight = 34,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = Brush(item.State == ActivityState.Failed ? "ErrorText"
                    : item.State == ActivityState.Warning ? "WarningText" : "TextSecondary")
            });
        }
        var time = new TextBlock
        {
            Text = Duration(item.Elapsed(DateTime.UtcNow)), FontSize = 12, Foreground = Brush("TextSecondary"),
            Margin = new Thickness(8, 1, 0, 0), VerticalAlignment = VerticalAlignment.Top
        };
        Grid.SetColumn(text, 1);
        Grid.SetColumn(time, 2);
        grid.Children.Add(icon);
        grid.Children.Add(text);
        grid.Children.Add(time);
        AutomationPropertiesHelper.SetName(grid, $"{item.Title}, {state}{(item.Summary != null ? ", " + item.Summary : "")}");
        grid.ToolTip = $"{item.Tool} · started {item.StartedUtc.ToLocalTime():HH:mm:ss}";
        return grid;
    }

    public static string Duration(TimeSpan t) =>
        t.TotalSeconds < 0.1 ? "<0.1 s"
        : t.TotalSeconds < 10 ? $"{t.TotalSeconds:0.0} s"
        : t.TotalSeconds < 60 ? $"{t.TotalSeconds:0} s"
        : $"{(int)t.TotalMinutes} min {t.Seconds} s";

    private Brush Brush(string key) => (Brush)FindResource(key);

    // ---- Animations: a pulse while listening, a spinner and a sliding bar while busy.

    private void Pulse(bool on)
    {
        if (on == _pulsing) return;
        _pulsing = on;
        if (!on || SystemParameters.HighContrast || !SystemParameters.ClientAreaAnimation)
        {
            PulseScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            PulseScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            PulseRing.BeginAnimation(OpacityProperty, null);
            PulseRing.Opacity = 0;
            return;
        }
        var grow = new DoubleAnimation(0.6, 1.6, TimeSpan.FromSeconds(1.8)) { RepeatBehavior = RepeatBehavior.Forever };
        var fade = new DoubleAnimation(0.45, 0, TimeSpan.FromSeconds(1.8)) { RepeatBehavior = RepeatBehavior.Forever };
        PulseScale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        PulseScale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
        PulseRing.BeginAnimation(OpacityProperty, fade);
    }

    private void Busy(bool on)
    {
        ProgressTrack.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (on == _animating) return;
        _animating = on;
        var motion = SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;
        if (on && motion)
        {
            NowSpin.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.2)) { RepeatBehavior = RepeatBehavior.Forever });
            var width = Math.Max(200, Width - 50);
            ProgressBlock.BeginAnimation(Canvas.LeftProperty,
                new DoubleAnimation(-ProgressBlock.Width, width, TimeSpan.FromSeconds(1.4))
                {
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                });
        }
        else
        {
            NowSpin.BeginAnimation(RotateTransform.AngleProperty, null);
            ProgressBlock.BeginAnimation(Canvas.LeftProperty, null);
            if (on) Canvas.SetLeft(ProgressBlock, 0); // still show activity without motion
        }
    }

    // ---- Buttons.

    private void Switch_Click(object sender, RoutedEventArgs e) => _actions.ToggleService();
    private void Settings_Click(object sender, RoutedEventArgs e) => _actions.OpenSettings();
    private void Close_Click(object sender, RoutedEventArgs e) => HidePanel();

    private void Collapse_Click(object sender, RoutedEventArgs e)
    {
        _collapsed = !_collapsed;
        Details.Visibility = _collapsed ? Visibility.Collapsed : Visibility.Visible;
        CollapseGlyph.Text = _collapsed ? "" : "";
        var label = _collapsed ? "Show more" : "Show less";
        CollapseButton.ToolTip = label;
        AutomationPropertiesHelper.SetName(CollapseButton, label);
        Render();
    }

    private void HidePanel()
    {
        _userHidden = true;
        Hide();
    }

    // ---- Window placement and z-order, in device pixels.

    /// <summary>Bottom right of the monitor Revit is on, above the taskbar.</summary>
    private void Place()
    {
        if (_placed) return;
        _placed = true;
        var hwnd = new WindowInteropHelper(this).Handle;
        var monitor = MonitorFromWindow(_revitWindow != IntPtr.Zero ? _revitWindow : hwnd, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
        if (!GetMonitorInfo(monitor, ref info)) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        var w = (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX);
        var h = (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY);
        var margin = (int)(16 * dpi.DpiScaleX);
        SetWindowPos(hwnd, IntPtr.Zero, info.Work.Right - w - margin, info.Work.Bottom - h - margin - (int)(28 * dpi.DpiScaleY),
            0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
    }

    /// <summary>Above Revit while Revit (or one of its dialogs) is in front; hidden while it is minimized.</summary>
    private void FollowRevit()
    {
        if (_userHidden) return;
        if (_revitWindow != IntPtr.Zero && IsIconic(_revitWindow))
        {
            if (IsVisible) Hide();
            return;
        }
        if (!IsVisible) Show();
        GetWindowThreadProcessId(GetForegroundWindow(), out var pid);
        var front = pid == (uint)Process.GetCurrentProcess().Id;
        if (Topmost != front) Topmost = front;
    }

    private void RoundCorners()
    {
        try
        {
            var preference = 2; // DWMWCP_ROUND; ignored before Windows 11
            DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 33, ref preference, sizeof(int));
        }
        catch { /* older Windows */ }
    }

    private const uint SwpNoSize = 0x0001, SwpNoZOrder = 0x0004, SwpNoActivate = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Rect Monitor; public Rect Work; public uint Flags; }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}

internal static class AutomationPropertiesHelper
{
    public static void SetName(DependencyObject element, string name) =>
        System.Windows.Automation.AutomationProperties.SetName(element, name);
}
