using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;

namespace BusbarCursorTrackingSample.Services;

/// <summary>A straight construction reference in model space. Axes are infinite, edges are finite.</summary>
internal readonly record struct ReferenceLine(Vec3 Start, Vec3 End, bool Infinite);

/// <summary>One "add" of reference geometry: can be switched on/off or removed on its own.</summary>
internal sealed class ReferenceGroup(int id, string name, List<Vec3> points, List<ReferenceLine> lines, string summary, List<Vec3> holeCentres)
{
    public int Id => id;
    public string Name => name;
    public string Summary => summary;
    public bool Enabled { get; set; } = true;
    public List<Vec3> Points => points;
    public List<ReferenceLine> Lines => lines;
    public List<Vec3> HoleCentres => holeCentres; // also in Points; drawn as centre marks
}

/// <summary>What the dashboard lists for each reference group.</summary>
public sealed record ReferenceGroupInfo(int Id, string Name, string Summary, bool Enabled);

/// <summary>
/// Construction references the cursor snaps to while drawing, kept as separate groups. Points are
/// vertices, circle centres, hole centres, reference points and sketch points; lines are edges, axes and
/// sketch lines (curved edges as short chords). Everything is in model (top-level document) coordinates.
/// A hole's centre (round, square, rectangular or a slot) is added on its own when an edge of the hole,
/// the face it is cut in, or its wall is selected, or sketch entities that close round it are.
/// </summary>
internal sealed class ReferenceSet
{
    private const int MaximumCurvePoints = 120;

    private readonly List<ReferenceGroup> _groups = [];
    private List<Vec3> _activePoints = [];
    private List<ReferenceLine> _activeLines = [];
    private List<Vec3> _activeHoleCentres = [];
    private int _nextId = 1;

    /// <summary>Points of all enabled groups.</summary>
    public IReadOnlyList<Vec3> Points => _activePoints;

    /// <summary>Lines of all enabled groups.</summary>
    public IReadOnlyList<ReferenceLine> Lines => _activeLines;

    /// <summary>Hole centres of all enabled groups (they are snap points too).</summary>
    public IReadOnlyList<Vec3> HoleCentres => _activeHoleCentres;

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
        _activeHoleCentres = _groups.Where(g => g.Enabled).SelectMany(g => g.HoleCentres).ToList();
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

        collector.AddHoleCentres();
        if (collector.Kinds.Count == 0)
        {
            return (0, ignored);
        }

