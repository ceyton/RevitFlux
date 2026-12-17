using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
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
    AutoApproveState AutoApprove { get; }
    void StopAutoApprove();
    /// <summary>The delegation in force (title, detail), or null.</summary>
    (string Title, string Detail)? Delegation { get; }
    void StopDelegation();
    /// <summary>Selects (zoom: and zooms to) elements on Revit's thread; <paramref name="done"/> gets one
    /// line back, on Revit's thread.</summary>
    void SelectElements(IReadOnlyList<long> ids, bool zoom, string? document, Action<string> done);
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
    private readonly DispatcherTimer _delegationClock;
    private bool _running;
    private int _port;
    private bool _collapsed;
    private bool _placed;
    private bool _userHidden;
    private bool _animating;
    private bool _pulsing;
    // The recent row that is open, and the answer to its last Select/Zoom click.
    private int _expanded;
    private string? _selectMessage;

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
        _delegationClock = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(30) };
        _delegationClock.Tick += (_, _) => Render(recent: false);

        _log.Changed += OnLogChanged;
        SourceInitialized += (_, _) =>
        {
            RoundCorners();
            // Dragged by its header: remember where the user left it.
            HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(OnMessage);
        };
        // SizeChanged comes before the window itself is resized: check after layout.
        SizeChanged += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(KeepOnScreen));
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

    public void Refresh() => Render();

    /// <summary>Opens a recent call's details, as a click on its row does.</summary>
    public void ShowDetails(int activityId)
    {
        _expanded = activityId;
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
    private int _newestId = -1;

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
            : _port > 0 ? $"Port {_port} · local only" : "Pipe · local only";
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

        // Auto mode.
        var auto = _actions.AutoApprove;
        AutoBanner.Visibility = auto.On && _running ? Visibility.Visible : Visibility.Collapsed;
        if (auto.On)
            AutoDetail.Text = (auto.Approved == 0 ? "Nothing allowed yet" : $"{auto.Approved} change{(auto.Approved == 1 ? "" : "s")} allowed")
                              + $" · since {auto.SinceUtc.ToLocalTime():HH:mm}";
        // Delegation: named operations run without a dialog until it ends or the user stops it.
        var delegation = _actions.Delegation;
        DelegationBanner.Visibility = delegation != null && _running ? Visibility.Visible : Visibility.Collapsed;
        if (delegation != null)
        {
            DelegationTitle.Text = delegation.Value.Title;
            DelegationDetail.Text = delegation.Value.Detail;
            // Ends on time even when nothing else happens: look again each half minute.
            if (!_delegationClock.IsEnabled) _delegationClock.Start();
        }
        else _delegationClock.Stop();
        if (busy) { if (!_clock.IsEnabled) _clock.Start(); }
        else _clock.Stop();

        if (!recent) return;

        // Recent.
        Totals.Text = snapshot.Calls == 0 ? ""
            : $"{snapshot.Calls} call{(snapshot.Calls == 1 ? "" : "s")}"
              + (snapshot.Warnings > 0 ? $" · {snapshot.Warnings} warning{(snapshot.Warnings == 1 ? "" : "s")}" : "")
              + (snapshot.Errors > 0 ? $" · {snapshot.Errors} failed" : "");
        EmptyText.Visibility = snapshot.Recent.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        // A plain panel: each row is a real button for the keyboard and screen readers (an
        // ItemsControl would wrap it in a list item).
        RecentList.Children.Clear();
        foreach (var item in snapshot.Recent) RecentList.Children.Add(Row(item));
        // A new call goes on top: show it, even when the list was scrolled down.
        var newestId = snapshot.Recent.Count > 0 ? snapshot.Recent[0].Id : -1;
        if (newestId != _newestId) RecentScroll.ScrollToTop();
        _newestId = newestId;
        // The list keeps the last few calls: say so once it no longer holds all of them.
        var finished = snapshot.Calls - snapshot.Active.Count;
        Footer.Text = finished > snapshot.Recent.Count ? $"Last {snapshot.Recent.Count} of {finished}" : "";
    }

    private FrameworkElement Row(ActivityItem item)
    {
        var open = item.Id == _expanded;
        var line = RowLine(item);
        // The details sit below the button, not inside it: their own buttons must not be nested in it.
        var button = new Button
        {
            Style = (Style)FindResource("RowButton"),
            Content = line,
            ToolTip = $"{item.Tool} · started {item.StartedUtc.ToLocalTime():HH:mm:ss} · click for details"
        };
        System.Windows.Automation.AutomationProperties.SetName(button,
            System.Windows.Automation.AutomationProperties.GetName(line) + (open ? ", details shown" : ""));
        button.Click += (_, _) =>
        {
            _expanded = open ? 0 : item.Id;
            _selectMessage = null;
            Render();
        };
        if (!open) return button;
        var row = new StackPanel();
        row.Children.Add(button);
        row.Children.Add(DetailPanel(item));
        return row;
    }

    /// <summary>What a call did: the error, changes, warnings, dialogs and approvals, with
    /// buttons to select or zoom to the elements and to copy it all.</summary>
    private FrameworkElement DetailPanel(ActivityItem item)
    {
        var d = item.Detail;
        var panel = new StackPanel { Margin = new Thickness(40, 0, 16, 8) };
        void Line(string text, string brush = "TextSecondary") => panel.Children.Add(new TextBlock
        {
            Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0),
            Foreground = Brush(brush)
        });

        if (item.Error != null && item.Error != item.Summary) Line(item.Error, "ErrorText");
        if (d != null && d.ShowsSteps) panel.Children.Add(StepList(d.Steps));
        if (d != null)
        {
            var changes = new List<string>();
            if (d.AddedCount > 0) changes.Add($"{d.AddedCount} added");
            if (d.ModifiedCount > 0) changes.Add($"{d.ModifiedCount} modified");
            if (d.DeletedCount > 0) changes.Add($"{d.DeletedCount} deleted");
            if (changes.Count > 0) Line("Model: " + string.Join(" · ", changes), "TextPrimary");
            foreach (var w in d.Warnings) Line($"Warning: {w.Text}" + (w.Count > 1 ? $" (×{w.Count})" : ""), "WarningText");
            foreach (var dialog in d.Dialogs) Line($"Dialog: {dialog}");
            // With steps shown, approvals are among them.
            if (!d.ShowsSteps) foreach (var approval in d.Approvals) Line(approval);
        }
        if (panel.Children.Count == 0) Line(item.State is ActivityState.Failed or ActivityState.Declined ? "Nothing changed." : "Read only: nothing changed in the model.");

        var ids = d == null ? new List<long>()
            : d.Selectable.Count > 0 ? d.Selectable.ToList()
            : d.Warnings.SelectMany(w => w.Ids).Distinct().ToList();
        var actions = new WrapPanel { Margin = new Thickness(-8, 4, 0, 0) };
        if (ids.Count > 0)
        {
            var what = d!.Selectable.Count > 0 ? "" : " warned";
            actions.Children.Add(ActionButton($"Select{what} ({ids.Count})", () => Select(item, ids, zoom: false)));
            actions.Children.Add(ActionButton("Zoom to", () => Select(item, ids, zoom: true)));
        }
        actions.Children.Add(ActionButton("Copy", () => CopyDetail(item)));
        panel.Children.Add(actions);
        if (_selectMessage != null) Line(_selectMessage, "TextPrimary");
        return panel;
    }

    /// <summary>The task's steps, earlier calls of the same plan included: a mark (done, failed,
    /// skipped), the stage and one line.</summary>
    private FrameworkElement StepList(IReadOnlyList<Core.Tasks.TaskStep> steps)
    {
        var list = new StackPanel { Margin = new Thickness(0, 2, 0, 4) };
        foreach (var step in steps)
        {
            var (glyph, brush, state) = step.State switch
            {
                Core.Tasks.StepState.Done => ("\uE73E", "SuccessText", "done"),
                Core.Tasks.StepState.Failed => ("\uE711", "ErrorText", "failed"),
                _ => ("\uE738", "TextSecondary", "skipped")
            };
            var grid = new Grid { Margin = new Thickness(0, 2, 0, 0) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var mark = new TextBlock
            {
                Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 11,
                Foreground = Brush(brush), Margin = new Thickness(0, 2, 0, 0)
            };
            var stage = new TextBlock
            {
                Text = step.Label, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Brush("TextPrimary"),
                Margin = new Thickness(0, 0, 6, 0)
            };
            var text = new TextBlock { Text = step.Text, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Brush("TextSecondary") };
            Grid.SetColumn(stage, 1);
            Grid.SetColumn(text, 2);
            grid.Children.Add(mark);
            grid.Children.Add(stage);
            grid.Children.Add(text);
            AutomationPropertiesHelper.SetName(grid, $"{step.Label}, {state}: {step.Text}");
            list.Children.Add(grid);
        }
        return list;
    }

    private Button ActionButton(string text, Action click)
    {
        var b = new Button { Content = text, Style = (Style)FindResource("LinkButton") };
        b.Click += (_, e) => { e.Handled = true; click(); };
        return b;
    }

    private void Select(ActivityItem item, IReadOnlyList<long> ids, bool zoom)
    {
        _selectMessage = "Working…";
        Render();
        var id = item.Id;
        _actions.SelectElements(ids, zoom, item.Detail?.Document, message => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_expanded != id) return;
            _selectMessage = message;
            Render();
        })));
    }

    private void CopyDetail(ActivityItem item)
    {
        var text = new StringBuilder();
        text.AppendLine($"{item.Tool} · {item.State} · {item.StartedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {Duration(item.Elapsed(DateTime.UtcNow))}");
        if (item.Error != null) text.AppendLine(item.Error);
        else if (item.Summary != null) text.AppendLine(item.Summary);
        var d = item.Detail;
        if (d != null)
        {
            if (d.AddedCount > 0) text.AppendLine($"Added ({d.AddedCount}): {string.Join(", ", d.Added)}");
            if (d.ModifiedCount > 0) text.AppendLine($"Modified ({d.ModifiedCount}): {string.Join(", ", d.Modified)}");
            if (d.DeletedCount > 0) text.AppendLine($"Deleted ({d.DeletedCount}): {string.Join(", ", d.Deleted)}");
            foreach (var w in d.Warnings) text.AppendLine($"Warning ×{w.Count}: {w.Text} [{string.Join(", ", w.Ids)}]");
            foreach (var dialog in d.Dialogs) text.AppendLine($"Dialog: {dialog}");
            foreach (var approval in d.Approvals) text.AppendLine(approval);
            if (d.ShowsSteps)
                foreach (var step in d.Steps) text.AppendLine($"{step.AtUtc.ToLocalTime():HH:mm:ss} {step.Label} ({step.State.ToString().ToLowerInvariant()}): {step.Text}");
        }
        try
        {
            Clipboard.SetText(text.ToString());
            _selectMessage = "Copied.";
        }
        catch { _selectMessage = "The clipboard is busy. Try again."; }
        Render();
    }

    private FrameworkElement RowLine(ActivityItem item)
    {
        var (glyph, brush, state) = item.State switch
        {
            ActivityState.Failed => ("", "ErrorText", "Failed"),
            ActivityState.Warning => ("", "WarningText", "Warning"),
            ActivityState.Declined => ("", "TextSecondary", "Declined"),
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
    private void StopAuto_Click(object sender, RoutedEventArgs e)
    {
        _actions.StopAutoApprove();
        Render();
    }

    private void StopDelegation_Click(object sender, RoutedEventArgs e)
    {
        _actions.StopDelegation();
        Render();
    }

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

    /// <summary>Where the user last left it, if that is still on a monitor; else bottom right of the
    /// monitor Revit is on, above the taskbar.</summary>
    private void Place()
    {
        if (_placed) return;
        _placed = true;
        var hwnd = new WindowInteropHelper(this).Handle;
        var saved = SavedPosition();
        if (saved != null && MonitorFromPoint(new Point32 { X = saved.Value.x, Y = saved.Value.y }, 0) != IntPtr.Zero)
        {
            SetWindowPos(hwnd, IntPtr.Zero, saved.Value.x, saved.Value.y, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
        }
        else
        {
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
        KeepOnScreen();
        GetWindowRect(hwnd, out var r);
        _bottom = r.Bottom;
    }

    private int _bottom;

    /// <summary>
    /// The panel changes height as calls come and details open. In the lower half of the screen it
    /// grows upward (its bottom edge stays put), in the upper half downward; it never leaves the
    /// monitor's work area.
    /// </summary>
    private void KeepOnScreen()
    {
        if (!_placed) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var r)) return;
        var info = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
        if (!GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref info)) return;
        var h = (int)Math.Ceiling(ActualHeight * VisualTreeHelper.GetDpi(this).DpiScaleY);
        var top = r.Top;
        var lowerHalf = _bottom != 0 && (r.Top + _bottom) / 2 > (info.Work.Top + info.Work.Bottom) / 2;
        if (lowerHalf) top = _bottom - h;
        top = Math.Max(info.Work.Top, Math.Min(top, info.Work.Bottom - h));
        if (top != r.Top)
            SetWindowPos(hwnd, IntPtr.Zero, r.Left, top, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
        _bottom = top + h;
    }

    private IntPtr OnMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WmExitSizeMove = 0x0232;
        if (msg == WmExitSizeMove && GetWindowRect(hwnd, out var r))
        {
            _bottom = r.Bottom;
            SavePosition(r.Left, r.Top);
        }
        return IntPtr.Zero;
    }

    private static (int x, int y)? SavedPosition()
    {
        try
        {
            var p = RevitFlux.Core.Security.CortexSettings.Load().StatusPanelPosition;
            return p != null && p.Length == 2 ? (p[0], p[1]) : null;
        }
        catch { return null; }
    }

    private static void SavePosition(int x, int y)
    {
        try
        {
            var settings = RevitFlux.Core.Security.CortexSettings.Load();
            settings.StatusPanelPosition = new[] { x, y };
            settings.Save();
        }
        catch { /* the position is a convenience */ }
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
    private struct Point32 { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Rect Monitor; public Rect Work; public uint Flags; }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(Point32 point, uint flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);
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
