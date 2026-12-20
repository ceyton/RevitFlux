using System;
using RevitFlux.Core.Packages;

namespace RevitFlux.Core.Workflows;

/// <summary>
/// The line a grid or level shows in one view, and where its ends should go. All in view mm.
/// Positions are given along the axis the line runs: up for an upright line, right for a lying
/// one, so one range fits every grid in a row. No Revit types.
/// </summary>
public sealed class DatumLine
{
    public DatumLine(P2 start, P2 end)
    {
        Start = start;
        End = end;
    }

    public P2 Start { get; }
    public P2 End { get; }

    /// <summary>Runs more up than right: a grid in a plan, usually.</summary>
    public bool Upright => Math.Abs(End.Y - Start.Y) > Math.Abs(End.X - Start.X);

    private double From => Upright ? Start.Y : Start.X;
    private double To => Upright ? End.Y : End.X;

    /// <summary>
    /// Where the positions lie on the line, as parts of its length (0 = start, 1 = end, also
    /// beyond). Always ascending: Revit refuses a curve that runs the other way.
    /// </summary>
    public (double T0, double T1)? Parts(double from, double to)
    {
        var length = To - From;
        if (Math.Abs(length) < 1 || Math.Abs(to - from) < 1) return null;
        double a = (from - From) / length, b = (to - From) / length;
        return a < b ? (a, b) : (b, a);
    }

    /// <summary>The range that covers the crop and sticks out of it by a margin (negative = stays inside).</summary>
    public (double From, double To) Across(Rect2 crop, double margin) => Upright
        ? (crop.MinY - margin, crop.MaxY + margin)
        : (crop.MinX - margin, crop.MaxX + margin);

    /// <summary>
    /// The range of a short piece outside one side of the crop, so only the head shows beside the
    /// drawing. Null when the line does not run to that side.
    /// </summary>
    public (double From, double To)? Stub(Rect2 crop, string side, double length, double gap)
    {
        switch (side)
        {
            case "top" when Upright: return (crop.MaxY + gap, crop.MaxY + gap + length);
            case "bottom" when Upright: return (crop.MinY - gap - length, crop.MinY - gap);
            case "right" when !Upright: return (crop.MaxX + gap, crop.MaxX + gap + length);
            case "left" when !Upright: return (crop.MinX - gap - length, crop.MinX - gap);
            default: return null;
        }
    }

    /// <summary>Which ends carry the bubble for a side. Null when the line does not run to that side.</summary>
    public (bool Start, bool End)? Bubbles(string side)
    {
        var forward = To > From;
        switch (side)
        {
            case "both": return (true, true);
            case "none": return (false, false);
            case "top" when Upright:
            case "right" when !Upright: return (!forward, forward);
            case "bottom" when Upright:
            case "left" when !Upright: return (forward, !forward);
            default: return null;
        }
    }

    /// <summary>The side of the view an end points to.</summary>
    public string SideOf(bool end)
    {
        var high = end == To > From;
        return Upright ? (high ? "top" : "bottom") : (high ? "right" : "left");
    }
}
