using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Graphs;

namespace RevitFlux.Plugin.Graphs;

/// <summary>
/// Asks the architect about outputs edited by hand that the graph would now change differently:
/// one row per conflict, a choice each. Only the genuine conflicts reach it; edits the graph
/// does not touch are kept without asking.
/// </summary>
internal static class ConflictDialog
{
    private static readonly (string label, ConflictChoice choice)[] Choices =
    {
        ("Keep mine", ConflictChoice.KeepMine),
        ("Use the graph's value", ConflictChoice.ApplyProposed),
        ("Make mine the rule here", ConflictChoice.AdoptAsRule),
        ("Detach from the graph", ConflictChoice.Detach)
    };

    /// <summary>The answers as apply's resolve list, or null when cancelled.</summary>
    public static JArray? Ask(Window owner, JArray conflicts)
    {
        var rows = new StackPanel();
        var picks = new List<(string key, string? field, ComboBox box)>();
        foreach (var conflict in conflicts.OfType<JObject>())
        {
            var key = conflict["key"]?.ToString() ?? "";
            if (conflict["fields"] is JArray fields)
            {
                foreach (var f in fields.OfType<JObject>())
                {
                    var field = f["field"]?.ToString() ?? "";
                    var text = $"{Label(field)}: you set {Show(f["mine"])}, the graph now gives {Show(f["proposed"])} (was {Show(f["base"])})";
                    picks.Add((key, field, Row(rows, text, field)));
                }
            }
            else
            {
                var why = conflict["why"]?.ToString() ?? "edited by hand";
                picks.Add((key, null, Row(rows, $"An output you edited by hand: {why}", "output")));
            }
        }

        var window = new Window
        {
            Title = "Your edits and the graph disagree",
            Owner = owner,
            Width = 560,
            SizeToContent = SizeToContent.Height,
            MaxHeight = 640,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false
        };
        window.SetResourceReference(Window.BackgroundProperty, "PanelBackground");
        window.SetResourceReference(Window.ForegroundProperty, "TextPrimary");
        var root = new DockPanel { Margin = new Thickness(20) };
        var intro = new TextBlock
        {
            Text = "These were changed by hand, and the graph now proposes something else. Everything else you edited is kept without asking.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        };
        DockPanel.SetDock(intro, Dock.Top);
        root.Children.Add(intro);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var apply = new Button { Content = "Apply", IsDefault = true, MinWidth = 88, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 88 };
        apply.Click += (_, _) => window.DialogResult = true;
        buttons.Children.Add(apply);
        buttons.Children.Add(cancel);
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        root.Children.Add(new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        window.Content = root;
        if (window.ShowDialog() != true) return null;

        var answers = new JArray();
        foreach (var (key, field, box) in picks)
        {
            var answer = new JObject { ["key"] = key, ["choice"] = Choices[box.SelectedIndex].choice.ToString() };
            if (field != null) answer["field"] = field;
            answers.Add(answer);
        }
        return answers;
    }

    private static ComboBox Row(Panel rows, string text, string name)
    {
        var row = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        row.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) });
        var box = new ComboBox { SelectedIndex = 0, Width = 240, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var (label, _) in Choices) box.Items.Add(label);
        AutomationProperties.SetName(box, "Choice for " + name);
        row.Children.Add(box);
        rows.Children.Add(row);
        return box;
    }

    private static string Label(string field) =>
        field.StartsWith("p:", System.StringComparison.Ordinal) ? field.Substring(2) : char.ToUpperInvariant(field[0]) + field.Substring(1);

    private static string Show(JToken? value) => value == null || value.Type == JTokenType.Null ? "nothing" : GraphEvaluator.Preview(value);
}
