using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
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
    /// <summary>Tools that only read the model; as nodes they output the ids they find.</summary>
    IReadOnlyList<string> ReadToolNames();
    /// <summary>Asks Revit to pick elements or a point, or to give its selection. done runs on any thread.</summary>
    void Pick(PickMode mode, Action<PickResult> done);
    /// <summary>Applies a graph on Revit's thread and waits: the graph tool's apply reply
    /// (plan, conflicts when some wait for an answer). resolve answers them.</summary>
    JObject Apply(FluxGraph graph, string key, IReadOnlyCollection<string> muted, JArray? resolve);
    /// <summary>Lets go of what the graph made in this model: it stays, the next Apply makes new elements.</summary>
    void Keep(FluxGraph graph);
    void Select(IReadOnlyList<long> ids, Action<string> done);
}

/// <summary>
/// The node canvas: recorded calls become nodes, their inputs become editable and can be driven
/// by sliders. Live preview shows what Apply would do and never writes; Apply writes only what
/// changed as one undo step and keeps hand edits. Runs on its own thread (see <see cref="GraphCanvasHost"/>).
/// </summary>
public partial class GraphCanvasWindow : Window
{
    private readonly IGraphActions _actions;
    private readonly bool _dark;
    private readonly NodeCanvas _canvas = new NodeCanvas();
    private readonly DispatcherTimer _liveTimer;
    private readonly LivePreviewScheduler _preview;
    private volatile HashSet<string> _previewMuted = new HashSet<string>();
    private readonly HashSet<string> _muted = new HashSet<string>();
    private readonly HashSet<int> _checkedCalls = new HashSet<int>();
    private string _key = NewKey();
    private bool _dirty;
    private bool _running;
    private bool _runAgain;
    // Counts graphs opened: a run that finishes after another graph was opened is not shown on it.
    private int _generation;
    private long _undoChars;
    private bool _loading;
    private bool _forceClose;
    private readonly Stack<string> _undo = new Stack<string>();
    private readonly Stack<string> _redo = new Stack<string>();
    private string _snapshot = "";
    private DateTime _lastPush;
    private IReadOnlyList<LibraryEntry>? _library;
    // The status toast hides itself after a while unless it reports a problem or a running job.
    private readonly DispatcherTimer _toastTimer;
    // Layers and properties are redrawn once per burst of changes (a slider drag), not per change.
    private bool _sideQueued;
    // The node the properties panel shows, and its editors (a second view of the same node).
    private NodeView? _propsView;
    private bool _panelsHidden;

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
        _canvas.NodeAction += OnNodeAction;
        _canvas.Command += OnCanvasCommand;
        _canvas.Catalog = Library;
        _canvas.Usage = new NodeUsage(System.IO.Path.Combine(_actions.Store.Folder, "usage.json"));
        _canvas.SelectionChanged += QueueSide;
        _canvas.ToolChanged += () =>
        {
            MoveTool.IsChecked = _canvas.Tool == CanvasTool.Move;
            HandTool.IsChecked = _canvas.Tool == CanvasTool.Hand;
        };
        Deactivated += (_, _) => _canvas.CloseSearch();
        LocationChanged += (_, _) => _canvas.CloseSearch();
        SizeChanged += (_, _) => UpdateInsets();
        ZoomText.Text = "100%";
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); Toast.Visibility = Visibility.Collapsed; };
        UpdateInsets();

        // Live Preview: computed off this thread, never in Revit; a burst of edits computes the
        // first and the newest only, and an answer for an older graph is dropped.
        _preview = new LivePreviewScheduler(
            (graph, generation) => LivePreview.Propose(graph, _previewMuted, generation: generation),
            proposal => Dispatcher.BeginInvoke(new Action(() => ShowProposal(proposal))));
        _liveTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(60) };
        _liveTimer.Tick += (_, _) => { _liveTimer.Stop(); PreviewNow(); };

        _actions.History.Changed += () => Dispatcher.BeginInvoke(new Action(FillHistory));
        PreviewKeyDown += OnKeys;
        Closing += OnClosing;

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
        // The assistant changed the graph that is open and saved here: one undo step, the view stays.
        if (graph != null && !_dirty && graph.Name == _canvas.Graph.Name && _canvas.Graph.Nodes.Count > 0)
        {
            Remember();
            _undo.Push(_snapshot);
            _redo.Clear();
            _loading = true;
            try
            {
                _canvas.Load(graph);
                _muted.IntersectWith(graph.Nodes.Select(n => n.Id));
                foreach (var id in _muted) if (_canvas.View(id) is NodeView v) v.Root.Opacity = 0.55;
                _snapshot = Snapshot(graph);
                _lastPush = DateTime.MinValue;
                SetDirty(false);
                UpdateEmpty();
            }
            finally { _loading = false; }
            SetStatus("The assistant changed this graph. Ctrl+Z undoes it.", "Accent");
            if (LiveSwitch.IsChecked == true && !_liveTimer.IsEnabled) _liveTimer.Start();
            return;
        }
        if (_dirty && _canvas.Graph.Nodes.Count > 0 && !ConfirmDiscard()) return;
        _generation++;
        _runAgain = false;
        _loading = true;
        try
        {
            graph ??= new FluxGraph { Name = "Untitled" };
            // Stable ids from the first moment: what Apply makes is bound to them.
            graph.EnsureIdentity();
            _preview.Cancel();
            _canvas.Load(graph);
            _muted.Clear();
            _key = NewKey();
            NameBox.Text = graph.Name;
            _undo.Clear();
            _redo.Clear();
            _undoChars = 0;
            _snapshot = Snapshot(graph);
            SetDirty(false);
            UpdateEmpty();
            SetStatus(graph.Nodes.Count == 0 ? "New graph." : $"Opened '{graph.Name}': {graph.Nodes.Count} nodes. Turn Live on to preview, Apply to write it to the model.", "TextSecondary");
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
        Remember();
        SetDirty(true);
        UpdateEmpty();
        QueueSide();
        // Throttled, not debounced: a slider being dragged updates Revit as it goes; runs that
        // would overlap are folded into one that starts when the current one ends.
        if (affectsRun && LiveSwitch.IsChecked == true && !_liveTimer.IsEnabled) _liveTimer.Start();
    }

    // ---------- Undo ----------

    /// <summary>Keeps the state before a change. Changes close together (a slider drag) are one step.</summary>
    private void Remember()
    {
        var now = Snapshot(_canvas.Graph);
        if (now == _snapshot) return;
        if (DateTime.UtcNow - _lastPush > TimeSpan.FromMilliseconds(700))
        {
            _undo.Push(_snapshot);
            _undoChars += _snapshot.Length;
            _redo.Clear();
            Trim();
        }
        _lastPush = DateTime.UtcNow;
        _snapshot = now;
    }

    /// <summary>One line of JSON: about half the size of the indented file, and faster to compare.</summary>
    private static string Snapshot(FluxGraph graph) => Newtonsoft.Json.JsonConvert.SerializeObject(graph, Newtonsoft.Json.Formatting.None);

    /// <summary>Keeps at most 200 steps and about 40 MB of them (a char is 2 bytes); the oldest go first.</summary>
    private void Trim()
    {
        const long maxChars = 20_000_000;
        if (_undo.Count <= 200 && _undoChars <= maxChars) return;
        var items = _undo.ToList(); // newest first
        var keep = new List<string>();
        long total = 0;
        foreach (var item in items)
        {
            if (keep.Count >= 200 || (keep.Count > 0 && total + item.Length > maxChars)) break;
            keep.Add(item);
            total += item.Length;
        }
        _undo.Clear();
        for (var i = keep.Count - 1; i >= 0; i--) _undo.Push(keep[i]);
        _undoChars = total;
    }

    private void Undo(bool redo)
    {
        NodeView.CommitFocused();
        Remember();
        var from = redo ? _redo : _undo;
        var to = redo ? _undo : _redo;
        if (from.Count == 0)
        {
            SetStatus(redo ? "Nothing to redo." : "Nothing to undo.", "TextSecondary");
            return;
        }
        to.Push(Snapshot(_canvas.Graph));
        var json = from.Pop();
        _undoChars = _undo.Sum(x => (long)x.Length);
        _loading = true;
        try
        {
            var graph = FluxGraph.FromJson(json);
            _canvas.Load(graph);
            _muted.IntersectWith(graph.Nodes.Select(n => n.Id));
            foreach (var id in _muted) if (_canvas.View(id) is NodeView v) v.Root.Opacity = 0.55;
            NameBox.Text = graph.Name;
        }
        finally { _loading = false; }
        _snapshot = json;
        _lastPush = DateTime.MinValue;
        SetDirty(true);
        UpdateEmpty();
        SetStatus(redo ? "Redone." : "Undone. Ctrl+Y redoes it.", "TextSecondary");
        if (LiveSwitch.IsChecked == true && !_liveTimer.IsEnabled) _liveTimer.Start();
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

    // ---------- Live Preview ----------

    /// <summary>Asks for a preview of the graph as it is now. Nothing reaches Revit.</summary>
    private void PreviewNow()
    {
        if (_canvas.Graph.Nodes.Count == 0) return;
        NodeView.CommitFocused();
        _previewMuted = new HashSet<string>(_muted);
        _preview.Request(_canvas.Graph.Clone());
    }

    private void ShowProposal(Proposal proposal)
    {
        // Live was turned off, or another graph opened, while this one computed.
        if (LiveSwitch.IsChecked != true || _running || _preview.IsStale) return;
        _canvas.ShowRun(LivePreview.NodeStates(_canvas.Graph, proposal.Run));
        foreach (var id in _muted) _canvas.View(id)?.SetState(NodeStatus.Skipped, "Off: skipped");
        QueueSide();
        if (proposal.Blocked != null)
        {
            SetStatus("Preview: " + proposal.Blocked + " Apply would not run.", "WarningText");
            return;
        }
        var writes = proposal.Writes;
        var reads = proposal.ReadsPending > 0 ? $" · {proposal.ReadsPending} read{(proposal.ReadsPending == 1 ? "" : "s")} on Apply" : "";
        SetStatus(writes == 0
            ? "Preview: nothing to write." + reads
            : $"Preview: {writes} call{(writes == 1 ? "" : "s")} on Apply{reads}. Nothing is written until you Apply; what did not change is left alone.", "Accent");
    }

    // ---------- Apply ----------

    private void Run() => Apply(null);

    /// <summary>Applies the graph: one undo step; outputs that did not change are not touched,
    /// fields edited by hand are kept, and real conflicts are asked about first.</summary>
    private void Apply(JArray? resolve)
    {
        if (_canvas.Graph.Nodes.Count == 0)
        {
            SetStatus("Nothing to apply. Add calls from History or nodes from Add nodes.", "TextSecondary");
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
        RunText.Text = "Applying…";
        RunGlyph.Text = "\uE895";
        SetStatus("Applying in Revit…", "Accent");
        var graph = _canvas.Graph.Clone();
        var key = _key;
        var muted = _muted.ToList();
        var clock = Stopwatch.StartNew();
        var generation = _generation;
        Task.Run(() =>
        {
            try { return _actions.Apply(graph, key, muted, resolve); }
            catch (Exception ex) { return new JObject { ["success"] = false, ["error"] = ex.Message }; }
        }).ContinueWith(t => Dispatcher.BeginInvoke(new Action(() => Applied(t.Result, clock.ElapsedMilliseconds, generation))));
    }

    private void Applied(JObject result, long ms, int generation)
    {
        _running = false;
        RunText.Text = "Apply";
        RunGlyph.Text = "\uE768";
        // Another graph was opened while this one applied: its result belongs to the old one.
        if (generation != _generation)
        {
            SetStatus("The previous graph was applied. Its result is not shown here.", "TextSecondary");
            return;
        }
        var plan = result["plan"] as JObject;
        if (result["success"]?.Value<bool>() == false || (result["applied"] == null && result["error"] != null))
        {
            SetStatus((result["error"]?.ToString() ?? "Apply failed") + " Nothing was changed.", "ErrorText");
        }
        else if (result["applied"]?.Value<bool>() == false && plan?["conflicts"] is JArray conflicts)
        {
            var answers = ConflictDialog.Ask(this, conflicts);
            if (answers == null)
            {
                SetStatus($"Nothing applied: {conflicts.Count} output{(conflicts.Count == 1 ? "" : "s")} edited by hand wait for your answer.", "WarningText");
            }
            else
            {
                Apply(answers);
                return;
            }
        }
        else
        {
            var writes = result["writes"]?.Value<int>() ?? 0;
            var kept = plan?["keptByHand"]?.Value<int>() ?? 0;
            var keptText = kept > 0 ? $" {kept} field{(kept == 1 ? "" : "s")} you edited by hand kept." : "";
            if (writes == 0) SetStatus("Nothing to change: the model already matches the graph." + keptText, "SuccessText");
            else
            {
                var parts = new List<string>();
                void Part(string name, string label) { if (plan?[name]?.Value<int>() is int n && n > 0) parts.Add($"{n} {label}"); }
                Part("create", "made");
                Part("change", "changed");
                Part("delete", "deleted");
                Part("update", "updated in place");
                Part("recreate", "replaced");
                Part("remove", "removed");
                SetStatus($"Applied in {ms / 1000.0:0.0} s · {string.Join(" · ", parts)}.{keptText} One undo step in Revit.", "SuccessText");
            }
        }
        if (_runAgain) { Apply(null); return; }
        if (LiveSwitch.IsChecked == true) PreviewNow();
    }

    private void SetStatus(string text, string brush)
    {
        StatusText.Text = text;
        // The toast is dark on light themes and light on dark: the dot takes colors that read on both.
        StatusDot.Fill = new SolidColorBrush(brush switch
        {
            "SuccessText" => Color.FromRgb(0x14, 0xAE, 0x5C),
            "ErrorText" => Color.FromRgb(0xF2, 0x48, 0x22),
            "WarningText" => Color.FromRgb(0xFF, 0xA6, 0x29),
            "Accent" => Color.FromRgb(0x0D, 0x99, 0xFF),
            _ => Color.FromRgb(0x8C, 0x8C, 0x8C)
        });
        if (SystemParameters.HighContrast) StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "ToastText");
        Toast.ToolTip = text + "\n(click to hide)";
        Toast.Visibility = Visibility.Visible;
        // Problems and a run in progress stay until something else is said; the rest fade away.
        _toastTimer.Stop();
        if (brush is not ("ErrorText" or "WarningText") && !_running) _toastTimer.Start();
    }

    private void OnToastClick(object sender, MouseButtonEventArgs e)
    {
        _toastTimer.Stop();
        Toast.Visibility = Visibility.Collapsed;
    }

    /// <summary>Tells the canvas what the floating panels cover, so fit and new nodes keep clear of them.</summary>
    private void UpdateInsets()
    {
        if (_panelsHidden)
        {
            _canvas.Insets = new Thickness(0, 0, 0, 0);
            return;
        }
        var left = LeftPanel.Visibility == Visibility.Visible ? LeftPanel.Width + 24 : 0;
        // A collapsed left panel is only its header: it covers little.
        if (TabsRow.Visibility != Visibility.Visible) left = 0;
        _canvas.Insets = new Thickness(left, 0, RightPanel.Visibility == Visibility.Visible ? RightPanel.Width + 24 : 0, 72);
    }

    // ---------- Run bar ----------

    private void OnRun(object sender, RoutedEventArgs e) => Run();

    private void OnLiveChanged(object sender, RoutedEventArgs e)
    {
        if (LiveSwitch.IsChecked == true)
        {
            SetStatus("Live preview: every change shows what Apply would do. Nothing is written until you Apply.", "Accent");
            PreviewNow();
        }
        else
        {
            _liveTimer.Stop();
            _preview.Cancel();
            _canvas.ClearRun();
            SetStatus("Live preview is off. Apply writes the graph to the model.", "TextSecondary");
        }
    }

    private void OnBake(object sender, RoutedEventArgs e)
    {
        var graph = _canvas.Graph.Clone();
        Task.Run(() => _actions.Keep(graph));
        _canvas.ClearRun();
        SetStatus("Kept. What the graph made stays as ordinary elements; the next Apply makes new ones.", "SuccessText");
    }

    private void OnSave(object sender, RoutedEventArgs e) => Save();

    private void OnNew(object sender, RoutedEventArgs e) => Load(null);

    /// <summary>The main menu: new, save, the saved graphs to open, the folder.</summary>
    private void OnMainMenu(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = OpenButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        var create = new MenuItem { Header = "New graph", InputGestureText = "Ctrl+N" };
        create.Click += (_, _) => Load(null);
        menu.Items.Add(create);
        var save = new MenuItem { Header = "Save", InputGestureText = "Ctrl+S" };
        save.Click += (_, _) => Save();
        menu.Items.Add(save);
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = "Open", IsEnabled = false });
        FillOpen(menu);
        menu.IsOpen = true;
    }

    private void OnOpen(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = OpenButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        FillOpen(menu);
        menu.IsOpen = true;
    }

    private void FillOpen(ContextMenu menu)
    {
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
    }

    /// <summary>Collapses the left panel to its title, as Figma's minimize does; again opens it.</summary>
    private void OnToggleSidebar(object sender, RoutedEventArgs e)
    {
        var open = TabsRow.Visibility != Visibility.Visible;
        TabsRow.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        LeftPanel.VerticalAlignment = open ? VerticalAlignment.Stretch : VerticalAlignment.Top;
        SidebarButton.Content = open ? "\uE70E" : "\uE70D";
        SidebarButton.ToolTip = open ? "Collapse the panel" : "Open the panel";
        AutomationProperties.SetName(SidebarButton, open ? "Collapse the panel" : "Open the panel");
        OnTab(this, e);
        UpdateInsets();
    }

    private void OnTab(object sender, RoutedEventArgs e)
    {
        if (HistoryScroll == null || LayersScroll == null || TabsRow == null) return;
        var open = TabsRow.Visibility == Visibility.Visible;
        var history = open && HistoryTab.IsChecked == true;
        var layers = open && LayersTab.IsChecked == true;
        var library = open && NodesTab.IsChecked == true;
        LayersScroll.Visibility = layers ? Visibility.Visible : Visibility.Collapsed;
        HistoryScroll.Visibility = history ? Visibility.Visible : Visibility.Collapsed;
        HistoryFooter.Visibility = history ? Visibility.Visible : Visibility.Collapsed;
        NodesScroll.Visibility = library ? Visibility.Visible : Visibility.Collapsed;
        if (layers) FillLayers();
    }

    /// <summary>Hides or shows both panels and the toolbar (Ctrl+\), for a clean view of the graph.</summary>
    private void ToggleUi()
    {
        _panelsHidden = !_panelsHidden;
        var v = _panelsHidden ? Visibility.Collapsed : Visibility.Visible;
        LeftPanel.Visibility = v;
        RightPanel.Visibility = v;
        Toolbar.Visibility = v;
        UpdateInsets();
        SetStatus(_panelsHidden ? "Panels hidden. Ctrl+\\ shows them." : "Panels shown.", "TextSecondary");
    }

    // ---------- Toolbar ----------

    private void OnToolChecked(object sender, RoutedEventArgs e)
    {
        if (HandTool == null) return;
        _canvas.Tool = HandTool.IsChecked == true ? CanvasTool.Hand : CanvasTool.Move;
        _canvas.Focus();
    }

    private void OnAddNodeClick(object sender, RoutedEventArgs e)
    {
        var area = new Point(_canvas.Insets.Left + (_canvas.ActualWidth - _canvas.Insets.Left - _canvas.Insets.Right) / 2 - 190,
            Math.Max(24, _canvas.ActualHeight / 2 - 220));
        _canvas.ShowSearch(area, null);
    }

    /// <summary>A toolbar shortcut for a common node, named by the button's Tag (a library title).</summary>
    private void OnQuickAdd(object sender, RoutedEventArgs e)
    {
        var title = (sender as FrameworkElement)?.Tag as string;
        var entry = Library().FirstOrDefault(x => x.Title == title)
                    ?? Library().FirstOrDefault(x => x.Title.StartsWith(title ?? "?", StringComparison.OrdinalIgnoreCase));
        if (entry == null)
        {
            SetStatus($"No '{title}' node in the library.", "WarningText");
            return;
        }
        AddEntry(entry);
        _canvas.Focus();
    }

    private void OnTidyClick(object sender, RoutedEventArgs e)
    {
        _canvas.Tidy();
        _canvas.Focus();
    }

    private void OnActionsClick(object sender, RoutedEventArgs e) => ShowActions();

    private void OnZoomMenu(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = ZoomButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        void Item(string header, string gesture, Action action)
        {
            var item = new MenuItem { Header = header, InputGestureText = gesture };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Item("Zoom in", "Ctrl++", () => _canvas.ZoomBy(1.25));
        Item("Zoom out", "Ctrl+-", () => _canvas.ZoomBy(0.8));
        Item("Zoom to fit", "Shift+1", _canvas.ZoomToFit);
        Item("Zoom to selection", "Shift+2", _canvas.FitSelection);
        menu.Items.Add(new Separator());
        Item("Zoom to 50%", "", () => _canvas.ZoomTo(0.5));
        Item("Zoom to 100%", "Shift+0", () => _canvas.ZoomTo(1));
        Item("Zoom to 200%", "", () => _canvas.ZoomTo(2));
        menu.IsOpen = true;
    }

    private void OnKeys(object sender, KeyEventArgs e)
    {
        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        if (!ctrl || _canvas.SearchOpen) return;
        var typing = Keyboard.FocusedElement is TextBox;
        switch (e.Key)
        {
            case Key.Z when !typing:
                Undo((Keyboard.Modifiers & ModifierKeys.Shift) != 0);
                e.Handled = true;
                break;
            case Key.Y when !typing:
                Undo(true);
                e.Handled = true;
                break;
            case Key.Oem2 when !typing: ShowActions(); e.Handled = true; break;
            case Key.Oem5 when !typing: ToggleUi(); e.Handled = true; break;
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
        _preview.Cancel();
        _runAgain = false;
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

    // ---------- Library ----------

    /// <summary>The curated library, then every other tool by name.</summary>
    private IReadOnlyList<LibraryEntry> Library()
    {
        if (_library != null) return _library;
        var list = new List<LibraryEntry>(NodeLibrary.Entries);
        var known = new HashSet<string>(list.Where(e => e.Tool != null).Select(e => e.Tool!));
        foreach (var name in _actions.ToolNames().Where(n => !known.Contains(n)).OrderBy(n => n)) list.Add(NodeLibrary.Raw(name, false));
        foreach (var name in _actions.ReadToolNames().Where(n => !known.Contains(n)).OrderBy(n => n)) list.Add(NodeLibrary.Raw(name, true));
        return _library = list;
    }

    /// <summary>The side panel's library: by category, or ranked by the search words.</summary>
    private void FillTools()
    {
        ToolList.Children.Clear();
        var words = (ToolSearch?.Text ?? "").Trim().ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        var entries = Library();
        IEnumerable<IGrouping<string, LibraryEntry>> groups = words.Length == 0
            ? entries.GroupBy(e => e.Category)
            : entries.Select(e => (e, score: NodeSearch.Score(e, words))).Where(x => x.score >= 0).OrderBy(x => x.score)
                .Take(60).Select(x => x.e).GroupBy(_ => "Results");
        var any = false;
        foreach (var group in groups)
        {
            var header = new TextBlock { Text = group.Key.ToUpperInvariant(), FontSize = 11, FontWeight = FontWeights.SemiBold, Margin = new Thickness(8, any ? 14 : 4, 8, 4) };
            header.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            ToolList.Children.Add(header);
            foreach (var entry in group)
            {
                var row = NodeCanvas.MenuRow(entry.Glyph, entry.Title, entry.Detail, entry.Brush);
                var e = entry;
                row.Click += (_, _) => AddEntry(e);
                ToolList.Children.Add(row);
                any = true;
            }
        }
        if (!any)
        {
            var none = new TextBlock { Text = "Nothing matches. Try wall, move, tag or pick.", FontSize = 12, Margin = new Thickness(8), TextWrapping = TextWrapping.Wrap };
            none.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            ToolList.Children.Add(none);
        }
    }

    private void OnToolSearch(object sender, TextChangedEventArgs e) => FillTools();

    private void AddEntry(LibraryEntry entry)
    {
        var center = _canvas.ToWorld(new Point(_canvas.ActualWidth / 2 - 140, _canvas.ActualHeight / 2 - 80));
        var view = _canvas.Add(entry, center);
        UpdateEmpty();
        // A bare tool needs its arguments first.
        if (view.Node.Kind == NodeKind.Tool && (view.Node.Args == null || view.Node.Args.Count == 0))
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => EditArguments(view)));
    }

    // ---------- Pick in Revit ----------

    private void OnCanvasCommand(string command)
    {
        switch (command)
        {
            case "mute": ToggleMute(_canvas.Selection.ToList()); break;
            case "actions": ShowActions(); break;
            case "ui": ToggleUi(); break;
        }
    }

    private void OnNodeAction(NodeView view, string action)
    {
        var node = view.Node;
        switch (action)
        {
            case "clear":
                node.Ids = new List<long>();
                node.Model = null;
                node.Text = null;
                view.Build();
                OnCanvasChanged(true);
                SetStatus("Cleared.", "TextSecondary");
                return;
            case "pick":
            case "selection":
            case "pick-point":
            {
                var mode = action == "pick" ? PickMode.Elements : action == "selection" ? PickMode.Selection : PickMode.Point;
                SetStatus(mode switch
                {
                    PickMode.Elements => "Pick elements in Revit, then click Finish on Revit's options bar. Esc cancels.",
                    PickMode.Point => "Click a point in Revit. Esc cancels.",
                    _ => "Reading Revit's selection…"
                }, "Accent");
                var id = node.Id;
                var generation = _generation;
                _actions.Pick(mode, result => Dispatcher.BeginInvoke(new Action(() => Picked(id, generation, mode, result))));
                return;
            }
        }
    }

    private void Picked(string nodeId, int generation, PickMode mode, PickResult result)
    {
        if (result.Cancelled)
        {
            SetStatus("Picking cancelled. Nothing changed.", "TextSecondary");
            return;
        }
        if (result.Error != null)
        {
            SetStatus(result.Error, "WarningText");
            return;
        }
        // The canvas stays usable while Revit picks: the node may be gone (deleted, undone, another graph).
        var view = generation == _generation ? _canvas.View(nodeId) : null;
        if (view == null)
        {
            SetStatus("The node you picked for is no longer on the canvas. Nothing changed.", "WarningText");
            return;
        }
        var node = view.Node;
        if (mode == PickMode.Point && result.Point != null)
        {
            string[] axes = { "x", "y", "z" };
            for (var i = 0; i < 3; i++)
                if (node.FindInput(axes[i]) is GraphInput input) input.Value = result.Point[i];
            SetStatus($"Point picked: {result.Summary} mm.", "SuccessText");
        }
        else
        {
            node.Ids = result.Ids.ToList();
            node.Model = result.Model;
            node.Text = result.Summary;
            SetStatus($"{result.Ids.Count} element{(result.Ids.Count == 1 ? "" : "s")} picked: {result.Summary}.", "SuccessText");
        }
        _canvas.Rebuild(node.Id);
        OnCanvasChanged(true);
        Activate();
    }

    // ---------- Node commands: the node menu and the properties panel ----------

    /// <summary>One thing a node can do. A null in a list is a separator; no action: a caption.</summary>
    private sealed class NodeCommand
    {
        public NodeCommand(string header, string glyph, Action? action, string gesture = "", bool enabled = true)
        {
            Header = header;
            Glyph = glyph;
            Action = action;
            Gesture = gesture;
            Enabled = enabled;
        }

        public string Header { get; }
        public string Glyph { get; }
        public Action? Action { get; }
        public string Gesture { get; }
        public bool Enabled { get; }
    }

    private List<NodeCommand?> NodeCommands(NodeView view, bool withDrive)
    {
        var node = view.Node;
        var list = new List<NodeCommand?>();
        if (node.Kind == NodeKind.Tool)
        {
            list.Add(new NodeCommand(view.LastAdded.Count > 0 ? $"Select {(node.Reads ? "found" : "made")} in Revit ({view.LastAdded.Count})" : "Select in Revit", "\uE8B0", () =>
                _actions.Select(view.LastAdded.ToList(), text => Dispatcher.BeginInvoke(new Action(() => SetStatus(text, "TextSecondary")))),
                enabled: view.LastAdded.Count > 0));
            list.Add(new NodeCommand("Edit arguments…", "\uE70F", () => EditArguments(view)));
            var exposable = node.Inputs.Where(i => i.Type is PortType.Number or PortType.Integer && !_canvas.Graph.Into(node.Id, i.Name).Any()).ToList();
            list.Add(new NodeCommand("Sliders for all numbers", "\uE9E9", () =>
            {
                foreach (var input in exposable) GraphBuilder.Expose(_canvas.Graph, node.Id, input.Name);
                Reload();
            }, enabled: exposable.Count > 0));
            var muted = _muted.Contains(node.Id);
            list.Add(new NodeCommand(muted ? "Turn on" : "Turn off (skip on runs)", muted ? "\uE7B3" : "\uED1A", () => ToggleMute(new[] { node.Id }), "Ctrl+E"));

            var free = withDrive ? node.Inputs.Where(i => i.Type != PortType.Ids && i.Type != PortType.Any && !_canvas.Graph.Into(node.Id, i.Name).Any()).Take(12).ToList() : new List<GraphInput>();
            if (free.Count > 0)
            {
                list.Add(null);
                list.Add(new NodeCommand("Drive an input with a new node", "", null));
                foreach (var input in free)
                {
                    var kind = input.Type switch { PortType.Bool => "toggle", PortType.Text => "text", PortType.Point => "point", _ => "slider" };
                    var name = input.Name;
                    list.Add(new NodeCommand($"{name}  ({kind})", NodeView.Glyph(input.Type switch
                    {
                        PortType.Bool => NodeKind.Toggle,
                        PortType.Text => NodeKind.Text,
                        PortType.Point => NodeKind.Point,
                        _ => NodeKind.Number
                    }), () =>
                    {
                        GraphBuilder.Expose(_canvas.Graph, node.Id, name);
                        Reload();
                    }));
                }
            }
            list.Add(null);
        }
        else if (node.Kind == NodeKind.Elements)
        {
            var ids = node.Ids ?? new List<long>();
            list.Add(new NodeCommand(ids.Count > 0 ? $"Select in Revit ({ids.Count})" : "Select in Revit", "\uE8B0", () =>
                _actions.Select(ids.ToList(), text => Dispatcher.BeginInvoke(new Action(() => SetStatus(text, "TextSecondary")))),
                enabled: ids.Count > 0));
            list.Add(new NodeCommand("Pick again", "\uE8B0", () => OnNodeAction(view, "pick")));
            list.Add(new NodeCommand("Use Revit's selection", "\uE762", () => OnNodeAction(view, "selection")));
            list.Add(null);
        }
        else if (node.Kind == NodeKind.Number)
        {
            list.Add(new NodeCommand(view.RangeOpen ? "Hide min, step, max" : "Set min, step, max", "\uE9E9", () =>
            {
                view.ToggleRange();
                QueueSide();
            }));
        }

        list.Add(new NodeCommand("Rename", "\uE8AC", view.BeginRename, "Double-click"));
        list.Add(new NodeCommand("Duplicate", "\uE8C8", _canvas.Duplicate, "Ctrl+D"));
        list.Add(new NodeCommand("Delete", "\uE74D", _canvas.DeleteSelection, "Del"));
        return list;
    }

    private void FillNodeMenu(NodeView view, ContextMenu menu)
    {
        foreach (var command in NodeCommands(view, true))
        {
            if (command == null)
            {
                menu.Items.Add(new Separator());
                continue;
            }
            var item = new MenuItem
            {
                Header = command.Header,
                InputGestureText = command.Gesture,
                IsEnabled = command.Enabled && command.Action != null,
                Icon = new TextBlock { Text = command.Glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 13 }
            };
            var action = command.Action;
            if (action != null) item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
    }

    /// <summary>Turns tool nodes off (skipped on runs) or on: all off when any of them is on.</summary>
    private void ToggleMute(IReadOnlyCollection<string> selection)
    {
        var ids = selection.Where(id => _canvas.Graph.Node(id)?.Kind == NodeKind.Tool).ToList();
        if (ids.Count == 0)
        {
            SetStatus("Only Revit action nodes can be turned off.", "TextSecondary");
            return;
        }
        var off = ids.Any(id => !_muted.Contains(id));
        foreach (var id in ids)
        {
            if (off) _muted.Add(id); else _muted.Remove(id);
            if (_canvas.View(id) is NodeView v)
            {
                v.Root.Opacity = off ? 0.55 : 1;
                v.SetState(off ? NodeStatus.Skipped : null, off ? "Off: skipped on runs" : null);
            }
        }
        SetStatus(off ? $"{ids.Count} node{(ids.Count == 1 ? "" : "s")} off: skipped on runs. Ctrl+E turns them on." : "Turned on.", "TextSecondary");
        OnCanvasChanged(true);
    }

    // ---------- Layers ----------

    private void QueueSide()
    {
        if (_sideQueued) return;
        _sideQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _sideQueued = false;
            if (LayersScroll.Visibility == Visibility.Visible && !MarkLayerSelection()) FillLayers();
            ShowProperties();
        }));
    }

    /// <summary>
    /// Every node, last added on top as in Figma's layers. A click selects it and brings it into
    /// view, Ctrl or Shift adds to the selection; the eye turns an action node off or on.
    /// </summary>
    private readonly Dictionary<string, Button> _layerRows = new Dictionary<string, Button>();
    private string _layerKey = "";

    /// <summary>What the layer rows show besides selection: when it is unchanged a selection
    /// only moves the highlight (200 rows are not rebuilt on every click).</summary>
    private string LayerKey() => string.Join("\n", _canvas.Graph.Nodes.Select(n => n.Id + "|" + n.DisplayTitle + "|" + _muted.Contains(n.Id)));

    /// <summary>Moves the selection highlight in the existing rows; false when they must be rebuilt.</summary>
    private bool MarkLayerSelection()
    {
        if (_layerRows.Count == 0 || _layerKey != LayerKey()) return false;
        var selected = new HashSet<string>(_canvas.Selection);
        foreach (var pair in _layerRows) pair.Value.Tag = selected.Contains(pair.Key) ? "selected" : null;
        return true;
    }

    private void FillLayers()
    {
        LayerList.Children.Clear();
        _layerRows.Clear();
        _layerKey = LayerKey();
        var nodes = _canvas.Graph.Nodes;
        if (nodes.Count == 0)
        {
            var none = new TextBlock { Text = "No nodes yet. Double-click the canvas, or add calls from History.", FontSize = 12, Margin = new Thickness(8), TextWrapping = TextWrapping.Wrap };
            none.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            LayerList.Children.Add(none);
            return;
        }
        var selected = new HashSet<string>(_canvas.Selection);
        for (var i = nodes.Count - 1; i >= 0; i--)
        {
            var node = nodes[i];
            var id = node.Id;
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var glyph = new TextBlock { Text = NodeLibrary.GlyphFor(node) ?? NodeView.Glyph(node.Kind), FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            glyph.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            grid.Children.Add(glyph);
            var title = new TextBlock { Text = node.DisplayTitle, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            title.SetResourceReference(TextBlock.ForegroundProperty, _muted.Contains(id) ? "TextDisabled" : "TextPrimary");
            Grid.SetColumn(title, 1);
            grid.Children.Add(title);
            if (node.Kind == NodeKind.Tool)
            {
                var muted = _muted.Contains(id);
                var eye = new Button { Content = muted ? "\uED1A" : "\uE7B3", Width = 22, Height = 22, FontSize = 11, ToolTip = muted ? "Off: skipped on runs. Click to turn on." : "Turn off (skip on runs)" };
                eye.SetResourceReference(StyleProperty, "IconButton");
                AutomationProperties.SetName(eye, muted ? $"Turn on {node.DisplayTitle}" : $"Turn off {node.DisplayTitle}");
                eye.Opacity = muted ? 1 : 0.55;
                eye.Click += (_, e) =>
                {
                    ToggleMute(new[] { id });
                    e.Handled = true;
                };
                Grid.SetColumn(eye, 2);
                grid.Children.Add(eye);
            }
            var row = new Button { Content = grid, Tag = selected.Contains(id) ? "selected" : null };
            row.SetResourceReference(StyleProperty, "MenuRow");
            AutomationProperties.SetName(row, node.DisplayTitle);
            row.ToolTip = node.Kind == NodeKind.Tool ? node.Tool : null;
            row.Click += (_, _) =>
            {
                var add = (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0;
                var ids = add ? new HashSet<string>(_canvas.Selection) : new HashSet<string>();
                if (add && ids.Contains(id)) ids.Remove(id); else ids.Add(id);
                _canvas.SelectOnly(ids);
                _canvas.Reveal(id);
            };
            row.MouseDoubleClick += (_, _) => _canvas.FitSelection();
            LayerList.Children.Add(row);
            _layerRows[id] = row;
        }
    }

    // ---------- Properties ----------

    private static TextBlock Caption(string text, double top = 0)
    {
        var t = new TextBlock { Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0) };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        return t;
    }

    private StackPanel Section(string title, bool first = false)
    {
        var section = new StackPanel { Margin = new Thickness(16, first ? 12 : 0, 16, 14) };
        if (!first)
        {
            var line = new System.Windows.Shapes.Rectangle { Height = 1, Margin = new Thickness(-16, 0, -16, 12) };
            line.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "PanelStroke");
            section.Children.Add(line);
        }
        var head = new TextBlock { Text = title };
        head.SetResourceReference(StyleProperty, "SectionTitle");
        section.Children.Add(head);
        Props.Children.Add(section);
        return section;
    }

    private static Button PanelButton(string glyph, string text, Action action, bool enabled = true, string? tip = null)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 12, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        var button = new Button { Content = panel, HorizontalContentAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 4), IsEnabled = enabled, ToolTip = tip };
        AutomationProperties.SetName(button, text);
        button.Click += (_, _) => action();
        return button;
    }

    /// <summary>
    /// The right panel, like Figma's design panel: the selected node's name, inputs, outputs with
    /// the last run's values and what it can do; for several nodes the align buttons; with nothing
    /// selected the graph and the shortcuts.
    /// </summary>
    private void ShowProperties()
    {
        // Typing or dragging a slider in the panel: leave it be, it already shows its own values.
        if ((Props.IsKeyboardFocusWithin || Props.IsMouseCaptureWithin) && _propsView != null
            && _canvas.Selection.Count == 1 && _canvas.Selection.Contains(_propsView.Node.Id)) return;
        Props.Children.Clear();
        _propsView = null;
        var ids = _canvas.Selection.Where(id => _canvas.View(id) != null).ToList();
        if (ids.Count == 0) ShowGraphProperties();
        else if (ids.Count == 1) ShowNodeProperties(_canvas.View(ids[0])!);
        else ShowSelectionProperties(ids);
    }

    private void ShowGraphProperties()
    {
        var graph = _canvas.Graph;
        var about = Section("Graph", true);
        var tools = graph.Nodes.Count(n => n.Kind == NodeKind.Tool);
        about.Children.Add(Caption(graph.Nodes.Count == 0
            ? "Empty. Add a node with Tab or a double-click, or add calls from History."
            : $"{graph.Nodes.Count} node{(graph.Nodes.Count == 1 ? "" : "s")}, {tools} Revit action{(tools == 1 ? "" : "s")}, {graph.Wires.Count} wire{(graph.Wires.Count == 1 ? "" : "s")}."));
        about.Children.Add(Caption("Live shows what Apply would do and writes nothing. Apply writes only what changed, as one undo step, and keeps your edits; Keep lets go of what it made.", 6));
        if (_muted.Count > 0) about.Children.Add(Caption($"{_muted.Count} node{(_muted.Count == 1 ? " is" : "s are")} off.", 6));

        var keys = Section("Shortcuts");
        foreach (var (key, what) in new[]
        {
            ("Tab, double-click", "Add a node"),
            ("Ctrl+/", "Quick actions"),
            ("Wheel, Shift+wheel", "Pan"),
            ("Ctrl+wheel", "Zoom"),
            ("Space+drag, H", "Hand"),
            ("Shift+1, Shift+2", "Fit all, selection"),
            ("Alt+drag", "Copy a node"),
            ("Ctrl (drag)", "Do not snap"),
            ("Arrows", "Nudge (Shift: 10)"),
            ("L", "Tidy up"),
            ("Ctrl+E", "Turn off or on"),
            ("Alt+click a wire", "Delete it"),
            ("Ctrl+\\", "Hide the panels")
        })
        {
            var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var w = new TextBlock { Text = what, FontSize = 12 };
            w.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
            row.Children.Add(w);
            var k = Caption(key);
            Grid.SetColumn(k, 1);
            row.Children.Add(k);
            keys.Children.Add(row);
        }
    }

    private void ShowSelectionProperties(IReadOnlyList<string> ids)
    {
        var head = Section($"{ids.Count} nodes", true);
        var align = new UniformGrid { Columns = 8, Margin = new Thickness(-4, 0, -4, 4) };
        foreach (var (glyph, how, tip) in new[]
        {
            ("\uE8E4", "left", "Align left"), ("\uE8E3", "center", "Align horizontal centers"), ("\uE8E2", "right", "Align right"),
            ("\uE8E4", "top", "Align top"), ("\uE8E3", "middle", "Align vertical centers"), ("\uE8E2", "bottom", "Align bottom"),
            ("\uECE7", "h", "Space evenly across"), ("\uECE7", "v", "Space evenly down")
        })
        {
            var button = new Button { Content = glyph, ToolTip = tip };
            button.SetResourceReference(StyleProperty, "IconButton");
            AutomationProperties.SetName(button, tip);
            // The same few glyphs turned for the vertical ones.
            if (how is "top" or "middle" or "bottom" or "h")
                button.LayoutTransform = new RotateTransform(90);
            var h = how;
            button.Click += (_, _) => _canvas.Align(h);
            align.Children.Add(button);
        }
        head.Children.Add(align);
        head.Children.Add(PanelButton("\uECA5", "Tidy up", _canvas.Tidy, tip: "Lay the selected nodes out left to right by their wires (L)"));
        var tools = ids.Where(id => _canvas.Graph.Node(id)?.Kind == NodeKind.Tool).ToList();
        if (tools.Count > 0)
        {
            var off = tools.Any(id => !_muted.Contains(id));
            head.Children.Add(PanelButton(off ? "\uED1A" : "\uE7B3", off ? "Turn off (skip on runs)" : "Turn on", () => ToggleMute(tools), tip: "Ctrl+E"));
        }
        head.Children.Add(PanelButton("\uE8C8", "Duplicate", _canvas.Duplicate, tip: "Ctrl+D"));
        head.Children.Add(PanelButton("\uE74D", "Delete", _canvas.DeleteSelection, tip: "Del"));
    }

    private void ShowNodeProperties(NodeView card)
    {
        var node = card.Node;
        // Name and kind
        var head = new StackPanel { Margin = new Thickness(16, 12, 16, 14) };
        var name = new TextBox { Text = node.DisplayTitle, FontSize = 13, FontWeight = FontWeights.SemiBold, Background = Brushes.Transparent, Padding = new Thickness(4, 3, 4, 3), Margin = new Thickness(-5, 0, -5, 0) };
        AutomationProperties.SetName(name, "Node name");
        void Rename()
        {
            var text = name.Text.Trim();
            if (text.Length == 0 || text == node.DisplayTitle) return;
            if (node.IsParameter)
            {
                node.Name = null;
                node.Name = GraphBuilder.UniqueName(_canvas.Graph, text);
                node.Title = null;
            }
            else node.Title = text;
            _canvas.Rebuild(node.Id);
            OnCanvasChanged(node.IsParameter);
        }
        name.LostKeyboardFocus += (_, _) => Rename();
        name.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { Rename(); _canvas.Focus(); e.Handled = true; }
            else if (e.Key == Key.Escape) { name.Text = node.DisplayTitle; _canvas.Focus(); e.Handled = true; }
        };
        head.Children.Add(name);
        var kind = node.Kind == NodeKind.Tool ? (node.Reads ? "Reads the model · " : (Core.Tools.EffectCatalog.Of(node.Tool) & Core.Tools.ToolEffects.Model) == 0 ? "Reads and writes files or settings · " : "Changes the model · ") + node.Tool
            : node.IsParameter && !string.IsNullOrEmpty(node.Name) ? $"{node.Kind} · parameter '{node.Name}'" : node.Kind.ToString();
        head.Children.Add(Caption(kind, 2));
        if (_muted.Contains(node.Id)) head.Children.Add(Caption("Off: skipped on runs.", 4));
        Props.Children.Add(head);

        // Inputs: the card's own editors, a second view of the same node.
        var hasInputs = node.Inputs.Count > 0 || node.Kind is NodeKind.Number or NodeKind.Toggle or NodeKind.Text or NodeKind.Expression or NodeKind.Elements or NodeKind.Point;
        if (hasInputs)
        {
            var inputs = Section(node.Kind == NodeKind.Tool || node.Inputs.Count > 1 ? "Inputs" : "Value");
            var editor = new NodeView(node, _canvas.Graph, panel: true);
            editor.Changed += affects =>
            {
                _canvas.Rebuild(node.Id);
                OnCanvasChanged(affects);
            };
            editor.PortsChanged += () => _canvas.Rebuild(node.Id);
            editor.ActionRequested += action => OnNodeAction(card, action);
            _propsView = editor;
            inputs.Children.Add(editor.Root);
        }

        // Outputs and what they gave on the last run.
        var outputs = node.OutputNames().ToList();
        if (outputs.Count > 0)
        {
            var section = Section("Outputs");
            foreach (var port in outputs)
            {
                var row = new Grid { Margin = new Thickness(0, 2, 0, 4) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var type = node.Kind == NodeKind.Tool && port == "result" ? PortType.Any : GraphNode.OutputType(node.Kind, port);
                var dot = new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Margin = new Thickness(0, 4, 8, 0), VerticalAlignment = VerticalAlignment.Top };
                dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, NodeView.PortBrush(type));
                row.Children.Add(dot);
                var texts = new StackPanel();
                var label = new TextBlock { Text = port, FontSize = 12 };
                label.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
                texts.Children.Add(label);
                var wired = _canvas.Graph.Wires.Where(w => w.From == node.Id && w.FromPort == port).Select(w => _canvas.Graph.Node(w.To)?.DisplayTitle).Where(t => t != null).Distinct().ToList();
                if (wired.Count > 0) texts.Children.Add(Caption("→ " + string.Join(", ", wired)));
                texts.Children.Add(Caption(card.Previews.TryGetValue(port, out var p) ? "Last run: " + p : "Not run yet"));
                Grid.SetColumn(texts, 1);
                row.Children.Add(texts);
                section.Children.Add(row);
            }
        }

        // Actions
        var actions = Section("Actions");
        foreach (var command in NodeCommands(card, false))
        {
            if (command?.Action == null) continue;
            if (command.Header == "Rename") continue;
            actions.Children.Add(PanelButton(command.Glyph, command.Header, command.Action, command.Enabled,
                string.IsNullOrEmpty(command.Gesture) ? null : command.Gesture));
        }
    }

    // ---------- Quick actions ----------

    /// <summary>
    /// Ctrl+/: one search over the canvas's commands and every node, as Figma's quick actions.
    /// Commands come first; a node is added in the middle of the view.
    /// </summary>
    private void ShowActions()
    {
        var commands = new List<(LibraryEntry entry, Action run)>();
        void Command(string title, string detail, string glyph, Action run) =>
            commands.Add((new LibraryEntry("Actions", title, detail, glyph, "TextSecondary", () => new GraphNode { Kind = NodeKind.Watch }, keywords: "command action"), run));
        Command("Apply", "Write the graph to the model as one undo step · Ctrl+Enter", "\uE768", Run);
        Command(LiveSwitch.IsChecked == true ? "Turn Live preview off" : "Turn Live preview on", "Show what Apply would do on every change", "\uE945", () => LiveSwitch.IsChecked = LiveSwitch.IsChecked != true);
        Command("Keep what it made", "The next Apply makes new elements", "\uE718", () => OnBake(this, new RoutedEventArgs()));
        Command("Save", "Ctrl+S", "\uE74E", () => Save());
        Command("New graph", "Ctrl+N", "\uE8F4", () => Load(null));
        Command("Open a saved graph", "Ctrl+O", "\uE838", () => OnOpen(this, new RoutedEventArgs()));
        Command("Tidy up", "Lay out left to right by the wires · L", "\uECA5", _canvas.Tidy);
        Command("Zoom to fit", "Shift+1", "\uE9A6", _canvas.ZoomToFit);
        Command("Zoom to selection", "Shift+2", "\uE71E", _canvas.FitSelection);
        Command("Select all", "Ctrl+A", "\uE8B3", _canvas.SelectAll);
        Command("Hand tool", "Drag to pan · H", "\uECE9", () => _canvas.Tool = CanvasTool.Hand);
        Command("Move tool", "Select and drag · V", "\uE8B0", () => _canvas.Tool = CanvasTool.Move);
        Command("Show or hide the panels", "Ctrl+\\", "\uE8A0", ToggleUi);
        Command("Undo", "Ctrl+Z", "\uE7A7", () => Undo(false));
        Command("Redo", "Ctrl+Y", "\uE7A6", () => Undo(true));
        Command("Open the graphs folder", "Where graphs are saved", "\uE838", () =>
        {
            System.IO.Directory.CreateDirectory(_actions.Store.Folder);
            Process.Start(new ProcessStartInfo(_actions.Store.Folder) { UseShellExecute = true });
        });
        var entries = commands.Select(c => c.entry).Concat(Library()).ToList();
        var area = new Point(_canvas.Insets.Left + (_canvas.ActualWidth - _canvas.Insets.Left - _canvas.Insets.Right) / 2 - 190, 56);
        _canvas.ShowSearch(area, null, entries, entry =>
        {
            var hit = commands.FirstOrDefault(c => ReferenceEquals(c.entry, entry));
            if (hit.run == null) return false;
            hit.run();
            return true;
        });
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
