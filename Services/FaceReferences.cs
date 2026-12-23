using SolidWorks.Interop.sldworks;

namespace BusbarCursorTrackingSample.Services;

/// <summary>
/// What slot positions on a flat busbar face are measured from, in face (u, v) mm: u along the bar (the ALONG
/// arrow), v across its height (the ACROSS arrow). Read from the face's straight outer edges:
/// <list type="bullet">
/// <item>Along the bar: an end edge of the face (across the bar). Where the face starts at a bend, positions are
/// measured from the bend's corner (virtual sharp: where the face's plane meets the next leg's face on the same
/// side), <see cref="FaceBend.SetbackMm"/> beyond the end edge; at a bar end, from the end edge itself.</item>
/// <item>Across the height: the bar's centre line (between the middles of the two end edges), or a long edge.</item>
/// </list>
/// The slot sketch (<see cref="SlotSketch"/>) and the dashboard read the same references, so the dashboard shows the
/// dimensions SOLIDWORKS gets. <c>faceAt</c> maps a point of the face's own part (or component) space to (u, v).
/// </summary>
internal sealed class FaceReferences
{
    /// <summary>A centre this close (mm) to the centre line is put on it, with no distance.</summary>
    public const double OnCentreLineMm = 1e-3;

    private const double RightAngle = 1e-4; // an edge's run in one direction below this fraction: at right angles to it
    private const double RightBend = 1e-6;  // |cos| of a bend angle below this: a right-angled bend
    private const int CurveSteps = 32;      // points along a curved edge of the outline

    /// <summary>A face without straight edges to measure from.</summary>
    public static readonly FaceReferences None = new(null, null, null, null);

    private FaceReferences(FaceEnd? start, FaceEnd? end, FaceSide? lower, FaceSide? upper)
    {
        Start = start;
        End = end;
        Lower = lower;
        Upper = upper;
        if (start is not null && end is not null && Math.Abs(start.MiddleV - end.MiddleV) < OnCentreLineMm)
        {
            CentreLineV = (start.MiddleV + end.MiddleV) / 2;
        }
    }

    /// <summary>The end edge at the tail of the ALONG arrow (the lowest u).</summary>
    public FaceEnd? Start { get; }

    /// <summary>The end edge at the head of the ALONG arrow (the highest u).</summary>
    public FaceEnd? End { get; }

    /// <summary>The long edge at the tail of the ACROSS arrow (the lowest v).</summary>
    public FaceSide? Lower { get; }

    /// <summary>The long edge at the head of the ACROSS arrow (the highest v).</summary>
    public FaceSide? Upper { get; }

    /// <summary>Where the bar's centre line is across the height (v mm); null unless both end edges are there, their middles in line.</summary>
    public double? CentreLineV { get; }

    /// <summary>The end a slot's position along the bar is measured from; null when the face has no straight end edge.</summary>
    public FaceEnd? AlongDatum(SlotAlongDatum choice) => choice switch
    {
        SlotAlongDatum.Start => Start ?? End,
        SlotAlongDatum.End => End ?? Start,
        _ => Start is { AtBend: true } ? Start : End is { AtBend: true } ? End : Start ?? End,
    };

    /// <summary>What a slot's position across the height is measured from, and where it is (v mm); null when the face has none of them.</summary>
    public (SlotAcrossDatum Datum, double V)? AcrossDatum(SlotAcrossDatum choice)
    {
        foreach (var datum in InOrder(choice))
        {
            if (AcrossV(datum) is double v)
            {
                return (datum, v);
            }
        }

        return null;
    }

    /// <summary>Where a reference across the height is (v mm); null when the face does not have it.</summary>
    public double? AcrossV(SlotAcrossDatum datum) => datum switch
    {
        SlotAcrossDatum.CentreLine => CentreLineV,
        SlotAcrossDatum.LowerEdge => Lower?.V,
        _ => Upper?.V,
    };

