namespace BusbarCursorTrackingSample.Services;

/// <summary>One value of an existing busbar that the dashboard can change. Kind: "mm" or "count".</summary>
public sealed record EditField(string Key, string Label, string Kind, double Value);

/// <summary>One straight run of the route: its length corner to corner, and its direction in the preview (0° right, 90° up).</summary>
public sealed record EditSegment(double LengthMm, double DirectionDegrees);

/// <summary>One slot (or hole) already cut in the busbar.</summary>
public sealed record EditSlot(string Name, string Shape, EditField[] Fields, string? Note, EditSlotPlace? Place = null);

/// <summary>
/// Where a slot is on the bar, for the 3D view, told so that it follows a changed route and size: by the face it is on and
/// the ends it is measured from. All in the preview's directions.
/// </summary>
/// <param name="Segment">The route segment it is on (0 = A).</param>
/// <param name="Face">Its face: how far left of the route, in thicknesses (0, 1, −1, or ±0.5 when centred).</param>
/// <param name="FromStart">Measured from the face's corner at the segment's start (else its end).</param>
/// <param name="AlongMm">How far its centre is from that corner.</param>
/// <param name="AcrossFrom">"centre", "low" or "high": the middle or an edge of the width.</param>
/// <param name="AcrossMm">How far its centre is from that, towards the front when positive.</param>
/// <param name="AlongBar">Its long side runs along the bar.</param>
/// <param name="Step">Which way its pattern goes (null: no pattern, or not recognised).</param>
/// <param name="RowStep">Which way the pattern's rows go.</param>
public sealed record EditSlotPlace(int Segment, double Face, bool FromStart, double AlongMm, string AcrossFrom, double AcrossMm,
    bool AlongBar, EditStep? Step, EditStep? RowStep);

/// <summary>A pattern direction: along the bar or across it, and to which side (1 or −1).</summary>
public sealed record EditStep(bool AlongBar, int Sign);

/// <summary>On which sides of the route the bar is, as the preview shows it, and its metal.</summary>
public sealed record EditSolid(string ThicknessSide, string WidthPlacement, string Material);

/// <summary>An existing busbar as loaded for editing. Version changes with every load, so the dashboard knows to start afresh.</summary>
public sealed record BusbarEditInfo(int Version, string Part, EditField[] Size, EditSegment[] Route, string? RouteNote, EditSlot[] Slots,
    EditSolid? Solid = null)
{
    /// <summary>True when the busbar still has the values it was loaded with (nobody changed it in SOLIDWORKS since).</summary>
    public bool SameValues(BusbarEditInfo other)
    {
        static bool Same(EditField[] a, EditField[] b) => a.Length == b.Length
            && a.Zip(b).All(pair => pair.First.Key == pair.Second.Key && Math.Abs(pair.First.Value - pair.Second.Value) < 1e-4);

        return Same(Size, other.Size)
               && Route.Length == other.Route.Length
               && Route.Zip(other.Route).All(pair => Math.Abs(pair.First.LengthMm - pair.Second.LengthMm) < 1e-3
                   && Math.Abs(BusbarEdit.Turn(pair.First.DirectionDegrees, pair.Second.DirectionDegrees)) < 1e-3)
               && Slots.Length == other.Slots.Length
               && Slots.Zip(other.Slots).All(pair => pair.First.Name == pair.Second.Name && Same(pair.First.Fields, pair.Second.Fields));
    }
}

/// <summary>
/// How the route sketch's axes are turned and mirrored for the preview, so that it looks as the busbar does on the
/// SOLIDWORKS screen: quarter turns and mirroring only, so horizontal stays horizontal.
/// </summary>
internal readonly record struct EditFrame(int RightX, int RightY, int UpX, int UpY)
{
    public static readonly EditFrame AsSketched = new(1, 0, 0, 1);

    /// <summary>From where the sketch's X and Y axes point on the screen (x right, y up).</summary>
    public static EditFrame FromScreen(Vec2 xAxis, Vec2 yAxis)
    {
        (EditFrame Frame, double Fit) best = (AsSketched, double.MinValue);
        foreach (var a in new[] { 1, -1 })
        {
            foreach (var b in new[] { 1, -1 })
            {
                var straight = new EditFrame(a, 0, 0, b);
                var turned = new EditFrame(0, a, b, 0);
                foreach (var frame in new[] { straight, turned })
                {
                    // Right = RightX·x + RightY·y, so a sketch axis is shown along (its part of right, its part of up).
                    var fit = xAxis.X * frame.RightX + xAxis.Y * frame.UpX + yAxis.X * frame.RightY + yAxis.Y * frame.UpY;
                    if (fit > best.Fit + 1e-9)
                    {
                        best = (frame, fit);
                    }
                }
            }
        }

        return best.Frame;
    }

    public Vec2 ToShown(Vec2 sketch) => new(RightX * sketch.X + RightY * sketch.Y, UpX * sketch.X + UpY * sketch.Y);

    public Vec2 ToSketch(Vec2 shown) => new(RightX * shown.X + UpX * shown.Y, RightY * shown.X + UpY * shown.Y);
}

