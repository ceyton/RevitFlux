using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Graphs;

namespace RevitFlux.Plugin.Graphs;

/// <summary>The canvas tool, as in Figma: Move selects and drags, Hand pans.</summary>
public enum CanvasTool { Move, Hand }

/// <summary>
/// The node editor surface, navigated like Figma: the wheel pans (Shift: sideways), Ctrl+wheel
/// zooms around the cursor, Space or the Hand tool drags the view, and right or middle drag pans
/// too. Nodes drag by their header and snap to their neighbours' edges and centers (red guides,
/// Ctrl skips snapping, Alt drags a copy); wires drag from a port dot to another; a drag on empty
/// space selects a box of nodes; arrow keys nudge; Delete removes the selection.
/// </summary>
public sealed class NodeCanvas : Grid
{
    public const double MinZoom = 0.1;
    public const double MaxZoom = 4;
    private const double SnapPixels = 6;

    private readonly DotGrid _grid = new DotGrid();
    private readonly Canvas _world = new Canvas();
    private readonly Canvas _wireLayer = new Canvas { IsHitTestVisible = true };
    // Smart guides while dragging, and the frame around a multiple selection: drawn in world units.
    private readonly Canvas _guideLayer = new Canvas { IsHitTestVisible = false };
    private readonly Rectangle _frame = new Rectangle { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly Border _frameLabel = new Border { IsHitTestVisible = false, Visibility = Visibility.Collapsed, CornerRadius = new CornerRadius(3), Padding = new Thickness(5, 1, 5, 2) };
    private readonly TextBlock _frameText = new TextBlock { FontSize = 11, Foreground = Brushes.White };
    private bool _spaceDown;
    private EventHandler? _animation;
    private readonly ScaleTransform _scale = new ScaleTransform(1, 1);
    private readonly TranslateTransform _pan = new TranslateTransform(40, 40);
    private readonly Dictionary<string, NodeView> _views = new Dictionary<string, NodeView>();
    private readonly List<(GraphWire wire, Path visible, Path hit)> _wires = new List<(GraphWire, Path, Path)>();
    private readonly HashSet<string> _selected = new HashSet<string>();
    private readonly Path _tempWire = new Path { StrokeThickness = 2, IsHitTestVisible = false, StrokeDashArray = new DoubleCollection { 4, 3 } };
    private readonly Rectangle _band = new Rectangle { StrokeThickness = 1, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    // Stays open until a click on the canvas, Esc, a choice or the window losing focus: a
    // popup that closes itself on mouse up would vanish right after a double-click opens it.
    private readonly Popup _search = new Popup { StaysOpen = true, AllowsTransparency = true, Placement = PlacementMode.Relative };
    private Point? _searchOnUp;
    private GraphWire? _selectedWire;
    private bool _wiresPending;
    // The node under the pointer: its wires stand out, the others step back.
    private string? _hoverNode;
    // While one loose node is dragged over a wire: the wire it would be inserted into.
    private GraphWire? _insertWire;

    private enum Drag { None, Pan, Band, Move, Wire }
    private Drag _drag;
    private Point _dragStart, _panStart;
    private bool _dragMoved;
    private Dictionary<string, Point> _moveStart = new Dictionary<string, Point>();
    private PortRef? _wireFrom;

    public NodeCanvas()
    {
        ClipToBounds = true;
        Focusable = true;
        FocusVisualStyle = null;
        Background = Brushes.Transparent;
        _grid.Pan = _pan;
        _grid.Scale = _scale;
        Children.Add(_grid);

        var group = new TransformGroup();
        group.Children.Add(_scale);
        group.Children.Add(_pan);
        _world.RenderTransform = group;
        _world.Children.Add(_wireLayer);
        Panel.SetZIndex(_wireLayer, 0);
        _tempWire.SetResourceReference(Shape.StrokeProperty, "Selection");
        _world.Children.Add(_tempWire);
        Panel.SetZIndex(_tempWire, 1000);
        _world.Children.Add(_guideLayer);
        Panel.SetZIndex(_guideLayer, 900);
        _frame.SetResourceReference(Shape.StrokeProperty, "Selection");
        _world.Children.Add(_frame);
        Panel.SetZIndex(_frame, 5);
        _frameLabel.SetResourceReference(Border.BackgroundProperty, "Selection");
        _frameLabel.Child = _frameText;
        _world.Children.Add(_frameLabel);
        Panel.SetZIndex(_frameLabel, 950);
        Children.Add(_world);

        _band.SetResourceReference(Shape.StrokeProperty, "Selection");
        _band.SetResourceReference(Shape.FillProperty, "SelectionFill");
        _band.HorizontalAlignment = HorizontalAlignment.Left;
        _band.VerticalAlignment = VerticalAlignment.Top;
        Children.Add(_band);
        // In the tree, so the menu finds the window's theme and styles.
        Children.Add(_search);

        Graph = new FluxGraph();
    }

    public FluxGraph Graph { get; private set; }

    public double Zoom => _scale.ScaleX;

    /// <summary>The graph changed. true: in a way that changes what a run does.</summary>
    public event Action<bool>? Changed;
    public event Action? ZoomChanged;
    /// <summary>Opens a node's menu; the window fills it.</summary>
    public event Action<NodeView, ContextMenu>? MenuOpening;
    /// <summary>A node's own button was pressed (pick, use selection, clear...).</summary>
    public event Action<NodeView, string>? NodeAction;
    /// <summary>A command for the window: "mute" (Ctrl+E) for the selected nodes.</summary>
    public event Action<string>? Command;
    /// <summary>How often each entry was added: the menu puts the usual ones first.</summary>
    public NodeUsage? Usage { get; set; }
    /// <summary>What the search menu offers.</summary>
    public Func<IReadOnlyList<LibraryEntry>>? Catalog { get; set; }

    public bool SearchOpen => _search.IsOpen;

    public IEnumerable<NodeView> Views => _views.Values;
    public IReadOnlyCollection<string> Selection => _selected;

    /// <summary>The selection changed (click, box, Select all, Delete, a layer row).</summary>
    public event Action? SelectionChanged;

    private CanvasTool _tool;
    /// <summary>Move or Hand. The window's toolbar shows it; V and H switch it.</summary>
    public CanvasTool Tool
    {
        get => _tool;
        set
        {
            if (_tool == value) return;
            _tool = value;
            UpdateCursor();
            ToolChanged?.Invoke();
        }
    }
    public event Action? ToolChanged;

    /// <summary>The parts of the canvas the floating panels cover: fit and new nodes keep clear of them.</summary>
    public Thickness Insets { get; set; }

    private Rect Usable()
    {
        var w = Math.Max(120, ActualWidth - Insets.Left - Insets.Right);
        var h = Math.Max(120, ActualHeight - Insets.Top - Insets.Bottom);
        return new Rect(ActualWidth - Insets.Left - Insets.Right < 120 ? 0 : Insets.Left, ActualHeight - Insets.Top - Insets.Bottom < 120 ? 0 : Insets.Top, w, h);
    }

    private void UpdateCursor() => Cursor = _drag == Drag.Pan ? Cursors.ScrollAll : _tool == CanvasTool.Hand || _spaceDown ? Cursors.Hand : null;

    /// <summary>Selects exactly these nodes (a layer row, the properties panel).</summary>
    public void SelectOnly(IEnumerable<string> ids)
    {
        _selected.Clear();
        _selectedWire = null;
        foreach (var id in ids) if (_views.ContainsKey(id)) _selected.Add(id);
        ApplySelection();
    }

    /// <summary>Pans (smoothly) so a node sits in the middle of the free part of the view; the zoom stays.</summary>
    public void Reveal(string id)
    {
        if (!_views.TryGetValue(id, out var view) || ActualWidth < 10) return;
        var area = Usable();
        var zoom = _scale.ScaleX;
        var cx = view.Node.X + view.Root.ActualWidth / 2;
        var cy = view.Node.Y + view.Root.ActualHeight / 2;
        var screen = new Point(cx * zoom + _pan.X, cy * zoom + _pan.Y);
        if (area.Contains(screen) && area.Contains(new Point(view.Node.X * zoom + _pan.X, view.Node.Y * zoom + _pan.Y))) return;
        AnimateView(zoom, area.X + area.Width / 2 - cx * zoom, area.Y + area.Height / 2 - cy * zoom);
    }

    /// <summary>Sets the zoom (1 = 100%) around the middle of the free part of the view.</summary>
    public void ZoomTo(double zoom, bool animate = true)
    {
        var area = Usable();
        var center = new Point(area.X + area.Width / 2, area.Y + area.Height / 2);
        var world = ToWorld(center);
        zoom = Math.Max(MinZoom, Math.Min(MaxZoom, zoom));
        var x = center.X - world.X * zoom;
        var y = center.Y - world.Y * zoom;
        if (animate) AnimateView(zoom, x, y); else SetView(zoom, x, y);
    }

    public void FitSelection()
    {
        if (_selected.Count > 0) FitTo(_selected.ToList(), true); else FitTo(_views.Keys.ToList(), true);
    }

    /// <summary>Lines up the selected nodes: left, center, right, top, middle, bottom; or spaces them evenly (h, v).</summary>
    public void Align(string how)
    {
        var views = _selected.Where(_views.ContainsKey).Select(id => _views[id]).ToList();
        if (views.Count < 2) return;
        Rect R(NodeView v) => new Rect(v.Node.X, v.Node.Y, Math.Max(1, v.Root.ActualWidth), Math.Max(1, v.Root.ActualHeight));
        var all = views.Select(R).ToList();
        var left = all.Min(r => r.Left);
        var right = all.Max(r => r.Right);
        var top = all.Min(r => r.Top);
        var bottom = all.Max(r => r.Bottom);
        switch (how)
        {
            case "h" when views.Count >= 3:
            {
                var sorted = views.OrderBy(v => v.Node.X).ToList();
                var gap = (right - left - sorted.Sum(v => R(v).Width)) / (sorted.Count - 1);
                var x = left;
                foreach (var v in sorted) { v.Node.X = Math.Round(x); x += R(v).Width + gap; }
                break;
            }
            case "v" when views.Count >= 3:
            {
                var sorted = views.OrderBy(v => v.Node.Y).ToList();
                var gap = (bottom - top - sorted.Sum(v => R(v).Height)) / (sorted.Count - 1);
                var y = top;
                foreach (var v in sorted) { v.Node.Y = Math.Round(y); y += R(v).Height + gap; }
                break;
            }
            case "h":
            case "v":
                MessageRequested?.Invoke("Select three or more nodes to space them evenly.");
                return;
            default:
                foreach (var v in views)
                {
                    var r = R(v);
                    switch (how)
                    {
                        case "left": v.Node.X = left; break;
                        case "center": v.Node.X = Math.Round((left + right) / 2 - r.Width / 2); break;
                        case "right": v.Node.X = Math.Round(right - r.Width); break;
                        case "top": v.Node.Y = top; break;
                        case "middle": v.Node.Y = Math.Round((top + bottom) / 2 - r.Height / 2); break;
                        case "bottom": v.Node.Y = Math.Round(bottom - r.Height); break;
                    }
                }
                break;
        }
        foreach (var v in views)
        {
            Canvas.SetLeft(v.Root, v.Node.X);
            Canvas.SetTop(v.Root, v.Node.Y);
        }
        MoveWires(views.Select(v => v.Node.Id).ToList());
        UpdateFrame();
        Changed?.Invoke(false);
    }

    public void Load(FluxGraph graph)
    {
        Graph = graph;
        Graph.Repair();
        _selected.Clear();
        _selectedWire = null;
        foreach (var view in _views.Values) _world.Children.Remove(view.Root);
        _views.Clear();
        foreach (var node in Graph.Nodes) AddView(node);
        RefreshWires();
        UpdateFrame();
        SelectionChanged?.Invoke();
    }

    private NodeView AddView(GraphNode node)
    {
        var view = new NodeView(node, Graph);
        Canvas.SetLeft(view.Root, node.X);
        Canvas.SetTop(view.Root, node.Y);
        Panel.SetZIndex(view.Root, 10);
        view.Changed += affects => Changed?.Invoke(affects);
        view.ActionRequested += action => NodeAction?.Invoke(view, action);
        view.PortsChanged += () =>
        {
            var before = Graph.Wires.Count;
            Graph.Repair();
            if (Graph.Wires.Count != before) RebuildAll();
            QueueWires();
        };
        view.Root.SizeChanged += (_, _) => QueueWires();
        view.Root.MouseEnter += (_, _) => { view.Hovered = _drag == Drag.None; Hover(node.Id); };
        view.Root.MouseLeave += (_, _) => { view.Hovered = false; if (_hoverNode == node.Id) Hover(null); };
        view.MenuButton.Click += (_, _) => OpenMenu(view, view.MenuButton);
        view.Root.ContextMenuOpening += (_, e) => e.Handled = true;
        _views[node.Id] = view;
        _world.Children.Add(view.Root);
        return view;
    }

    private void OpenMenu(NodeView view, FrameworkElement target)
    {
        if (!_selected.Contains(view.Node.Id)) Select(view.Node.Id, false);
        var menu = new ContextMenu { PlacementTarget = target, Placement = PlacementMode.Bottom };
        MenuOpening?.Invoke(view, menu);
        menu.IsOpen = true;
    }

    // ---------- Changes from outside ----------

    /// <summary>Adds a node; with no position given it goes to the middle of the view.</summary>
    public NodeView AddNode(GraphNode node, Point? world = null)
    {
        var area = Usable();
        var at = world ?? ToWorld(new Point(area.X + area.Width / 2 - 120, area.Y + area.Height / 2 - 60));
        node.X = Math.Round(at.X);
        node.Y = Math.Round(at.Y);
        node.EnsurePorts();
        Graph.Add(node);
        var view = AddView(node);
        Select(node.Id, false);
        Changed?.Invoke(node.Kind != NodeKind.Tool);
        return view;
    }

    /// <summary>Adds nodes already placed in the graph (from history), shifted to free space on the right.</summary>
    public void AddPlaced(IList<GraphNode> nodes)
    {
        if (nodes.Count == 0) return;
        var right = _views.Values.Where(v => !nodes.Contains(v.Node)).Select(v => v.Node.X + v.Root.ActualWidth).DefaultIfEmpty(double.NaN).Max();
        var shiftX = double.IsNaN(right) ? 0 : right + 120 - nodes.Min(n => n.X);
        foreach (var node in nodes)
        {
            node.X += shiftX;
            AddView(node);
        }
        RebuildAll();
        _selected.Clear();
        foreach (var n in nodes) _selected.Add(n.Id);
        ApplySelection();
        Changed?.Invoke(false);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => FitTo(nodes.Select(n => n.Id).ToList())));
    }

