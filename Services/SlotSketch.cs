using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace BusbarCursorTrackingSample.Services;

/// <summary>
/// One slot sketch on the busbar face (the sketch is open): draws the cut-outs at their exact size and position,
/// then fully defines the sketch so that every size and position is a dimension that can be edited in SOLIDWORKS.
/// <list type="bullet">
/// <item>Size: diameter, width and overall length, or side. Further copies of the same slot in one sketch are
/// Equal to its first one.</item>
/// <item>Direction: each cut-out's long axis is parallel (or perpendicular) to the bar's centre line.</item>
/// <item>Position: each centre is dimensioned from the references its slot chose (<see cref="FaceReferences"/>).
/// Along the bar: an end of the face. Where the face starts at a bend, that is the bend's corner (virtual sharp:
/// where the face's plane meets the next leg's face on the same side), not the bend line; at a bar end it is the
/// end edge. Across the height: the bar's centre line (a centre on it is put on it), or a long edge. The centre
/// line is a construction line between the middles of the face's two end edges, so it stays in the middle of the
/// bar when the bar changes.</item>
/// </list>
/// A reference the face does not have is replaced by the next one it has (no centre line: a long edge). Anything
/// still free at the end is closed with SOLIDWORKS Fully Define Sketch.
/// </summary>
internal sealed class SlotSketch
{
    private const double DimensionGapMm = 6;    // from the cut-out to its dimension text
    private const double SamePointM = 1e-6;     // sketch points this close (m) are the same point

    private readonly ModelDoc2 _part;
    private readonly Sketch _sketch;
    private readonly SketchConstraints _tools;
    private readonly Func<double, double, Vec3> _sketchAt;   // face (u, v) mm → sketch space (m)
    private readonly Func<double, double, Vec3> _partAt;     // face (u, v) mm → part space (m), where dimension text goes
    private readonly Func<Vec3, (double U, double V)> _faceAt; // part space → face (u, v) mm
    private readonly List<CutOut> _cutOuts = [];

    private FaceReferences _references = FaceReferences.None;
    private readonly Dictionary<int, SketchSegment?> _cornerLines = []; // per end (its Side): a construction line on its bend corner
    private readonly HashSet<int> _nextLegRefused = [];                // ends whose next-leg edge SOLIDWORKS would not dimension to
    private SketchSegment? _centreLine; // construction line along the middle of the bar (drawn when first needed)
    private bool _centreLineTried;

    public SlotSketch(ModelDoc2 part, Sketch sketch, Func<double, double, Vec3> sketchAt, Func<double, double, Vec3> partAt,
        Func<Vec3, (double U, double V)> faceAt)
    {
        _part = part;
        _sketch = sketch;
        _tools = new SketchConstraints(part, sketch);
        _sketchAt = sketchAt;
        _partAt = partAt;
        _faceAt = faceAt;
    }

    /// <summary>How many cut-outs are drawn.</summary>
    public int Count => _cutOuts.Count;

    /// <summary>Draws the cut-outs (centres in face mm) at their exact size and position. Returns how many were drawn.</summary>
    public int Draw(IEnumerable<(FaceSlot Slot, double U, double V)> shapes)
    {
        var manager = _part.SketchManager;
        manager.AddToDB = true; // exact positions: no snapping and no automatic relations
        try
        {
            foreach (var (slot, u, v) in shapes)
            {
                if (DrawCutOut(manager, slot, u, v) is CutOut cutOut)
                {
                    _cutOuts.Add(cutOut);
                }
            }
        }
        finally
        {
            manager.AddToDB = false;
        }

        return _cutOuts.Count;
    }

