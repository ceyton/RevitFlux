using System;
using System.Collections.Generic;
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

/// <summary>
/// The node editor surface: an endless dotted plane that pans (right or middle drag) and zooms
/// (wheel, around the cursor). Nodes drag by their header; wires drag from a port dot to another;
/// a drag on empty space selects a box of nodes; Delete removes the selection.
/// </summary>
public sealed class NodeCanvas : Grid
{
    public const double MinZoom = 0.25;
    public const double MaxZoom = 2;

    private readonly DotGrid _grid = new DotGrid();
    private readonly Canvas _world = new Canvas();
    private readonly Canvas _wireLayer = new Canvas { IsHitTestVisible = true };
    private readonly ScaleTransform _scale = new ScaleTransform(1, 1);
    private readonly TranslateTransform _pan = new TranslateTransform(40, 40);
    private readonly Dictionary<string, NodeView> _views = new Dictionary<string, NodeView>();
    private readonly List<(GraphWire wire, Path visible, Path hit)> _wires = new List<(GraphWire, Path, Path)>();
    private readonly HashSet<string> _selected = new HashSet<string>();
    private readonly Path _tempWire = new Path { StrokeThickness = 2, IsHitTestVisible = false, StrokeDashArray = new DoubleCollection { 4, 3 } };
    private readonly Rectangle _band = new Rectangle { StrokeThickness = 1, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly Popup _quickAdd = new Popup { StaysOpen = false, AllowsTransparency = true, Placement = PlacementMode.MousePoint };
    private GraphWire? _selectedWire;
    private bool _wiresPending;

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
        _tempWire.SetResourceReference(Shape.StrokeProperty, "Accent");
        _world.Children.Add(_tempWire);
        Panel.SetZIndex(_tempWire, 1000);
        Children.Add(_world);

        _band.SetResourceReference(Shape.StrokeProperty, "Accent");
        _band.SetResourceReference(Shape.FillProperty, "NavSelected");
        _band.HorizontalAlignment = HorizontalAlignment.Left;
        _band.VerticalAlignment = VerticalAlignment.Top;
        _band.Opacity = 0.6;
        Children.Add(_band);

        Graph = new FluxGraph();
    }

    public FluxGraph Graph { get; private set; }

    public double Zoom => _scale.ScaleX;

    /// <summary>The graph changed. true: in a way that changes what a run does.</summary>
    public event Action<bool>? Changed;
    public event Action? ZoomChanged;
    /// <summary>Opens a node's menu; the window fills it.</summary>
    public event Action<NodeView, ContextMenu>? MenuOpening;
    /// <summary>The quick-add list: what can be added (title, glyph, factory).</summary>
    public Func<IEnumerable<(string title, string glyph, string detail, Func<GraphNode> make)>>? Catalog { get; set; }