    /// <summary>The chosen reference across the height first, then the ones used when the face does not have it.</summary>
    public static SlotAcrossDatum[] InOrder(SlotAcrossDatum choice) => choice switch
    {
        SlotAcrossDatum.LowerEdge => [SlotAcrossDatum.LowerEdge, SlotAcrossDatum.UpperEdge, SlotAcrossDatum.CentreLine],
        SlotAcrossDatum.UpperEdge => [SlotAcrossDatum.UpperEdge, SlotAcrossDatum.LowerEdge, SlotAcrossDatum.CentreLine],
        _ => [SlotAcrossDatum.CentreLine, SlotAcrossDatum.LowerEdge, SlotAcrossDatum.UpperEdge],
    };

    /// <summary>Reads the face's end edges (with the bend at each), long edges and centre line.</summary>
    public static FaceReferences Of(Face2 face, Func<Vec3, (double U, double V)> faceAt)
    {
        try
        {
            var normal = ComValues.ToVec3(face.Normal)?.Normalized(); // outward, in the face's own space
            var ends = new List<(Edge Edge, double U, double V, double LowV, double HighV)>(); // across the bar; middle (u, v) mm
            var sides = new List<(Edge Edge, double V)>();                                     // along the bar
            double uMin = double.MaxValue, uMax = double.MinValue, vMin = double.MaxValue, vMax = double.MinValue;
            foreach (var edge in Loops(face).Where(loop => loop.IsOuter()).SelectMany(EdgesOf))
            {
                if (EndPoints(edge) is not { } span)
                {
                    continue;
                }

                var (ua, va) = faceAt(span.A);
                var (ub, vb) = faceAt(span.B);
                (uMin, uMax) = (Math.Min(uMin, Math.Min(ua, ub)), Math.Max(uMax, Math.Max(ua, ub)));
                (vMin, vMax) = (Math.Min(vMin, Math.Min(va, vb)), Math.Max(vMax, Math.Max(va, vb)));
                var length = Math.Sqrt((ub - ua) * (ub - ua) + (vb - va) * (vb - va));
                if (length < 0.1 || edge.GetCurve() is not Curve curve || !curve.IsLine())
                {
                    continue;
                }

                if (Math.Abs(ub - ua) < length * RightAngle)
                {
                    ends.Add((edge, (ua + ub) / 2, (va + vb) / 2, Math.Min(va, vb), Math.Max(va, vb)));
                }
                else if (Math.Abs(vb - va) < length * RightAngle)
                {
                    sides.Add((edge, (va + vb) / 2));
                }
            }

            FaceEnd MakeEnd((Edge Edge, double U, double V, double LowV, double HighV) edge, int side) =>
                new(edge.Edge, side, edge.U, edge.V, edge.LowV, edge.HighV, BendAt(edge.Edge, normal));

            // Two end edges: the start and the end of the face. Only one: the end of the face it is nearer.
            FaceEnd? start = null, end = null;
            if (ends.Count > 0)
            {
                var (first, last) = (ends.MinBy(e => e.U), ends.MaxBy(e => e.U));
                if (last.U - first.U > 1)
                {
                    (start, end) = (MakeEnd(first, -1), MakeEnd(last, 1));
                }
                else if (first.U < (uMin + uMax) / 2)
                {
                    start = MakeEnd(first, -1);
                }
                else
                {
                    end = MakeEnd(first, 1);
                }
            }

            FaceSide? lower = null, upper = null;
            if (sides.Count > 0)
            {
                var (bottom, top) = (sides.MinBy(s => s.V), sides.MaxBy(s => s.V));
                if (top.V - bottom.V > 0.1)
                {
                    (lower, upper) = (new FaceSide(bottom.Edge, bottom.V), new FaceSide(top.Edge, top.V));
                }
                else if (bottom.V < (vMin + vMax) / 2)
                {
                    lower = new FaceSide(bottom.Edge, bottom.V);
                }
                else
                {
                    upper = new FaceSide(bottom.Edge, bottom.V);
                }
            }

            return new FaceReferences(start, end, lower, upper);
        }
        catch (Exception exception) when (SketchConstraints.IsInteropError(exception) || exception is InvalidOperationException)
        {
            return None;
        }
    }

