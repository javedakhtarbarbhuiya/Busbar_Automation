using System.Drawing;

namespace BusbarCursorTrackingSample.Services;

/// <summary>Shape of a cut-out.</summary>
public enum SlotShape
{
    /// <summary>Straight slot with round ends: length × width.</summary>
    Slot,

    /// <summary>Rectangle with square corners: length × width.</summary>
    Rectangle,

    /// <summary>Square: side = width.</summary>
    Square,

    /// <summary>Round hole: diameter = width.</summary>
    Circle,
}

/// <summary>
/// What a slot's position along the bar is measured from: an end of the face. Where the face starts at a bend
/// that is the bend's corner (virtual sharp), at a bar end the end edge.
/// </summary>
public enum SlotAlongDatum
{
    /// <summary>The end of the face at a bend (its bend corner); the start when both ends, or neither, are at a bend.</summary>
    Auto,

    /// <summary>The start of the face: the end at the tail of the ALONG arrow.</summary>
    Start,

    /// <summary>The end of the face at the head of the ALONG arrow.</summary>
    End,
}

/// <summary>What a slot's position across the bar height is measured from.</summary>
public enum SlotAcrossDatum
{
    /// <summary>The bar's centre line, between the middles of the face's end edges (a slot on it is put on it).</summary>
    CentreLine,

    /// <summary>The long edge at the tail of the ACROSS arrow (which points up the screen when the face is picked).</summary>
    LowerEdge,

    /// <summary>The long edge at the head of the ACROSS arrow: the one that looked higher when the face was picked.</summary>
    UpperEdge,
}

/// <summary>
/// The dashboard "Slots" card: shape, size, direction and pattern of the selected slot, and of slots
/// placed next. Lengths in mm.
/// </summary>
public sealed class SlotSettings
{
    public SlotShape Shape { get; set; } = SlotShape.Slot;

    /// <summary>Overall length, end to end (slot and rectangle). Default 3/4 in.</summary>
    public double LengthMm { get; set; } = 19.05;

    /// <summary>Width (slot, rectangle), side (square) or diameter (circle). Default 7/16 in (3/8 in bolt).</summary>
    public double WidthMm { get; set; } = 11.1125;

    /// <summary>True: the long axis follows the bar; false: it runs across the bar height (slot, rectangle).</summary>
    public bool AlongBar { get; set; } = true;

    /// <summary>Pattern along the bar: number of instances (1 = no pattern).</summary>
    public int CountAlong { get; set; } = 1;

    /// <summary>
    /// Centre-to-centre spacing along the bar; negative = the copies go against the ALONG arrow (the card's Flip
    /// direction). Default 1 1/2 in.
    /// </summary>
    public double SpacingAlongMm { get; set; } = 38.1;

    /// <summary>Pattern across the bar height: number of instances (1 = no pattern).</summary>
    public int CountAcross { get; set; } = 1;

    /// <summary>
    /// Centre-to-centre spacing across the height; negative = the rows go against the ACROSS arrow (the card's Flip
    /// direction). Default 1 1/2 in.
    /// </summary>
    public double SpacingAcrossMm { get; set; } = 38.1;

    /// <summary>
    /// False (default): the first slot goes where you click, along the bar and across its height (near the
    /// face's centre line it snaps onto it). True: a click sets only the position along the bar and the slot
    /// (or its rows across the height) is centred on the face height.
    /// </summary>
    public bool CentreOnHeight { get; set; }

    /// <summary>
    /// True: each slot is cut once (a sketch with its size dimensions) and repeated with a SOLIDWORKS Linear
    /// Pattern, so count, spacing and size stay editable. False: every instance in one sketch and one cut.
    /// </summary>
    public bool UsePattern { get; set; } = true;

    /// <summary>What the slot's sketch measures its position along the bar from (default: the bend corner).</summary>
    public SlotAlongDatum MeasureAlong { get; set; } = SlotAlongDatum.Auto;

    /// <summary>What the slot's sketch measures its position across the height from (default: the centre line).</summary>
    public SlotAcrossDatum MeasureAcross { get; set; } = SlotAcrossDatum.CentreLine;
}

/// <summary>
/// A slot placed on the selected busbar face, with its pattern. <see cref="U"/> / <see cref="V"/> (mm, along
/// the bar / across the height from the middle of the face) are the centre of the first (seed) instance;
/// with <see cref="CentreOnHeight"/> V is the middle of the face height and the rows across it are centred on it.
/// </summary>
public sealed record FaceSlot(int Id, double U, double V, SlotShape Shape, bool AlongBar, double LengthMm, double WidthMm,
    int CountAlong, double SpacingAlongMm, int CountAcross, double SpacingAcrossMm, bool CentreOnHeight, string? Warning = null)
{
    public int InstanceCount => Math.Max(1, CountAlong) * Math.Max(1, CountAcross);

    /// <summary>What its sketch measures its position along the bar from.</summary>
    public SlotAlongDatum MeasureAlong { get; init; }

    /// <summary>What its sketch measures its position across the height from.</summary>
    public SlotAcrossDatum MeasureAcross { get; init; }
}

