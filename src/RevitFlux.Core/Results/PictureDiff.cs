using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace RevitFlux.Core.Results;

/// <summary>A rectangle of pixels; right and bottom are not part of it.</summary>
public readonly struct PixelBox
{
    public PixelBox(int left, int top, int right, int bottom) { Left = left; Top = top; Right = right; Bottom = bottom; }
    public int Left { get; }
    public int Top { get; }
    public int Right { get; }
    public int Bottom { get; }
}

/// <summary>
/// Compares two pictures of the same size (4 bytes per pixel, blue first) and groups what changed
/// into areas. No image library: the caller reads and writes the files.
/// </summary>
public sealed class PictureDiff
{
    /// <summary>Changes nearer than this many pixels are one area.</summary>
    private const int Tile = 16;

    /// <summary>A colour step below this is smoothing, not a change.</summary>
    private const int Tolerance = 32;

    private readonly byte[] _now;
    private readonly bool[] _changed;

    public int ChangedPixels { get; }
    public IReadOnlyList<PixelBox> Areas { get; }

    public PictureDiff(byte[] before, byte[] now, int width, int height)
    {
        if (before.Length != now.Length || now.Length != width * height * 4)
            throw new ArgumentException("the pictures must have the same size");
        _now = now;
        _changed = new bool[width * height];
        int cols = (width + Tile - 1) / Tile, rows = (height + Tile - 1) / Tile;
        var tiles = new PixelBox?[cols * rows];
        for (var i = 0; i < _changed.Length; i++)
        {
            var p = i * 4;
            if (Math.Abs(before[p] - now[p]) < Tolerance && Math.Abs(before[p + 1] - now[p + 1]) < Tolerance
                && Math.Abs(before[p + 2] - now[p + 2]) < Tolerance) continue;
            _changed[i] = true;
            ChangedPixels++;
            int x = i % width, y = i / width, t = y / Tile * cols + x / Tile;
            tiles[t] = Join(tiles[t], new PixelBox(x, y, x + 1, y + 1));
        }
        Areas = Group(tiles, cols, rows).OrderByDescending(b => (long)(b.Right - b.Left) * (b.Bottom - b.Top)).ToList();
    }

    private static PixelBox Join(PixelBox? a, PixelBox b) => a is not PixelBox p ? b
        : new PixelBox(Math.Min(p.Left, b.Left), Math.Min(p.Top, b.Top), Math.Max(p.Right, b.Right), Math.Max(p.Bottom, b.Bottom));

    private static IEnumerable<PixelBox> Group(PixelBox?[] tiles, int cols, int rows)
    {
        var open = new Stack<int>();
        for (var start = 0; start < tiles.Length; start++)
        {
            if (tiles[start] == null) continue;
            PixelBox? area = null;
            open.Push(start);
            while (open.Count > 0)
            {
                var t = open.Pop();
                if (tiles[t] is not PixelBox box) continue;
                area = Join(area, box);
                tiles[t] = null;
                for (var y = Math.Max(0, t / cols - 1); y <= Math.Min(rows - 1, t / cols + 1); y++)
                    for (var x = Math.Max(0, t % cols - 1); x <= Math.Min(cols - 1, t % cols + 1); x++)
                        if (tiles[y * cols + x] != null) open.Push(y * cols + x);
            }
            yield return area!.Value;
        }
    }

    /// <summary>The new picture, faded, with every changed pixel in red.</summary>
    public byte[] Picture()
    {
        var o = new byte[_now.Length];
        for (var i = 0; i < _changed.Length; i++)
        {
            var p = i * 4;
            if (_changed[i]) o[p + 2] = 230;
            else for (var c = 0; c < 3; c++) o[p + c] = (byte)(255 - (255 - _now[p + c]) / 4);
            o[p + 3] = 255;
        }
        return o;
    }

    /// <summary>
    /// Areas that changed at the same place on nearly every sheet, such as a printed date and time:
    /// per sheet, which of its areas are such ones. Needs three sheets; a larger change that covers
    /// such a place is not one of them.
    /// </summary>
    public static List<bool[]> Repeated(IReadOnlyList<IReadOnlyList<PixelBox>> sheets, int margin = 40)
    {
        bool Within(PixelBox a, PixelBox b) => a.Left >= b.Left - margin && a.Top >= b.Top - margin
            && a.Right <= b.Right + margin && a.Bottom <= b.Bottom + margin;
        var enough = Math.Max(3, (int)Math.Ceiling(sheets.Count * 0.8));
        return sheets.Select(own => own.Select(a => sheets.Count(s => s.Any(b => Within(a, b) && Within(b, a))) >= enough).ToArray()).ToList();
    }

    /// <summary>
    /// An area in paper mm as [left, bottom, right, top]. Null when the picture does not have the
    /// proportions of the paper: the place would be a guess.
    /// </summary>
    public static double[]? ToPaper(PixelBox b, int width, int height, double[] paper)
    {
        double w = paper[2] - paper[0], h = paper[3] - paper[1];
        if (w <= 0 || h <= 0 || Math.Abs(height / (double)width / (h / w) - 1) > 0.01) return null;
        double x(int px) => Math.Round(paper[0] + px * w / width, 1);
        double y(int py) => Math.Round(paper[3] - py * h / height, 1);
        return new[] { x(b.Left), y(b.Bottom), x(b.Right), y(b.Top) };
    }
}

/// <summary>File names that stay the same from one export to the next.</summary>
public static class PictureNames
{
    /// <summary>The label with what a file name cannot hold replaced; the id is added when the name is taken.</summary>
    public static string For(string? prefix, string label, long id, ISet<string> taken)
    {
        var name = Clean((string.IsNullOrWhiteSpace(prefix) ? "" : prefix!.Trim() + "_") + label);
        if (!taken.Add(name.ToLowerInvariant())) taken.Add((name += "_" + id).ToLowerInvariant());
        return name;
    }

    public static string Clean(string text)
    {
        var o = new StringBuilder();
        foreach (var c in text.Trim())
            o.Append(c < 32 || "<>:\"/\\|?*".IndexOf(c) >= 0 || Path.GetInvalidFileNameChars().Contains(c) ? '-' : c);
        var name = o.ToString().TrimEnd('.', ' ');
        if (name.Length > 100) name = name.Substring(0, 100);
        return name.Length == 0 ? "view" : name;
    }
}