    /// <summary>
    /// Adds the relations and dimensions that fully define the sketch (<paramref name="face"/>: the part face it is
    /// on). Returns null when SOLIDWORKS reports the sketch fully defined, otherwise what it is ("under defined" …).
    /// </summary>
    public string? FullyDefine(Face2 face)
    {
        FindSlotEntities();
        foreach (var slot in _cutOuts.Where(cutOut => cutOut.SlotEntity is not null))
        {
            // Axis is still the slot's own centre line here (or nothing): the centre goes in its middle.
            if (slot.CentreFree && _tools.Relate(swConstraintType_e.swConstraintType_ATMIDDLE, slot.Centre, slot.Axis) == RelationOutcome.Failed)
            {
                slot.Centre = null; // a loose point would not place the slot: Fully Define Sketch does that
            }

            slot.Axis ??= slot.Sides.FirstOrDefault(); // a side runs along the long axis too, centre to centre long
        }

        _references = FaceReferences.Of(face, _faceAt);
        foreach (var cutOut in _cutOuts.Where(cutOut => cutOut.Lines.Length == 4))
        {
            KeepRectangle(cutOut);
        }

        foreach (var group in _cutOuts.GroupBy(cutOut => cutOut.Slot.Id))
        {
            var first = group.First();
            DimensionSize(first);
            foreach (var copy in group.Skip(1))
            {
                SameSize(copy, first);
            }
        }

        foreach (var cutOut in _cutOuts)
        {
            Orient(cutOut);
            Locate(cutOut);
        }

        // Whatever is still free: SOLIDWORKS Fully Define Sketch, measured from the first slot's references.
        object? alongDatum = null, acrossDatum = null;
        if (_cutOuts.FirstOrDefault()?.Slot is FaceSlot firstSlot)
        {
            if (AlongEnd(firstSlot) is FaceEnd end)
            {
                alongDatum = (_cornerLines.GetValueOrDefault(end.Side) as object) ?? end.Edge;
            }

            acrossDatum = AcrossReference(firstSlot)?.Entity;
        }

        var along = _sketchAt(1, 0) - _sketchAt(0, 0);
        var barAlongX = Math.Abs(along.X) >= Math.Abs(along.Y);
        return _tools.Finish(barAlongX ? alongDatum : acrossDatum, barAlongX ? acrossDatum : alongDatum);
    }

    // ----- Drawing --------------------------------------------------------------------------------------------

    private CutOut? DrawCutOut(SketchManager manager, FaceSlot slot, double u, double v)
    {
        var cutOut = new CutOut(slot, u, v);
        var (length, width) = SlotGeometry.Size(slot);
        Vec3 At(double a, double b) => SketchPointOf(cutOut, a, b);

        if (SlotGeometry.IsRound(slot))
        {
            var centre = At(0, 0);
            if (manager.CreateCircleByRadius(centre.X, centre.Y, 0, width / 2000d) is not SketchSegment circle)
            {
                return null;
            }

            cutOut.Circle = circle;
            cutOut.Centre = (circle as SketchArc)?.GetCenterPoint2() as SketchPoint;
            return cutOut;
        }

        if (slot.Shape == SlotShape.Slot)
        {
            var half = (length - width) / 2;
            var (start, end) = (At(-half, 0), At(half, 0));
            if (manager.CreateSketchSlot(
                    (int)swSketchSlotCreationType_e.swSketchSlotCreationType_line,
                    (int)swSketchSlotLengthType_e.swSketchSlotLengthType_CenterCenter,
                    width / 1000d, start.X, start.Y, 0, end.X, end.Y, 0, 0, 0, 0, 1, false) is not SketchSlot sketchSlot)
            {
                return null;
            }

            cutOut.SlotEntity = sketchSlot;
            try
            {
                cutOut.Centre = sketchSlot.GetCenterPointHandle(); // the slot's own centre point
            }
            catch (COMException)
            {
                cutOut.Centre = null;
            }

            if (cutOut.Centre is null)
            {
                var centre = At(0, 0);
                cutOut.Centre = manager.CreatePoint(centre.X, centre.Y, 0);
            }

            // A centre point the slot does not hold itself is tied to the middle of its centre line (once that is found).
            cutOut.CentreFree = cutOut.Centre is SketchPoint point && RelationCount(point) == 0;
            return cutOut;
        }

        // Rectangle / square: bottom, right, top, left (along / across the cut-out's long axis).
        var corners = new[] { At(-length / 2, -width / 2), At(length / 2, -width / 2), At(length / 2, width / 2), At(-length / 2, width / 2) };
        var lines = new SketchSegment[4];
        for (var i = 0; i < 4; i++)
        {
            var (a, b) = (corners[i], corners[(i + 1) % 4]);
            if (manager.CreateLine(a.X, a.Y, 0, b.X, b.Y, 0) is not SketchSegment line)
            {
                return null;
            }

            lines[i] = line;
        }

        cutOut.Lines = lines;
        cutOut.Axis = lines[0];

        // Its centre: a point in the middle of a construction diagonal, corner to corner.
        cutOut.Diagonal = manager.CreateCenterLine(corners[0].X, corners[0].Y, 0, corners[2].X, corners[2].Y, 0);
        var middle = At(0, 0);
        cutOut.Centre = manager.CreatePoint(middle.X, middle.Y, 0);
        return cutOut;
    }