/// <summary>A dimension of a sketch: its number in the order it was made (D1, D2 …; null when renamed), its value (m) and kind.</summary>
internal sealed record SketchDimension(string Name, int? Number, bool Angular, double Value);

/// <summary>
/// The sums behind editing an existing busbar, without SOLIDWORKS: which dimension is which (they are recognised by the
/// order <see cref="RouteSketch"/> and <see cref="SlotSketch"/> make them in, checked against the drawn geometry), and
/// the route's corners from its lengths and directions.
/// </summary>
internal static class BusbarEdit
{
    private const double SameM = 1e-6;

    /// <summary>The turn from one direction to another, −180° … 180°.</summary>
    public static double Turn(double fromDegrees, double toDegrees)
    {
        var turn = (toDegrees - fromDegrees) % 360;
        return turn > 180 ? turn - 360 : turn <= -180 ? turn + 360 : turn;
    }

    /// <summary>The route's runs as shown, from its corners in the sketch (m).</summary>
    public static EditSegment[] Segments(IReadOnlyList<Vec2> corners, EditFrame frame) =>
        Enumerable.Range(0, corners.Count - 1).Select(i =>
        {
            var span = frame.ToShown(corners[i + 1] - corners[i]);
            var degrees = Math.Round(Math.Atan2(span.Y, span.X) * 180 / Math.PI, 6);
            return new EditSegment(Math.Round(span.Length * 1000, 6), degrees <= -180 ? 180 : degrees);
        }).ToArray();

    /// <summary>The route's corners in the sketch (m) from its runs as shown. The start stays where it is.</summary>
    public static Vec2[] Corners(Vec2 start, IReadOnlyList<EditSegment> route, EditFrame frame)
    {
        var corners = new Vec2[route.Count + 1];
        corners[0] = start;
        for (var i = 0; i < route.Count; i++)
        {
            var (length, angle) = (route[i].LengthMm / 1000, route[i].DirectionDegrees * Math.PI / 180);
            corners[i + 1] = corners[i] + frame.ToSketch(new Vec2(length * Math.Cos(angle), length * Math.Sin(angle)));
        }

        return corners;
    }

    /// <summary>Why the route cannot be built (null when it can be tried).</summary>
    public static string? RouteProblem(IReadOnlyList<EditSegment> route)
    {
        for (var i = 0; i < route.Count; i++)
        {
            if (!double.IsFinite(route[i].LengthMm) || !double.IsFinite(route[i].DirectionDegrees) || route[i].LengthMm < 0.1)
            {
                return $"segment {SegmentName(i)} needs a length greater than zero and a direction";
            }

            if (i > 0 && Math.Abs(Turn(route[i - 1].DirectionDegrees, route[i].DirectionDegrees)) > 179)
            {
                return $"segment {SegmentName(i)} folds straight back on {SegmentName(i - 1)}";
            }
        }

        return null;
    }

    /// <summary>A, B … Z, AA …, as the dashboard names segments.</summary>
    public static string SegmentName(int index) =>
        (index >= 26 ? SegmentName(index / 26 - 1) : "") + (char)('A' + index % 26);

    /// <summary>The segments in the order they follow each other from the start, or null when they do not form one open line.</summary>
    public static int[]? Chain(IReadOnlyList<(Vec2 Start, Vec2 End)> lines)
    {
        static bool Meet(Vec2 a, Vec2 b) => (a - b).Length < SameM;
        var first = Enumerable.Range(0, lines.Count).Where(i => !lines.Any(line => Meet(line.End, lines[i].Start))).ToArray();
        if (first.Length != 1)
        {
            return null;
        }

        var order = new List<int> { first[0] };
        while (order.Count < lines.Count)
        {
            var next = Enumerable.Range(0, lines.Count).Where(i => !order.Contains(i) && Meet(lines[i].Start, lines[order[^1]].End)).ToArray();
            if (next.Length != 1)
            {
                return null;
            }

            order.Add(next[0]);
        }

        return [.. order];
    }