    public void DeleteSelection()
    {
        if (_selectedWire != null)
        {
            Graph.Wires.Remove(_selectedWire);
            var target = _selectedWire.To;
            _selectedWire = null;
            Rebuild(target);
            RefreshWires();
            Changed?.Invoke(true);
            return;
        }
        if (_selected.Count == 0) return;
        var touched = Graph.Wires.Where(w => _selected.Contains(w.From)).Select(w => w.To).ToList();
        foreach (var id in _selected.ToList())
        {
            if (_views.TryGetValue(id, out var view)) _world.Children.Remove(view.Root);
            _views.Remove(id);
            Graph.Remove(id);
        }
        _selected.Clear();
        foreach (var id in touched.Distinct()) Rebuild(id);
        RefreshWires();
        UpdateFrame();
        SelectionChanged?.Invoke();
        Changed?.Invoke(true);
    }

    /// <summary>Copies the selected nodes and the wires between them; the copies become the selection.</summary>
    public void Duplicate() => Duplicate(40);

    private void Duplicate(double offset)
    {
        if (_selected.Count == 0) return;
        var map = new Dictionary<string, string>();
        var copies = new List<GraphNode>();
        foreach (var id in _selected)
        {
            var node = Graph.Node(id);
            if (node == null) continue;
            var copy = Newtonsoft.Json.JsonConvert.DeserializeObject<GraphNode>(Newtonsoft.Json.JsonConvert.SerializeObject(node))!;
            copy.Id = "";
            copy.Uid = null; // a copy is a new node: it owns nothing the original made
            copy.X += offset;
            copy.Y += offset;
            if (copy.IsParameter && copy.Name != null) copy.Name = GraphBuilder.UniqueName(Graph, copy.Name);
            Graph.Add(copy);
            map[id] = copy.Id;
            copies.Add(copy);
        }
        // Wires between copied nodes are copied too.
        foreach (var w in Graph.Wires.Where(w => map.ContainsKey(w.From) && map.ContainsKey(w.To)).ToList())
            Graph.Connect(map[w.From], w.FromPort, map[w.To], w.ToPort, add: true);
        foreach (var c in copies) AddView(c);
        _selected.Clear();
        foreach (var c in copies) _selected.Add(c.Id);
        ApplySelection(newWires: true);
        RefreshWires();
        Changed?.Invoke(true);
    }