    /// <summary>Sorts each slot's own segments, found by where they are: its centre line, straight sides and end arcs.</summary>
    private void FindSlotEntities()
    {
        var slots = _cutOuts.Where(cutOut => cutOut.SlotEntity is not null).ToArray();
        if (slots.Length == 0)
        {
            return;
        }

        foreach (var segment in ((_sketch.GetSketchSegments() as object[]) ?? []).OfType<SketchSegment>())
        {
            if (segment.GetSketchSlot() is null)
            {
                continue;
            }

            var type = segment.GetType();
            if (type == (int)swSketchSegments_e.swSketchARC)
            {
                if (segment is SketchArc arc && PointAt(arc.GetCenterPoint2()) is Vec3 centre
                    && slots.FirstOrDefault(slot => IsEndCentre(slot, centre)) is CutOut arcOwner)
                {
                    arcOwner.Ends.Add(segment);
                }
            }
            else if (type == (int)swSketchSegments_e.swSketchLINE && segment is SketchLine line
                     && PointAt(line.GetStartPoint2()) is Vec3 start && PointAt(line.GetEndPoint2()) is Vec3 end)
            {
                var middle = (start + end) * 0.5;
                if (segment.ConstructionGeometry)
                {
                    if (slots.FirstOrDefault(slot => Same(middle, SketchPointOf(slot, 0, 0))) is CutOut axisOwner)
                    {
                        axisOwner.Axis ??= segment;
                    }
                }
                else if (slots.FirstOrDefault(slot => IsSideMiddle(slot, middle)) is CutOut sideOwner)
                {
                    sideOwner.Sides.Add(segment);
                }
            }
        }
    }

    private bool IsEndCentre(CutOut slot, Vec3 point)
    {
        var (length, width) = SlotGeometry.Size(slot.Slot);
        var half = (length - width) / 2;
        return Same(point, SketchPointOf(slot, -half, 0)) || Same(point, SketchPointOf(slot, half, 0));
    }

    private bool IsSideMiddle(CutOut slot, Vec3 point)
    {
        var half = SlotGeometry.Size(slot.Slot).Width / 2;
        return Same(point, SketchPointOf(slot, 0, -half)) || Same(point, SketchPointOf(slot, 0, half));
    }

    // ----- References ----------------------------------------------------------------------------------------

    /// <summary>The end of the face the slot's position along the bar is measured from (null: the face has no straight end edge).</summary>
    private FaceEnd? AlongEnd(FaceSlot slot) => _references.AlongDatum(slot.MeasureAlong);

    /// <summary>
    /// What the slot's position across the height is measured from in the sketch: the reference it chose, else the
    /// next one the face has (no centre line: a long edge). V: where it is (face mm).
    /// </summary>
    private (object Entity, double V, bool IsCentreLine)? AcrossReference(FaceSlot slot)
    {
        foreach (var datum in FaceReferences.InOrder(slot.MeasureAcross))
        {
            switch (datum)
            {
                case SlotAcrossDatum.CentreLine when _references.CentreLineV is double v && CentreLine() is SketchSegment line:
                    return (line, v, true);
                case SlotAcrossDatum.LowerEdge when _references.Lower is { } lower:
                    return (lower.Edge, lower.V, false);
                case SlotAcrossDatum.UpperEdge when _references.Upper is { } upper:
                    return (upper.Edge, upper.V, false);
            }
        }

        return null;
    }

    /// <summary>
    /// The bar's centre line, drawn the first time a slot needs it: a construction line from the middle of one end
    /// edge to the middle of the other. Null when the face has no such line, or SOLIDWORKS would not tie it to them.
    /// </summary>
    private SketchSegment? CentreLine()
    {
        if (_centreLineTried)
        {
            return _centreLine;
        }

        _centreLineTried = true;
        if (_references is not { Start: { } start, End: { } end, CentreLineV: not null })
        {
            return null;
        }

        var line = DrawConstructionLine(_sketchAt(start.U, start.MiddleV), _sketchAt(end.U, end.MiddleV));
        if (line is SketchLine centreLine
            && _tools.Relate(swConstraintType_e.swConstraintType_ATMIDDLE, centreLine.GetStartPoint2(), start.Edge) == RelationOutcome.Added
            && _tools.Relate(swConstraintType_e.swConstraintType_ATMIDDLE, centreLine.GetEndPoint2(), end.Edge) == RelationOutcome.Added)
        {
            return _centreLine = line;
        }

        if (line is not null)
        {
            _tools.Delete(line); // not tied to the end edges: positions across are measured from a long edge instead
        }

        return null;
    }