    public IEnumerable<NodeView> Views => _views.Values;
    public IReadOnlyCollection<string> Selection => _selected;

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
    }

    private NodeView AddView(GraphNode node)
    {
        var view = new NodeView(node, Graph);
        Canvas.SetLeft(view.Root, node.X);
        Canvas.SetTop(view.Root, node.Y);
        Panel.SetZIndex(view.Root, 10);
        view.Changed += affects => Changed?.Invoke(affects);
        view.PortsChanged += () =>
        {
            var before = Graph.Wires.Count;
            Graph.Repair();
            if (Graph.Wires.Count != before) RebuildAll();
            QueueWires();
        };
        view.Root.SizeChanged += (_, _) => QueueWires();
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
        var at = world ?? ToWorld(new Point(ActualWidth / 2 - 120, ActualHeight / 2 - 60));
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
        Changed?.Invoke(true);
    }

    public void Duplicate()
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
            copy.X += 40;
            copy.Y += 40;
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
        ApplySelection();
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
            view.SetState(status, state["message"]?.ToString());
        }
    }

    public void ClearRun()
    {
        foreach (var view in _views.Values)
        {
            view.LastAdded.Clear();
            view.SetState(null, null);
        }
    }

    // ---------- View ----------

    public Point ToWorld(Point screen) => new Point((screen.X - _pan.X) / _scale.ScaleX, (screen.Y - _pan.Y) / _scale.ScaleY);

    public void ZoomBy(double factor, Point? around = null)
    {
        var center = around ?? new Point(ActualWidth / 2, ActualHeight / 2);
        var before = ToWorld(center);
        var zoom = Math.Max(MinZoom, Math.Min(MaxZoom, _scale.ScaleX * factor));
        _scale.ScaleX = _scale.ScaleY = zoom;
        _pan.X = center.X - before.X * zoom;
        _pan.Y = center.Y - before.Y * zoom;
        _grid.InvalidateVisual();
        ZoomChanged?.Invoke();
    }

    public void FitAll() => FitTo(_views.Keys.ToList());

    private void FitTo(IReadOnlyCollection<string> ids)
    {
        var views = ids.Select(View).Where(v => v != null).ToList();
        if (views.Count == 0 || ActualWidth < 10)
        {
            _scale.ScaleX = _scale.ScaleY = 1;
            _pan.X = 40;
            _pan.Y = 40;
            _grid.InvalidateVisual();
            ZoomChanged?.Invoke();
            return;
        }
        var left = views.Min(v => v!.Node.X);
        var top = views.Min(v => v!.Node.Y);
        var right = views.Max(v => v!.Node.X + Math.Max(v.Root.ActualWidth, v.Root.Width));
        var bottom = views.Max(v => v!.Node.Y + Math.Max(v.Root.ActualHeight, 80));
        const double margin = 48;
        var zoom = Math.Min((ActualWidth - margin * 2) / Math.Max(1, right - left), (ActualHeight - margin * 2) / Math.Max(1, bottom - top));
        zoom = Math.Max(MinZoom, Math.Min(1.1, zoom));
        _scale.ScaleX = _scale.ScaleY = zoom;
        _pan.X = (ActualWidth - (right - left) * zoom) / 2 - left * zoom;
        _pan.Y = Math.Max(margin, (ActualHeight - (bottom - top) * zoom) / 2) - top * zoom;
        _grid.InvalidateVisual();
        ZoomChanged?.Invoke();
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

    public void RefreshWires()
    {
        _wireLayer.Children.Clear();
        _wires.Clear();
        foreach (var wire in Graph.Wires)
        {
            if (!_views.TryGetValue(wire.From, out var from) || !_views.TryGetValue(wire.To, out var to)) continue;
            if (!from.OutPorts.TryGetValue(wire.FromPort, out var a) || !to.InPorts.TryGetValue(wire.ToPort, out var b)) continue;
            var p0 = Center(a);
            var p1 = Center(b);
            if (p0 == null || p1 == null) continue;
            var geometry = Curve(p0.Value, p1.Value);
            var ids = GraphNode.OutputType(from.Node.Kind, wire.FromPort) == PortType.Ids;
            var visible = new Path { Data = geometry, StrokeThickness = wire == _selectedWire ? 3 : 2, IsHitTestVisible = false };
            visible.SetResourceReference(Shape.StrokeProperty, wire == _selectedWire ? "FocusStroke" : ids ? "Accent" : "TextSecondary");
            if (!ids && wire != _selectedWire) visible.Opacity = 0.85;
            var hit = new Path { Data = geometry, StrokeThickness = 12, Stroke = Brushes.Transparent, Cursor = Cursors.Hand, Tag = wire };
            hit.ToolTip = $"{from.Node.DisplayTitle}.{wire.FromPort} → {to.Node.DisplayTitle}.{wire.ToPort}";
            _wireLayer.Children.Add(visible);
            _wireLayer.Children.Add(hit);
            _wires.Add((wire, visible, hit));
        }
    }

    private Point? Center(FrameworkElement dot)
    {
        if (!dot.IsLoaded && dot.ActualWidth == 0) return null;
        try { return dot.TransformToAncestor(_world).Transform(new Point(dot.ActualWidth / 2, dot.ActualHeight / 2)); }
        catch (InvalidOperationException) { return null; }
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

    private void ApplySelection()
    {
        foreach (var pair in _views)
        {
            pair.Value.Selected = _selected.Contains(pair.Key);
            Panel.SetZIndex(pair.Value.Root, pair.Value.Selected ? 20 : 10);
        }
        RefreshWires();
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
        var source = e.OriginalSource as DependencyObject;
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
        if (e.Handled) return;
        var source = e.OriginalSource as DependencyObject;
        var position = e.GetPosition(this);

        if (e.ChangedButton is MouseButton.Middle or MouseButton.Right)
        {
            _drag = Drag.Pan;
            _dragStart = position;
            _panStart = new Point(_pan.X, _pan.Y);
            _dragMoved = false;
            CaptureMouse();
            e.Handled = true;
            return;
        }
        if (e.ChangedButton != MouseButton.Left) return;
        Focus();

        if (source is Path { Tag: GraphWire wire })
        {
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
            ShowQuickAdd(ToWorld(position));
            e.Handled = true;
            return;
        }
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0) ClearSelection();
        _drag = Drag.Band;
        _dragStart = position;
        CaptureMouse();
        e.Handled = true;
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
        CaptureMouse();
        UpdateTempWire(e.GetPosition(_world));
        _tempWire.Visibility = Visibility.Visible;
        e.Handled = true;
    }

    private void UpdateTempWire(Point world)
    {
        if (_wireFrom == null) return;
        var ports = _wireFrom.IsOutput ? _wireFrom.View.OutPorts : _wireFrom.View.InPorts;
        var start = ports.TryGetValue(_wireFrom.Name, out var dot) ? Center(dot) : null;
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
                break;
            case Drag.Move:
            {
                var delta = (position - _dragStart) / _scale.ScaleX;
                if (delta.Length > 1) _dragMoved = true;
                foreach (var pair in _moveStart)
                {
                    var view = _views[pair.Key];
                    view.Node.X = Math.Round(pair.Value.X + delta.X);
                    view.Node.Y = Math.Round(pair.Value.Y + delta.Y);
                    Canvas.SetLeft(view.Root, view.Node.X);
                    Canvas.SetTop(view.Root, view.Node.Y);
                }
                RefreshWires();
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
        var position = e.GetPosition(this);
        switch (_drag)
        {
            case Drag.Pan:
                if (!_dragMoved && e.ChangedButton == MouseButton.Right)
                {
                    var view = ViewOf(InputHitTest(position) as DependencyObject);
                    if (view != null) OpenMenu(view, view.Root);
                    else ShowQuickAdd(ToWorld(position));
                }
                break;
            case Drag.Move:
                if (_dragMoved) Changed?.Invoke(false);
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
                FinishWire(position);
                break;
        }
        _drag = Drag.None;
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    private void FinishWire(Point position)
    {
        _tempWire.Visibility = Visibility.Collapsed;
        var from = _wireFrom;
        _wireFrom = null;
        if (from == null) return;
        var target = PortAt(position);
        if (target == null || target.IsOutput == from.IsOutput || target.View == from.View) return;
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
                var c = Center(dot);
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
        var source = e.OriginalSource as DependencyObject;
        // A scrolling text box keeps its wheel.
        if (Find<TextBox>(source) is TextBox { IsKeyboardFocused: true }) return;
        ZoomBy(e.Delta > 0 ? 1.12 : 1 / 1.12, e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || Keyboard.FocusedElement is TextBox) return;
        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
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
                if (_selected.Count > 0) FitTo(_selected.ToList()); else FitAll();
                e.Handled = true;
                break;
            case Key.Escape:
                ClearSelection();
                e.Handled = true;
                break;
            case Key.Space when !ctrl:
                ShowQuickAdd(ToWorld(Mouse.GetPosition(this)));
                e.Handled = true;
                break;
        }
    }

    // ---------- Quick add ----------

    private void ShowQuickAdd(Point world)
    {
        if (Catalog == null) return;
        var items = Catalog().ToList();
        var border = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(6), Width = 300 };
        border.SetResourceReference(Border.BackgroundProperty, "CardBackground");
        border.SetResourceReference(Border.BorderBrushProperty, "CardStroke");
        var stack = new StackPanel();
        var search = new TextBox { FontSize = 13, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(0, 0, 0, 6) };
        System.Windows.Automation.AutomationProperties.SetName(search, "Search nodes");
        var list = new StackPanel();
        var scroll = new ScrollViewer { MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = list };
        stack.Children.Add(search);
        stack.Children.Add(scroll);
        border.Child = stack;
        _quickAdd.Child = border;

        void Fill()
        {
            list.Children.Clear();
            var words = search.Text.Trim().ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var item in items.Where(i => words.All(w => (i.title + " " + i.detail).ToLowerInvariant().Contains(w))).Take(60))
            {
                var row = MenuRow(item.glyph, item.title, item.detail);
                var make = item.make;
                row.Click += (_, _) =>
                {
                    _quickAdd.IsOpen = false;
                    AddNode(make(), world);
                };
                list.Children.Add(row);
            }
        }
        search.TextChanged += (_, _) => Fill();
        search.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && list.Children.Count > 0)
            {
                ((Button)list.Children[0]).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                e.Handled = true;
            }
            else if (e.Key == Key.Escape) _quickAdd.IsOpen = false;
            else if (e.Key == Key.Down && list.Children.Count > 0) { ((Button)list.Children[0]).Focus(); e.Handled = true; }
        };
        Fill();
        _quickAdd.PlacementTarget = this;
        _quickAdd.IsOpen = true;
        search.Focus();
        Keyboard.Focus(search);
    }

    /// <summary>A flat row: glyph, title and a short caption.</summary>
    public static Button MenuRow(string glyph, string title, string? detail)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var icon = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 14, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
        icon.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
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

    /// <summary>The dotted background; moves and scales with the view.</summary>
    private sealed class DotGrid : FrameworkElement
    {
        public TranslateTransform? Pan;
        public ScaleTransform? Scale;

        public DotGrid() => IsHitTestVisible = false;

        protected override void OnRender(DrawingContext dc)
        {
            var brush = TryFindResource("Divider") as Brush ?? Brushes.Gray;
            var background = TryFindResource("PageBackground") as Brush ?? Brushes.Transparent;
            dc.DrawRectangle(background, null, new Rect(0, 0, ActualWidth, ActualHeight));
            var zoom = Scale?.ScaleX ?? 1;
            var spacing = 24 * zoom;
            while (spacing < 12) spacing *= 2;
            var ox = (Pan?.X ?? 0) % spacing;
            var oy = (Pan?.Y ?? 0) % spacing;
            var r = Math.Max(0.8, 1.2 * Math.Min(1, zoom));
            for (var x = ox; x < ActualWidth; x += spacing)
                for (var y = oy; y < ActualHeight; y += spacing)
                    dc.DrawEllipse(brush, null, new Point(x, y), r, r);
        }
    }
}