        var summary = string.Join(", ", collector.Kinds
            .GroupBy(kind => kind)
            .Select(g => $"{g.Count()} {(g.Count() == 1 ? g.Key : Plural(g.Key))}"));
        var id = _nextId++;
        _groups.Add(new ReferenceGroup(id, $"Ref {id}", collector.Points, collector.Lines, summary, collector.HoleCentres));
        Rebuild();
        return (collector.Kinds.Count, ignored);
    }

    private static string Plural(string kind) => kind switch
    {
        "vertex" => "vertices",
        "face" => "faces",
        "axis" => "axes",
        _ => kind + "s",
    };

    /// <summary>Converts selected SOLIDWORKS objects into points and lines.</summary>
    private sealed class Collector(MathUtility math)
    {
        public List<Vec3> Points { get; } = [];
        public List<ReferenceLine> Lines { get; } = [];
        public List<string> Kinds { get; } = [];

        private readonly List<Vec3> _holeCentres = [];               // model space, one per hole

        public List<Vec3> HoleCentres => _holeCentres;
        private readonly List<(Vec3 Start, Vec3 End)> _sketchEnds = []; // selected sketch lines / arcs, model space

        /// <summary>The hole centres found (each once), and the centres of sketch outlines that close on themselves.</summary>
        public void AddHoleCentres()
        {
            foreach (var centre in SketchOutlineCentres())
            {
                AddHoleCentre(centre);
            }

            foreach (var centre in _holeCentres)
            {
                if (!Points.Any(point => (point - centre).Length < 1e-7))
                {
                    Points.Add(centre);
                }

                Kinds.Add("hole centre");
            }
        }

        private void AddHoleCentre(Vec3 centre)
        {
            if (!_holeCentres.Any(other => (other - centre).Length < 1e-7))
            {
                _holeCentres.Add(centre);
            }
        }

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
                    if (InnerLoop(edge) is Loop2 hole && LoopCentre(hole, toModel) is Vec3 holeCentre)
                    {
                        AddHoleCentre(holeCentre); // the hole this edge runs round
                    }

                    return true;

                case Face2 face when AddFaceHoles(face, toModel):
                    Kinds.Add("face");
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
                    _sketchEnds.Add((start, end));
                    return true;

                case SketchArc arc when arc.GetCenterPoint2() is SketchPoint centre:
                    Points.Add(Transform(SketchToModel(sketch, centre), toModel));
                    if (arc.GetStartPoint2() is SketchPoint s && arc.GetEndPoint2() is SketchPoint e)
                    {
                        var arcStart = Transform(SketchToModel(sketch, s), toModel);
                        var arcEnd = Transform(SketchToModel(sketch, e), toModel);
                        Points.Add(arcStart);
                        Points.Add(arcEnd);
                        if ((arcStart - arcEnd).Length > 1e-9)
                        {
                            _sketchEnds.Add((arcStart, arcEnd)); // a slot's round end, part of an outline
                        }
                    }

                    return true;

                default:
                    return false;
            }
        }

        /// <summary>
        /// A selected face: the centre of every hole cut in it (a flat face, such as a bracket's front), or, for a
        /// hole's wall (a cylinder, or a face with no holes in it that is not flat), the centre of the hole it lines.
        /// </summary>
        private bool AddFaceHoles(Face2 face, MathTransform? toModel)
        {
            var loops = ((face.GetLoops() as object[]) ?? []).OfType<Loop2>().ToList();
            var flat = face.GetSurface() is Surface surface && surface.IsPlane();
            var holes = loops.Where(loop => !loop.IsOuter()).ToList();
            var before = _holeCentres.Count;
            if (flat)
            {
                foreach (var loop in holes)
                {
                    if (LoopCentre(loop, toModel) is Vec3 centre)
                    {
                        AddHoleCentre(centre);
                    }
                }
            }
            else
            {
                // A wall: the middle of its circular edges' centres (both rims of a round hole).
                var centres = ((face.GetEdges() as object[]) ?? []).OfType<Edge>()
                    .Select(edge => edge.GetCurve() as Curve)
                    .Where(curve => curve is not null && curve.IsCircle())
                    .Select(curve => ComValues.ToVec3(curve!.CircleParams))
                    .OfType<Vec3>()
                    .ToList();
                if (centres.Count > 0)
                {
                    var sum = centres.Aggregate(new Vec3(0, 0, 0), (total, centre) => total + centre);
                    AddHoleCentre(Transform(sum * (1d / centres.Count), toModel));
                }
            }

            return _holeCentres.Count > before;
        }

        /// <summary>The hole an edge runs round: an inner loop of the flat face it is cut in.</summary>
        private static Loop2? InnerLoop(Edge edge)
        {
            foreach (var coEdge in ((edge.GetCoEdges() as object[]) ?? []).OfType<CoEdge>())
            {
                if (coEdge.GetLoop() is Loop2 loop && !loop.IsOuter()
                    && loop.GetFace() is Face2 face && face.GetSurface() is Surface surface && surface.IsPlane())
                {
                    return loop;
                }
            }

            return null;
        }

        /// <summary>
        /// The centre of a hole's outline (model space). A hole of straight edges (square, rectangle): where its
        /// diagonals cross, the middle of its corners. With round edges (a circle, a slot's ends) the middle of the
        /// outline's points, the edges' own tessellation; those holes are symmetric, so that is their centre.
        /// </summary>
        private Vec3? LoopCentre(Loop2 loop, MathTransform? toModel)
        {
            var corners = new List<Vec3>();
            var outline = new List<Vec3>();
            var round = false;
            foreach (var edge in ((loop.GetEdges() as object[]) ?? []).OfType<Edge>())
            {
                var range = edge.GetCurveParams3();
                if (edge.GetCurve() is not Curve curve
                    || ComValues.ToVec3(range?.StartPoint) is not Vec3 start || ComValues.ToVec3(range?.EndPoint) is not Vec3 end)
                {
                    continue;
                }

                corners.Add(start);
                corners.Add(end);
                if (curve.IsLine())
                {
                    continue;
                }

                round = true;
                if (curve.GetTessPts(0.0002, 0.001, start.ToArray(), end.ToArray()) is object tessellation)
                {
                    var values = ComValues.ToDoubleArray(tessellation);
                    for (var i = 0; i + 2 < values.Length; i += 3)
                    {
                        outline.Add(new Vec3(values[i], values[i + 1], values[i + 2]));
                    }
                }

                if (curve.IsCircle() && ComValues.ToDoubleArray(curve.CircleParams) is { Length: >= 7 } circle
                    && (start - end).Length < 1e-9)
                {
                    return Transform(new Vec3(circle[0], circle[1], circle[2]), toModel); // a whole circle: its centre
                }
            }

            var points = round && outline.Count > 0 ? outline.Concat(corners).ToList() : corners;
            return points.Count == 0 ? null : Transform(Middle(points), toModel);
        }

        /// <summary>Centres of the selected sketch lines / arcs that join up into closed outlines (a drawn square, slot …).</summary>
        private IEnumerable<Vec3> SketchOutlineCentres()
        {
            var unused = _sketchEnds.ToList();
            while (unused.Count > 0)
            {
                // Grow one chain of segments that share end points.
                var chain = new List<(Vec3 Start, Vec3 End)> { unused[0] };
                unused.RemoveAt(0);
                for (var grown = true; grown;)
                {
                    grown = false;
                    for (var i = unused.Count - 1; i >= 0; i--)
                    {
                        if (chain.Any(segment => Touches(segment, unused[i])))
                        {
                            chain.Add(unused[i]);
                            unused.RemoveAt(i);
                            grown = true;
                        }
                    }
                }

                // Closed: every end point is shared by exactly two segment ends.
                var ends = chain.SelectMany(segment => new[] { segment.Start, segment.End }).ToList();
                if (chain.Count >= 2 && ends.All(end => ends.Count(other => (other - end).Length < 1e-7) == 2))
                {
                    yield return Middle(ends);
                }
            }
        }

        private static bool Touches((Vec3 Start, Vec3 End) a, (Vec3 Start, Vec3 End) b) =>
            (a.Start - b.Start).Length < 1e-7 || (a.Start - b.End).Length < 1e-7
            || (a.End - b.Start).Length < 1e-7 || (a.End - b.End).Length < 1e-7;

        /// <summary>The middle of the points' extent (in model axes).</summary>
        private static Vec3 Middle(List<Vec3> points) => new(
            (points.Min(p => p.X) + points.Max(p => p.X)) / 2,
            (points.Min(p => p.Y) + points.Max(p => p.Y)) / 2,
            (points.Min(p => p.Z) + points.Max(p => p.Z)) / 2);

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