    /// <summary>
    /// The corner of a bend that is not a right angle: a construction line across the face (between its long edges,
    /// extended), parallel to the end edge and set back from it by the bend's setback, drawn once per end. Null at
    /// a bar end.
    /// </summary>
    private SketchSegment? CornerLine(FaceEnd end)
    {
        if (_cornerLines.TryGetValue(end.Side, out var known))
        {
            return known;
        }

        _cornerLines[end.Side] = null;
        if (end.Bend is not { } bend || _references.Lower is not { } lower || _references.Upper is not { } upper)
        {
            return null;
        }

        var line = DrawConstructionLine(_sketchAt(end.CornerU, lower.V), _sketchAt(end.CornerU, upper.V));
        if (line is not SketchLine cornerLine)
        {
            return null;
        }

        _tools.Relate(swConstraintType_e.swConstraintType_COINCIDENT, cornerLine.GetStartPoint2(), lower.Edge);
        _tools.Relate(swConstraintType_e.swConstraintType_COINCIDENT, cornerLine.GetEndPoint2(), upper.Edge);
        _tools.Relate(swConstraintType_e.swConstraintType_PARALLEL, line, end.Edge);
        _tools.Dimension(_partAt(end.U + end.Side * bend.SetbackMm / 2, upper.V + DimensionGapMm),
            swDimensionType_e.swLinearDimension, line, end.Edge);
        return _cornerLines[end.Side] = line;
    }

    /// <summary>
    /// A right-angled bend: dimensions the centre from the next leg's edge, which lies on the bend's corner. False
    /// when the end has no such edge or SOLIDWORKS would not (then the corner gets a construction line instead).
    /// </summary>
    private bool DimensionToNextLeg(FaceEnd end, SketchPoint centre, Vec3 textAt)
    {
        if (end.Bend?.NextLegEdge is not Edge nextLeg || _nextLegRefused.Contains(end.Side))
        {
            return false;
        }

        if (_tools.Dimension(textAt, swDimensionType_e.swLinearDimension, centre, nextLeg) is not null)
        {
            return true;
        }

        _nextLegRefused.Add(end.Side);
        return false;
    }

    private SketchSegment? DrawConstructionLine(Vec3 a, Vec3 b)
    {
        var manager = _part.SketchManager;
        manager.AddToDB = true;
        try
        {
            return manager.CreateCenterLine(a.X, a.Y, 0, b.X, b.Y, 0);
        }
        finally
        {
            manager.AddToDB = false;
        }
    }

    // ----- Relations and dimensions ---------------------------------------------------------------------------

    /// <summary>Rectangle / square: closed corners, right angles (equal sides for a square), and its centre point.</summary>
    private void KeepRectangle(CutOut cutOut)
    {
        var lines = cutOut.Lines;
        for (var i = 0; i < 4; i++)
        {
            if (lines[i] is SketchLine current && lines[(i + 1) % 4] is SketchLine next)
            {
                _tools.Merge(current.GetEndPoint2(), next.GetStartPoint2());
            }
        }

        _tools.Relate(swConstraintType_e.swConstraintType_PARALLEL, lines[0], lines[2]);
        _tools.Relate(swConstraintType_e.swConstraintType_PARALLEL, lines[1], lines[3]);
        _tools.Relate(swConstraintType_e.swConstraintType_PERPENDICULAR, lines[0], lines[1]);
        if (cutOut.Slot.Shape == SlotShape.Square)
        {
            _tools.Relate(swConstraintType_e.swConstraintType_SAMELENGTH, lines[0], lines[1]);
        }

        if (cutOut.Diagonal is SketchLine diagonal && lines[0] is SketchLine bottom && lines[1] is SketchLine right)
        {
            _tools.Merge(diagonal.GetStartPoint2(), bottom.GetStartPoint2());
            _tools.Merge(diagonal.GetEndPoint2(), right.GetEndPoint2());
            _tools.Relate(swConstraintType_e.swConstraintType_ATMIDDLE, cutOut.Centre, cutOut.Diagonal);
        }
    }