    public void SelectAll()
    {
        _selected.Clear();
        foreach (var id in _views.Keys) _selected.Add(id);
        ApplySelection();
    }

    public void Rebuild(string nodeId)
    {
        if (_views.TryGetValue(nodeId, out var view)) view.Build();
        QueueWires();
    }

    public void RebuildAll()
    {
        foreach (var view in _views.Values) view.Build();
        QueueWires();
    }

    public NodeView? View(string id) => _views.TryGetValue(id, out var v) ? v : null;

    /// <summary>Shows the result of a run on the nodes.</summary>
    public void ShowRun(JObject? nodes)
    {
        foreach (var view in _views.Values)
        {
            var state = nodes?[view.Node.Id] as JObject;
            view.LastAdded.Clear();
            view.SetPreviews(state?["preview"] as JObject);
            if (state == null)
            {
                view.SetState(null, null);
                continue;
            }
            var status = state["status"]?.ToString() switch
            {
                "done" => NodeStatus.Done,
                "failed" => NodeStatus.Failed,
                "skipped" => NodeStatus.Skipped,
                _ => (NodeStatus?)null
            };
            if (state["added"] is JArray added) view.LastAdded.AddRange(added.Select(t => t.Value<long>()));
            if (state["found"] is JArray found) view.LastAdded.AddRange(found.Select(t => t.Value<long>()));
            var message = state["message"]?.ToString();
            // Slow nodes say how long they took: the first place to look when a run drags.
            if (state["ms"]?.Value<long>() is long ms && ms >= 250 && status == NodeStatus.Done)
                message = (string.IsNullOrEmpty(message) ? "" : message + " · ") + (ms >= 1000 ? $"{ms / 1000.0:0.0} s" : $"{ms} ms");
            view.SetState(status, message);
        }
    }

    public void ClearRun()
    {
        foreach (var view in _views.Values)
        {
            view.LastAdded.Clear();
            view.SetPreviews(null);
            view.SetState(null, null);
        }
    }

    // ---------- View ----------

    public Point ToWorld(Point screen) => new Point((screen.X - _pan.X) / _scale.ScaleX, (screen.Y - _pan.Y) / _scale.ScaleY);

    public void ZoomBy(double factor, Point? around = null)
    {
        StopAnimation();
        var area = Usable();
        var center = around ?? new Point(area.X + area.Width / 2, area.Y + area.Height / 2);
        var before = ToWorld(center);
        var zoom = Math.Max(MinZoom, Math.Min(MaxZoom, _scale.ScaleX * factor));
        SetView(zoom, center.X - before.X * zoom, center.Y - before.Y * zoom);
    }

    private void SetView(double zoom, double x, double y)
    {
        _scale.ScaleX = _scale.ScaleY = zoom;
        _pan.X = x;
        _pan.Y = y;
        _grid.InvalidateVisual();
        UpdateFrame();
        ZoomChanged?.Invoke();
    }

    private void PanBy(double dx, double dy)
    {
        StopAnimation();
        SetView(_scale.ScaleX, _pan.X + dx, _pan.Y + dy);
    }

    /// <summary>Glides to a view in about 200 ms (ease out); at once when the canvas is not on screen.</summary>
    private void AnimateView(double zoom, double x, double y)
    {
        StopAnimation();
        if (!IsVisible || !IsLoaded)
        {
            SetView(zoom, x, y);
            return;
        }
        double z0 = _scale.ScaleX, x0 = _pan.X, y0 = _pan.Y;
        var clock = Stopwatch.StartNew();
        _animation = (_, _) =>
        {
            var t = Math.Min(1, clock.Elapsed.TotalMilliseconds / 200.0);
            var k = 1 - Math.Pow(1 - t, 3);
            // Zoom eases in log space, so a big change does not rush at the end.
            var z = Math.Exp(Math.Log(z0) + (Math.Log(zoom) - Math.Log(z0)) * k);
            // The world point under the final center stays put along the way.
            var px = x0 + (x - x0) * k;
            var py = y0 + (y - y0) * k;
            SetView(z, px, py);
            if (t >= 1)
            {
                StopAnimation();
                SetView(zoom, x, y);
            }
        };
        CompositionTarget.Rendering += _animation;
    }

    private void StopAnimation()
    {
        if (_animation == null) return;
        CompositionTarget.Rendering -= _animation;
        _animation = null;
    }

    public void FitAll() => FitTo(_views.Keys.ToList(), false);

    /// <summary>Glides to show every node (Shift+1).</summary>
    public void ZoomToFit() => FitTo(_views.Keys.ToList(), true);

    private void FitTo(IReadOnlyCollection<string> ids, bool animate = false)
    {
        StopAnimation();
        var views = ids.Select(View).Where(v => v != null).ToList();
        var area = Usable();
        if (views.Count == 0 || ActualWidth < 10)
        {
            SetView(1, area.X + 40, area.Y + 40);
            return;
        }
        var left = views.Min(v => v!.Node.X);
        var top = views.Min(v => v!.Node.Y);
        var right = views.Max(v => v!.Node.X + Math.Max(v.Root.ActualWidth, v.Root.Width));
        var bottom = views.Max(v => v!.Node.Y + Math.Max(v.Root.ActualHeight, 80));
        const double margin = 40;
        var zoom = Math.Min((area.Width - margin * 2) / Math.Max(1, right - left), (area.Height - margin * 2) / Math.Max(1, bottom - top));
        zoom = Math.Max(MinZoom, Math.Min(1, zoom));
        var x = area.X + (area.Width - (right - left) * zoom) / 2 - left * zoom;
        var y = area.Y + Math.Max(margin, (area.Height - (bottom - top) * zoom) / 2) - top * zoom;
        if (animate) AnimateView(zoom, x, y); else SetView(zoom, x, y);
    }

    // ---------- Wires ----------