    /// <summary>
    /// The length dimension of each segment (null: none that is certain). The sketch gets them in segment order, before
    /// the start's; when that does not fit the geometry (the user changed the sketch), a dimension is only taken for a
    /// segment when its value fits no other one.
    /// </summary>
    public static SketchDimension?[] LengthDimensions(IEnumerable<SketchDimension> dimensions, IReadOnlyList<double> lengths)
    {
        static bool Fits(SketchDimension dimension, double length) => Math.Abs(dimension.Value - length) < SameM;
        var linear = dimensions.Where(dimension => !dimension.Angular).OrderBy(dimension => dimension.Number ?? int.MaxValue).ToArray();
        if (linear.Length >= lengths.Count && linear.Take(lengths.Count).All(dimension => dimension.Number is not null)
            && lengths.Select((length, i) => Fits(linear[i], length)).All(fits => fits))
        {
            return linear.Take(lengths.Count).ToArray();
        }

        return lengths.Select(length => lengths.Count(other => Math.Abs(other - length) < SameM) == 1
                && linear.Where(dimension => Fits(dimension, length)).ToArray() is [var only] ? only : null).ToArray();
    }

    /// <summary>What a slot sketch's dimensions are, in the order they were made; "setback" is where a bend's corner is.</summary>
    /// <param name="shape">The cut-out.</param>
    /// <param name="values">The values (m) of its linear and diameter dimensions, in the order they were made.</param>
    /// <param name="fromLines">How far the cut-out's centre is from each construction line that is not its own (m).</param>
    public static string[] SlotLabels(SlotShape shape, IReadOnlyList<double> values, IReadOnlyList<double> fromLines)
    {
        string[] size = shape switch
        {
            SlotShape.Circle => ["Diameter"],
            SlotShape.Square => ["Side"],
            _ => ["Width", "Length"],
        };
        var onCentreLine = fromLines.Any(distance => distance < SameM);
        string[]? position = (values.Count - size.Length) switch
        {
            0 => [],
            1 => ["Distance along"],
            2 => onCentreLine ? ["setback", "Distance along"] : ["Distance along", "Distance across"],
            3 => ["setback", "Distance along", "Distance across"],
            _ => null,
        };

        // With a setback, the distance along is measured from its construction line.
        if (position is ["setback", ..] && !fromLines.Any(distance => Math.Abs(distance - values[size.Length + 1]) < SameM))
        {
            position = null;
        }

        return position is null
            ? values.Select((_, i) => $"Dimension {i + 1}").ToArray()
            : [.. size, .. position];
    }

    // ----- Where things are in the preview's space (mm): x right, y up, z towards the viewer, from the route's start -----

    /// <summary>The route's corners as shown (mm), its start at 0, 0.</summary>
    public static Vec2[] ShownCorners(IReadOnlyList<EditSegment> route) =>
        Corners(new Vec2(0, 0), route, EditFrame.AsSketched).Select(corner => new Vec2(corner.X * 1000, corner.Y * 1000)).ToArray();

    /// <summary>Corner <paramref name="i"/> of the route moved <paramref name="offset"/> to its left: a corner (virtual sharp) of that face.</summary>
    public static Vec2 FaceCorner(IReadOnlyList<Vec2> corners, int i, double offset)
    {
        Vec2 Left(int segment)
        {
            var span = corners[segment + 1] - corners[segment];
            return new Vec2(-span.Y / span.Length, span.X / span.Length);
        }

        var (before, after) = (Left(Math.Max(i - 1, 0)), Left(Math.Min(i, corners.Count - 2)));
        var scale = offset / Math.Max(1 + before.X * after.X + before.Y * after.Y, 0.05);
        return new Vec2(corners[i].X + (before.X + after.X) * scale, corners[i].Y + (before.Y + after.Y) * scale);
    }

    /// <summary>
    /// The sides the bar is on, from its corners in space: thickness from those at the route's start, width from how far
    /// they reach to the front and back.
    /// </summary>
    public static (ThicknessSide Thickness, WidthPlacement Width) Sides(IReadOnlyList<Vec2> corners, IReadOnlyList<Vec3> vertices, double thickness)
    {
        const double near = 0.01;
        var along = corners[1] - corners[0];
        along = new Vec2(along.X / along.Length, along.Y / along.Length);
        var left = vertices.Where(v => Math.Abs((v.X - corners[0].X) * along.X + (v.Y - corners[0].Y) * along.Y) < near)
            .Select(v => (v.Y - corners[0].Y) * along.X - (v.X - corners[0].X) * along.Y)
            .Where(offset => Math.Abs(offset) < thickness + near).ToArray();
        var side = left.Any(offset => Math.Abs(offset - thickness) < near) ? ThicknessSide.Left
            : left.Any(offset => Math.Abs(offset + thickness) < near) ? ThicknessSide.Right
            : ThicknessSide.Centred;
        var width = vertices.Count == 0 ? WidthPlacement.Centred
            : Math.Abs(vertices.Min(v => v.Z)) < near ? WidthPlacement.OneSide
            : Math.Abs(vertices.Max(v => v.Z)) < near ? WidthPlacement.OtherSide
            : WidthPlacement.Centred;
        return (side, width);
    }

