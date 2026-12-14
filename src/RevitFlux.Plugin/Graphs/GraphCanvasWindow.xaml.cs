using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Graphs;
using RevitFlux.Plugin.UI;

namespace RevitFlux.Plugin.Graphs;

/// <summary>What the canvas asks of the add-in. Members may be called from the canvas thread.</summary>
public interface IGraphActions
{
    CallHistory History { get; }
    GraphStore Store { get; }
    /// <summary>Tools that can be nodes: the ones that change the model.</summary>
    IReadOnlyList<string> ToolNames();
    /// <summary>Runs a graph on Revit's thread and waits: the graph tool's reply with node states.</summary>
    JObject Run(FluxGraph graph, string key, bool replace, IReadOnlyCollection<string> muted);
    /// <summary>Keeps what the last run with this key made: the next run adds new elements.</summary>
    void Bake(string key);
    void Select(IReadOnlyList<long> ids, Action<string> done);
}

/// <summary>
/// The node canvas: recorded calls become nodes, their inputs become editable and can be driven
/// by sliders; Run plays the graph in Revit as one undo step, Live re-runs on every change and
/// replaces what the last run made. Runs on its own thread (see <see cref="GraphCanvasHost"/>).
/// </summary>
public partial class GraphCanvasWindow : Window
{
    private readonly IGraphActions _actions;
    private readonly bool _dark;
    private readonly NodeCanvas _canvas = new NodeCanvas();
    private readonly DispatcherTimer _liveTimer;
    private readonly HashSet<string> _muted = new HashSet<string>();
    private readonly HashSet<int> _checkedCalls = new HashSet<int>();
    private string _key = NewKey();
    private bool _dirty;
    private bool _running;
    private bool _runAgain;
    private bool _loading;
    private bool _forceClose;

    public GraphCanvasWindow(IGraphActions actions, bool dark)
    {
        _actions = actions;
        _dark = dark;
        InitializeComponent();
        Theme.Apply(this, dark);
        BrandImage.Source = IconFactory.CreateBrand(20);

        CanvasHost.Children.Insert(0, _canvas);
        _canvas.Changed += OnCanvasChanged;
        _canvas.ZoomChanged += () => ZoomText.Text = $"{Math.Round(_canvas.Zoom * 100)}%";
        _canvas.MenuOpening += FillNodeMenu;
        _canvas.MessageRequested += text => SetStatus(text, "WarningText");
        _canvas.Catalog = Catalog;
        ZoomText.Text = "100%";

        _liveTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(220) };
        _liveTimer.Tick += (_, _) => { _liveTimer.Stop(); Run(); };

        _actions.History.Changed += () => Dispatcher.BeginInvoke(new Action(FillHistory));
        PreviewKeyDown += OnKeys;
        Closing += OnClosing;