    private void QueueWires()
    {
        if (_wiresPending) return;
        _wiresPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _wiresPending = false;
            RefreshWires();
        }));
    }

    private int _wireRetries;

    public void RefreshWires()
    {
        _wireLayer.Children.Clear();
        _wires.Clear();
        var missing = false;
        foreach (var wire in Graph.Wires)
        {
            if (!_views.TryGetValue(wire.From, out var from) || !_views.TryGetValue(wire.To, out var to)) continue;
            if (!from.OutPorts.TryGetValue(wire.FromPort, out var a) || !to.InPorts.TryGetValue(wire.ToPort, out var b)) continue;
            var p0 = Center(from, a);
            var p1 = Center(to, b);
            if (p0 == null || p1 == null)
            {
                missing = true;
                continue;
            }
            var geometry = Curve(p0.Value, p1.Value);
            var type = from.Node.Kind == NodeKind.Tool && wire.FromPort == "result" ? PortType.Any : GraphNode.OutputType(from.Node.Kind, wire.FromPort);
            var visible = new Path { Data = geometry, IsHitTestVisible = false, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Tag = type };
            var hit = new Path { Data = geometry, StrokeThickness = 12, Stroke = Brushes.Transparent, Cursor = Cursors.Hand, Tag = wire };
            hit.ToolTip = $"{from.Node.DisplayTitle}.{wire.FromPort} → {to.Node.DisplayTitle}.{wire.ToPort}\nAlt+click deletes it";
            _wireLayer.Children.Add(visible);
            _wireLayer.Children.Add(hit);
            _wires.Add((wire, visible, hit));
            StyleWire(wire, visible);
        }
        // Dots built a moment ago have no layout yet: draw those wires once it is done (a few tries).
        if (missing && _wireRetries < 3)
        {
            _wireRetries++;
            QueueWires();
        }
        else _wireRetries = 0;
    }

    private void StyleWire(GraphWire wire, Path visible)
    {
        var type = visible.Tag is PortType t ? t : PortType.Any;
        var touched = _hoverNode != null && (wire.From == _hoverNode || wire.To == _hoverNode);
        var strong = wire == _selectedWire || wire == _insertWire || touched;
        visible.StrokeThickness = wire == _insertWire ? 5 : strong ? 3.5 : 2.25;
        visible.SetResourceReference(Shape.StrokeProperty, wire == _selectedWire || wire == _insertWire ? "Selection" : NodeView.PortBrush(type));
        visible.Opacity = strong ? 1 : _hoverNode != null ? 0.3 : 0.9;
    }

    /// <summary>Restyles the wires without rebuilding them (hover, insert target).</summary>
    private void RestyleWires()
    {
        foreach (var (wire, visible, _) in _wires) StyleWire(wire, visible);
    }

    private void Hover(string? nodeId)
    {
        if (_hoverNode == nodeId || _drag == Drag.Wire) return;
        _hoverNode = nodeId;
        RestyleWires();
    }

    /// <summary>
    /// A port dot's center in world units: the node's position plus where the dot sits on its card.
    /// The card's own layout does not change while it moves, so wires follow a drag at once.
    /// </summary>
    private Point? Center(NodeView view, FrameworkElement dot)
    {
        if (!dot.IsLoaded && dot.ActualWidth == 0) return null;
        try
        {
            var inCard = dot.TransformToAncestor(view.Root).Transform(new Point(dot.ActualWidth / 2, dot.ActualHeight / 2));
            return new Point(view.Node.X + inCard.X, view.Node.Y + inCard.Y);
        }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>Moves the wires of the given nodes to where their dots are now.</summary>
    private void MoveWires(ICollection<string> ids)
    {
        foreach (var (wire, visible, hit) in _wires)
        {
            if (!ids.Contains(wire.From) && !ids.Contains(wire.To)) continue;
            if (!_views.TryGetValue(wire.From, out var from) || !_views.TryGetValue(wire.To, out var to)) continue;
            if (!from.OutPorts.TryGetValue(wire.FromPort, out var a) || !to.InPorts.TryGetValue(wire.ToPort, out var b)) continue;
            var p0 = Center(from, a);
            var p1 = Center(to, b);
            if (p0 == null || p1 == null) continue;
            var geometry = Curve(p0.Value, p1.Value);
            visible.Data = geometry;
            hit.Data = geometry;
        }
    }

    /// <summary>The wire under a world point, if any (not one touching <paramref name="except"/>).</summary>
    private GraphWire? WireAt(Point world, string? except = null)
    {
        var pen = new Pen(Brushes.Black, 14 / Math.Max(0.25, _scale.ScaleX));
        foreach (var (wire, _, hit) in _wires)
        {
            if (except != null && (wire.From == except || wire.To == except)) continue;
            if (hit.Data != null && hit.Data.StrokeContains(pen, world)) return wire;
        }
        return null;
    }

    private static Geometry Curve(Point a, Point b)
    {
        var dx = Math.Max(48, Math.Abs(b.X - a.X) * 0.5);
        var figure = new PathFigure { StartPoint = a, IsFilled = false };
        figure.Segments.Add(new BezierSegment(new Point(a.X + dx, a.Y), new Point(b.X - dx, b.Y), b, true));
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        geometry.Freeze();
        return geometry;
    }

    // ---------- Selection ----------

    private void Select(string id, bool toggle)
    {
        _selectedWire = null;
        if (toggle)
        {
            if (!_selected.Remove(id)) _selected.Add(id);
        }
        else if (!_selected.Contains(id))
        {
            _selected.Clear();
            _selected.Add(id);
        }
        ApplySelection();
    }

    /// <summary>Shows the selection: only cards whose state changed are touched, and wires are
    /// restyled, not rebuilt (a selection never changes them), unless <paramref name="newWires"/>.</summary>
    private void ApplySelection(bool newWires = false)
    {
        foreach (var pair in _views)
        {
            var selected = _selected.Contains(pair.Key);
            if (pair.Value.Selected == selected) continue;
            pair.Value.Selected = selected;
            Panel.SetZIndex(pair.Value.Root, selected ? 20 : 10);
        }
        if (newWires) RefreshWires(); else RestyleWires();
        UpdateFrame();
        SelectionChanged?.Invoke();
    }

    /// <summary>
    /// The thin blue frame around two or more selected nodes, with a count under it, as Figma
    /// draws a multiple selection. Line widths stay one screen pixel at any zoom.
    /// </summary>
    private void UpdateFrame()
    {
        var views = _selected.Count < 2 ? null : _selected.Where(_views.ContainsKey).Select(id => _views[id]).ToList();
        if (views == null || views.Count < 2)
        {
            _frame.Visibility = Visibility.Collapsed;
            _frameLabel.Visibility = Visibility.Collapsed;
            return;
        }
        var zoom = _scale.ScaleX;
        var pad = 6 / zoom;
        var left = views.Min(v => v.Node.X) - pad;
        var top = views.Min(v => v.Node.Y) - pad;
        var right = views.Max(v => v.Node.X + v.Root.ActualWidth) + pad;
        var bottom = views.Max(v => v.Node.Y + v.Root.ActualHeight) + pad;
        _frame.StrokeThickness = 1 / zoom;
        _frame.Width = Math.Max(0, right - left);
        _frame.Height = Math.Max(0, bottom - top);
        Canvas.SetLeft(_frame, left);
        Canvas.SetTop(_frame, top);
        _frame.Visibility = Visibility.Visible;
        _frameText.Text = $"{views.Count} nodes";
        _frameLabel.LayoutTransform = new ScaleTransform(1 / zoom, 1 / zoom);
        _frameLabel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(_frameLabel, (left + right) / 2 - _frameLabel.DesiredSize.Width / 2);
        Canvas.SetTop(_frameLabel, bottom + 6 / zoom);
        _frameLabel.Visibility = Visibility.Visible;
    }

    // ---------- Smart guides ----------

    /// <summary>
    /// Snaps a drag so the moving nodes' box lines up with another node's left, center or right
    /// (and top, middle or bottom) when it comes within a few screen pixels, and draws the red
    /// guide for each match. Returns the corrected move.
    /// </summary>
    private Vector Snap(Vector delta)
    {
        _guideLayer.Children.Clear();
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 || _moveStart.Count == 0) return delta;
        var moving = _moveStart.Select(p => new Rect(p.Value.X + delta.X, p.Value.Y + delta.Y,
            Math.Max(1, _views[p.Key].Root.ActualWidth), Math.Max(1, _views[p.Key].Root.ActualHeight))).ToList();
        var box = moving.Aggregate(Rect.Union);
        var others = _views.Values.Where(v => !_moveStart.ContainsKey(v.Node.Id) && v.Root.ActualWidth > 0)
            .Select(v => new Rect(v.Node.X, v.Node.Y, v.Root.ActualWidth, v.Root.ActualHeight)).ToList();
        if (others.Count == 0) return delta;
        var limit = SnapPixels / _scale.ScaleX;

        double? Best(double[] mine, Func<Rect, double[]> theirs, out double at)
        {
            double? best = null;
            at = 0;
            foreach (var r in others)
                foreach (var o in theirs(r))
                    foreach (var m in mine)
                    {
                        var d = o - m;
                        if (Math.Abs(d) <= limit && (best == null || Math.Abs(d) < Math.Abs(best.Value)))
                        {
                            best = d;
                            at = o;
                        }
                    }
            return best;
        }

        var dx = Best(new[] { box.Left, box.Left + box.Width / 2, box.Right }, r => new[] { r.Left, r.Left + r.Width / 2, r.Right }, out var gx);
        var dy = Best(new[] { box.Top, box.Top + box.Height / 2, box.Bottom }, r => new[] { r.Top, r.Top + r.Height / 2, r.Bottom }, out var gy);
        if (dx is double ddx) { delta.X += ddx; box.X += ddx; }
        if (dy is double ddy) { delta.Y += ddy; box.Y += ddy; }

        var thin = 1 / _scale.ScaleX;
        void Line(double x1, double y1, double x2, double y2)
        {
            var line = new Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, StrokeThickness = thin };
            line.SetResourceReference(Shape.StrokeProperty, "Guide");
            _guideLayer.Children.Add(line);
        }
        static bool Near(double a, double b) => Math.Abs(a - b) < 0.5;
        if (dx != null)
        {
            // From the highest to the lowest box that has an edge or center on the guide.
            var hits = others.Where(r => Near(r.Left, gx) || Near(r.Right, gx) || Near(r.Left + r.Width / 2, gx)).Append(box).ToList();
            Line(gx, hits.Min(r => r.Top) - 8 * thin, gx, hits.Max(r => r.Bottom) + 8 * thin);
        }
        if (dy != null)
        {
            var hits = others.Where(r => Near(r.Top, gy) || Near(r.Bottom, gy) || Near(r.Top + r.Height / 2, gy)).Append(box).ToList();
            Line(hits.Min(r => r.Left) - 8 * thin, gy, hits.Max(r => r.Right) + 8 * thin, gy);
        }
        return delta;
    }

    public void ClearSelection()
    {
        _selected.Clear();
        _selectedWire = null;
        ApplySelection();
    }

    // ---------- Mouse ----------

    private static T? Find<T>(DependencyObject? d, Func<T, bool>? test = null) where T : DependencyObject
    {
        while (d != null)
        {
            if (d is T t && (test == null || test(t))) return t;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    private NodeView? ViewOf(DependencyObject? d)
    {
        var border = Find<Border>(d, b => _views.Values.Any(v => v.Root == b));
        return border == null ? null : _views.Values.FirstOrDefault(v => v.Root == border);
    }

    private static bool InEditor(DependencyObject? d) =>
        Find<TextBox>(d) != null || Find<ButtonBase>(d) != null || Find<FluxSlider>(d) != null;

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseDown(e);
        // The menu's own events route through the canvas too (it is the menu's parent).
        if (InSearch(e.OriginalSource)) return;
        // A click anywhere on the canvas closes the search menu.
        if (_search.IsOpen) CloseSearch();
        var source = e.OriginalSource as DependencyObject;
        if (e.ChangedButton == MouseButton.Left && (_tool == CanvasTool.Hand || _spaceDown) && !InEditor(source))
        {
            BeginPan(e.GetPosition(this));
            e.Handled = true;
            return;
        }
        if (e.ChangedButton == MouseButton.Left && source is Ellipse { Tag: PortRef port })
        {
            BeginWire(port, e);
            return;
        }
        if (!InEditor(source) && Keyboard.FocusedElement is TextBox) Focus();
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Handled || InSearch(e.OriginalSource)) return;
        var source = e.OriginalSource as DependencyObject;
        var position = e.GetPosition(this);

        if (e.ChangedButton is MouseButton.Middle or MouseButton.Right)
        {
            BeginPan(position);
            e.Handled = true;
            return;
        }
        if (e.ChangedButton != MouseButton.Left) return;
        Focus();

        if (source is Path { Tag: GraphWire wire })
        {
            if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0)
            {
                Graph.Wires.Remove(wire);
                if (_selectedWire == wire) _selectedWire = null;
                Rebuild(wire.To);
                Rebuild(wire.From);
                RefreshWires();
                Changed?.Invoke(true);
                e.Handled = true;
                return;
            }
            _selected.Clear();
            _selectedWire = wire;
            ApplySelection();
            e.Handled = true;
            return;
        }

        var view = ViewOf(source);
        if (view != null)
        {
            var ctrl = (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0;
            Select(view.Node.Id, ctrl);
            if (e.ClickCount == 2 && Find<Grid>(source, g => g == view.Header) != null && !InEditor(source))
            {
                view.BeginRename();
                e.Handled = true;
                return;
            }
            if (Find<Grid>(source, g => g == view.Header) != null && !InEditor(source))
            {
                // Alt drags a copy and leaves the originals where they are, as in Figma.
                if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0) Duplicate(0);
                foreach (var v in _views.Values) v.Hovered = false;
                _drag = Drag.Move;
                _dragStart = position;
                _dragMoved = false;
                _moveStart = _selected.Where(_views.ContainsKey).ToDictionary(id => id, id => new Point(_views[id].Node.X, _views[id].Node.Y));
                CaptureMouse();
                e.Handled = true;
            }
            return;
        }

        if (e.ClickCount == 2)
        {
            // Opened when the button comes up, so the release does not land on the menu.
            _searchOnUp = position;
            e.Handled = true;
            return;
        }
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0) ClearSelection();
        _drag = Drag.Band;
        _dragStart = position;
        CaptureMouse();
        e.Handled = true;
    }

    private void BeginPan(Point position)
    {
        StopAnimation();
        _drag = Drag.Pan;
        _dragStart = position;
        _panStart = new Point(_pan.X, _pan.Y);
        _dragMoved = false;
        CaptureMouse();
        UpdateCursor();
    }

    private void BeginWire(PortRef port, MouseButtonEventArgs e)
    {
        Focus();
        if (!port.IsOutput)
        {
            // Pick up the wire on this input and carry it on from its source.
            var existing = Graph.Into(port.View.Node.Id, port.Name).LastOrDefault();
            if (existing != null && _views.TryGetValue(existing.From, out var source) && source.OutPorts.TryGetValue(existing.FromPort, out var dot))
            {
                Graph.Wires.Remove(existing);
                port.View.Build();
                RefreshWires();
                Changed?.Invoke(true);
                port = (PortRef)dot.Tag;
            }
        }
        _wireFrom = port;
        _drag = Drag.Wire;
        _dragStart = e.GetPosition(this);
        _tempWire.SetResourceReference(Shape.StrokeProperty, NodeView.PortBrush(port.Type));
        CaptureMouse();
        UpdateTempWire(e.GetPosition(_world));
        _tempWire.Visibility = Visibility.Visible;
        e.Handled = true;
    }

    private void UpdateTempWire(Point world)
    {
        if (_wireFrom == null) return;
        var ports = _wireFrom.IsOutput ? _wireFrom.View.OutPorts : _wireFrom.View.InPorts;
        var start = ports.TryGetValue(_wireFrom.Name, out var dot) ? Center(_wireFrom.View, dot) : null;
        if (start == null) return;
        _tempWire.Data = _wireFrom.IsOutput ? Curve(start.Value, world) : Curve(world, start.Value);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var position = e.GetPosition(this);
        switch (_drag)
        {
            case Drag.Pan:
                if ((position - _dragStart).Length > 3) _dragMoved = true;
                _pan.X = _panStart.X + position.X - _dragStart.X;
                _pan.Y = _panStart.Y + position.Y - _dragStart.Y;
                _grid.InvalidateVisual();
                ZoomChanged?.Invoke();
                break;
            case Drag.Move:
            {
                var delta = (position - _dragStart) / _scale.ScaleX;
                if (delta.Length > 1) _dragMoved = true;
                if (_dragMoved) delta = Snap(delta);
                foreach (var pair in _moveStart)
                {
                    var view = _views[pair.Key];
                    view.Node.X = Math.Round(pair.Value.X + delta.X);
                    view.Node.Y = Math.Round(pair.Value.Y + delta.Y);
                    Canvas.SetLeft(view.Root, view.Node.X);
                    Canvas.SetTop(view.Root, view.Node.Y);
                }
                MoveWires(_moveStart.Keys);
                UpdateFrame();
                // One loose node over a wire: show where it would go in.
                var insert = _moveStart.Count == 1 && _dragMoved && !Graph.Wires.Any(w => _moveStart.ContainsKey(w.From) || _moveStart.ContainsKey(w.To))
                    ? WireAt(e.GetPosition(_world), _moveStart.Keys.First()) : null;
                if (insert != _insertWire)
                {
                    _insertWire = insert;
                    RestyleWires();
                }
                break;
            }
            case Drag.Band:
            {
                var x = Math.Min(position.X, _dragStart.X);
                var y = Math.Min(position.Y, _dragStart.Y);
                _band.Margin = new Thickness(x, y, 0, 0);
                _band.Width = Math.Abs(position.X - _dragStart.X);
                _band.Height = Math.Abs(position.Y - _dragStart.Y);
                _band.Visibility = _band.Width + _band.Height > 6 ? Visibility.Visible : Visibility.Collapsed;
                break;
            }
            case Drag.Wire:
                UpdateTempWire(e.GetPosition(_world));
                break;
        }
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (InSearch(e.OriginalSource) && _drag == Drag.None) return;
        var position = e.GetPosition(this);
        if (_searchOnUp is Point at && e.ChangedButton == MouseButton.Left)
        {
            _searchOnUp = null;
            _drag = Drag.None;
            if (IsMouseCaptured) ReleaseMouseCapture();
            ShowSearch(at, null);
            return;
        }
        switch (_drag)
        {
            case Drag.Pan:
                if (!_dragMoved && e.ChangedButton == MouseButton.Right)
                {
                    var view = ViewOf(InputHitTest(position) as DependencyObject);
                    if (view != null) OpenMenu(view, view.Root);
                    else OpenCanvasMenu(position);
                }
                break;
            case Drag.Move:
                _guideLayer.Children.Clear();
                if (_insertWire != null && _moveStart.Count == 1)
                {
                    var wire = _insertWire;
                    _insertWire = null;
                    if (!Splice(_moveStart.Keys.First(), wire)) RestyleWires();
                }
                else if (_dragMoved) Changed?.Invoke(false);
                break;
            case Drag.Band:
                if (_band.Visibility == Visibility.Visible)
                {
                    var a = ToWorld(new Point(_band.Margin.Left, _band.Margin.Top));
                    var b = ToWorld(new Point(_band.Margin.Left + _band.Width, _band.Margin.Top + _band.Height));
                    var box = new Rect(a, b);
                    foreach (var view in _views.Values)
                    {
                        var r = new Rect(view.Node.X, view.Node.Y, view.Root.ActualWidth, view.Root.ActualHeight);
                        if (box.IntersectsWith(r)) _selected.Add(view.Node.Id);
                    }
                    ApplySelection();
                }
                _band.Visibility = Visibility.Collapsed;
                break;
            case Drag.Wire:
                FinishWire(position, (position - _dragStart).Length > 24);
                break;
        }
        _drag = Drag.None;
        if (IsMouseCaptured) ReleaseMouseCapture();
        UpdateCursor();
    }

    /// <summary>Right-click on empty canvas: what can be done here.</summary>
    private void OpenCanvasMenu(Point position)
    {
        var world = ToWorld(position);
        var menu = new ContextMenu { PlacementTarget = this, Placement = PlacementMode.MousePoint };
        void Item(string header, string glyph, string gesture, Action action, bool enabled = true)
        {
            var item = new MenuItem
            {
                Header = header,
                InputGestureText = gesture,
                IsEnabled = enabled,
                Icon = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 13 }
            };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Item("Add a node…", "\uE710", "Tab", () => ShowSearch(position, null));
        Item("Paste here", "\uE77F", "Ctrl+V", () => Paste(world), CanPaste());
        menu.Items.Add(new Separator());
        Item("Select all", "\uE8B3", "Ctrl+A", SelectAll, _views.Count > 0);
        Item("Tidy up", "\uECA5", "L", Tidy, _views.Count > 0);
        Item("Zoom to fit", "\uE9A6", "Shift+1", () => FitTo(_views.Keys.ToList(), true), _views.Count > 0);
        Item("Zoom to 100%", "\uE71E", "Shift+0", () => ZoomTo(1));
        menu.Items.Add(new Separator());
        Item("Quick actions…", "\uE945", "Ctrl+/", () => Command?.Invoke("actions"));
        Item("Show or hide the panels", "\uE8A0", "Ctrl+\\", () => Command?.Invoke("ui"));
        menu.IsOpen = true;
    }

    private static bool CanPaste()
    {
        try { return Clipboard.ContainsText() && Clipboard.GetText().StartsWith(ClipboardTag, StringComparison.Ordinal); }
        catch (System.Runtime.InteropServices.ExternalException) { return false; }
    }

    private void FinishWire(Point position, bool moved)
    {
        _tempWire.Visibility = Visibility.Collapsed;
        var from = _wireFrom;
        _wireFrom = null;
        if (from == null) return;
        var target = PortAt(position);
        if (target == null)
        {
            // Dropped on empty space: offer the nodes that fit this wire.
            if (moved && ViewOf(InputHitTest(position) as DependencyObject) == null) ShowSearch(position, from);
            return;
        }
        if (target.IsOutput == from.IsOutput || target.View == from.View) return;
        var fromType = from.IsOutput ? from.Type : target.Type;
        var toType = from.IsOutput ? target.Type : from.Type;
        if (!GraphNode.Fits(fromType, toType))
        {
            MessageRequested?.Invoke($"{Describe(fromType)} cannot go into {Describe(toType)}.");
            return;
        }
        var output = from.IsOutput ? from : target;
        var input = from.IsOutput ? target : from;
        var add = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        var wire = Graph.Connect(output.View.Node.Id, output.Name, input.View.Node.Id, input.Name, add);
        if (wire == null)
        {
            if (Graph.CreatesCycle(output.View.Node.Id, input.View.Node.Id))
                MessageRequested?.Invoke("That wire would make a loop.");
            return;
        }
        input.View.Build();
        output.View.Build();
        RefreshWires();
        Changed?.Invoke(true);
    }

    /// <summary>A short message for the status bar.</summary>
    public event Action<string>? MessageRequested;

    /// <summary>The port under a point, with a little slack around each dot.</summary>
    private PortRef? PortAt(Point position)
    {
        PortRef? best = null;
        var bestDistance = 14.0;
        foreach (var view in _views.Values)
        {
            foreach (var dot in view.InPorts.Values.Concat(view.OutPorts.Values))
            {
                var c = Center(view, dot);
                if (c == null) continue;
                var screen = new Point(c.Value.X * _scale.ScaleX + _pan.X, c.Value.Y * _scale.ScaleY + _pan.Y);
                var d = (screen - position).Length;
                if (d < bestDistance)
                {
                    bestDistance = d;
                    best = (PortRef)dot.Tag;
                }
            }
        }
        return best;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (InSearch(e.OriginalSource)) return;
        var source = e.OriginalSource as DependencyObject;
        // A scrolling text box keeps its wheel.
        if (Find<TextBox>(source) is TextBox { IsKeyboardFocused: true }) return;
        // As in Figma: Ctrl+wheel (and a touchpad pinch) zooms, Shift+wheel pans sideways, the wheel pans.
        var mods = Keyboard.Modifiers;
        if ((mods & ModifierKeys.Control) != 0)
            ZoomBy(Math.Pow(1.0015, e.Delta), e.GetPosition(this));
        else if ((mods & ModifierKeys.Shift) != 0)
            PanBy(e.Delta * 0.6, 0);
        else
            PanBy(0, e.Delta * 0.6);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        // The menu handles its own keys; nothing may reach the nodes behind it.
        if (e.Handled || _search.IsOpen || Keyboard.FocusedElement is TextBox) return;
        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        switch (e.Key)
        {
            case Key.Delete:
            case Key.Back:
                DeleteSelection();
                e.Handled = true;
                break;
            case Key.A when ctrl:
                SelectAll();
                e.Handled = true;
                break;
            case Key.D when ctrl:
                Duplicate();
                e.Handled = true;
                break;
            case Key.F when !ctrl:
            case Key.D2 when shift && !ctrl:
                FitSelection();
                e.Handled = true;
                break;
            case Key.D1 when shift && !ctrl:
                FitTo(_views.Keys.ToList(), true);
                e.Handled = true;
                break;
            case Key.D0 when shift && !ctrl:
                ZoomTo(1);
                e.Handled = true;
                break;
            case Key.OemPlus when ctrl:
            case Key.Add when ctrl:
                ZoomBy(1.25);
                e.Handled = true;
                break;
            case Key.OemMinus when ctrl:
            case Key.Subtract when ctrl:
                ZoomBy(0.8);
                e.Handled = true;
                break;
            case Key.V when !ctrl:
                Tool = CanvasTool.Move;
                e.Handled = true;
                break;
            case Key.H when !ctrl:
                Tool = CanvasTool.Hand;
                e.Handled = true;
                break;
            case Key.Left:
            case Key.Right:
            case Key.Up:
            case Key.Down:
                Nudge(e.Key, shift ? 10 : 1);
                e.Handled = true;
                break;
            case Key.Oem2 when ctrl:
                Command?.Invoke("actions");
                e.Handled = true;
                break;
            case Key.Oem5 when ctrl:
                Command?.Invoke("ui");
                e.Handled = true;
                break;
            case Key.Escape:
                ClearSelection();
                e.Handled = true;
                break;
            case Key.Space when !ctrl:
                // Held: the hand. The view drags with the left button until it is let go.
                if (!_spaceDown)
                {
                    _spaceDown = true;
                    UpdateCursor();
                }
                e.Handled = true;
                break;
            case Key.Tab when !ctrl:
                ShowSearch(Mouse.GetPosition(this), null);
                e.Handled = true;
                break;
            case Key.C when ctrl:
                CopySelection();
                e.Handled = true;
                break;
            case Key.E when ctrl:
                if (_selected.Count > 0) Command?.Invoke("mute");
                e.Handled = true;
                break;
            case Key.L when !ctrl:
                Tidy();
                e.Handled = true;
                break;
            case Key.V when ctrl:
                Paste(ToWorld(Mouse.GetPosition(this)));
                e.Handled = true;
                break;
        }
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (e.Key == Key.Space && _spaceDown)
        {
            _spaceDown = false;
            UpdateCursor();
            e.Handled = true;
        }
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        // A Space released elsewhere must not leave the hand on.
        if (_spaceDown && !IsKeyboardFocusWithin)
        {
            _spaceDown = false;
            UpdateCursor();
        }
    }

    /// <summary>Moves the selected nodes by a few world units (Shift: 10).</summary>
    private void Nudge(Key key, double step)
    {
        if (_selected.Count == 0) return;
        var dx = key == Key.Left ? -step : key == Key.Right ? step : 0;
        var dy = key == Key.Up ? -step : key == Key.Down ? step : 0;
        foreach (var id in _selected)
        {
            if (!_views.TryGetValue(id, out var v)) continue;
            v.Node.X += dx;
            v.Node.Y += dy;
            Canvas.SetLeft(v.Root, v.Node.X);
            Canvas.SetTop(v.Root, v.Node.Y);
        }
        MoveWires(_selected.ToList());
        UpdateFrame();
        Changed?.Invoke(false);
    }

    // ---------- Insert and tidy ----------

    /// <summary>
    /// Puts a node into a wire: the wire's source feeds the node's first input that fits, and
    /// the node's first output that fits feeds what the wire fed.
    /// </summary>
    private bool Splice(string nodeId, GraphWire wire)
    {
        var node = Graph.Node(nodeId);
        var source = Graph.Node(wire.From);
        var target = Graph.Node(wire.To);
        var targetInput = target?.FindInput(wire.ToPort);
        if (node == null || source == null || targetInput == null) return false;
        var type = source.Kind == NodeKind.Tool && wire.FromPort == "result" ? PortType.Any : GraphNode.OutputType(source.Kind, wire.FromPort);
        var input = node.Inputs.FirstOrDefault(i => i.Type == type) ?? node.Inputs.FirstOrDefault(i => GraphNode.Fits(type, i.Type));
        var output = node.OutputNames().FirstOrDefault(o =>
            GraphNode.Fits(node.Kind == NodeKind.Tool && o == "result" ? PortType.Any : GraphNode.OutputType(node.Kind, o), targetInput.Type));
        if (input == null || output == null)
        {
            MessageRequested?.Invoke($"{node.DisplayTitle} does not fit on that wire.");
            return false;
        }
        Graph.Wires.Remove(wire);
        Graph.Connect(source.Id, wire.FromPort, node.Id, input.Name);
        Graph.Connect(node.Id, output, target!.Id, wire.ToPort);
        Rebuild(source.Id);
        Rebuild(node.Id);
        Rebuild(target.Id);
        RefreshWires();
        MessageRequested?.Invoke($"Inserted {node.DisplayTitle} between {source.DisplayTitle} and {target.DisplayTitle}.");
        Changed?.Invoke(true);
        return true;
    }

    /// <summary>Lays out the selection (two or more nodes) or the whole graph left to right by its wires.</summary>
    public void Tidy()
    {
        var ids = _selected.Count > 1 ? _selected.ToList() : _views.Keys.ToList();
        if (ids.Count == 0) return;
        GraphLayout.Arrange(Graph, ids, n => _views.TryGetValue(n.Id, out var v) && v.Root.ActualWidth > 0
            ? (v.Root.ActualWidth, v.Root.ActualHeight) : GraphLayout.Estimate(n));
        foreach (var id in ids)
        {
            if (!_views.TryGetValue(id, out var v)) continue;
            Canvas.SetLeft(v.Root, v.Node.X);
            Canvas.SetTop(v.Root, v.Node.Y);
        }
        MoveWires(ids);
        UpdateFrame();
        Changed?.Invoke(false);
        if (_selected.Count <= 1) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => FitTo(_views.Keys.ToList(), true)));
    }

    // ---------- Search menu ----------

    private static string Describe(PortType type) => type switch
    {
        PortType.Ids => "Elements",
        PortType.Integer => "A whole number",
        PortType.Bool => "A toggle",
        PortType.Any => "Anything",
        _ => "A " + type.ToString().ToLowerInvariant()
    };

    /// <summary>True for an event that comes from inside the search menu.</summary>
    private bool InSearch(object? source)
    {
        if (!_search.IsOpen || _search.Child == null || source is not DependencyObject d) return false;
        while (d != null)
        {
            if (ReferenceEquals(d, _search.Child) || ReferenceEquals(d, _search)) return true;
            d = (d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : null) ?? LogicalTreeHelper.GetParent(d);
        }
        return false;
    }

    public void CloseSearch()
    {
        if (!_search.IsOpen) return;
        _search.IsOpen = false;
        _search.Child = null;
        _tempWire.Visibility = Visibility.Collapsed;
        Focus();
    }

    /// <summary>
    /// Opens the search menu at a point of the canvas. With a wire dropped on empty space
    /// (<paramref name="from"/>), the nodes that fit it come first and the chosen one is wired in.
    /// Quick actions pass their own <paramref name="list"/> and take the entries they know
    /// (<paramref name="take"/> returns true); other entries are added as nodes in the middle of the view.
    /// </summary>
    public void ShowSearch(Point position, PortRef? from, IReadOnlyList<LibraryEntry>? list = null, Func<LibraryEntry, bool>? take = null)
    {
        if (list == null && Catalog == null) return;
        CloseSearch();
        var entries = list ?? Catalog!();
        List<LibrarySuggestion>? suggested = null;
        string? context = null;
        if (from != null)
        {
            suggested = NodeLibrary.Suggest(entries, from.Type, from.IsOutput, Usage == null ? null : Usage.Count);
            context = from.IsOutput
                ? $"Connect {from.View.Node.DisplayTitle} · {from.Name} to a new node"
                : $"Feed {from.View.Node.DisplayTitle} · {from.Name} from a new node";
            // Keep the dropped wire on screen while choosing.
            _wireFrom = from;
            UpdateTempWire(ToWorldPoint(position));
            _wireFrom = null;
            _tempWire.Visibility = Visibility.Visible;
        }
        var area = Usable();
        var world = take == null ? ToWorld(position) : ToWorld(new Point(area.X + area.Width / 2 - 120, area.Y + area.Height / 2 - 60));
        var menu = new NodeSearch(entries, suggested, take != null ? "Quick actions: commands and nodes" : context, Usage == null ? null : Usage.Count);
        menu.Closed += CloseSearch;
        menu.Picked += (entry, port) =>
        {
            CloseSearch();
            if (take != null && take(entry)) return;
            Add(entry, world, from, port);
        };
        _search.Child = menu;
        _search.PlacementTarget = this;
        // The menu's top left corner at the point; Popup keeps it on the screen.
        _search.HorizontalOffset = position.X - 12;
        _search.VerticalOffset = position.Y - 12;
        _search.IsOpen = true;
        menu.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(menu.FocusSearch));
    }

    private Point ToWorldPoint(Point screen) => ToWorld(screen);

    /// <summary>Adds a library entry at a world point; wires it to <paramref name="from"/> through <paramref name="port"/>.</summary>
    public NodeView Add(LibraryEntry entry, Point world, PortRef? from = null, string? port = null)
    {
        var node = entry.Make();
        Usage?.Bump(entry);
        if (node.IsParameter && string.IsNullOrEmpty(node.Name))
            node.Name = GraphBuilder.UniqueName(Graph, entry.Title.Split(' ')[0]);
        // Wired from an output: the new node sits right of the drop point; into an input: left of it.
        var width = node.Kind == NodeKind.Tool ? NodeView.ToolWidth : NodeView.ValueWidth;
        var at = from == null ? world : from.IsOutput ? new Point(world.X + 16, world.Y - 48) : new Point(world.X - width - 16, world.Y - 48);
        var view = AddNode(node, at);
        if (from != null && port != null)
        {
            var wire = from.IsOutput
                ? Graph.Connect(from.View.Node.Id, from.Name, node.Id, port, add: (Keyboard.Modifiers & ModifierKeys.Shift) != 0)
                : Graph.Connect(node.Id, port, from.View.Node.Id, from.Name);
            if (wire != null)
            {
                from.View.Build();
                view.Build();
                QueueWires();
                Changed?.Invoke(true);
            }
        }
        return view;
    }

    // ---------- Copy and paste ----------

    private const string ClipboardTag = "revitflux-nodes:";

    public void CopySelection()
    {
        if (_selected.Count == 0) return;
        var part = new FluxGraph { Name = "clip" };
        part.Nodes.AddRange(Graph.Nodes.Where(n => _selected.Contains(n.Id)));
        part.Wires.AddRange(Graph.Wires.Where(w => _selected.Contains(w.From) && _selected.Contains(w.To)));
        try { Clipboard.SetText(ClipboardTag + Newtonsoft.Json.JsonConvert.SerializeObject(part)); }
        catch (System.Runtime.InteropServices.ExternalException) { MessageRequested?.Invoke("The clipboard is busy. Try again."); }
    }

    /// <summary>Pastes copied nodes with their wires between them, the top left one at the point.</summary>
    public void Paste(Point world)
    {
        string text;
        try { text = Clipboard.ContainsText() ? Clipboard.GetText() : ""; }
        catch (System.Runtime.InteropServices.ExternalException) { return; }
        if (!text.StartsWith(ClipboardTag, StringComparison.Ordinal)) return;
        FluxGraph part;
        try { part = FluxGraph.FromJson(text.Substring(ClipboardTag.Length)); }
        catch (Newtonsoft.Json.JsonException) { return; }
        if (part.Nodes.Count == 0) return;
        var dx = world.X - part.Nodes.Min(n => n.X);
        var dy = world.Y - part.Nodes.Min(n => n.Y);
        var map = new Dictionary<string, string>();
        var copies = new List<GraphNode>();
        foreach (var node in part.Nodes)
        {
            var old = node.Id;
            node.Id = "";
            node.Uid = null; // a pasted node is new: it owns nothing the original made
            node.X = Math.Round(node.X + dx);
            node.Y = Math.Round(node.Y + dy);
            if (node.IsParameter && node.Name != null) node.Name = GraphBuilder.UniqueName(Graph, node.Name);
            Graph.Add(node);
            map[old] = node.Id;
            copies.Add(node);
        }
        foreach (var w in part.Wires)
            if (map.TryGetValue(w.From, out var a) && map.TryGetValue(w.To, out var b)) Graph.Connect(a, w.FromPort, b, w.ToPort, add: true);
        foreach (var c in copies) AddView(c);
        _selected.Clear();
        foreach (var c in copies) _selected.Add(c.Id);
        ApplySelection(newWires: true);
        RebuildAll();
        Changed?.Invoke(true);
    }

    /// <summary>A flat row: glyph, title and a short caption.</summary>
    public static Button MenuRow(string glyph, string title, string? detail, string brush = "Accent")
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var icon = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 14, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
        icon.SetResourceReference(TextBlock.ForegroundProperty, brush);
        grid.Children.Add(icon);
        var texts = new StackPanel();
        var t = new TextBlock { Text = title, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        texts.Children.Add(t);
        if (!string.IsNullOrEmpty(detail))
        {
            var d = new TextBlock { Text = detail, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
            d.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            texts.Children.Add(d);
        }
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);
        var button = new Button { Content = grid, ToolTip = detail };
        button.SetResourceReference(FrameworkElement.StyleProperty, "MenuRow");
        System.Windows.Automation.AutomationProperties.SetName(button, title);
        return button;
    }

    /// <summary>The dotted background; moves and scales with the view. One tiled brush, not a dot per call.</summary>
    private sealed class DotGrid : FrameworkElement
    {
        public TranslateTransform? Pan;
        public ScaleTransform? Scale;
        private DrawingBrush? _tile;
        private Brush? _tileDot;
        private double _tileSpacing, _tileRadius;

        public DotGrid() => IsHitTestVisible = false;

        protected override void OnRender(DrawingContext dc)
        {
            var dot = TryFindResource("CanvasDot") as Brush ?? Brushes.Gray;
            var background = TryFindResource("CanvasBackground") as Brush ?? Brushes.Transparent;
            var bounds = new Rect(0, 0, ActualWidth, ActualHeight);
            dc.DrawRectangle(background, null, bounds);
            var zoom = Scale?.ScaleX ?? 1;
            var spacing = 24 * zoom;
            while (spacing < 12) spacing *= 2;
            var r = Math.Max(0.8, 1.2 * Math.Min(1, zoom));
            if (_tile == null || !ReferenceEquals(dot, _tileDot) || Math.Abs(spacing - _tileSpacing) > 0.01 || Math.Abs(r - _tileRadius) > 0.01)
            {
                // A dot in the corner of a spacing-sized tile; the brush repeats it.
                var group = new DrawingGroup();
                group.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, spacing, spacing))));
                group.Children.Add(new GeometryDrawing(dot, null, new EllipseGeometry(new Point(0, 0), r, r)));
                group.Children.Add(new GeometryDrawing(dot, null, new EllipseGeometry(new Point(spacing, 0), r, r)));
                group.Children.Add(new GeometryDrawing(dot, null, new EllipseGeometry(new Point(0, spacing), r, r)));
                group.Children.Add(new GeometryDrawing(dot, null, new EllipseGeometry(new Point(spacing, spacing), r, r)));
                group.Freeze();
                _tile = new DrawingBrush(group)
                {
                    TileMode = TileMode.Tile,
                    ViewportUnits = BrushMappingMode.Absolute,
                    ViewboxUnits = BrushMappingMode.Absolute,
                    Viewbox = new Rect(0, 0, spacing, spacing),
                    Stretch = Stretch.None
                };
                _tileDot = dot;
                _tileSpacing = spacing;
                _tileRadius = r;
            }
            var ox = (Pan?.X ?? 0) % spacing;
            var oy = (Pan?.Y ?? 0) % spacing;
            _tile.Viewport = new Rect(ox, oy, spacing, spacing);
            dc.DrawRectangle(_tile, null, bounds);
        }
    }
}
