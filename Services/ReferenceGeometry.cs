using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;

namespace BusbarCursorTrackingSample.Services;

/// <summary>A straight construction reference in model space. Axes are infinite, edges are finite.</summary>
internal readonly record struct ReferenceLine(Vec3 Start, Vec3 End, bool Infinite);

/// <summary>One "add" of reference geometry: can be switched on/off or removed on its own.</summary>
internal sealed class ReferenceGroup(int id, string name, List<Vec3> points, List<ReferenceLine> lines, string summary)
{
    public int Id => id;
    public string Name => name;
    public string Summary => summary;
    public bool Enabled { get; set; } = true;
    public List<Vec3> Points => points;
    public List<ReferenceLine> Lines => lines;
}

/// <summary>What the dashboard lists for each reference group.</summary>
public sealed record ReferenceGroupInfo(int Id, string Name, string Summary, bool Enabled);

/// <summary>
/// Construction references the cursor snaps to while drawing, kept as separate groups. Points are
/// vertices, circle centres, reference points and sketch points; lines are edges, axes and sketch
/// lines (curved edges as short chords). Everything is in model (top-level document) coordinates.
/// </summary>
internal sealed class ReferenceSet
{
    private const int MaximumCurvePoints = 120;

    private readonly List<ReferenceGroup> _groups = [];
    private List<Vec3> _activePoints = [];
    private List<ReferenceLine> _activeLines = [];
    private int _nextId = 1;

    /// <summary>Points of all enabled groups.</summary>
    public IReadOnlyList<Vec3> Points => _activePoints;

    /// <summary>Lines of all enabled groups.</summary>
    public IReadOnlyList<ReferenceLine> Lines => _activeLines;

    public bool IsEmpty => _activePoints.Count == 0 && _activeLines.Count == 0;

    public int GroupCount => _groups.Count;

    public ReferenceGroupInfo[] Describe() =>
        _groups.Select(g => new ReferenceGroupInfo(g.Id, g.Name, g.Summary, g.Enabled)).ToArray();

    public void Clear()
    {
        _groups.Clear();
        _nextId = 1;
        Rebuild();
    }

    public void SetEnabled(int id, bool enabled)
    {
        if (_groups.FirstOrDefault(g => g.Id == id) is { } group)
        {
            group.Enabled = enabled;
            Rebuild();
        }
    }

    public void Remove(int id)
    {
        _groups.RemoveAll(g => g.Id == id);
        Rebuild();
    }

    private void Rebuild()
    {
        _activePoints = _groups.Where(g => g.Enabled).SelectMany(g => g.Points).ToList();
        _activeLines = _groups.Where(g => g.Enabled).SelectMany(g => g.Lines).ToList();
    }

    /// <summary>Adds everything currently selected in SOLIDWORKS as a new group. Returns (added, ignored) item counts.</summary>
    public (int Added, int Ignored) AddSelection(ModelDoc2 model, MathUtility math)
    {
        var selection = (SelectionMgr)model.SelectionManager;
        var count = selection.GetSelectedObjectCount2(-1);
        var collector = new Collector(math);
        var ignored = 0;

        for (var index = 1; index <= count; index++)
        {
            try
            {
                var item = selection.GetSelectedObject6(index, -1);
                var component = selection.GetSelectedObjectsComponent4(index, -1) as Component2;
                if (!collector.Add(item, component?.Transform2 as MathTransform))
                {
                    ignored++;
                }
            }
            catch (COMException)
            {
                ignored++;
            }
            catch (InvalidCastException)
            {
                ignored++;
            }
        }

        if (collector.Kinds.Count == 0)
        {
            return (0, ignored);
        }

        var summary = string.Join(", ", collector.Kinds
            .GroupBy(kind => kind)
            .Select(g => $"{g.Count()} {(g.Count() == 1 ? g.Key : Plural(g.Key))}"));
        var id = _nextId++;
        _groups.Add(new ReferenceGroup(id, $"Ref {id}", collector.Points, collector.Lines, summary));
        Rebuild();
        return (collector.Kinds.Count, ignored);
    }

    private static string Plural(string kind) => kind switch
    {
        "vertex" => "vertices",
        "axis" => "axes",
        _ => kind + "s",
    };

    /// <summary>Converts selected SOLIDWORKS objects into points and lines.</summary>
    private sealed class Collector(MathUtility math)
    {
        public List<Vec3> Points { get; } = [];
        public List<ReferenceLine> Lines { get; } = [];
        public List<string> Kinds { get; } = [];

