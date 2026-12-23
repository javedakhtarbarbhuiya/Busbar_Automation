using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace BusbarCursorTrackingSample.Services;

/// <summary>
/// Fully defines a busbar route sketch, the open polyline the Base Flange is built from, so the busbar can be
/// changed through its dimensions:
/// <list type="bullet">
/// <item>Length: every segment's length is a dimension (corner to corner, as sheet metal measures a line sketch).</item>
/// <item>Direction: a horizontal or vertical segment gets that relation. An angled segment gets a dimension of its
/// angle to the neighbouring segment on the way to a horizontal / vertical one; when no segment is horizontal or
/// vertical, the first one's angle is measured from a horizontal construction line.</item>
/// <item>Position: the start point is dimensioned from the part origin, horizontally and vertically (or lies on
/// it, or level with it).</item>
/// </list>
/// Anything still free is closed with SOLIDWORKS Fully Define Sketch.
/// </summary>
internal static class RouteSketch
{
    private const double Straight = 1e-6;   // the sine of an angle this small: horizontal, vertical or straight on
    private const double SamePlaceM = 1e-8; // an offset this small (m) from the origin is none

    private enum Run
    {
        Horizontal,
        Vertical,
        Angled,
    }

    /// <param name="part">The part the sketch is in (open for editing).</param>
    /// <param name="sketch">The route sketch.</param>
    /// <param name="lines">The route's segments in order, each starting where the one before ends.</param>
    /// <param name="points">The route's corners in sketch space (m, Z = 0), from its start.</param>
    /// <param name="toModel">Sketch space → model space (dimension text is placed in model space).</param>
    /// <param name="origin">The part origin: its point, and where it falls in the sketch.</param>
    /// <returns>Null when SOLIDWORKS reports the sketch fully defined, otherwise what it is ("under defined" …).</returns>
    public static string? FullyDefine(ModelDoc2 part, Sketch sketch, IReadOnlyList<SketchLine> lines, IReadOnlyList<Vec3> points,
        Func<Vec3, Vec3> toModel, (object Point, Vec3 At)? origin)
    {
        var tools = new SketchConstraints(part, sketch);
        var count = lines.Count;
        var lengths = new double[count];
        var directions = new Vec3[count];
        var runs = new Run[count];
        for (var i = 0; i < count; i++)
        {
            var span = points[i + 1] - points[i];
            lengths[i] = span.Length;
            directions[i] = span.Normalized();
            runs[i] = Math.Abs(directions[i].Y) < Straight ? Run.Horizontal
                : Math.Abs(directions[i].X) < Straight ? Run.Vertical
                : Run.Angled;
        }

        var gap = Math.Clamp(lengths.Max() * 0.08, 0.01, 0.06); // dimension text distance from the route (m)
        var centre = points.Aggregate(new Vec3(0, 0, 0), (sum, point) => sum + point) * (1d / points.Count);

        // Directions: horizontal / vertical relations, then each angled segment's angle to a neighbour, chained
        // towards the first horizontal / vertical segment so that every direction is set exactly once.
        for (var i = 0; i < count; i++)
        {
            if (runs[i] != Run.Angled)
            {
                tools.Relate(runs[i] == Run.Horizontal
                    ? swConstraintType_e.swConstraintType_HORIZONTAL
                    : swConstraintType_e.swConstraintType_VERTICAL, lines[i]);
            }
        }

        var firstSquare = Array.FindIndex(runs, run => run != Run.Angled);
        for (var i = 0; i < count; i++)
        {
            if (runs[i] != Run.Angled)
            {
                continue;
            }

            var other = firstSquare >= 0 && i < firstSquare ? i + 1 : i - 1;
            if (other >= 0)
            {
                Angle(tools, lines, points, directions, lengths, Math.Min(i, other), toModel);
            }
            else
            {
                AngleFromHorizontal(part, tools, lines[0], points[0], directions[0], lengths[0], toModel);
            }
        }

        // Lengths, the text on the outside of the route.
        for (var i = 0; i < count; i++)
        {
            var middle = (points[i] + points[i + 1]) * 0.5;
            var side = new Vec3(-directions[i].Y, directions[i].X, 0);
            if ((middle - centre).Dot(side) < 0)
            {
                side = -side;
            }

            tools.Dimension(toModel(middle + side * gap), swDimensionType_e.swLinearDimension, lines[i]);
        }

        // The start, from the part origin.
        if (origin is { } from && lines[0].GetStartPoint2() is SketchPoint start)
        {
            Locate(tools, start, points[0], from.Point, from.At, gap, toModel);
        }

        return tools.Finish();
    }

