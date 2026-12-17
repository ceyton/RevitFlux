using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Graphs;

namespace RevitFlux.Plugin.Graphs;

/// <summary>A port dot: which node, which port, which side.</summary>
public sealed class PortRef
{
    public PortRef(NodeView view, string name, bool isOutput, PortType type)
    {
        View = view;
        Name = name;
        IsOutput = isOutput;
        Type = type;
    }

    public NodeView View { get; }
    public string Name { get; }
    public bool IsOutput { get; }
    public PortType Type { get; }
}

/// <summary>
/// The card of one node: a header (kind, title, state, menu), a row per input with its editor
/// (hidden while a wire feeds it), a row per output and the last run's message.
/// </summary>
public sealed class NodeView
{
    public const double ToolWidth = 290;
    public const double ValueWidth = 250;
    private const double PortSize = 12;

    private readonly FluxGraph _graph;
    private readonly StackPanel _body = new StackPanel { Margin = new Thickness(0, 6, 0, 6) };
    private readonly TextBlock _title = new TextBlock { FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _subtitle = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Ellipse _dot = new Ellipse { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 4, 0) };
    private readonly TextBlock _message = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 0, 12, 10), Visibility = Visibility.Collapsed };
    private readonly bool _panel;
    private bool _selected;
    private bool _hovered;
    private NodeStatus? _status;
    private bool _rangeOpen;

    /// <summary>
    /// A node's card; with <paramref name="panel"/> only its editors, without ports or frame, for
    /// the properties panel (the same node, edited from the side).
    /// </summary>
    public NodeView(GraphNode node, FluxGraph graph, bool panel = false)
    {
        Node = node;
        _graph = graph;
        _panel = panel;

        Root = new Border
        {
            Width = panel ? double.NaN : node.Kind == NodeKind.Tool ? ToolWidth : ValueWidth,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(panel ? 0 : 1),
            SnapsToDevicePixels = true
        };
        if (!panel) Root.SetResourceReference(Border.BackgroundProperty, "NodeBackground");
        AutomationProperties.SetName(Root, node.DisplayTitle);

        var stack = new StackPanel();
        Root.Child = stack;

        Header = new Grid { Background = Brushes.Transparent, Cursor = Cursors.SizeAll, Margin = new Thickness(10, 8, 4, 8) };
        Header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        // The kind's glyph on a soft chip of its color.
        var chip = new Grid { Width = 24, Height = 24, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        var tint = new Border { CornerRadius = new CornerRadius(6), Opacity = 0.14 };
        tint.SetResourceReference(Border.BackgroundProperty, BarBrush(node));
        chip.Children.Add(tint);
        var glyph = new TextBlock { Text = Glyph(node), FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        glyph.SetResourceReference(TextBlock.ForegroundProperty, BarBrush(node));
        chip.Children.Add(glyph);
        Header.Children.Add(chip);
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        _title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        _subtitle.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        titles.Children.Add(_title);
        titles.Children.Add(_subtitle);
        Grid.SetColumn(titles, 1);
        Header.Children.Add(titles);
        Grid.SetColumn(_dot, 2);
        Header.Children.Add(_dot);
        MenuButton = new Button { Content = "", ToolTip = "Node menu", Width = 24, Height = 24, FontSize = 12 };
        AutomationProperties.SetName(MenuButton, "Node menu");
        MenuButton.SetResourceReference(FrameworkElement.StyleProperty, "IconButton");
        Grid.SetColumn(MenuButton, 3);
        Header.Children.Add(MenuButton);
        if (!panel)
        {
            stack.Children.Add(Header);
            var line = new Rectangle { Height = 1 };
            line.SetResourceReference(Shape.FillProperty, "NodeStroke");
            stack.Children.Add(line);
        }
        else
        {
            _body.Margin = new Thickness(0);
            _message.Margin = new Thickness(0, 6, 0, 0);
        }
        stack.Children.Add(_body);
        _message.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        stack.Children.Add(_message);

        Build();
        SetState(null, null);
    }

    public GraphNode Node { get; }
    public Border Root { get; }
    public Grid Header { get; }
    public Button MenuButton { get; }
    public Dictionary<string, Ellipse> InPorts { get; } = new Dictionary<string, Ellipse>();
    public Dictionary<string, Ellipse> OutPorts { get; } = new Dictionary<string, Ellipse>();

    /// <summary>A value changed. true: it changes what a run does.</summary>
    public event Action<bool>? Changed;
    /// <summary>The inputs changed (an expression got a new variable): wires need checking.</summary>
    public event Action? PortsChanged;
    /// <summary>The header was double-clicked.</summary>
    public event Action? RenameRequested;
    /// <summary>A button on the card: pick, selection, clear, pick-point.</summary>
    public event Action<string>? ActionRequested;

    /// <summary>Elements the last run of this node added, for Select in Revit.</summary>
    public List<long> LastAdded { get; } = new List<long>();

    private readonly Dictionary<string, string> _previews = new Dictionary<string, string>();

    /// <summary>What each output gave on the last run; shown when the pointer rests on its dot.</summary>
    public void SetPreviews(JObject? previews)
    {
        _previews.Clear();
        if (previews != null)
            foreach (var p in previews.Properties()) _previews[p.Name] = p.Value.ToString();
        UpdatePortTips();
    }

    private void UpdatePortTips()
    {
        foreach (var pair in OutPorts)
            if (pair.Value.Tag is PortRef port)
                pair.Value.ToolTip = PortTip(port) + (_previews.TryGetValue(pair.Key, out var p) ? "\nLast run: " + p : "");
    }

    public bool Selected
    {
        get => _selected;
        set { _selected = value; ApplyBorder(); }
    }

    /// <summary>The pointer is over the card: a thin blue outline, as Figma shows what a click would select.</summary>
    public bool Hovered
    {
        get => _hovered;
        set
        {
            if (_hovered == value) return;
            _hovered = value;
            ApplyBorder();
        }
    }

    /// <summary>What each output gave on the last run (port, short text).</summary>
    public IReadOnlyDictionary<string, string> Previews => _previews;

    public void SetState(NodeStatus? status, string? message)
    {
        _status = status;
        _dot.SetResourceReference(Shape.FillProperty, status switch
        {
            NodeStatus.Done => "SuccessText",
            NodeStatus.Failed => "ErrorText",
            NodeStatus.Skipped => "TextDisabled",
            _ => "ControlStroke"
        });
        _dot.ToolTip = status switch
        {
            NodeStatus.Done => "Ran",
            NodeStatus.Failed => "Failed",
            NodeStatus.Skipped => "Not run",
            _ => "Not run yet"
        };
        var show = !string.IsNullOrEmpty(message) && Node.Kind != NodeKind.Number;
        _message.Text = message ?? "";
        _message.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        _message.SetResourceReference(TextBlock.ForegroundProperty, status == NodeStatus.Failed ? "ErrorText" : "TextSecondary");
        if (Node.Kind == NodeKind.Watch)
        {
            _message.FontFamily = new FontFamily("Cascadia Mono, Consolas");
            _message.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        }
        ApplyBorder();
    }

    private void ApplyBorder()
    {
        if (_panel) return;
        var thick = _selected || _status == NodeStatus.Failed;
        Root.BorderThickness = new Thickness(thick ? 2 : 1);
        Root.SetResourceReference(Border.BorderBrushProperty,
            _selected ? "Selection" : _status == NodeStatus.Failed ? "ErrorText" : _hovered ? "Selection" : "NodeStroke");
        // Keep the content still when the border grows.
        Root.Padding = new Thickness(thick ? 0 : 1);
    }

    /// <summary>The color of a node: tools by what they do, values by the kind of value they give.</summary>
    private static string BarBrush(GraphNode node) => node.Kind switch
    {
        NodeKind.Tool => node.Reads ? "PortIds" : "Accent",
        NodeKind.Number or NodeKind.Series or NodeKind.Range or NodeKind.Expression => "PortNumber",
        NodeKind.Toggle => "PortBool",
        NodeKind.Text => "PortText",
        NodeKind.Point => "PortPoint",
        NodeKind.Elements => "PortIds",
        _ => "PortAny"
    };

    /// <summary>The color of a port and its wires, by the kind of value.</summary>
    public static string PortBrush(PortType type) => type switch
    {
        PortType.Number or PortType.Integer => "PortNumber",
        PortType.Point => "PortPoint",
        PortType.Ids => "PortIds",
        PortType.Text => "PortText",
        PortType.Bool => "PortBool",
        _ => "PortAny"
    };

    private static string Glyph(GraphNode node) =>
        NodeLibrary.GlyphFor(node) ?? (node.Kind == NodeKind.Tool && node.Reads ? "\uE71C" : Glyph(node.Kind));

    public static string Glyph(NodeKind kind) => kind switch
    {
        NodeKind.Tool => "",
        NodeKind.Number => "",
        NodeKind.Toggle => "",
        NodeKind.Text => "",
        NodeKind.Point => "",
        NodeKind.Series => "",
        NodeKind.Range => "",
        NodeKind.Expression => "",
        NodeKind.Watch => "",
        NodeKind.Item => "",
        NodeKind.Elements => "\uE8B0",
        NodeKind.Gate => "\uE71C",
        NodeKind.Dispatch => "\uE8AB",
        _ => ""
    };

    /// <summary>Rebuilds the rows: after a wire change, an expression edit, or a rename.</summary>
    public void Build()
    {
        BuildBody();
        UpdatePortTips();
    }

    private void BuildBody()
    {
        InPorts.Clear();
        OutPorts.Clear();
        _body.Children.Clear();
        _title.Text = Node.DisplayTitle;
        _subtitle.Text = Node.Kind == NodeKind.Tool ? (Node.Reads ? "Reads · " : "") + (Node.Tool ?? "") : Node.IsParameter && !string.IsNullOrEmpty(Node.Name) ? "Parameter" : KindLabel(Node.Kind);
        _subtitle.Visibility = string.IsNullOrEmpty(_subtitle.Text) ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(Root, Node.DisplayTitle);

        switch (Node.Kind)
        {
            case NodeKind.Tool:
                foreach (var input in Node.Inputs) _body.Children.Add(InputRow(input));
                if (Node.Inputs.Count == 0)
                    _body.Children.Add(Note("No inputs. Use Edit arguments in the node menu."));
                var hidden = Node.Args == null ? 0 : Math.Max(0, CountValues(Node.Args) - Node.Inputs.Count);
                if (hidden > 0) _body.Children.Add(Note($"{hidden} more value{(hidden == 1 ? "" : "s")} kept as recorded"));
                if (!_panel) _body.Children.Add(Divider());
                if (Node.Reads)
                {
                    _body.Children.Add(OutputRow("ids", "Found elements"));
                    _body.Children.Add(OutputRow("related", "Related (levels, hosts)"));
                    _body.Children.Add(OutputRow("result", "Reply"));
                }
                else
                {
                    _body.Children.Add(OutputRow("added", "Added elements"));
                    _body.Children.Add(OutputRow("modified", "Changed elements"));
                    _body.Children.Add(OutputRow("result", "Reply"));
                }
                break;
            case NodeKind.Elements:
                BuildElements();
                break;
            case NodeKind.Point:
                foreach (var input in Node.Inputs) _body.Children.Add(InputRow(input));
                if (!Node.Inputs.Any(i => _graph.Into(Node.Id, i.Name).Any()))
                {
                    var pick = SmallButton("\uE81D", "Pick in Revit", "Click a point in a Revit view (a plan works best). Esc cancels.");
                    pick.Click += (_, _) => ActionRequested?.Invoke("pick-point");
                    pick.HorizontalAlignment = HorizontalAlignment.Left;
                    _body.Children.Add(Row(pick, null, null));
                }
                _body.Children.Add(OutputRow("point", "Point"));
                break;
            case NodeKind.Number:
                BuildNumber();
                break;
            case NodeKind.Toggle:
            {
                var toggle = new CheckBox { IsChecked = Node.Value != 0 };
                toggle.SetResourceReference(FrameworkElement.StyleProperty, "Switch");
                AutomationProperties.SetName(toggle, Node.DisplayTitle);
                var state = Label(Node.Value != 0 ? "On" : "Off");
                state.Margin = new Thickness(8, 0, 0, 0);
                toggle.Checked += (_, _) => { Node.Value = 1; state.Text = "On"; Changed?.Invoke(true); };
                toggle.Unchecked += (_, _) => { Node.Value = 0; state.Text = "Off"; Changed?.Invoke(true); };
                var panel = new StackPanel { Orientation = Orientation.Horizontal };
                panel.Children.Add(toggle);
                panel.Children.Add(state);
                _body.Children.Add(Row(panel, null, "value"));
                break;
            }
            case NodeKind.Text:
            {
                var box = TextEditor(Node.Text ?? "", Node.DisplayTitle, text => { Node.Text = text; Changed?.Invoke(true); });
                _body.Children.Add(Row(box, null, "value"));
                break;
            }
            case NodeKind.Expression:
            {
                var formula = TextEditor(Node.Text ?? "", "Formula", text =>
                {
                    if (FluxExpression.TryVariables(text) == null)
                    {
                        SetState(NodeStatus.Failed, "The formula does not parse. Use numbers, names, + - * / ^ ( ) and functions like sin, sqrt, round, min, max.");
                        return;
                    }
                    Node.Text = text;
                    Node.EnsurePorts();
                    Build();
                    PortsChanged?.Invoke();
                    Changed?.Invoke(true);
                });
                formula.FontFamily = new FontFamily("Cascadia Mono, Consolas");
                formula.ToolTip = "Formula: + - * / % ^ ( ), sin cos tan sqrt abs round floor ceil min max pow ln log rad deg if pi. Names become inputs.";
                _body.Children.Add(Row(formula, null, null));
                foreach (var input in Node.Inputs) _body.Children.Add(InputRow(input));
                _body.Children.Add(OutputRow("result", "Result"));
                break;
            }
            case NodeKind.Watch:
                _body.Children.Add(InputRow(Node.Inputs[0]));
                break;
            default:
                foreach (var input in Node.Inputs) _body.Children.Add(InputRow(input));
                foreach (var output in Node.OutputNames()) _body.Children.Add(OutputRow(output, output == "list" ? "List" : output == "point" ? "Point" : output == "item" ? "Item" : output == "yes" ? "Yes" : output == "no" ? "No" : output == "value" ? "Value" : output));
                break;
        }
    }

    private static string KindLabel(NodeKind kind) => kind switch
    {
        NodeKind.Series => "start + step × i",
        NodeKind.Range => "Evenly spaced",
        NodeKind.Expression => "Formula",
        NodeKind.Watch => "Shows a value",
        NodeKind.Point => "x, y, z in mm",
        NodeKind.Item => "One item of a list",
        NodeKind.Gate => "Passes when the condition holds",
        NodeKind.Dispatch => "Split by a true/false pattern",
        _ => ""
    };

    /// <summary>Elements: how many and of what, buttons to pick, take the selection, clear.</summary>
    private void BuildElements()
    {
        var ids = Node.Ids ?? new List<long>();
        var summary = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap };
        summary.SetResourceReference(TextBlock.ForegroundProperty, ids.Count == 0 ? "TextSecondary" : "TextPrimary");
        summary.Text = ids.Count == 0 ? "Nothing picked yet" : $"{ids.Count} element{(ids.Count == 1 ? "" : "s")}";
        if (ids.Count > 0)
            summary.ToolTip = "Ids: " + string.Join(", ", ids.Take(40)) + (ids.Count > 40 ? $", … ({ids.Count - 40} more)" : "");
        var texts = new StackPanel();
        texts.Children.Add(summary);
        if (ids.Count > 0 && !string.IsNullOrEmpty(Node.Text))
        {
            var detail = Label(Node.Text!);
            detail.TextWrapping = TextWrapping.Wrap;
            texts.Children.Add(detail);
        }
        _body.Children.Add(Row(texts, null, null));

        var buttons = new WrapPanel { Margin = new Thickness(0, 4, 0, 2) };
        var pick = SmallButton("\uE8B0", "Pick", "Pick elements in Revit, then click Finish on Revit's options bar. Esc cancels.");
        pick.Click += (_, _) => ActionRequested?.Invoke("pick");
        buttons.Children.Add(pick);
        var selection = SmallButton("\uE762", "Use selection", "Take what is selected in Revit now");
        selection.Click += (_, _) => ActionRequested?.Invoke("selection");
        buttons.Children.Add(selection);
        if (ids.Count > 0)
        {
            var clear = SmallButton("\uE894", "Clear", "Forget the picked elements");
            clear.Click += (_, _) => ActionRequested?.Invoke("clear");
            buttons.Children.Add(clear);
        }
        _body.Children.Add(Row(buttons, null, null));
        _body.Children.Add(OutputRow("elements", "Elements"));
    }

    private static Button SmallButton(string glyph, string text, string tip)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        var icon = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 12, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(icon);
        panel.Children.Add(new TextBlock { Text = text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        var button = new Button { Content = panel, Padding = new Thickness(8, 3, 10, 3), Margin = new Thickness(0, 0, 6, 4), ToolTip = tip, MinHeight = 26 };
        AutomationProperties.SetName(button, text);
        return button;
    }

    private static int CountValues(JObject args) => ArgPaths.Inputs(args, out var more).Count + more;

    private void BuildNumber()
    {
        var min = Node.Min ?? 0;
        var max = Node.Max ?? 10;
        var step = Node.Step ?? 1;
        var slider = new FluxSlider { Margin = new Thickness(0, 0, 8, 0) };
        AutomationProperties.SetName(slider, Node.DisplayTitle);
        slider.Configure(min, max, step, Node.Value);
        var box = NumberEditor(Node.Value, Node.DisplayTitle, v =>
        {
            Node.Value = v;
            // A typed value may go past the slider: widen it.
            if (v < (Node.Min ?? v)) Node.Min = v;
            if (v > (Node.Max ?? v)) Node.Max = v;
            slider.Configure(Node.Min ?? 0, Node.Max ?? 10, Node.Step ?? 1, v);
            Changed?.Invoke(true);
        }, () => Node.Step ?? 1);
        box.Width = 76;
        slider.ValueChanged += (v, final) =>
        {
            Node.Value = v;
            box.Text = GraphEvaluator.Format(v);
            Changed?.Invoke(true);
        };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(slider);
        Grid.SetColumn(box, 1);
        grid.Children.Add(box);
        _body.Children.Add(Row(grid, null, "value"));

        if (_rangeOpen)
        {
            var range = new Grid { Margin = new Thickness(0, 6, 0, 0) };
            for (var i = 0; i < 3; i++) range.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            void Add(int column, string label, double value, Action<double> set)
            {
                var panel = new StackPanel { Margin = new Thickness(column == 0 ? 0 : 4, 0, 0, 0) };
                var caption = Label(label);
                caption.FontSize = 11;
                panel.Children.Add(caption);
                panel.Children.Add(NumberEditor(value, label, set, () => Node.Step ?? 1));
                Grid.SetColumn(panel, column);
                range.Children.Add(panel);
            }
            Add(0, "Min", min, v => { Node.Min = Math.Min(v, Node.Max ?? v); Node.Value = Math.Max(Node.Value, Node.Min.Value); Build(); Changed?.Invoke(true); });
            Add(1, "Step", step, v => { Node.Step = v > 0 ? v : null; Node.EnsurePorts(); Build(); Changed?.Invoke(false); });
            Add(2, "Max", max, v => { Node.Max = Math.Max(v, Node.Min ?? v); Node.Value = Math.Min(Node.Value, Node.Max.Value); Build(); Changed?.Invoke(true); });
            _body.Children.Add(Row(range, null, null));
        }
    }

    /// <summary>Shows or hides the min/step/max row of a number slider.</summary>
    public void ToggleRange()
    {
        _rangeOpen = !_rangeOpen;
        Build();
        PortsChanged?.Invoke();
    }

    public bool RangeOpen => _rangeOpen;

    private UIElement InputRow(GraphInput input)
    {
        var wires = _graph.Into(Node.Id, input.Name).ToList();
        var label = Label(input.Name);
        label.ToolTip = input.Path != null ? $"{input.Path} ({input.Type.ToString().ToLowerInvariant()})" : input.Type.ToString().ToLowerInvariant();
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        UIElement? editor;
        if (wires.Count > 0)
        {
            var names = wires.Select(w => _graph.Node(w.From)?.DisplayTitle ?? w.From).Distinct().ToList();
            var from = Label("← " + string.Join(", ", names));
            from.FontStyle = FontStyles.Italic;
            from.TextTrimming = TextTrimming.CharacterEllipsis;
            from.HorizontalAlignment = HorizontalAlignment.Right;
            from.ToolTip = "Wired: drag the wire off the dot to use a value here instead";
            editor = from;
        }
        else
        {
            editor = Editor(input, label);
        }

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(_panel ? 92 : Node.Kind == NodeKind.Tool ? 96 : 64) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(label);
        if (editor != null)
        {
            Grid.SetColumn(editor, 1);
            grid.Children.Add(editor);
        }
        else
        {
            Grid.SetColumnSpan(label, 2);
        }
        return Row(grid, input, null);
    }

    private UIElement? Editor(GraphInput input, TextBlock label)
    {
        void Set(JToken value)
        {
            input.Value = value;
            Changed?.Invoke(true);
        }

        switch (input.Type)
        {
            case PortType.Number:
            case PortType.Integer:
            {
                var value = SafeDouble(input.Value);
                var integer = input.Type == PortType.Integer;
                double Step() => integer ? 1 : GraphNode.NiceStep(Math.Max(10, Math.Abs(SafeDouble(input.Value)) * 2));
                var box = NumberEditor(value, input.Name, v => Set(integer ? new JValue((long)Math.Round(v)) : new JValue(v)), Step);
                Scrub(label, box, Step);
                return box;
            }
            case PortType.Bool:
            {
                var toggle = new CheckBox { IsChecked = input.Value?.Type == JTokenType.Boolean && input.Value.Value<bool>(), HorizontalAlignment = HorizontalAlignment.Right };
                toggle.SetResourceReference(FrameworkElement.StyleProperty, "Switch");
                AutomationProperties.SetName(toggle, input.Name);
                toggle.Checked += (_, _) => Set(new JValue(true));
                toggle.Unchecked += (_, _) => Set(new JValue(false));
                return toggle;
            }
            case PortType.Text:
                return TextEditor(input.Value?.Type == JTokenType.String ? input.Value.Value<string>() ?? "" : input.Value?.ToString() ?? "", input.Name,
                    text => Set(new JValue(text)));
            case PortType.Point:
            {
                var p = input.Value as JObject ?? new JObject { ["x"] = 0, ["y"] = 0, ["z"] = 0 };
                var grid = new Grid();
                var axes = p.Properties().Select(x => x.Name).ToList();
                if (axes.Count == 0) axes = new List<string> { "x", "y", "z" };
                for (var i = 0; i < axes.Count; i++)
                {
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    var axis = axes[i];
                    var box = NumberEditor(SafeDouble(p[axis]), $"{input.Name} {axis}", v =>
                    {
                        var copy = (JObject)(input.Value as JObject ?? p).DeepClone();
                        copy[axis] = v;
                        Set(copy);
                    }, () => 100);
                    box.ToolTip = axis + " (mm)";
                    box.Margin = new Thickness(i == 0 ? 0 : 3, 0, 0, 0);
                    Grid.SetColumn(box, i);
                    grid.Children.Add(box);
                }
                return grid;
            }
            case PortType.Ids:
            {
                var ids = input.Value as JArray ?? new JArray();
                var box = TextEditor(string.Join(", ", ids.Select(t => t.ToString())), input.Name, text =>
                {
                    var list = new JArray();
                    foreach (var part in text.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries))
                        if (long.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)) list.Add(id);
                    Set(list);
                });
                box.ToolTip = "Element ids, comma separated. Wire an Added output here to use the elements a node creates.";
                return box;
            }
            case PortType.Any:
                if (Node.Kind == NodeKind.Watch) return null;
                var json = input.Value?.ToString(Newtonsoft.Json.Formatting.None) ?? "";
                var any = TextEditor(json, input.Name, text =>
                {
                    try { Set(JToken.Parse(text)); }
                    catch (Newtonsoft.Json.JsonException) { Set(new JValue(text)); }
                });
                any.FontFamily = new FontFamily("Cascadia Mono, Consolas");
                return any;
        }
        return null;
    }

    private static double SafeDouble(JToken? t)
    {
        try { return GraphEvaluator.ToDouble(t); }
        catch (FormatException) { return 0; }
    }

    private Grid Row(UIElement content, GraphInput? input, string? output)
    {
        var grid = new Grid { Margin = new Thickness(0, 2, 0, 2), MinHeight = 28 };
        var inner = new Border { Padding = new Thickness(_panel ? 0 : 14, 0, _panel ? 0 : 14, 0), Child = content, VerticalAlignment = VerticalAlignment.Center };
        grid.Children.Add(inner);
        if (_panel) return grid;
        if (input != null)
        {
            var dot = Port(new PortRef(this, input.Name, false, input.Type), _graph.Into(Node.Id, input.Name).Any());
            dot.HorizontalAlignment = HorizontalAlignment.Left;
            dot.Margin = new Thickness(-PortSize / 2 - 1, 0, 0, 0);
            grid.Children.Add(dot);
            InPorts[input.Name] = dot;
        }
        if (output != null)
        {
            var dot = Port(new PortRef(this, output, true, GraphNode.OutputType(Node.Kind, output)), _graph.Wires.Any(w => w.From == Node.Id && w.FromPort == output));
            dot.HorizontalAlignment = HorizontalAlignment.Right;
            dot.Margin = new Thickness(0, 0, -PortSize / 2 - 1, 0);
            grid.Children.Add(dot);
            OutPorts[output] = dot;
        }
        return grid;
    }

    private UIElement OutputRow(string port, string label)
    {
        // The properties panel lists outputs on its own, with what each gave on the last run.
        if (_panel) return new Grid { Visibility = Visibility.Collapsed };
        var text = Label(label);
        text.HorizontalAlignment = HorizontalAlignment.Right;
        return Row(text, null, port);
    }

    private static Ellipse Port(PortRef port, bool connected)
    {
        var dot = new Ellipse
        {
            Width = PortSize,
            Height = PortSize,
            StrokeThickness = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Tag = port,
            Cursor = Cursors.Cross,
            ToolTip = PortTip(port)
        };
        dot.SetResourceReference(Shape.StrokeProperty, PortBrush(port.Type));
        dot.SetResourceReference(Shape.FillProperty, connected ? PortBrush(port.Type) : "NodeBackground");
        AutomationProperties.SetName(dot, (port.IsOutput ? "Output " : "Input ") + port.Name);
        dot.MouseEnter += (_, _) => { dot.Width = dot.Height = PortSize + 4; };
        dot.MouseLeave += (_, _) => { dot.Width = dot.Height = PortSize; };
        return dot;
    }

    private static string PortTip(PortRef port) => port.IsOutput
        ? $"{port.Name} ({TypeName(port.Type)}): drag to an input, or to empty space for suggestions"
        : $"{port.Name} ({TypeName(port.Type)}): drag from here to empty space for nodes that can feed it";

    private static string TypeName(PortType type) => type switch
    {
        PortType.Ids => "elements",
        PortType.Integer => "whole number",
        PortType.Bool => "on/off",
        PortType.Any => "any value",
        _ => type.ToString().ToLowerInvariant()
    };

    private static TextBlock Label(string text)
    {
        var t = new TextBlock { Text = text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        return t;
    }

    private static TextBlock Note(string text)
    {
        var t = Label(text);
        t.TextWrapping = TextWrapping.Wrap;
        t.Margin = new Thickness(14, 2, 14, 2);
        return t;
    }

    private static UIElement Divider()
    {
        var r = new Rectangle { Height = 1, Margin = new Thickness(14, 6, 14, 4) };
        r.SetResourceReference(Shape.FillProperty, "NodeStroke");
        return r;
    }

    private static TextBox SmallBox(string text, string name)
    {
        var box = new TextBox { Text = text, FontSize = 12, Padding = new Thickness(6, 3, 6, 3), MinHeight = 26 };
        AutomationProperties.SetName(box, name);
        return box;
    }

    /// <summary>A text editor that commits on Enter or when it loses focus; Escape restores.</summary>
    private static TextBox TextEditor(string text, string name, Action<string> commit)
    {
        var box = SmallBox(text, name);
        var multiline = text.Length > 48 || text.Contains("\n");
        if (multiline)
        {
            box.AcceptsReturn = true;
            box.TextWrapping = TextWrapping.Wrap;
            box.MaxHeight = 120;
            box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        }
        var committed = text;
        void Commit()
        {
            if (box.Text == committed) return;
            committed = box.Text;
            commit(box.Text);
        }
        box.LostKeyboardFocus += (_, _) => Commit();
        Pending.Add(box, Commit);
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && (!multiline || Keyboard.Modifiers == ModifierKeys.Control)) { Commit(); e.Handled = true; }
            else if (e.Key == Key.Escape) { box.Text = committed; e.Handled = true; }
        };
        return box;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TextBox, Action> Pending = new();

    /// <summary>Applies what is being typed in the focused editor, so a run uses it.</summary>
    public static void CommitFocused()
    {
        if (Keyboard.FocusedElement is TextBox box && Pending.TryGetValue(box, out var commit)) commit();
    }

    /// <summary>A number editor: type a value or a formula of numbers ("2*1500"); arrow keys step.</summary>
    private static TextBox NumberEditor(double value, string name, Action<double> commit, Func<double> step)
    {
        var box = SmallBox(GraphEvaluator.Format(value), name);
        box.TextAlignment = TextAlignment.Right;
        box.FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        var committed = box.Text;
        void Commit()
        {
            if (box.Text == committed) return;
            if (!TryNumber(box.Text, out var v))
            {
                box.Text = committed;
                return;
            }
            box.Text = committed = GraphEvaluator.Format(v);
            commit(v);
        }
        box.LostKeyboardFocus += (_, _) => Commit();
        Pending.Add(box, Commit);
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { Commit(); e.Handled = true; }
            else if (e.Key == Key.Escape) { box.Text = committed; e.Handled = true; }
            else if (e.Key is Key.Up or Key.Down && TryNumber(box.Text, out var v))
            {
                v += (e.Key == Key.Up ? 1 : -1) * step() * (Keyboard.Modifiers == ModifierKeys.Shift ? 10 : 1);
                box.Text = GraphEvaluator.Format(v);
                Commit();
                e.Handled = true;
            }
        };
        box.Tag = (Action)Commit;
        return box;
    }

    private static bool TryNumber(string text, out double value)
    {
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return true;
        try
        {
            var f = FluxExpression.Parse(text);
            if (f.Variables.Count > 0) return false;
            value = f.Evaluate(new Dictionary<string, double>());
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException) { return false; }
    }

    /// <summary>Dragging the label left or right changes the number, one step per 4 pixels.</summary>
    private static void Scrub(TextBlock label, TextBox box, Func<double> step)
    {
        label.Cursor = Cursors.SizeWE;
        label.Background = Brushes.Transparent;
        double startX = 0, startValue = 0;
        label.MouseLeftButtonDown += (_, e) =>
        {
            if (!TryNumber(box.Text, out startValue)) return;
            startX = e.GetPosition(null).X;
            label.CaptureMouse();
            e.Handled = true;
        };
        label.MouseMove += (_, e) =>
        {
            if (!label.IsMouseCaptured) return;
            var ticks = Math.Round((e.GetPosition(null).X - startX) / 4);
            box.Text = GraphEvaluator.Format(startValue + ticks * step());
        };
        label.MouseLeftButtonUp += (_, e) =>
        {
            if (!label.IsMouseCaptured) return;
            label.ReleaseMouseCapture();
            (box.Tag as Action)?.Invoke();
            e.Handled = true;
        };
    }

    /// <summary>Header double-click: rename in place.</summary>
    public void BeginRename()
    {
        var titles = (StackPanel)_title.Parent;
        var box = SmallBox(Node.DisplayTitle, "Node name");
        var index = titles.Children.IndexOf(_title);
        titles.Children.RemoveAt(index);
        titles.Children.Insert(index, box);
        var done = false;
        void Finish(bool keep)
        {
            if (done) return;
            done = true;
            if (keep && box.Text.Trim().Length > 0 && box.Text.Trim() != Node.DisplayTitle)
            {
                var text = box.Text.Trim();
                if (Node.IsParameter)
                {
                    Node.Name = null;
                    Node.Name = GraphBuilder.UniqueName(_graph, text);
                    Node.Title = null;
                }
                else Node.Title = text;
                Changed?.Invoke(false);
            }
            titles.Children.Remove(box);
            titles.Children.Insert(index, _title);
            Build();
            PortsChanged?.Invoke();
        }
        box.LostKeyboardFocus += (_, _) => Finish(true);
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { Finish(true); e.Handled = true; }
            else if (e.Key == Key.Escape) { Finish(false); e.Handled = true; }
        };
        box.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
    }

    internal void RaiseRename() => RenameRequested?.Invoke();
}
