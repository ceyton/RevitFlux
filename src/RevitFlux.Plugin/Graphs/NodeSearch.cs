using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using RevitFlux.Core.Graphs;

namespace RevitFlux.Plugin.Graphs;

/// <summary>
/// The search menu of the canvas: a search box over the node library. Empty search lists the
/// library by category, or, when a wire was dropped on empty space, the nodes that fit it first.
/// Up/Down move, Enter adds, Esc closes. The focus stays in the search box.
/// </summary>
public sealed class NodeSearch : Border
{
    private readonly IReadOnlyList<LibraryEntry> _entries;
    private readonly IReadOnlyList<LibrarySuggestion> _suggested;
    private readonly TextBox _search = new TextBox { FontSize = 13, Padding = new Thickness(30, 6, 8, 6), BorderThickness = new Thickness(1) };
    private readonly StackPanel _list = new StackPanel();
    private readonly ScrollViewer _scroll;
    private readonly List<(Button row, LibraryEntry entry, string? port)> _rows = new List<(Button, LibraryEntry, string?)>();
    private int _highlight;

    /// <summary>An entry was chosen; port: the input or output to wire to the dropped wire.</summary>
    public event Action<LibraryEntry, string?>? Picked;
    public event Action? Closed;

    private readonly Func<LibraryEntry, int> _used;

    public NodeSearch(IReadOnlyList<LibraryEntry> entries, IReadOnlyList<LibrarySuggestion>? suggested, string? context, Func<LibraryEntry, int>? used = null)
    {
        _entries = entries;
        _used = used ?? (_ => 0);
        _suggested = suggested ?? Array.Empty<LibrarySuggestion>();
        Width = 380;
        CornerRadius = new CornerRadius(10);
        BorderThickness = new Thickness(1);
        Padding = new Thickness(6);
        Margin = new Thickness(12); // room for the shadow
        SetResourceReference(BackgroundProperty, "CardBackground");
        SetResourceReference(BorderBrushProperty, "CardStroke");
        Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 4, Opacity = 0.22, Direction = 270 };

        var stack = new StackPanel();
        if (context != null)
        {
            var caption = new TextBlock { Text = context, FontSize = 12, Margin = new Thickness(8, 2, 8, 6), TextTrimming = TextTrimming.CharacterEllipsis };
            caption.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            stack.Children.Add(caption);
        }

        var box = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        _search.SetResourceReference(TextBox.BackgroundProperty, "ControlBackground");
        _search.SetResourceReference(TextBox.ForegroundProperty, "TextPrimary");
        _search.SetResourceReference(TextBox.BorderBrushProperty, "Accent");
        AutomationProperties.SetName(_search, "Search nodes");
        box.Children.Add(_search);
        var glyph = new TextBlock { Text = "", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 14, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        glyph.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        box.Children.Add(glyph);
        var hint = new TextBlock { Text = "Search nodes and Revit actions", FontSize = 13, Margin = new Thickness(31, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextDisabled");
        box.Children.Add(hint);
        _search.TextChanged += (_, _) =>
        {
            hint.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            Fill();
        };
        stack.Children.Add(box);

        _scroll = new ScrollViewer { MaxHeight = 420, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _list, Focusable = false };
        stack.Children.Add(_scroll);

        var footer = new TextBlock { Text = "↑ ↓ move · Enter adds · Esc closes", FontSize = 12, Margin = new Thickness(8, 6, 8, 2) };
        footer.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        stack.Children.Add(footer);
        Child = stack;

        _search.PreviewKeyDown += OnKey;
        Fill();
    }

    public void FocusSearch()
    {
        _search.Focus();
        Keyboard.Focus(_search);
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down:
                Move(1);
                e.Handled = true;
                break;
            case Key.Up:
                Move(-1);
                e.Handled = true;
                break;
            case Key.PageDown:
                Move(8);
                e.Handled = true;
                break;
            case Key.PageUp:
                Move(-8);
                e.Handled = true;
                break;
            case Key.Enter:
                if (_rows.Count > 0) Choose(_highlight);
                e.Handled = true;
                break;
            case Key.Escape:
                Closed?.Invoke();
                e.Handled = true;
                break;
        }
    }

    private void Move(int by)
    {
        if (_rows.Count == 0) return;
        Highlight(Math.Max(0, Math.Min(_rows.Count - 1, _highlight + by)));
    }

    private void Highlight(int index)
    {
        if (_rows.Count == 0) return;
        if (_highlight < _rows.Count) _rows[_highlight].row.Tag = null;
        _highlight = index;
        var row = _rows[index].row;
        row.Tag = "hi";
        row.BringIntoView();
    }

    private void Choose(int index)
    {
        var (_, entry, port) = _rows[index];
        Picked?.Invoke(entry, port);
    }

    private void Fill()
    {
        _list.Children.Clear();
        _rows.Clear();
        _highlight = 0;
        var words = _search.Text.Trim().ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            if (_suggested.Count > 0)
            {
                Header("Fits this wire");
                foreach (var s in _suggested.Take(14)) Row(s.Entry, s.Port);
                Header("Everything else: type to search");
            }
            else
            {
                foreach (var group in _entries.GroupBy(e => e.Category))
                {
                    Header(group.Key);
                    foreach (var entry in group) Row(entry, null);
                }
            }
        }
        else
        {
            var fits = _suggested.ToDictionary(s => s.Entry, s => s.Port);
            var ranked = _entries
                .Select(e => (entry: e, score: Score(e, words)))
                .Where(x => x.score >= 0)
                // Entries that fit the dropped wire come first.
                .OrderBy(x => fits.Count > 0 && !fits.ContainsKey(x.entry) ? 1 : 0)
                .ThenBy(x => x.score)
                .ThenByDescending(x => _used(x.entry))
                .Take(60)
                .ToList();
            if (ranked.Count == 0)
            {
                var none = new TextBlock { Text = "No node matches. Try another word, like wall, move or tag.", FontSize = 12, Margin = new Thickness(8, 8, 8, 8), TextWrapping = TextWrapping.Wrap };
                none.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
                _list.Children.Add(none);
            }
            foreach (var (entry, _) in ranked) Row(entry, fits.TryGetValue(entry, out var p) ? p : null);
        }
        if (_rows.Count > 0) Highlight(0);
        _scroll.ScrollToTop();
    }

    /// <summary>Lower is better; -1: a word is missing.</summary>
    internal static int Score(LibraryEntry entry, string[] words) => NodeLibrary.Score(entry, words);

    private void Header(string text)
    {
        var t = new TextBlock { Text = text.ToUpperInvariant(), FontSize = 11, FontWeight = FontWeights.SemiBold, Margin = new Thickness(8, _list.Children.Count == 0 ? 2 : 10, 8, 4) };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        _list.Children.Add(t);
    }

    private void Row(LibraryEntry entry, string? port)
    {
        var row = NodeCanvas.MenuRow(entry.Glyph, entry.Title, port != null ? $"{entry.Detail} · wires to {port}" : entry.Detail, entry.Brush);
        row.Focusable = false;
        var index = _rows.Count;
        row.Click += (_, _) => Choose(index);
        row.MouseEnter += (_, _) => Highlight(index);
        _rows.Add((row, entry, port));
        _list.Children.Add(row);
    }
}