/// <summary>
/// What the dashboard lists for each slot: its settings, where its sketch will measure it from
/// (<see cref="Measure"/>), and every instance's outline as face (u, v) mm pairs: u0, v0, u1, v1, …
/// </summary>
public sealed record SlotInfo(int Id, string Name, double AlongMm, double HeightMm, string Shape, bool AlongBar,
    double LengthMm, double WidthMm, int CountAlong, double SpacingAlongMm, int CountAcross, double SpacingAcrossMm,
    bool Selected, string? Warning, bool CentreOnHeight, string MeasureAlong, string MeasureAcross, SlotMeasure Measure,
    double[][] Outlines);

/// <summary>
/// Where a slot's sketch measures the centre of its first cut-out (<see cref="SeedU"/>, <see cref="SeedV"/>, face mm)
/// from, and the two distances it dimensions:
/// <list type="bullet">
/// <item>Along the bar: from the "start" or "end" of the face (<see cref="AlongEnd"/>), its bend corner when
/// <see cref="AlongAtBend"/> (else its end edge), at u = <see cref="AlongDatumU"/>, <see cref="AlongMm"/> away.</item>
/// <item>Across the height: from the "CentreLine", "LowerEdge" or "UpperEdge" (<see cref="AcrossFrom"/>) at
/// v = <see cref="AcrossDatumV"/>, <see cref="AcrossMm"/> away; or on the centre line (no distance).</item>
/// </list>
/// Null parts: the face has no such reference (SOLIDWORKS Fully Define Sketch places it). The extents (mm) are the
/// cut-out's size along and across the bar, for placing the dimensions on the dashboard.
/// </summary>
public sealed record SlotMeasure(double SeedU, double SeedV, double ExtentAlongMm, double ExtentAcrossMm, string? AlongEnd,
    bool AlongAtBend, double? AlongDatumU, double? AlongMm, string? AcrossFrom, double? AcrossDatumV, double? AcrossMm,
    bool OnCentreLine);

/// <summary>
/// The slot face for the dashboard's slot view, in face (u, v) mm from its middle (u along the ALONG arrow, v along
/// the ACROSS arrow): its loops (outer first, then holes), its two ends (null: no straight end edge there), its long
/// edges (v) and its centre line (v; null without two end edges in line).
/// </summary>
public sealed record SlotFaceInfo(string Name, double HalfLengthMm, double HalfHeightMm, SlotFaceLoop[] Loops,
    SlotFaceEnd? Start, SlotFaceEnd? End, double? LowerV, double? UpperV, double? CentreLineV)
{
    /// <summary>
    /// Which way the ALONG arrow pointed on the SOLIDWORKS screen when the face was picked (unit x, y: right, up;
    /// null when the face was seen edge-on), so the slot view shows the face turned the same way.
    /// </summary>
    public double[]? ScreenAlong { get; init; }

    /// <summary>Which way the ACROSS arrow pointed on the SOLIDWORKS screen when the face was picked (as <see cref="ScreenAlong"/>).</summary>
    public double[]? ScreenAcross { get; init; }
}

/// <summary>Another selected face that gets the same slots, for the dashboard's list.</summary>
public sealed record SlotOtherFace(int Id, string Name);

/// <summary>A loop of the slot face as (u, v) mm pairs: u0, v0, u1, v1, … (Outer: the face's outline, else a hole).</summary>
public sealed record SlotFaceLoop(bool Outer, double[] Points);

/// <summary>
/// An end of the slot face: its end edge across the bar at u (from v LowV to HighV), and where positions along the
/// bar are measured from there (CornerU): the bend's corner (virtual sharp) at a bend, the edge itself at a bar end.
/// At a bend also its angle, its radius on the face's side, the corner's distance from the edge (the bend line), and
/// whether the bar turns to the face's front (the face is on the inside of the bend).
/// </summary>
public sealed record SlotFaceEnd(double U, double LowV, double HighV, double CornerU, double? BendAngleDegrees,
    double? BendRadiusMm, double? SetbackMm, bool BendTowardNormal);

/// <summary>
/// A slot drawn over SOLIDWORKS (view-normalised): one outline per instance, the first being the seed that is
/// sketched and cut (the rest are its pattern copies), and the seed centre for the name label.
/// </summary>
public sealed record SlotOverlay(int Id, string Name, PointF Anchor, PointF[][] Outlines, bool Warning, bool Selected);

/// <summary>
/// The face slots are placed on, drawn over SOLIDWORKS (view-normalised): its edges, the ALONG / ACROSS arrows,
/// its centre line along the bar (the middle of its height) and what the Slots card's slot is measured from.
/// </summary>
public sealed record SlotFaceOverlay(PointF[][] Edges, PointF[] AlongArrow, PointF[] AcrossArrow, PointF[] CentreLine,
    SlotDatumLine[] Datums);