    /// <summary>The face of the bar a slot's centre is on: the segment, the face (thicknesses left of the route) and how far along it.</summary>
    public static (int Segment, double Face, double AlongMm, double LengthMm)? FaceOf(IReadOnlyList<Vec2> corners, ThicknessSide side,
        double thickness, Vec3 centre)
    {
        const double near = 0.01;
        double[] faces = side switch { ThicknessSide.Left => [0, 1], ThicknessSide.Right => [0, -1], _ => [0.5, -0.5] };
        foreach (var face in faces)
        {
            for (var i = 0; i + 1 < corners.Count; i++)
            {
                var (a, b) = (FaceCorner(corners, i, face * thickness), FaceCorner(corners, i + 1, face * thickness));
                var (span, to) = (b - a, new Vec2(centre.X, centre.Y) - a);
                var along = (to.X * span.X + to.Y * span.Y) / span.Length;
                if (Math.Abs(span.X * to.Y - span.Y * to.X) / span.Length < near && along > -near && along < span.Length + near)
                {
                    return (i, face, along, span.Length);
                }
            }
        }

        return null;
    }

    /// <summary>Which end the distance along is measured from: the one it fits; both: null (undecided); neither: the start.</summary>
    public static bool? FromStart(double alongMm, double lengthMm, double? distanceMm)
    {
        var (start, end) = (Math.Abs(alongMm - (distanceMm ?? alongMm)) < 0.005, Math.Abs(lengthMm - alongMm - (distanceMm ?? -1)) < 0.005);
        return start && end ? null : !end;
    }

    /// <summary>What the distance across is measured from, and the (signed) distance from it.</summary>
    /// <param name="z">The centre, across the bar.</param>
    /// <param name="low">The bar's back edge; its front edge is <paramref name="width"/> further.</param>
    /// <param name="width">The bar's width.</param>
    /// <param name="distanceMm">The dimension across (null: on the centre line).</param>
    /// <param name="toCentreLine">Its sketch has the centre line at that distance.</param>
    public static (string From, double Mm) Across(double z, double low, double width, double? distanceMm, bool toCentreLine)
    {
        var fromCentre = z - low - width / 2;
        if (distanceMm is not double distance || (toCentreLine && Math.Abs(Math.Abs(fromCentre) - distance) < 0.005))
        {
            return ("centre", fromCentre);
        }

        return Math.Abs(z - low - distance) < 0.005 ? ("low", z - low)
            : Math.Abs(low + width - z - distance) < 0.005 ? ("high", z - low - width)
            : ("centre", fromCentre);
    }

    /// <summary>
    /// Which way a pattern of <paramref name="count"/> goes from the first cut-out: the way that has a hole at every step.
    /// Holes and centre: (along, across) mm on the face. Null when none has.
    /// </summary>
    public static EditStep? Step(Vec2 centre, IReadOnlyList<Vec2> holes, int count, double spacingMm, bool? alongBar = null)
    {
        foreach (var along in new[] { true, false })
        {
            foreach (var sign in new[] { 1, -1 })
            {
                if (alongBar is { } only && only != along)
                {
                    continue;
                }

                if (Enumerable.Range(1, count - 1).All(k => holes.Any(hole =>
                        (hole - centre - new Vec2(along ? sign * k * spacingMm : 0, along ? 0 : sign * k * spacingMm)).Length < 0.02)))
                {
                    return new EditStep(along, sign);
                }
            }
        }

        return null;
    }

    /// <summary>
    /// A bend corner's setback (R·tan(turn / 2), R on the face's side) after the bends changed: found by which bend and
    /// side it fits now. Null when none does, or when the ones it fits would give different answers.
    /// </summary>
    public static double? NewSetback(double setbackMm, IReadOnlyList<EditSegment> before, double radiusBefore, double thicknessBefore,
        IReadOnlyList<EditSegment> after, double radiusAfter, double thicknessAfter)
    {
        static double Setback(IReadOnlyList<EditSegment> route, int bend, double radius) =>
            radius * Math.Tan(Math.Abs(Turn(route[bend].DirectionDegrees, route[bend + 1].DirectionDegrees)) * Math.PI / 360);

        double? found = null;
        for (var bend = 0; bend + 1 < before.Count; bend++)
        {
            foreach (var outside in new[] { 0, 1 })
            {
                if (Math.Abs(Setback(before, bend, radiusBefore + outside * thicknessBefore) - setbackMm) > 1e-3)
                {
                    continue;
                }

                var now = Setback(after, bend, radiusAfter + outside * thicknessAfter);
                if (found is double other && Math.Abs(other - now) > 1e-3)
                {
                    return null;
                }

                found = now;
            }
        }

        return found is > 1e-3 ? found : null;
    }
}