    /// <summary>The angle between segment <paramref name="first"/> and the next one, measured inside their corner.</summary>
    private static void Angle(SketchConstraints tools, IReadOnlyList<SketchLine> lines, IReadOnlyList<Vec3> points,
        Vec3[] directions, double[] lengths, int first, Func<Vec3, Vec3> toModel)
    {
        var second = first + 1;
        var back = -directions[first];  // from the corner back along the first segment
        var ahead = directions[second]; // from the corner along the second
        if (Math.Abs(back.X * ahead.Y - back.Y * ahead.X) < Straight)
        {
            tools.Relate(swConstraintType_e.swConstraintType_PARALLEL, lines[first], lines[second]); // straight on
            return;
        }

        var radius = Math.Clamp(Math.Min(lengths[first], lengths[second]) * 0.35, 0.008, 0.04);
        var inside = (back + ahead).Normalized();
        tools.Dimension(toModel(points[second] + inside * radius), swDimensionType_e.swAngularDimension, lines[first], lines[second]);
    }

    /// <summary>
    /// No segment is horizontal or vertical: the first segment's angle from a horizontal construction line drawn
    /// from the start. The line is as long as the segment (Equal), so it needs no dimension of its own.
    /// </summary>
    private static void AngleFromHorizontal(ModelDoc2 part, SketchConstraints tools, SketchLine line, Vec3 start, Vec3 direction,
        double length, Func<Vec3, Vec3> toModel)
    {
        var along = new Vec3(direction.X >= 0 ? 1 : -1, 0, 0); // towards the segment: the angle stays under 90°
        var end = start + along * length;
        var manager = part.SketchManager;
        SketchSegment? reference;
        manager.AddToDB = true;
        try
        {
            reference = manager.CreateCenterLine(start.X, start.Y, 0, end.X, end.Y, 0);
        }
        finally
        {
            manager.AddToDB = false;
        }

        if (reference is not SketchLine referenceLine)
        {
            return;
        }

        tools.Merge(referenceLine.GetStartPoint2(), line.GetStartPoint2());
        tools.Relate(swConstraintType_e.swConstraintType_HORIZONTAL, reference);
        tools.Relate(swConstraintType_e.swConstraintType_SAMELENGTH, reference, line);
        var inside = (along + direction).Normalized();
        tools.Dimension(toModel(start + inside * Math.Clamp(length * 0.35, 0.008, 0.04)), swDimensionType_e.swAngularDimension,
            reference, line);
    }

    /// <summary>The start point from the part origin: on it, level / plumb with it, or a horizontal and a vertical dimension.</summary>
    private static void Locate(SketchConstraints tools, SketchPoint start, Vec3 at, object origin, Vec3 originAt, double gap,
        Func<Vec3, Vec3> toModel)
    {
        var (dx, dy) = (at.X - originAt.X, at.Y - originAt.Y);
        if (Math.Abs(dx) < SamePlaceM && Math.Abs(dy) < SamePlaceM)
        {
            if (tools.Relate(swConstraintType_e.swConstraintType_COINCIDENT, start, origin) == RelationOutcome.Failed)
            {
                tools.Merge(start, origin);
            }

            return;
        }

        if (Math.Abs(dx) < SamePlaceM)
        {
            Level(tools, swConstraintType_e.swConstraintType_VERTPOINTS, swConstraintType_e.swConstraintType_VERTICAL, start, origin);
        }
        else
        {
            tools.Dimension(toModel(new Vec3((at.X + originAt.X) / 2, Math.Min(at.Y, originAt.Y) - gap, 0)),
                swDimensionType_e.swHorLinearDimension, origin, start);
        }

        if (Math.Abs(dy) < SamePlaceM)
        {
            Level(tools, swConstraintType_e.swConstraintType_HORIZPOINTS, swConstraintType_e.swConstraintType_HORIZONTAL, start, origin);
        }
        else
        {
            tools.Dimension(toModel(new Vec3(Math.Min(at.X, originAt.X) - gap, (at.Y + originAt.Y) / 2, 0)),
                swDimensionType_e.swVertLinearDimension, origin, start);
        }
    }

    /// <summary>Two points level (or plumb) with each other: the points relation, or the line one SOLIDWORKS also takes for two points.</summary>
    private static void Level(SketchConstraints tools, swConstraintType_e pointsRelation, swConstraintType_e lineRelation, object a, object b)
    {
        if (tools.Relate(pointsRelation, a, b) == RelationOutcome.Failed)
        {
            tools.Relate(lineRelation, a, b);
        }
    }
}