        public bool Add(object? item, MathTransform? toModel)
        {
            Vec3 P(object? value) => Transform(ComValues.ToVec3(value) ?? throw new InvalidCastException(), toModel);

            switch (item)
            {
                case Vertex vertex:
                    Points.Add(P(vertex.GetPoint()));
                    Kinds.Add("vertex");
                    return true;

                case Edge edge when AddEdge(edge, toModel):
                    Kinds.Add("edge");
                    return true;

                case RefPoint refPoint:
                    Points.Add(P(refPoint.GetRefPoint()?.ArrayData));
                    Kinds.Add("point");
                    return true;

                case RefAxis refAxis when AddAxis(refAxis, toModel):
                    Kinds.Add("axis");
                    return true;

                case Feature feature when feature.GetTypeName2() == "RefPoint" && feature.GetSpecificFeature2() is RefPoint featurePoint:
                    Points.Add(P(featurePoint.GetRefPoint()?.ArrayData));
                    Kinds.Add("point");
                    return true;

                case Feature feature when feature.GetTypeName2() == "RefAxis" && feature.GetSpecificFeature2() is RefAxis featureAxis
                                          && AddAxis(featureAxis, toModel):
                    Kinds.Add("axis");
                    return true;

                case SketchPoint sketchPoint:
                    Points.Add(Transform(SketchToModel(sketchPoint.GetSketch(), sketchPoint), toModel));
                    Kinds.Add("sketch point");
                    return true;

                case SketchSegment segment when AddSketchSegment(segment, toModel):
                    Kinds.Add("sketch entity");
                    return true;

                default:
                    return false;
            }
        }

        private bool AddEdge(Edge edge, MathTransform? toModel)
        {
            if (edge.GetCurve() is not Curve curve)
            {
                return false;
            }

            var parameters = edge.GetCurveParams3();
            var start = ComValues.ToVec3(parameters?.StartPoint);
            var end = ComValues.ToVec3(parameters?.EndPoint);
            if (start is null || end is null)
            {
                return false;
            }

            if (curve.IsLine())
            {
                Lines.Add(new ReferenceLine(Transform(start.Value, toModel), Transform(end.Value, toModel), false));
                Points.Add(Transform(start.Value, toModel));
                Points.Add(Transform(end.Value, toModel));
                return true;
            }

            if (curve.IsCircle() && ComValues.ToVec3(curve.CircleParams) is Vec3 centre)
            {
                Points.Add(Transform(centre, toModel)); // hole / arc centre
            }

            // Curved edge: short chords so the cursor can slide along it, plus its end points.
            if (curve.GetTessPts(0.0005, 0.002, start.Value.ToArray(), end.Value.ToArray()) is object tessellation)
            {
                var values = ComValues.ToDoubleArray(tessellation);
                var points = new List<Vec3>();
                var stride = Math.Max(1, values.Length / 3 / MaximumCurvePoints);
                for (var i = 0; i + 2 < values.Length; i += 3 * stride)
                {
                    points.Add(Transform(new Vec3(values[i], values[i + 1], values[i + 2]), toModel));
                }

                for (var i = 1; i < points.Count; i++)
                {
                    Lines.Add(new ReferenceLine(points[i - 1], points[i], false));
                }
            }

            if ((start.Value - end.Value).Length > 1e-9)
            {
                Points.Add(Transform(start.Value, toModel));
                Points.Add(Transform(end.Value, toModel));
            }

            return true;
        }

        private bool AddAxis(RefAxis axis, MathTransform? toModel)
        {
            var values = ComValues.ToDoubleArray(axis.GetRefAxisParams());
            if (values.Length < 6)
            {
                return false;
            }

            Lines.Add(new ReferenceLine(
                Transform(new Vec3(values[0], values[1], values[2]), toModel),
                Transform(new Vec3(values[3], values[4], values[5]), toModel),
                true));
            return true;
        }

        private bool AddSketchSegment(SketchSegment segment, MathTransform? toModel)
        {
            var sketch = segment.GetSketch();
            switch (segment)
            {
                case SketchLine line when line.GetStartPoint2() is SketchPoint a && line.GetEndPoint2() is SketchPoint b:
                    var start = Transform(SketchToModel(sketch, a), toModel);
                    var end = Transform(SketchToModel(sketch, b), toModel);
                    Lines.Add(new ReferenceLine(start, end, false));
                    Points.Add(start);
                    Points.Add(end);
                    return true;

                case SketchArc arc when arc.GetCenterPoint2() is SketchPoint centre:
                    Points.Add(Transform(SketchToModel(sketch, centre), toModel));
                    if (arc.GetStartPoint2() is SketchPoint s) Points.Add(Transform(SketchToModel(sketch, s), toModel));
                    if (arc.GetEndPoint2() is SketchPoint e) Points.Add(Transform(SketchToModel(sketch, e), toModel));
                    return true;

                default:
                    return false;
            }
        }

        private Vec3 SketchToModel(Sketch sketch, SketchPoint point)
        {
            var local = new Vec3(point.X, point.Y, point.Z);
            return sketch.ModelToSketchTransform?.Inverse() is MathTransform toModel
                ? Transform(local, toModel)
                : local;
        }

        private Vec3 Transform(Vec3 point, MathTransform? transform)
        {
            if (transform is null)
            {
                return point;
            }

            var mathPoint = (MathPoint)math.CreatePoint(point.ToArray());
            return ComValues.ToVec3(((MathPoint)mathPoint.MultiplyTransform(transform)).ArrayData) ?? point;
        }
    }
}