        FillPalette();
        FillTools();
        FillHistory();
        Load(null);
        SetStatus("Ready. Nothing has run yet.", "TextSecondary");
    }

    /// <summary>Shown when something on the canvas thread failed; the window stays usable.</summary>
    public void ShowError(Exception ex)
    {
        SetStatus("Something went wrong in the canvas: " + ex.Message, "ErrorText");
    }

    private static string NewKey() => GraphTool.CanvasToken + ":" + Guid.NewGuid().ToString("N");

    // ---------- Graph ----------

    /// <summary>Opens a graph (null: a new, empty one). Asks first when the current one has unsaved changes.</summary>
    public void Load(FluxGraph? graph)
    {
        if (_dirty && _canvas.Graph.Nodes.Count > 0 && !ConfirmDiscard()) return;
        _loading = true;
        try
        {
            graph ??= new FluxGraph { Name = "Untitled" };
            _canvas.Load(graph);
            _muted.Clear();
            _key = NewKey();
            NameBox.Text = graph.Name;
            SetDirty(false);
            UpdateEmpty();
            SetStatus(graph.Nodes.Count == 0 ? "New graph." : $"Opened '{graph.Name}': {graph.Nodes.Count} nodes. Press Run to play it in Revit.", "TextSecondary");
        }
        finally { _loading = false; }
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(_canvas.FitAll));
    }

    private bool ConfirmDiscard()
    {
        var answer = MessageBox.Show(this, $"Save the changes to '{_canvas.Graph.Name}' first?", "RevitFlux Canvas",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        if (answer == MessageBoxResult.Cancel) return false;
        if (answer == MessageBoxResult.Yes) return Save();
        return true;
    }

    private void SetDirty(bool dirty)
    {
        _dirty = dirty;
        DirtyText.Text = dirty ? "Not saved" : _actions.Store.Exists(_canvas.Graph.Name) ? "Saved" : "";
        Title = (dirty ? "• " : "") + _canvas.Graph.Name + " - RevitFlux Canvas";
    }

    private void UpdateEmpty() => EmptyState.Visibility = _canvas.Graph.Nodes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void OnCanvasChanged(bool affectsRun)
    {
        if (_loading) return;
        SetDirty(true);
        UpdateEmpty();
        // Throttled, not debounced: a slider being dragged updates Revit as it goes; runs that
        // would overlap are folded into one that starts when the current one ends.
        if (affectsRun && LiveSwitch.IsChecked == true && !_liveTimer.IsEnabled) _liveTimer.Start();
    }

    private void OnNameChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        _canvas.Graph.Name = NameBox.Text.Trim().Length == 0 ? "Untitled" : NameBox.Text.Trim();
        SetDirty(true);
    }

    private bool Save()
    {
        try
        {
            var path = _actions.Store.Save(_canvas.Graph);
            SetDirty(false);
            SetStatus($"Saved to {path}", "SuccessText");
            return true;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            SetStatus("Could not save: " + ex.Message, "ErrorText");
            return false;
        }
    }

    // ---------- Run ----------

    private void Run()
    {
        if (_canvas.Graph.Nodes.Count == 0)
        {
            SetStatus("Nothing to run. Add calls from History or nodes from Add nodes.", "TextSecondary");
            return;
        }
        if (_running)
        {
            _runAgain = true;
            return;
        }
        NodeView.CommitFocused();
        _running = true;
        _runAgain = false;
        RunText.Text = "Running…";
        RunGlyph.Text = "";
        SetStatus("Running in Revit…", "Accent");
        var graph = _canvas.Graph.Clone();
        var key = _key;
        var muted = _muted.ToList();
        var clock = Stopwatch.StartNew();
        Task.Run(() =>
        {
            try { return _actions.Run(graph, key, true, muted); }
            catch (Exception ex) { return new JObject { ["success"] = false, ["error"] = ex.Message }; }
        }).ContinueWith(t => Dispatcher.BeginInvoke(new Action(() => Finished(t.Result, clock.ElapsedMilliseconds))));
    }

    private void Finished(JObject result, long ms)
    {
        _running = false;
        RunText.Text = "Run";
        RunGlyph.Text = "";
        _canvas.ShowRun(result["nodes"] as JObject);
        foreach (var id in _muted) _canvas.View(id)?.SetState(NodeStatus.Skipped, "Muted: skipped on runs");
        if (result["success"]?.Value<bool>() == true)
        {
            var parts = new List<string>();
            var added = result["added"]?.Value<int>() ?? 0;
            var modified = result["modified"]?.Value<int>() ?? 0;
            var replaced = result["replaced"]?.Value<int>() ?? 0;
            if (added > 0) parts.Add($"{added} added");
            if (modified > 0) parts.Add($"{modified} changed");
            if (replaced > 0) parts.Add($"{replaced} from the last run replaced");
            var calls = result["toolCalls"]?.Value<int>() ?? 0;
            parts.Add($"{calls} tool call{(calls == 1 ? "" : "s")}");
            SetStatus($"Ran in {ms / 1000.0:0.0} s · {string.Join(" · ", parts)}. One undo step in Revit.", "SuccessText");
        }
        else
        {
            var error = result["error"]?.ToString() ?? "The run failed";
            var rolledBack = result["rolledBack"]?.Value<bool>() == true ? " Nothing was changed: the run was rolled back." : "";
            SetStatus(error + rolledBack, "ErrorText");
        }
        if (_runAgain) Run();
    }

    private void SetStatus(string text, string brush)
    {
        StatusText.Text = text;
        StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, brush);
        StatusText.ToolTip = text;
    }

    // ---------- Toolbar ----------

    private void OnRun(object sender, RoutedEventArgs e) => Run();

    private void OnLiveChanged(object sender, RoutedEventArgs e)
    {
        if (LiveSwitch.IsChecked == true)
        {
            SetStatus("Live: every change runs the graph again and replaces what the last run made. Keep stops replacing.", "Accent");
            Run();
        }
        else
        {
            _liveTimer.Stop();
            SetStatus("Live is off. Press Run to play the graph.", "TextSecondary");
        }
    }

    private void OnBake(object sender, RoutedEventArgs e)
    {
        var key = _key;
        Task.Run(() => _actions.Bake(key));
        _key = NewKey();
        _canvas.ClearRun();
        SetStatus("Kept. The elements of the last run stay in the model; the next run makes new ones.", "SuccessText");
    }

    private void OnSave(object sender, RoutedEventArgs e) => Save();

    private void OnNew(object sender, RoutedEventArgs e) => Load(null);

    private void OnOpen(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = OpenButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        var entries = _actions.Store.List();
        if (entries.Count == 0) menu.Items.Add(new MenuItem { Header = "No saved graphs yet", IsEnabled = false });
        foreach (var entry in entries.Take(30))
        {
            var item = new MenuItem { Header = entry.Name, InputGestureText = entry.ModifiedUtc.ToLocalTime().ToString("MMM d, HH:mm") };
            var name = entry.Name;
            item.Click += (_, _) =>
            {
                try
                {
                    var graph = _actions.Store.Load(name);
                    if (graph != null) Load(graph);
                }
                catch (Exception ex) when (ex is System.IO.IOException or Newtonsoft.Json.JsonException)
                {
                    SetStatus($"Could not open '{name}': {ex.Message}", "ErrorText");
                }
            };
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var folder = new MenuItem { Header = "Open the graphs folder" };
        folder.Click += (_, _) =>
        {
            System.IO.Directory.CreateDirectory(_actions.Store.Folder);
            Process.Start(new ProcessStartInfo(_actions.Store.Folder) { UseShellExecute = true });
        };
        menu.Items.Add(folder);
        menu.IsOpen = true;
    }

    private void OnToggleSidebar(object sender, RoutedEventArgs e)
    {
        var show = Sidebar.Visibility != Visibility.Visible;
        Sidebar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        SidebarColumn.Width = show ? new GridLength(300) : new GridLength(0);
    }

    private void OnZoomIn(object sender, RoutedEventArgs e) => _canvas.ZoomBy(1.2);
    private void OnZoomOut(object sender, RoutedEventArgs e) => _canvas.ZoomBy(1 / 1.2);
    private void OnFit(object sender, RoutedEventArgs e) => _canvas.FitAll();

    private void OnTab(object sender, RoutedEventArgs e)
    {
        if (HistoryScroll == null) return;
        var history = HistoryTab.IsChecked == true;
        HistoryScroll.Visibility = history ? Visibility.Visible : Visibility.Collapsed;
        HistoryFooter.Visibility = history ? Visibility.Visible : Visibility.Collapsed;
        NodesScroll.Visibility = history ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnKeys(object sender, KeyEventArgs e)
    {
        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        if (!ctrl) return;
        switch (e.Key)
        {
            case Key.S: Save(); e.Handled = true; break;
            case Key.Enter: Run(); e.Handled = true; break;
            case Key.N: Load(null); e.Handled = true; break;
            case Key.O: OnOpen(this, new RoutedEventArgs()); e.Handled = true; break;
        }
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_forceClose) return;
        if (_dirty && _canvas.Graph.Nodes.Count > 0 && !ConfirmDiscard()) { e.Cancel = true; return; }
        // The host keeps one window: hide it, keep its state.
        e.Cancel = true;
        _liveTimer.Stop();
        LiveSwitch.IsChecked = false;
        Hide();
    }

    /// <summary>Closes for real (Revit shuts down).</summary>
    public void CloseNow()
    {
        _forceClose = true;
        Close();
    }

    // ---------- History ----------

    private void FillHistory()
    {
        HistoryList.Children.Clear();
        var calls = _actions.History.Snapshot();
        _checkedCalls.IntersectWith(calls.Select(c => c.Id));
        if (calls.Count == 0)
        {
            var empty = new StackPanel { Margin = new Thickness(8, 16, 8, 0) };
            empty.Children.Add(new TextBlock { Text = "No calls yet", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
            var hint = new TextBlock { Text = "When the assistant creates or changes something in Revit, each call shows here, grouped by task. Pick calls and add them to the canvas to run them again with other values.", TextWrapping = TextWrapping.Wrap, FontSize = 12 };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            empty.Children.Add(hint);
            HistoryList.Children.Add(empty);
            UpdateSelectionText();
            return;
        }

        foreach (var task in calls.GroupBy(c => c.Task).OrderByDescending(g => g.Key))
        {
            var list = task.ToList();
            var header = new Grid { Margin = new Thickness(8, 12, 4, 4) };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var title = new TextBlock { Text = $"Task {task.Key} · {list[0].AtUtc.ToLocalTime():HH:mm}", FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            header.Children.Add(title);
            var all = new Button { Content = "Select all", FontSize = 12, Padding = new Thickness(8, 2, 8, 2) };
            all.SetResourceReference(FrameworkElement.StyleProperty, "MenuRow");
            all.SetResourceReference(Control.ForegroundProperty, "Accent");
            AutomationProperties.SetName(all, $"Select all calls of task {task.Key}");
            all.Click += (_, _) =>
            {
                var every = list.All(c => _checkedCalls.Contains(c.Id));
                foreach (var c in list) { if (every) _checkedCalls.Remove(c.Id); else _checkedCalls.Add(c.Id); }
                FillHistory();
            };
            Grid.SetColumn(all, 1);
            header.Children.Add(all);
            HistoryList.Children.Add(header);

            foreach (var call in list)
            {
                var row = new CheckBox { IsChecked = _checkedCalls.Contains(call.Id), Margin = new Thickness(8, 4, 8, 4) };
                row.SetResourceReference(FrameworkElement.StyleProperty, "Check");
                var texts = new StackPanel();
                texts.Children.Add(new TextBlock { Text = call.Title, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis });
                var detail = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
                detail.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
                detail.Text = $"{call.AtUtc.ToLocalTime():HH:mm:ss}" + (string.IsNullOrEmpty(call.Summary) ? "" : " · " + call.Summary);
                texts.Children.Add(detail);
                row.Content = texts;
                row.ToolTip = Preview(call.Args);
                AutomationProperties.SetName(row, $"{call.Title}, {detail.Text}");
                var id = call.Id;
                row.Checked += (_, _) => { _checkedCalls.Add(id); UpdateSelectionText(); };
                row.Unchecked += (_, _) => { _checkedCalls.Remove(id); UpdateSelectionText(); };
                HistoryList.Children.Add(row);
            }
        }
        UpdateSelectionText();
    }

    private static string Preview(JObject args)
    {
        var text = args.ToString(Newtonsoft.Json.Formatting.Indented);
        return text.Length <= 900 ? text : text.Substring(0, 899) + "…";
    }

    private void UpdateSelectionText()
    {
        var n = _checkedCalls.Count;
        SelectionText.Text = n == 0 ? "Pick calls to add" : $"{n} call{(n == 1 ? "" : "s")} picked";
        AddCallsButton.IsEnabled = n > 0;
    }

    private void OnAddCalls(object sender, RoutedEventArgs e)
    {
        var calls = _actions.History.Find(_checkedCalls);
        if (calls.Count == 0) return;
        var wasEmpty = _canvas.Graph.Nodes.Count == 0;
        var nodes = GraphBuilder.AddCalls(_canvas.Graph, calls, 0, 0);
        if (wasEmpty && (_canvas.Graph.Name == "Untitled" || string.IsNullOrWhiteSpace(_canvas.Graph.Name)))
        {
            _loading = true;
            NameBox.Text = _canvas.Graph.Name = $"Task {calls[0].Task}";
            _loading = false;
        }
        _canvas.AddPlaced(nodes);
        _checkedCalls.Clear();
        FillHistory();
        var wired = _canvas.Graph.Wires.Count(w => nodes.Any(n => n.Id == w.To));
        SetStatus($"Added {nodes.Count} node{(nodes.Count == 1 ? "" : "s")}" +
                  (wired > 0 ? $", {wired} wired to the elements earlier calls made" : "") +
                  ". Edit values, or use a node's menu to drive them with sliders.", "SuccessText");
        UpdateEmpty();
    }

    // ---------- Palette ----------

    private static readonly (NodeKind kind, string title, string detail)[] ValueKinds =
    {
        (NodeKind.Number, "Number slider", "A number you drag: lengths, counts, angles"),
        (NodeKind.Toggle, "Toggle", "On or off"),
        (NodeKind.Text, "Text", "A name, a type, a parameter value"),
        (NodeKind.Point, "Point", "x, y, z in mm, from numbers or lists"),
        (NodeKind.Series, "Series", "start, start + step, ... : a list"),
        (NodeKind.Range, "Range", "count values from one number to another"),
        (NodeKind.Expression, "Formula", "Math on inputs: a * 2 + b"),
        (NodeKind.Item, "List item", "Pick one item of a list by its index (0 is the first, -1 the last)"),
        (NodeKind.Watch, "Watch", "Shows what flows through a wire"),
    };

    private static GraphNode Make(NodeKind kind)
    {
        var node = new GraphNode { Kind = kind };
        switch (kind)
        {
            case NodeKind.Number:
                node.Value = 1000; node.Min = 0; node.Max = 5000; node.Step = 50;
                break;
            case NodeKind.Text:
                node.Text = "";
                break;
            case NodeKind.Expression:
                node.Text = "a * 2";
                break;
        }
        node.EnsurePorts();
        return node;
    }

    private void AddValue(NodeKind kind)
    {
        var node = Make(kind);
        if (node.IsParameter) node.Name = GraphBuilder.UniqueName(_canvas.Graph, ValueKinds.First(v => v.kind == kind).title.Split(' ')[0]);
        _canvas.AddNode(node);
        UpdateEmpty();
    }

    private void FillPalette()
    {
        foreach (var (kind, title, detail) in ValueKinds)
        {
            var row = NodeCanvas.MenuRow(NodeView.Glyph(kind), title, detail);
            row.Click += (_, _) => AddValue(kind);
            Palette.Children.Add(row);
        }
    }

    private void FillTools()
    {
        ToolList.Children.Clear();
        var words = (ToolSearch?.Text ?? "").Trim().ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var name in _actions.ToolNames().Where(n => words.All(w => n.Contains(w))).Take(80))
        {
            var row = NodeCanvas.MenuRow(NodeView.Glyph(NodeKind.Tool), GraphNode.Friendly(name), name);
            var tool = name;
            row.Click += (_, _) => AddTool(tool, null);
            ToolList.Children.Add(row);
        }
    }

    private void OnToolSearch(object sender, TextChangedEventArgs e) => FillTools();

    private void AddTool(string tool, Point? at)
    {
        var view = _canvas.AddNode(new GraphNode { Kind = NodeKind.Tool, Tool = tool, Args = new JObject() }, at);
        UpdateEmpty();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => EditArguments(view)));
    }

    private IEnumerable<(string title, string glyph, string detail, Func<GraphNode> make)> Catalog()
    {
        foreach (var (kind, title, detail) in ValueKinds)
        {
            var k = kind;
            yield return (title, NodeView.Glyph(kind), detail, () =>
            {
                var node = Make(k);
                if (node.IsParameter) node.Name = GraphBuilder.UniqueName(_canvas.Graph, title.Split(' ')[0]);
                return node;
            });
        }
        foreach (var name in _actions.ToolNames())
        {
            var tool = name;
            yield return (GraphNode.Friendly(name), NodeView.Glyph(NodeKind.Tool), name, () => new GraphNode { Kind = NodeKind.Tool, Tool = tool, Args = new JObject() });
        }
    }

    // ---------- Node menu ----------

    private void FillNodeMenu(NodeView view, ContextMenu menu)
    {
        var node = view.Node;
        MenuItem Item(string header, string glyph, Action action, string? gesture = null, bool enabled = true)
        {
            var item = new MenuItem
            {
                Header = header,
                InputGestureText = gesture ?? "",
                IsEnabled = enabled,
                Icon = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 14 }
            };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
            return item;
        }

        if (node.Kind == NodeKind.Tool)
        {
            Item(view.LastAdded.Count > 0 ? $"Select in Revit ({view.LastAdded.Count})" : "Select in Revit", "", () =>
                _actions.Select(view.LastAdded.ToList(), text => Dispatcher.BeginInvoke(new Action(() => SetStatus(text, "TextSecondary")))),
                enabled: view.LastAdded.Count > 0);
            Item("Edit arguments…", "", () => EditArguments(view));
            var exposable = node.Inputs.Where(i => i.Type is PortType.Number or PortType.Integer && !_canvas.Graph.Into(node.Id, i.Name).Any()).ToList();
            Item("Sliders for all numbers", "", () =>
            {
                foreach (var input in exposable) GraphBuilder.Expose(_canvas.Graph, node.Id, input.Name);
                Reload();
            }, enabled: exposable.Count > 0);
            var muted = _muted.Contains(node.Id);
            Item(muted ? "Turn on" : "Turn off (skip on runs)", muted ? "" : "", () =>
            {
                if (!_muted.Remove(node.Id)) _muted.Add(node.Id);
                view.Root.Opacity = _muted.Contains(node.Id) ? 0.55 : 1;
                OnCanvasChanged(true);
            });

            var free = node.Inputs.Where(i => i.Type != PortType.Ids && i.Type != PortType.Any && !_canvas.Graph.Into(node.Id, i.Name).Any()).Take(12).ToList();
            if (free.Count > 0)
            {
                menu.Items.Add(new Separator());
                menu.Items.Add(new MenuItem { Header = "Drive an input with a new node", IsEnabled = false });
                foreach (var input in free)
                {
                    var kind = input.Type switch { PortType.Bool => "toggle", PortType.Text => "text", PortType.Point => "point", _ => "slider" };
                    var name = input.Name;
                    Item($"{name}  ({kind})", NodeView.Glyph(input.Type switch
                    {
                        PortType.Bool => NodeKind.Toggle,
                        PortType.Text => NodeKind.Text,
                        PortType.Point => NodeKind.Point,
                        _ => NodeKind.Number
                    }), () =>
                    {
                        GraphBuilder.Expose(_canvas.Graph, node.Id, name);
                        Reload();
                    });
                }
            }
            menu.Items.Add(new Separator());
        }
        else if (node.Kind == NodeKind.Number)
        {
            Item(view.RangeOpen ? "Hide min, step, max" : "Set min, step, max", "", view.ToggleRange);
        }

        Item("Rename", "", view.BeginRename, "Double-click");
        Item("Duplicate", "", _canvas.Duplicate, "Ctrl+D");
        Item("Delete", "", _canvas.DeleteSelection, "Del");
    }

    /// <summary>Redraws after the graph changed under the canvas (new nodes and wires).</summary>
    private void Reload()
    {
        var graph = _canvas.Graph;
        _loading = true;
        _canvas.Load(graph);
        foreach (var id in _muted) if (_canvas.View(id) is NodeView v) v.Root.Opacity = 0.55;
        _loading = false;
        OnCanvasChanged(true);
    }

    private void EditArguments(NodeView view)
    {
        var node = view.Node;
        var dialog = new Window
        {
            Title = $"Arguments of {node.DisplayTitle}",
            Owner = this,
            Width = 560,
            Height = 480,
            MinWidth = 360,
            MinHeight = 260,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            FontSize = 14
        };
        Theme.Apply(dialog, _dark);
        dialog.SetResourceReference(BackgroundProperty, "PageBackground");
        var grid = new Grid { Margin = new Thickness(16) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var help = new TextBlock
        {
            Text = $"The JSON arguments {node.Tool} gets. Each number, text, toggle, point and id list becomes an input on the node. Ask the assistant for the right arguments, or copy them from a call in History.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 8)
        };
        help.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        grid.Children.Add(help);
        var box = new TextBox
        {
            Text = (node.Args ?? new JObject()).ToString(Newtonsoft.Json.Formatting.Indented),
            AcceptsReturn = true,
            AcceptsTab = true,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 13,
            VerticalContentAlignment = VerticalAlignment.Top,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        AutomationProperties.SetName(box, "Arguments JSON");
        Grid.SetRow(box, 1);
        grid.Children.Add(box);
        var error = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        error.SetResourceReference(TextBlock.ForegroundProperty, "ErrorText");
        Grid.SetRow(error, 2);
        grid.Children.Add(error);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var ok = new Button { Content = "Apply", IsDefault = true, MinWidth = 96, Margin = new Thickness(0, 0, 8, 0) };
        ok.SetResourceReference(StyleProperty, "AccentButton");
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 96 };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        Grid.SetRow(buttons, 3);
        grid.Children.Add(buttons);
        dialog.Content = grid;
        ok.Click += (_, _) =>
        {
            try
            {
                if (JToken.Parse(box.Text) is not JObject args) { error.Text = "The arguments must be a JSON object: { ... }"; return; }
                // Keep wires whose input survives under the same name.
                node.Args = args;
                node.Inputs = ArgPaths.Inputs(args, out _);
                _canvas.Graph.Repair();
                dialog.DialogResult = true;
            }
            catch (Newtonsoft.Json.JsonException ex)
            {
                error.Text = "Not valid JSON: " + ex.Message;
            }
        };
        dialog.Loaded += (_, _) => { box.Focus(); };
        if (dialog.ShowDialog() == true) Reload();
    }
}