    /// <summary>
    /// The bend at an end edge of the face, or null at a bar end: the angle it turns the bar through (seen from its
    /// axis), its radius on this side, and how far beyond the end edge its corner is (R·tan(angle / 2)). For a
    /// right-angled bend also the next leg's edge on this side: seen from the face it lies exactly on that corner,
    /// and it follows the bar when the bar changes.
    /// </summary>
    private static FaceBend? BendAt(Edge endEdge, Vec3? faceNormal)
    {
        try
        {
            var bend = AdjacentFaces(endEdge).FirstOrDefault(other => other.GetSurface() is Surface surface && surface.IsCylinder());
            if (bend?.GetSurface() is not Surface cylinder || Middle(endEdge) is not Vec3 endMiddle)
            {
                return null; // a bar end
            }

            // The bend's other straight edge, where the next leg starts.
            var parameters = ComValues.ToDoubleArray(cylinder.CylinderParams); // point on the axis, axis, radius (m)
            var nextEdge = ((bend.GetEdges() as object[]) ?? []).OfType<Edge>()
                .Where(edge => edge.GetCurve() is Curve curve && curve.IsLine() && Middle(edge) is not null)
                .MaxBy(edge => (Middle(edge)!.Value - endMiddle).Length);
            if (parameters.Length < 7 || nextEdge is null || Middle(nextEdge) is not Vec3 nextMiddle)
            {
                return null;
            }

            var onAxis = new Vec3(parameters[0], parameters[1], parameters[2]);
            var axis = new Vec3(parameters[3], parameters[4], parameters[5]).Normalized();
            Vec3 FromAxis(Vec3 point)
            {
                var offset = point - onAxis;
                return (offset - axis * offset.Dot(axis)).Normalized();
            }

            var angle = Math.Acos(Math.Clamp(FromAxis(endMiddle).Dot(FromAxis(nextMiddle)), -1, 1));
            if (angle < 1e-3 || angle > Math.PI - 1e-3)
            {
                return null; // no real bend, or folded flat
            }

            // The axis in front of the face: the bar turns to the face's front (the face is the inside of the bend).
            var radiusMm = parameters[6] * 1000;
            return new FaceBend(angle * 180 / Math.PI, radiusMm, radiusMm * Math.Tan(angle / 2),
                faceNormal is Vec3 normal && (onAxis - endMiddle).Dot(normal) > 0,
                Math.Abs(Math.Cos(angle)) < RightBend ? nextEdge : null);
        }
        catch (Exception exception) when (SketchConstraints.IsInteropError(exception) || exception is InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// The face's loops as (u, v) mm polylines, the outer loop first, for the dashboard: each edge in turn, curved
    /// edges in small steps. Empty when SOLIDWORKS does not give them.
    /// </summary>
    public static SlotFaceLoop[] Outline(Face2 face, Func<Vec3, (double U, double V)> faceAt)
    {
        try
        {
            return Loops(face)
                .Select(loop => (Outer: loop.IsOuter(), Points: Chain(EdgesOf(loop).Select(edge => Sample(edge, faceAt)).Where(p => p.Count >= 2).ToList())))
                .Where(loop => loop.Points.Count >= 3)
                .OrderByDescending(loop => loop.Outer)
                .Select(loop => new SlotFaceLoop(loop.Outer,
                    loop.Points.SelectMany(p => new[] { Math.Round(p.U, 3), Math.Round(p.V, 3) }).ToArray()))
                .ToArray();
        }
        catch (Exception exception) when (SketchConstraints.IsInteropError(exception) || exception is InvalidOperationException)
        {
            return [];
        }
    }

    /// <summary>Points along an edge (u, v mm): its two ends for a straight edge, small steps along a curved one.</summary>
    private static List<(double U, double V)> Sample(Edge edge, Func<Vec3, (double U, double V)> faceAt)
    {
        var points = new List<(double U, double V)>();
        try
        {
            if (edge.GetCurve() is Curve curve && !curve.IsLine() && edge.GetCurveParams3() is CurveParamData range)
            {
                for (var i = 0; i <= CurveSteps; i++)
                {
                    var t = range.UMinValue + (range.UMaxValue - range.UMinValue) * i / CurveSteps;
                    if (ComValues.ToVec3(edge.Evaluate2(t, 0)) is Vec3 point)
                    {
                        points.Add(faceAt(point));
                    }
                }
            }
        }
        catch (Exception exception) when (SketchConstraints.IsInteropError(exception) || exception is InvalidOperationException)
        {
            points.Clear();
        }

        if (points.Count < 2 && EndPoints(edge) is { } span)
        {
            points = [faceAt(span.A), faceAt(span.B)];
        }

        return points;
    }

    /// <summary>Joins a loop's edges, each running either way, into one polyline (without repeating its first point).</summary>
    private static List<(double U, double V)> Chain(List<List<(double U, double V)>> pieces)
    {
        static double Distance((double U, double V) a, (double U, double V) b) => Math.Sqrt((a.U - b.U) * (a.U - b.U) + (a.V - b.V) * (a.V - b.V));
        if (pieces.Count == 0)
        {
            return [];
        }

        var chain = new List<(double U, double V)>(pieces[0]);
        pieces.RemoveAt(0);
        while (pieces.Count > 0)
        {
            var tail = chain[^1];
            var (best, reverse, nearest) = (0, false, double.MaxValue);
            for (var i = 0; i < pieces.Count; i++)
            {
                if (Distance(tail, pieces[i][0]) is var toStart && toStart < nearest)
                {
                    (best, reverse, nearest) = (i, false, toStart);
                }

                if (Distance(tail, pieces[i][^1]) is var toEnd && toEnd < nearest)
                {
                    (best, reverse, nearest) = (i, true, toEnd);
                }
            }

            var piece = pieces[best];
            pieces.RemoveAt(best);
            if (reverse)
            {
                piece.Reverse();
            }

            chain.AddRange(piece.Skip(1));
        }

        if (chain.Count > 2 && Distance(chain[0], chain[^1]) < 1e-3)
        {
            chain.RemoveAt(chain.Count - 1);
        }

        return chain;
    }

    private static IEnumerable<Loop2> Loops(Face2 face) => ((face.GetLoops() as object[]) ?? []).OfType<Loop2>();

    private static IEnumerable<Edge> EdgesOf(Loop2 loop) => ((loop.GetEdges() as object[]) ?? []).OfType<Edge>();

    private static IEnumerable<Face2> AdjacentFaces(Edge edge) => ((edge.GetTwoAdjacentFaces2() as object[]) ?? []).OfType<Face2>();

    private static (Vec3 A, Vec3 B)? EndPoints(Edge edge) =>
        edge.GetStartVertex() is Vertex start && edge.GetEndVertex() is Vertex end
        && ComValues.ToVec3(start.GetPoint()) is Vec3 a && ComValues.ToVec3(end.GetPoint()) is Vec3 b
            ? (a, b)
            : null;

    private static Vec3? Middle(Edge edge) => EndPoints(edge) is { } span ? (span.A + span.B) * 0.5 : null;
}

/// <summary>
/// An end edge of the face, across the bar at u (from v LowV to HighV, its middle at MiddleV). Side: −1 at the start
/// of the face (the tail of the ALONG arrow), +1 at its end. Positions along the bar are measured from
/// <see cref="CornerU"/>: the bend's corner at a bend, the edge itself at a bar end.
/// </summary>
internal sealed record FaceEnd(Edge Edge, int Side, double U, double MiddleV, double LowV, double HighV, FaceBend? Bend)
{
    public bool AtBend => Bend is not null;

    public double CornerU => U + Side * (Bend?.SetbackMm ?? 0);
}

/// <summary>A long edge of the face, along the bar at v.</summary>
internal sealed record FaceSide(Edge Edge, double V);

/// <summary>
/// The bend at an end of the face: the angle it turns the bar through, its radius on the face's side, and how far
/// beyond the end edge (the bend line) its corner is. TowardNormal: the bar turns to the face's front (the face is
/// on the inside of the bend). NextLegEdge: at a right-angled bend, the next leg's edge on the face's side, which
/// the face's sketch sees on that corner.
/// </summary>
internal sealed record FaceBend(double AngleDegrees, double RadiusMm, double SetbackMm, bool TowardNormal, Edge? NextLegEdge);