    /// <summary>
    /// Size dimensions of the first cut-out of a slot: diameter (circle), width and overall length (slot), width
    /// and length (rectangle) or side (square).
    /// </summary>
    private void DimensionSize(CutOut cutOut)
    {
        var (length, width) = SlotGeometry.Size(cutOut.Slot);
        Vec3 TextAt(double a, double b)
        {
            var (u, v) = SlotGeometry.ToFace(cutOut.Slot, cutOut.U, cutOut.V, a, b);
            return _partAt(u, v);
        }

        if (cutOut.Circle is SketchSegment circle)
        {
            var corner = width * 0.36 + DimensionGapMm;
            _tools.Dimension(TextAt(corner, corner), swDimensionType_e.swDiameterDimension, circle);
            return;
        }

        if (cutOut.SlotEntity is not null)
        {
            if (cutOut.Sides.Count == 2)
            {
                _tools.Dimension(TextAt(length / 2 + DimensionGapMm, 0), swDimensionType_e.swLinearDimension, cutOut.Sides[0], cutOut.Sides[1]);
            }

            if (cutOut.Ends.Count == 2
                && _tools.Dimension(TextAt(0, width / 2 + DimensionGapMm), swDimensionType_e.swLinearDimension, cutOut.Ends[0], cutOut.Ends[1])
                    is DisplayDimension overall)
            {
                MeasureEndToEnd(overall, length);
            }

            return;
        }

        if (cutOut.Lines.Length == 4)
        {
            _tools.Dimension(TextAt(length / 2 + DimensionGapMm, 0), swDimensionType_e.swLinearDimension, cutOut.Lines[0], cutOut.Lines[2]);
            if (cutOut.Slot.Shape == SlotShape.Rectangle)
            {
                _tools.Dimension(TextAt(0, width / 2 + DimensionGapMm), swDimensionType_e.swLinearDimension, cutOut.Lines[1], cutOut.Lines[3]);
            }
        }
    }

    /// <summary>Another copy of a slot in the same sketch: Equal to its first one, so one set of dimensions sizes them all.</summary>
    private void SameSize(CutOut copy, CutOut first)
    {
        if (copy.Circle is not null)
        {
            _tools.Relate(swConstraintType_e.swConstraintType_SAMELENGTH, copy.Circle, first.Circle);
        }
        else if (copy.SlotEntity is not null)
        {
            _tools.Relate(swConstraintType_e.swConstraintType_SAMELENGTH, copy.Ends.FirstOrDefault(), first.Ends.FirstOrDefault()); // width
            _tools.Relate(swConstraintType_e.swConstraintType_SAMELENGTH, copy.Axis, first.Axis); // length
        }
        else if (copy.Lines.Length == 4 && first.Lines.Length == 4)
        {
            _tools.Relate(swConstraintType_e.swConstraintType_SAMELENGTH, copy.Lines[0], first.Lines[0]);
            if (copy.Slot.Shape == SlotShape.Rectangle)
            {
                _tools.Relate(swConstraintType_e.swConstraintType_SAMELENGTH, copy.Lines[1], first.Lines[1]);
            }
        }
    }

    /// <summary>The cut-out's long axis parallel to the bar's centre line, or perpendicular when it runs across the height.</summary>
    private void Orient(CutOut cutOut)
    {
        if (cutOut.Axis is not SketchSegment axis)
        {
            return; // a circle has no direction
        }

        // The reference runs along the bar (centre line, long edge), or else across it (end edge).
        var (reference, referenceAlongBar) = AcrossReference(cutOut.Slot) is { } across
            ? (across.Entity, true)
            : ((object?)AlongEnd(cutOut.Slot)?.Edge, false);
        if (reference is not null)
        {
            _tools.Relate(SlotGeometry.LongAxisAlongBar(cutOut.Slot) == referenceAlongBar
                ? swConstraintType_e.swConstraintType_PARALLEL
                : swConstraintType_e.swConstraintType_PERPENDICULAR, axis, reference);
        }
    }