/// <summary>A line slot positions are measured from (view-normalised), drawn red over SOLIDWORKS with its label at the end.</summary>
public sealed record SlotDatumLine(PointF[] Points, bool Dotted, string Label);

/// <summary>Slot layout maths shared by the overlay, the checks and the SOLIDWORKS cut.</summary>
internal static class SlotGeometry
{
    /// <summary>True when the cut-out's long axis runs along the bar (squares and circles have none).</summary>
    public static bool LongAxisAlongBar(FaceSlot slot) =>
        slot.Shape is not (SlotShape.Slot or SlotShape.Rectangle) || slot.AlongBar;

    /// <summary>One cut-out's size along its own axes (mm): long axis length and width.</summary>
    public static (double Length, double Width) Size(FaceSlot slot) => slot.Shape switch
    {
        SlotShape.Slot => (Math.Max(slot.LengthMm, slot.WidthMm), slot.WidthMm),
        SlotShape.Rectangle => (slot.LengthMm, slot.WidthMm),
        _ => (slot.WidthMm, slot.WidthMm),
    };

    /// <summary>True when the shape is drawn as a circle (a circle, or a slot no longer than it is wide).</summary>
    public static bool IsRound(FaceSlot slot) =>
        slot.Shape == SlotShape.Circle || (slot.Shape == SlotShape.Slot && slot.LengthMm - slot.WidthMm < 1e-4);

    /// <summary>One cut-out's extent along the bar and across the height (mm).</summary>
    public static (double Along, double Across) Extent(FaceSlot slot)
    {
        var (length, width) = Size(slot);
        return LongAxisAlongBar(slot) ? (length, width) : (width, length);
    }

    /// <summary>Centre (u, v in mm) of every instance of the pattern; the first is the seed.</summary>
    public static (double U, double V)[] Instances(FaceSlot slot)
    {
        var along = Math.Max(1, slot.CountAlong);
        var across = Math.Max(1, slot.CountAcross);
        var result = new (double U, double V)[along * across];
        for (var j = 0; j < across; j++)
        {
            var v = slot.CentreOnHeight
                ? slot.V + (j - (across - 1) / 2d) * slot.SpacingAcrossMm
                : slot.V + j * slot.SpacingAcrossMm;
            for (var i = 0; i < along; i++)
            {
                result[j * along + i] = (slot.U + i * slot.SpacingAlongMm, v);
            }
        }

        return result;
    }

    /// <summary>
    /// Outline of one cut-out as a closed polygon in its own frame (a along the long axis, b across it),
    /// centred on the origin.
    /// </summary>
    public static (double A, double B)[] Outline(FaceSlot slot, int arcSteps = 10)
    {
        var (length, width) = Size(slot);
        var outline = new List<(double, double)>();
        if (slot.Shape is SlotShape.Rectangle or SlotShape.Square)
        {
            outline.Add((-length / 2, -width / 2));
            outline.Add((length / 2, -width / 2));
            outline.Add((length / 2, width / 2));
            outline.Add((-length / 2, width / 2));
            return outline.ToArray();
        }

        // Slot: two half-circles joined by straight sides (a circle when no longer than wide).
        var radius = width / 2;
        var half = Math.Max(0, length - width) / 2;
        for (var i = 0; i <= arcSteps; i++) // right end: -90° → +90°
        {
            var angle = -Math.PI / 2 + Math.PI * i / arcSteps;
            outline.Add((half + radius * Math.Cos(angle), radius * Math.Sin(angle)));
        }

        for (var i = 0; i <= arcSteps; i++) // left end: +90° → 270°
        {
            var angle = Math.PI / 2 + Math.PI * i / arcSteps;
            outline.Add((-half + radius * Math.Cos(angle), radius * Math.Sin(angle)));
        }

        return outline.ToArray();
    }

    /// <summary>Every instance's outline as (u, v) face coordinates in mm.</summary>
    public static (double U, double V)[][] FaceOutlines(FaceSlot slot, int arcSteps = 10)
    {
        var outline = Outline(slot, arcSteps);
        var along = LongAxisAlongBar(slot);
        return Instances(slot)
            .Select(centre => outline.Select(p => along ? (centre.U + p.A, centre.V + p.B) : (centre.U + p.B, centre.V + p.A)).ToArray())
            .ToArray();
    }

    /// <summary>Converts a point of the cut-out's own frame (a along the long axis, b across) to face coordinates.</summary>
    public static (double U, double V) ToFace(FaceSlot slot, double centreU, double centreV, double a, double b) =>
        LongAxisAlongBar(slot) ? (centreU + a, centreV + b) : (centreU + b, centreV + a);
}