    /// <summary>
    /// The centre: its distance from the end of the face its slot chose (the bend's corner, or the bar end), and
    /// from the centre line (or on it) or the long edge it chose.
    /// </summary>
    private void Locate(CutOut cutOut)
    {
        if (cutOut.Centre is not SketchPoint centre)
        {
            return;
        }

        var (alongExtent, acrossExtent) = SlotGeometry.Extent(cutOut.Slot);
        if (AlongEnd(cutOut.Slot) is FaceEnd end)
        {
            var textAt = _partAt((cutOut.U + end.CornerU) / 2, cutOut.V + acrossExtent / 2 + DimensionGapMm);
            if (!DimensionToNextLeg(end, centre, textAt))
            {
                // To a construction line on the bend's corner (at a bar end, to the end edge).
                _tools.Dimension(textAt, swDimensionType_e.swLinearDimension, centre, CornerLine(end) ?? (object)end.Edge);
            }
        }

        if (AcrossReference(cutOut.Slot) is not { } across)
        {
            return;
        }

        if (across.IsCentreLine && Math.Abs(cutOut.V - across.V) < FaceReferences.OnCentreLineMm)
        {
            _tools.Relate(swConstraintType_e.swConstraintType_COINCIDENT, centre, across.Entity);
        }
        else
        {
            _tools.Dimension(_partAt(cutOut.U + alongExtent / 2 + DimensionGapMm, (cutOut.V + across.V) / 2),
                swDimensionType_e.swLinearDimension, centre, across.Entity);
        }
    }

    /// <summary>
    /// Makes a dimension between a slot's end arcs measure end to end (its overall length, as on the dashboard)
    /// instead of centre to centre. If SOLIDWORKS does not take the change, it stays centre to centre.
    /// </summary>
    private static void MeasureEndToEnd(DisplayDimension display, double overallMm)
    {
        Dimension? dimension;
        try
        {
            dimension = display.GetDimension2(0);
        }
        catch (COMException)
        {
            return;
        }

        if (dimension is null)
        {
            return;
        }

        // Both ends to their far side. Whether the API numbers the ends 1, 2 or 0, 1, one of these numbers does
        // not exist and is refused; each end is set by one of the others.
        int[] ends = [1, 2, 0];
        foreach (var end in ends)
        {
            try
            {
                dimension.SetArcEndCondition(end, (int)swArcEndCondition_e.swArcEndConditionMax);
            }
            catch (COMException)
            {
                // Not an end of this dimension.
            }
        }

        int Condition(int end)
        {
            try
            {
                return dimension.GetArcEndCondition(end);
            }
            catch (COMException)
            {
                return (int)swArcEndCondition_e.swArcEndConditionNone;
            }
        }

        if (ends.Count(end => Condition(end) == (int)swArcEndCondition_e.swArcEndConditionMax) < 2)
        {
            return;
        }

        // It measures end to end now: its value is the overall length (so the slot keeps its size even if
        // SOLIDWORKS kept the centre-to-centre number for the new measure).
        try
        {
            dimension.SystemValue = overallMm / 1000d;
        }
        catch (COMException)
        {
            // The geometry already has that length.
        }
    }

    private static int RelationCount(SketchPoint point)
    {
        try
        {
            return point.GetRelationsCount();
        }
        catch (COMException)
        {
            return 0;
        }
    }

    private Vec3 SketchPointOf(CutOut cutOut, double a, double b)
    {
        var (u, v) = SlotGeometry.ToFace(cutOut.Slot, cutOut.U, cutOut.V, a, b);
        return _sketchAt(u, v);
    }

    private static Vec3? PointAt(object? point) => point is SketchPoint sketchPoint ? new Vec3(sketchPoint.X, sketchPoint.Y, 0) : null;

    private static bool Same(Vec3 a, Vec3 b) => Math.Abs(a.X - b.X) < SamePointM && Math.Abs(a.Y - b.Y) < SamePointM;

    /// <summary>One drawn cut-out and the sketch entities that define it.</summary>
    private sealed class CutOut(FaceSlot slot, double u, double v)
    {
        public FaceSlot Slot { get; } = slot;
        public double U { get; } = u;
        public double V { get; } = v;
        public SketchPoint? Centre { get; set; }
        public bool CentreFree { get; set; }              // slot: its centre point is not held by the slot itself
        public SketchSegment? Axis { get; set; }          // along the long axis: the slot's centre line, a rectangle's first side
        public SketchSegment? Circle { get; set; }
        public SketchSlot? SlotEntity { get; set; }
        public List<SketchSegment> Sides { get; } = [];   // slot: its two straight sides
        public List<SketchSegment> Ends { get; } = [];    // slot: its two end arcs
        public SketchSegment[] Lines { get; set; } = [];  // rectangle / square: bottom, right, top, left
        public SketchSegment? Diagonal { get; set; }      // rectangle / square: construction line corner to corner
    }
}
