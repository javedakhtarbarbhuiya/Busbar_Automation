using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace BusbarCursorTrackingSample.Services;

/// <summary>
/// Changes a busbar that exists already: its size (Base Flange), its route and the slots cut in it. It works on the
/// busbar's own features, so everything stays editable in SOLIDWORKS: sizes, segment lengths and slots are the
/// features' values and sketch dimensions; when a segment's direction changes, the route sketch's corners are moved and
/// it is fully defined afresh. After the change the part is rebuilt and checked. If SOLIDWORKS reports a new error, or
/// the busbar did not get the new values, everything is put back. Nothing is saved until the result is right.
/// </summary>
internal sealed class BusbarEditor(ISldWorks application, MathUtility math)
{
    private const double SameM = 1e-6;
    private const int FlangeThickness = 1, FlangeRadius = 2;

    /// <summary>A busbar as loaded, and what is needed to find it again.</summary>
    /// <param name="Info">Its values, for the dashboard.</param>
    /// <param name="Component">Its component in the assembly; null in a part.</param>
    /// <param name="FlangeName">Its Base Flange feature.</param>
    /// <param name="Frame">How its route is turned for the preview.</param>
    /// <param name="DocumentKey">The active document it was loaded from.</param>
    internal sealed record Loaded(BusbarEditInfo Info, Component2? Component, string FlangeName, EditFrame Frame, string DocumentKey);

    /// <summary>SOLIDWORKS refused a step (so it may still work in the part's own window).</summary>
    private sealed class RefusedException(string message) : InvalidOperationException(message);

    private sealed record Route(Feature Sketch, SketchLine[] Lines, Vec2[] Corners, SketchDimension?[] Lengths);

    private sealed record SlotCut(string CutName, string? SketchName, string[] Labels, double[] ValuesMm, string[] Dimensions, bool HasPattern,
        SlotDrawing? Drawing);

    /// <summary>What a slot's sketch draws: its shape, centre and long side's direction (sketch space, m), and the centre's distances from construction lines.</summary>
    private sealed record SlotDrawing(SlotShape Shape, Vec2 Centre, Vec2 LongSide, double[] FromLines);

    private sealed record State(ModelDoc2 Part, Feature Flange, Route? Route, List<SlotCut> Slots, BusbarEditInfo Info);

    // ----- Loading --------------------------------------------------------------------------------------------

    /// <summary>Loads the busbar selected in SOLIDWORKS (any face or edge of it, or its component), or null with the reason.</summary>
    /// <param name="toScreen">Active document space → view pixels (y down), to turn the preview as the busbar looks now.</param>
    public Loaded? Load(ModelDoc2 active, string documentKey, int version, Func<Vec3, Vec3> toScreen, out string error)
    {
        error = "";
        var selection = (SelectionMgr)active.SelectionManager;
        var selected = selection.GetSelectedObjectCount2(-1) > 0 ? selection.GetSelectedObject6(1, -1) : null;
        Component2? component = null;
        if (active is AssemblyDoc)
        {
            component = selected as Component2
                ?? (selected is null ? null : selection.GetSelectedObjectsComponent4(1, -1) as Component2);
            if (component is null)
            {
                error = "Select a busbar in SOLIDWORKS first (click a face of it), then press Load selected busbar.";
                return null;
            }
        }

        if (PartOf(active, component) is not { } part)
        {
            error = "The selection is not a part. Select a face of the busbar.";
            return null;
        }

        var ofFace = (selected as Face2)?.GetFeature() as Feature;
        var flanges = Features(part).Where(IsFlange).ToArray();
        if (flanges.FirstOrDefault(flange => flange.Name == ofFace?.Name) is not { } chosen)
        {
            if (flanges.Length == 0)
            {
                error = $"{part.GetTitle()} has no Base Flange: it is not a busbar this app can edit.";
                return null;
            }

            if (flanges.Length > 1)
            {
                error = $"This part has {flanges.Length} busbars. Select a flat face of the one to edit.";
                return null;
            }

            chosen = flanges[0];
        }

        var flangeName = chosen.Name;
        var frame = EditFrame.AsSketched;
        if (RouteOf(chosen) is { } route && route.Sketch.GetSpecificFeature2() is Sketch sketch
            && sketch.ModelToSketchTransform?.Inverse() is MathTransform toPart)
        {
            var toModel = component?.Transform2 as MathTransform;
            Vec2 OnScreen(double x, double y)
            {
                var view = toScreen(Transform(Transform(new Vec3(x, y, 0), toPart), toModel));
                return new Vec2(view.X, -view.Y);
            }

            var origin = OnScreen(0, 0);
            frame = EditFrame.FromScreen(OnScreen(0.1, 0) - origin, OnScreen(0, 0.1) - origin);
        }

        return Read(part, flangeName, frame, version) is { } state
            ? new Loaded(WithPlaces(state, frame), component, flangeName, frame, documentKey)
            : Fail("Could not read the busbar's Base Flange.", out error);

        static Loaded? Fail(string reason, out string error)
        {
            error = reason;
            return null;
        }
    }

    /// <summary>The same busbar with its values now, or null when it is gone.</summary>
    public Loaded? Reload(ModelDoc2 active, Loaded loaded, int version) =>
        PartOf(active, loaded.Component) is { } part && Read(part, loaded.FlangeName, loaded.Frame, version) is { } state
            ? loaded with { Info = WithPlaces(state, loaded.Frame) }
            : null;

    private static ModelDoc2? PartOf(ModelDoc2 active, Component2? component)
    {
        if (component is null)
        {
            return active is PartDoc ? active : null;
        }

        if (component.GetSuppression2() is (int)swComponentSuppressionState_e.swComponentLightweight
            or (int)swComponentSuppressionState_e.swComponentFullyLightweight)
        {
            component.SetSuppression2((int)swComponentSuppressionState_e.swComponentFullyResolved);
        }

        return component.GetModelDoc2() is ModelDoc2 model && model is PartDoc ? model : null;
    }

    private static State? Read(ModelDoc2 part, string flangeName, EditFrame frame, int version)
    {
        if (Find(part, flangeName) is not { } flange || flange.GetDefinition() is not BaseFlangeFeatureData data)
        {
            return null;
        }

        EditField[] size =
        [
            new("width", "Width (height of the bar)", "mm", Mm(data.D1EndConditionDistance)),
            new("thickness", "Thickness", "mm", Mm(data.Thickness)),
            new("radius", "Inner bend radius", "mm", Mm(data.BendRadius)),
        ];

        var route = RouteOf(flange);
        var slots = new List<SlotCut>();
        var shown = new List<EditSlot>();
        foreach (var cut in Features(part).Where(feature => feature.GetTypeName2() is "Cut" or "ICE"))
        {
            if (ReadSlot(part, cut, slots.Count) is var (slot, info))
            {
                slots.Add(slot);
                shown.Add(info);
            }
        }

        var path = part.GetPathName();
        return new State(part, flange, route, slots, new BusbarEditInfo(version,
            string.IsNullOrEmpty(path) ? part.GetTitle() : Path.GetFileNameWithoutExtension(path), size,
            route is null ? [] : BusbarEdit.Segments(route.Corners, frame),
            route is null ? "Its route is not one open line of straight segments, so only its size and slots can be changed here." : null,
            [.. shown]));
    }

    private static bool IsFlange(Feature feature) => feature.GetTypeName2() == "SMBaseFlange" && !feature.IsSuppressed();

    /// <summary>The Base Flange's sketch, read as a line of straight segments in order; null when it is something else.</summary>
    private static Route? RouteOf(Feature flange) =>
        SketchOf(flange) is { } feature && feature.GetSpecificFeature2() is Sketch sketch ? RouteIn(feature, sketch) : null;

    private static Route? RouteIn(Feature feature, Sketch sketch)
    {
        var segments = ((sketch.GetSketchSegments() as object[]) ?? []).OfType<SketchSegment>()
            .Where(segment => !segment.ConstructionGeometry).ToArray();
        var lines = segments.OfType<SketchLine>().ToArray();
        if (lines.Length == 0 || lines.Length != segments.Length)
        {
            return null;
        }

        var ends = new List<(Vec2 Start, Vec2 End)>();
        foreach (var line in lines)
        {
            if (line.GetStartPoint2() is not SketchPoint start || line.GetEndPoint2() is not SketchPoint end)
            {
                return null;
            }

            ends.Add((new Vec2(start.X, start.Y), new Vec2(end.X, end.Y)));
        }

        if (BusbarEdit.Chain(ends) is not { } order)
        {
            return null;
        }

        Vec2[] corners = [ends[order[0]].Start, .. order.Select(i => ends[i].End)];
        var lengths = order.Select(i => (ends[i].End - ends[i].Start).Length).ToArray();
        return new Route(feature, order.Select(i => lines[i]).ToArray(), corners,
            BusbarEdit.LengthDimensions(DimensionsOf(feature), lengths));
    }

    /// <summary>A cut made from one sketch: what its dimensions are, and its linear pattern. Null when it has no sketch of its own.</summary>
    private static (SlotCut Slot, EditSlot Info)? ReadSlot(ModelDoc2 part, Feature cut, int index)
    {
        if (cut.IsSuppressed() || SketchOf(cut) is not { } sketchFeature || sketchFeature.GetSpecificFeature2() is not Sketch sketch)
        {
            return null;
        }

        var dimensions = DimensionsOf(sketchFeature).Where(dimension => !dimension.Angular)
            .OrderBy(dimension => dimension.Number ?? int.MaxValue).ToArray();
        var values = dimensions.Select(dimension => dimension.Value).ToArray();
        var drawing = DrawingOf(sketch, values);
        var shape = drawing?.Shape;
        var labels = drawing is { } known
            ? BusbarEdit.SlotLabels(known.Shape, values, known.FromLines)
            : values.Select((_, i) => $"Dimension {i + 1}").ToArray();
        var fields = new List<EditField>();
        for (var i = 0; i < dimensions.Length; i++)
        {
            if (labels[i] != "setback") // follows the bend by itself
            {
                fields.Add(new EditField($"slot{index}:{i}", labels[i], "mm", Mm(values[i])));
            }
        }

        var hasPattern = false;
        if (Find(part, $"{cut.Name} pattern") is { } pattern && !pattern.IsSuppressed()
            && pattern.GetDefinition() is LinearPatternFeatureData data)
        {
            hasPattern = true;
            fields.Add(new EditField($"slot{index}:n1", "Number", "count", data.D1TotalInstances));
            fields.Add(new EditField($"slot{index}:s1", "Spacing", "mm", Mm(data.D1Spacing)));
            if (data.D2TotalInstances > 1)
            {
                fields.Add(new EditField($"slot{index}:n2", "Rows", "count", data.D2TotalInstances));
                fields.Add(new EditField($"slot{index}:s2", "Row spacing", "mm", Mm(data.D2Spacing)));
            }
        }

        if (fields.Count == 0)
        {
            return null;
        }

        var note = shape is null ? "Several cut-outs in one sketch, or a shape this app did not make: the dimensions are numbered as in its sketch."
            : labels.Contains("Distance along") && !labels.Contains("Distance across") ? "On the centre line of the bar."
            : null;
        return (new SlotCut(cut.Name, sketchFeature.Name, labels, values.Select(Mm).ToArray(),
                dimensions.Select(dimension => dimension.Name).ToArray(), hasPattern, drawing),
            new EditSlot(cut.Name, shape?.ToString() ?? "Cut", [.. fields], note));
    }

    /// <summary>The single cut-out the sketch draws (null: something else).</summary>
    private static SlotDrawing? DrawingOf(Sketch sketch, double[] values)
    {
        var arcs = new List<SketchArc>();
        var lines = new List<(Vec2 A, Vec2 B)>();
        var others = new List<(Vec2 A, Vec2 B)>(); // construction lines, not a slot's own
        var inSlot = false;
        foreach (var segment in ((sketch.GetSketchSegments() as object[]) ?? []).OfType<SketchSegment>())
        {
            var ofSlot = segment.GetSketchSlot() is not null;
            inSlot |= ofSlot;
            if (segment is SketchLine line && line.GetStartPoint2() is SketchPoint a && line.GetEndPoint2() is SketchPoint b)
            {
                var ends = (new Vec2(a.X, a.Y), new Vec2(b.X, b.Y));
                if (!segment.ConstructionGeometry)
                {
                    lines.Add(ends);
                }
                else if (!ofSlot)
                {
                    others.Add(ends);
                }
            }
            else if (segment is SketchArc arc)
            {
                if (!segment.ConstructionGeometry)
                {
                    arcs.Add(arc);
                }
            }
            else
            {
                return null;
            }
        }

        SlotShape shape;
        Vec2 centre, longSide;
        if (arcs.Count == 1 && lines.Count == 0 && arcs[0].IsCircle() != 0)
        {
            shape = SlotShape.Circle;
            (centre, longSide) = (CentreOf(arcs[0]), new Vec2(1, 0));
        }
        else if (arcs.Count == 2 && lines.Count == 2 && inSlot)
        {
            shape = SlotShape.Slot;
            (centre, longSide) = (Middle(CentreOf(arcs[0]), CentreOf(arcs[1])), CentreOf(arcs[1]) - CentreOf(arcs[0]));
        }
        else if (arcs.Count == 0 && lines.Count == 4)
        {
            var corners = lines.SelectMany(line => new[] { line.A, line.B }).ToArray();
            centre = new Vec2(corners.Average(corner => corner.X), corners.Average(corner => corner.Y));
            others.RemoveAll(line => corners.Any(corner => Same(corner, line.A)) && corners.Any(corner => Same(corner, line.B))); // the diagonal
            var sides = lines.Select(line => (line.B - line.A).Length).ToArray();
            var square = sides.Max() - sides.Min() < SameM && !(values.Length > 1 && Math.Abs(values[1] - sides[0]) < SameM);
            shape = square ? SlotShape.Square : SlotShape.Rectangle;
            var side = lines.FirstOrDefault(line => values.Length > 1 && Math.Abs((line.B - line.A).Length - values[1]) < SameM, lines[0]);
            longSide = side.B - side.A; // the sides as long as its Length dimension
        }
        else
        {
            return null;
        }

        return new SlotDrawing(shape, centre, longSide, others.Select(line => Distance(centre, line.A, line.B)).ToArray());

        static bool Same(Vec2 a, Vec2 b) => (a - b).Length < SameM;
        static Vec2 Middle(Vec2 a, Vec2 b) => new((a.X + b.X) / 2, (a.Y + b.Y) / 2);
        static Vec2 CentreOf(SketchArc arc) => arc.GetCenterPoint2() is SketchPoint point ? new Vec2(point.X, point.Y) : default;
        static double Distance(Vec2 point, Vec2 a, Vec2 b)
        {
            var (along, to) = (b - a, point - a);
            return along.Length < SameM ? to.Length : Math.Abs(along.X * to.Y - along.Y * to.X) / along.Length;
        }
    }

    /// <summary>The sketch's driving dimensions (reference ones cannot be set).</summary>
    private static List<SketchDimension> DimensionsOf(Feature sketch)
    {
        var found = new List<SketchDimension>();
        for (var display = sketch.GetFirstDisplayDimension() as DisplayDimension; display is not null;
             display = sketch.GetNextDisplayDimension(display) as DisplayDimension)
        {
            if (display.GetDimension2(0) is not { } dimension || dimension.DrivenState == (int)swDimensionDrivenState_e.swDimensionDriven
                || found.Any(other => other.Name == dimension.Name))
            {
                continue;
            }

            var name = dimension.Name;
            found.Add(new SketchDimension(name, name.StartsWith('D') && int.TryParse(name.AsSpan(1), out var number) ? number : null,
                display.Type2 == (int)swDimensionType_e.swAngularDimension, dimension.SystemValue));
        }

        return found;
    }

    // ----- For the 3D view ------------------------------------------------------------------------------------

    /// <summary>The busbar's values with the sides its bar is on and where its slots are. Without them (or some slots) if that cannot be read.</summary>
    private static BusbarEditInfo WithPlaces(State state, EditFrame frame)
    {
        var info = state.Info;
        try
        {
            if (state.Route is not { } route || route.Sketch.GetSpecificFeature2() is not Sketch sketch
                || (state.Flange.GetFaces() as object[])?.OfType<Face2>().FirstOrDefault()?.GetBody() is not Body2 body)
            {
                return info;
            }

            // Part space (m) → the preview's space (mm): x right, y up as on the screen, z towards the viewer.
            var toSketch = new Placement(sketch.ModelToSketchTransform);
            var start = frame.ToShown(route.Corners[0]);
            var front = frame.RightX * frame.UpY - frame.RightY * frame.UpX; // −1: the sketch is seen from behind
            Vec3 Shown(Vec3 part)
            {
                var point = toSketch.Point(part);
                var shown = frame.ToShown(new Vec2(point.X, point.Y));
                return new Vec3((shown.X - start.X) * 1000, (shown.Y - start.Y) * 1000, front * point.Z * 1000);
            }

            var corners = BusbarEdit.ShownCorners(info.Route);
            var vertices = ((body.GetVertices() as object[]) ?? []).OfType<Vertex>()
                .Select(vertex => ComValues.ToVec3(vertex.GetPoint())).OfType<Vec3>().Select(Shown).ToArray();
            var (width, thickness) = (info.Size[0].Value, info.Size[1].Value);
            var sides = BusbarEdit.Sides(corners, vertices, thickness);
            var low = sides.Width switch { WidthPlacement.OneSide => 0, WidthPlacement.OtherSide => -width, _ => -width / 2 };
            var metal = (state.Part as PartDoc)?.GetMaterialPropertyName2("", out _) ?? "";
            var aluminium = metal.Contains("Alloy", StringComparison.OrdinalIgnoreCase) || metal.Contains("Alumin", StringComparison.OrdinalIgnoreCase);
            return info with
            {
                Solid = new EditSolid(sides.Thickness.ToString(), sides.Width.ToString(),
                    (aluminium ? BusbarMaterial.Aluminium : BusbarMaterial.Copper).ToString()),
                Slots = info.Slots.Select((slot, i) => slot with
                {
                    Place = PlaceOf(state, state.Slots[i], slot, body, Shown, corners, sides.Thickness, thickness, low, width),
                }).ToArray(),
            };
        }
        catch (Exception exception) when (SketchConstraints.IsInteropError(exception) || exception is InvalidOperationException)
        {
            return info;
        }
    }

    private static EditSlotPlace? PlaceOf(State state, SlotCut slot, EditSlot info, Body2 body, Func<Vec3, Vec3> shown,
        Vec2[] corners, ThicknessSide side, double thickness, double low, double width)
    {
        try
        {
            if (slot.Drawing is not { } drawing || slot.SketchName is null || Find(state.Part, slot.SketchName) is not { } feature
                || feature.GetSpecificFeature2() is not Sketch sketch || sketch.ModelToSketchTransform?.Inverse() is not MathTransform inverse)
            {
                return null;
            }

            var toPart = new Placement(inverse);
            var inPart = toPart.Point(new Vec3(drawing.Centre.X, drawing.Centre.Y, 0));
            var longSide = drawing.Centre + drawing.LongSide;
            var (centre, tip) = (shown(inPart), shown(toPart.Point(new Vec3(longSide.X, longSide.Y, 0))));
            if (BusbarEdit.FaceOf(corners, side, thickness, centre) is not var (segment, face, along, length))
            {
                return null;
            }

            double? Value(string label) => info.Fields.FirstOrDefault(field => field.Label == label)?.Value;
            var (a, b) = (BusbarEdit.FaceCorner(corners, segment, face * thickness), BusbarEdit.FaceCorner(corners, segment + 1, face * thickness));
            var direction = new Vec2((b.X - a.X) / length, (b.Y - a.Y) / length);
            Vec2 OnFace(Vec3 point) => new((point.X - a.X) * direction.X + (point.Y - a.Y) * direction.Y, point.Z);

            var distance = Value("Distance along");
            var fromStart = BusbarEdit.FromStart(along, length, distance)
                ?? MeasuredFromStart(feature, slot, point => OnFace(shown(point)).X, length);
            var across = Value("Distance across");
            var acrossFrom = BusbarEdit.Across(centre.Z, low, width, across,
                drawing.FromLines.Any(line => Math.Abs(line * 1000 - (across ?? -1)) < 0.005));

            // The pattern: which way has a hole at every step.
            EditStep? step = null, rowStep = null;
            if (Value("Number") is double number && Value("Spacing") is double spacing)
            {
                var holes = HolesBeside(body, inPart, toPart.Vector(new Vec3(0, 0, 1)), point => OnFace(shown(point)));
                var at = OnFace(centre);
                step = BusbarEdit.Step(at, holes, (int)number, spacing);
                if (step is not null && Value("Rows") is double rows && Value("Row spacing") is double rowSpacing)
                {
                    rowStep = BusbarEdit.Step(at, holes, (int)rows, rowSpacing, !step.AlongBar);
                }
            }

            var (dx, dy, dz) = (tip.X - centre.X, tip.Y - centre.Y, tip.Z - centre.Z);
            return new EditSlotPlace(segment, face, fromStart, fromStart ? along : length - along, acrossFrom.From, acrossFrom.Mm,
                Math.Sqrt(dx * dx + dy * dy) >= Math.Abs(dz), step, rowStep);
        }
        catch (Exception exception) when (SketchConstraints.IsInteropError(exception) || exception is InvalidOperationException)
        {
            return null; // only not shown in 3D
        }
    }

    /// <summary>A slot in the middle of its face: whether its distance along goes to an edge at the face's start or its end.</summary>
    private static bool MeasuredFromStart(Feature sketch, SlotCut slot, Func<Vec3, double> alongOf, double length)
    {
        var name = slot.Dimensions[Array.IndexOf(slot.Labels, "Distance along")];
        for (var display = sketch.GetFirstDisplayDimension() as DisplayDimension; display is not null;
             display = sketch.GetNextDisplayDimension(display) as DisplayDimension)
        {
            if (display.GetDimension2(0)?.Name != name)
            {
                continue;
            }

            foreach (var edge in ((display.GetAnnotation() as Annotation)?.GetAttachedEntities3() as object[] ?? []).OfType<Edge>())
            {
                if (edge.GetStartVertex() is Vertex vertex && ComValues.ToVec3(vertex.GetPoint()) is Vec3 point)
                {
                    return alongOf(point) < length / 2;
                }
            }
        }

        return true;
    }

    /// <summary>The middles of the holes in the flat face the point is on (part space), as (along, across) mm.</summary>
    private static List<Vec2> HolesBeside(Body2 body, Vec3 point, Vec3 normal, Func<Vec3, Vec2> onFace)
    {
        (Face2 Face, double Distance)? best = null;
        foreach (var face in ((body.GetFaces() as object[]) ?? []).OfType<Face2>())
        {
            if (ComValues.ToVec3(face.Normal) is not Vec3 faceNormal || faceNormal.Length < 0.5 || Math.Abs(faceNormal.Normalized().Dot(normal.Normalized())) < 0.9999
                || ComValues.ToVec3(face.GetClosestPointOn(point.X, point.Y, point.Z)) is not Vec3 closest
                || Math.Abs((closest - point).Dot(faceNormal.Normalized())) > SameM)
            {
                continue;
            }

            var distance = (closest - point).Length;
            if (best is null || distance < best.Value.Distance)
            {
                best = (face, distance);
            }
        }

        return best is not { } found ? [] : FaceReferences.Outline(found.Face, p =>
            {
                var at = onFace(p);
                return (at.X, at.Y);
            }).Where(loop => !loop.Outer && loop.Points.Length >= 2).Select(loop =>
            {
                var x = loop.Points.Where((_, i) => i % 2 == 0).ToArray();
                var y = loop.Points.Where((_, i) => i % 2 == 1).ToArray();
                return new Vec2((x.Min() + x.Max()) / 2, (y.Min() + y.Max()) / 2);
            }).ToList();
    }

    /// <summary>A SOLIDWORKS transform worked out here, without a call per point: p' = scale · (p · R) + T.</summary>
    private readonly struct Placement(MathTransform transform)
    {
        private readonly double[] _m = ComValues.ToDoubleArray(transform.ArrayData);

        public Vec3 Vector(Vec3 v) => new(
            v.X * _m[0] + v.Y * _m[3] + v.Z * _m[6],
            v.X * _m[1] + v.Y * _m[4] + v.Z * _m[7],
            v.X * _m[2] + v.Y * _m[5] + v.Z * _m[8]);

        public Vec3 Point(Vec3 p) => Vector(p) * (_m[12] == 0 ? 1 : _m[12]) + new Vec3(_m[9], _m[10], _m[11]);
    }

    // ----- Applying -------------------------------------------------------------------------------------------

    /// <summary>
    /// Gives the busbar the new values (mm or counts by field key; those left out stay) and route (null: stays).
    /// Done in the background, in the part as the assembly has it loaded; in the part's window only if SOLIDWORKS
    /// refuses a step that way. A busbar part in an assembly is saved. Changed: false when the busbar is as it was.
    /// </summary>
    public (bool Changed, string Message) Apply(ModelDoc2 active, Loaded loaded, IReadOnlyDictionary<string, double> values,
        IReadOnlyList<EditSegment>? route)
    {
        if (PartOf(active, loaded.Component) is not { } part)
        {
            return (false, "The busbar is not in the assembly any more. Load it again.");
        }

        if (part.SketchManager.ActiveSketch is not null)
        {
            return (false, "Exit the active sketch in SOLIDWORKS, then press Apply again.");
        }

        if (Problem(loaded.Info, values, route) is { } problem)
        {
            return (false, $"Nothing was changed: {problem}.");
        }

        var result = Try(part);
        if (result is { Changed: false, Refused: true } && loaded.Component is not null && !part.Visible)
        {
            result = SlotFace.InWindow(application, active, part, () => Try(part));
        }

        return (result.Changed, result.Message);

        (bool Changed, bool Refused, string Message) Try(ModelDoc2 target) => SketchConstraints.Quietly(application, () =>
        {
            var attempt = ApplyOnce(active, target, loaded, values, route);
            if (!attempt.Changed || loaded.Component is null || string.IsNullOrEmpty(target.GetPathName()))
            {
                return attempt;
            }

            int errors = 0, warnings = 0;
            var file = Path.GetFileName(target.GetPathName());
            return attempt with
            {
                Message = attempt.Message + (target.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings)
                    ? $" Saved {file}."
                    : $" Could not save {file} (error {errors}): save it in SOLIDWORKS."),
            };
        });
    }

    /// <summary>What is wrong with the new values themselves (null: nothing).</summary>
    private static string? Problem(BusbarEditInfo info, IReadOnlyDictionary<string, double> values, IReadOnlyList<EditSegment>? route)
    {
        var fields = info.Size.Select(field => (Where: "", Field: field))
            .Concat(info.Slots.SelectMany(slot => slot.Fields.Select(field => (Where: $"{slot.Name}: ", Field: field))))
            .ToDictionary(item => item.Field.Key);
        foreach (var (key, value) in values)
        {
            if (!fields.TryGetValue(key, out var item))
            {
                return "the dashboard shows an older version of this busbar, load it again";
            }

            var name = item.Where + item.Field.Label.ToLowerInvariant();
            if (item.Field.Kind == "count" ? value is < 2 or > 100 || value % 1 != 0 : !double.IsFinite(value) || value < 0.01)
            {
                return item.Field.Kind == "count" ? $"{name} must be a whole number from 2 to 100" : $"{name} must be greater than zero";
            }
        }

        return route is null ? null
            : route.Count != info.Route.Length ? "the number of segments cannot be changed"
            : BusbarEdit.RouteProblem(route);
    }

    private (bool Changed, bool Refused, string Message) ApplyOnce(ModelDoc2 active, ModelDoc2 part, Loaded loaded,
        IReadOnlyDictionary<string, double> values, IReadOnlyList<EditSegment>? newRoute)
    {
        if (Read(part, loaded.FlangeName, loaded.Frame, loaded.Info.Version) is not { } state)
        {
            return (false, false, "The busbar's Base Flange was not found any more. Load the busbar again.");
        }

        if (!state.Info.SameValues(loaded.Info))
        {
            return (false, false, "The busbar was changed in SOLIDWORKS since it was loaded, so nothing was applied. Its values now are shown: make the change again.");
        }

        var errorsBefore = Errors(part);
        var undo = new Stack<Action>();
        var notes = new List<string>();
        var refused = false;
        string reason;
        try
        {
            var expected = Change(part, state, loaded, values, newRoute, undo, notes);
            part.ForceRebuild3(false);
            if (Errors(part).Where(error => !errorsBefore.Contains(error)).ToArray() is { Length: > 0 } broken)
            {
                reason = $"SOLIDWORKS could not rebuild {string.Join(", ", broken.Take(4).Select(name => $"\"{name}\""))} with these values";
            }
            else if (Read(part, loaded.FlangeName, loaded.Frame, loaded.Info.Version) is { } now && now.Info.SameValues(expected))
            {
                return (true, false, $"Updated {loaded.Info.Part}: {Describe(loaded.Info, expected)}.{string.Concat(notes.Select(note => " " + note))}");
            }
            else
            {
                (reason, refused) = ("SOLIDWORKS did not give the busbar exactly these values", true);
            }
        }
        catch (RefusedException exception)
        {
            (reason, refused) = (exception.Message, true);
        }
        catch (Exception exception) when (SketchConstraints.IsInteropError(exception) || exception is InvalidOperationException)
        {
            (reason, refused) = ($"SOLIDWORKS reported an error ({exception.Message})", true);
        }

        return PutBack(active, part, loaded, undo, errorsBefore)
            ? (false, refused, $"Nothing was changed: {reason}. The busbar was put back as it was.")
            : (false, false, $"{reason}, and the busbar could not be put back completely. It was not saved: check it in SOLIDWORKS, "
                             + "or close it without saving to get the saved one back.");
    }

    /// <summary>Makes the changes, each with the step that undoes it. Returns the values the busbar should have then.</summary>
    private BusbarEditInfo Change(ModelDoc2 part, State state, Loaded loaded, IReadOnlyDictionary<string, double> values,
        IReadOnlyList<EditSegment>? newRoute, Stack<Action> undo, List<string> notes)
    {
        var before = state.Info;
        var size = before.Size.Select(field => field with { Value = values.GetValueOrDefault(field.Key, field.Value) }).ToArray();
        var expected = before with
        {
            Size = size,
            Slots = before.Slots.Select(slot => slot with
            {
                Fields = slot.Fields.Select(field => field with { Value = values.GetValueOrDefault(field.Key, field.Value) }).ToArray(),
            }).ToArray(),
        };

        // Dimensions first: they wait for the next rebuild, so a shorter leg and a slot moved to fit it go in together.
        var redraw = false;
        if (newRoute is not null && state.Route is { } route)
        {
            expected = expected with { Route = [.. newRoute] };
            var turned = before.Route.Zip(newRoute).Any(pair => Math.Abs(BusbarEdit.Turn(pair.First.DirectionDegrees, pair.Second.DirectionDegrees)) > 1e-4);
            var longer = Enumerable.Range(0, newRoute.Count).Where(i => Math.Abs(newRoute[i].LengthMm - before.Route[i].LengthMm) > 1e-6).ToArray();
            redraw = turned || longer.Any(i => route.Lengths[i] is null);
            if (!redraw)
            {
                foreach (var i in longer)
                {
                    SetDimension(part, route.Sketch.Name, route.Lengths[i]!.Name, before.Route[i].LengthMm, newRoute[i].LengthMm, undo);
                }
            }
        }

        var (thicknessOld, thicknessNew) = (before.Size[1].Value, size[1].Value);
        var (radiusOld, radiusNew) = (before.Size[2].Value, size[2].Value);
        var bendsChanged = Math.Abs(thicknessNew - thicknessOld) > 1e-6 || Math.Abs(radiusNew - radiusOld) > 1e-6 || redraw;
        for (var index = 0; index < state.Slots.Count; index++)
        {
            var slot = state.Slots[index];
            for (var i = 0; i < slot.Dimensions.Length; i++)
            {
                if (values.TryGetValue($"slot{index}:{i}", out var value))
                {
                    SetDimension(part, slot.SketchName!, slot.Dimensions[i], slot.ValuesMm[i], value, undo);
                }
                else if (slot.Labels[i] == "setback" && bendsChanged)
                {
                    if (BusbarEdit.NewSetback(slot.ValuesMm[i], before.Route, radiusOld, thicknessOld, expected.Route, radiusNew, thicknessNew) is double setback)
                    {
                        SetDimension(part, slot.SketchName!, slot.Dimensions[i], slot.ValuesMm[i], setback, undo);
                    }
                    else
                    {
                        notes.Add($"Check {slot.CutName}'s distance from its bend: the bend's corner could not be updated.");
                    }
                }
            }
        }

        if (redraw)
        {
            var oldCorners = state.Route!.Corners;
            if (MoveCorners(part, loaded.FlangeName, BusbarEdit.Corners(oldCorners[0], newRoute!, loaded.Frame),
                    () => undo.Push(() => MoveCorners(part, loaded.FlangeName, oldCorners, () => { }))) is { } definition)
            {
                notes.Add($"Its route sketch is {definition}: check it in SOLIDWORKS.");
            }

            if (state.Slots.Count > 0 && Enumerable.Range(1, before.Route.Length - 1).Any(i => RightAngled(before.Route, i) && !RightAngled(newRoute!, i)))
            {
                notes.Add("A 90° bend changed: check the slots measured from it.");
            }
        }

        ChangeFlange(part, loaded.FlangeName, "width", before.Size[0].Value, size[0].Value, undo);
        ChangeFlange(part, loaded.FlangeName, "thickness", thicknessOld, thicknessNew, undo);
        ChangeFlange(part, loaded.FlangeName, "radius", radiusOld, radiusNew, undo);

        for (var index = 0; index < state.Slots.Count; index++)
        {
            var slot = state.Slots[index];
            if (thicknessNew > thicknessOld)
            {
                DeepenBlindCut(part, slot.CutName, thicknessNew, undo);
            }

            var pattern = before.Slots[index].Fields.Where(field => field.Key.Contains(":n") || field.Key.Contains(":s")).ToArray();
            if (slot.HasPattern && pattern.Any(field => values.ContainsKey(field.Key)))
            {
                ChangePattern(part, $"{slot.CutName} pattern",
                    pattern.Select(field => field with { Value = values.GetValueOrDefault(field.Key, field.Value) }).ToArray());
                undo.Push(() => ChangePattern(part, $"{slot.CutName} pattern", pattern));
            }
        }

        return expected;

        static bool RightAngled(IReadOnlyList<EditSegment> route, int i) =>
            Math.Abs(Math.Abs(BusbarEdit.Turn(route[i - 1].DirectionDegrees, route[i].DirectionDegrees)) - 90) < 1e-3;
    }

    /// <summary>Undoes every step made, newest first. True when the busbar is as it was loaded, without new errors.</summary>
    private bool PutBack(ModelDoc2 active, ModelDoc2 part, Loaded loaded, Stack<Action> undo, HashSet<string> errorsBefore)
    {
        var undone = true;
        while (undo.TryPop(out var step))
        {
            try
            {
                CloseSketch(active, part);
                step();
            }
            catch (Exception exception) when (SketchConstraints.IsInteropError(exception) || exception is InvalidOperationException)
            {
                undone = false; // the rest is still put back
            }
        }

        try
        {
            CloseSketch(active, part);
            part.ForceRebuild3(false);
            return undone && Errors(part).IsSubsetOf(errorsBefore)
                   && Read(part, loaded.FlangeName, loaded.Frame, loaded.Info.Version) is { } now && now.Info.SameValues(loaded.Info);
        }
        catch (Exception exception) when (SketchConstraints.IsInteropError(exception) || exception is InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Closes a sketch a failed step left open (none was open before).</summary>
    private static void CloseSketch(ModelDoc2 active, ModelDoc2 part)
    {
        foreach (var document in new[] { part, active })
        {
            document.SketchManager.AddToDB = false;
            if (document.SketchManager.ActiveSketch is not null)
            {
                document.SketchManager.InsertSketch(true);
            }

            document.ClearSelection2(true);
        }
    }

    private static void SetDimension(ModelDoc2 part, string sketch, string dimension, double oldMm, double newMm, Stack<Action> undo)
    {
        if (Math.Abs(newMm - oldMm) < 1e-9)
        {
            return;
        }

        Set(newMm);
        undo.Push(() => Set(oldMm));

        void Set(double millimetres)
        {
            if (part.Parameter($"{dimension}@{sketch}") is not Dimension found
                || found.SetSystemValue3(millimetres / 1000, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null)
                    != (int)swSetValueReturnStatus_e.swSetValue_Successful)
            {
                throw new RefusedException($"SOLIDWORKS would not change the dimension {dimension}@{sketch}");
            }
        }
    }

    /// <summary>
    /// Moves the route sketch's corners (sketch space, m) and defines it afresh, as a new busbar's route is. Its lines stay
    /// the same ones, so the Base Flange and the slots' references hold. <paramref name="opened"/> runs once the sketch is
    /// open, before anything changes. Returns what the sketch is when not fully defined.
    /// </summary>
    private string? MoveCorners(ModelDoc2 part, string flangeName, IReadOnlyList<Vec2> corners, Action opened)
    {
        if (Find(part, flangeName) is not { } flange || SketchOf(flange) is not { } feature)
        {
            throw new RefusedException("The route sketch was not found");
        }

        part.ClearSelection2(true);
        feature.Select2(false, 0);
        part.EditSketch();
        if (part.SketchManager.ActiveSketch is not Sketch sketch)
        {
            throw new RefusedException("SOLIDWORKS would not open the route sketch");
        }

        try
        {
            opened();

            // Free it: its relations and dimensions, and the helper line an angled route is measured from.
            sketch.RelationManager.DeleteAllRelations();
            var displays = new List<DisplayDimension>();
            for (var display = feature.GetFirstDisplayDimension() as DisplayDimension; display is not null;
                 display = feature.GetNextDisplayDimension(display) as DisplayDimension)
            {
                displays.Add(display);
            }

            foreach (var display in displays)
            {
                part.ClearSelection2(true);
                if (display.GetAnnotation() is Annotation annotation && annotation.Select3(false, null))
                {
                    part.EditDelete();
                }
            }

            var tools = new SketchConstraints(part, sketch);
            foreach (var helper in ((sketch.GetSketchSegments() as object[]) ?? []).OfType<SketchSegment>()
                         .Where(segment => segment.ConstructionGeometry).ToArray())
            {
                tools.Delete(helper);
            }

            if (RouteIn(feature, sketch) is not { } route || route.Lines.Length != corners.Count - 1)
            {
                throw new RefusedException("The route sketch came apart");
            }

            for (var i = 0; i < corners.Count; i++)
            {
                if ((i == 0 ? route.Lines[0].GetStartPoint2() : route.Lines[i - 1].GetEndPoint2()) is not SketchPoint point
                    || !point.SetCoords(corners[i].X, corners[i].Y, 0))
                {
                    throw new RefusedException($"SOLIDWORKS would not move corner {i + 1} of the route");
                }
            }

            return new BusbarBuilder(application, math).DefineRoute(part, sketch, route.Lines,
                corners.Select(corner => new Vec3(corner.X, corner.Y, 0)).ToArray(), sketch.ModelToSketchTransform);
        }
        finally
        {
            part.ClearSelection2(true);
            part.SketchManager.InsertSketch(true); // closes it
        }
    }

    private static void ChangeFlange(ModelDoc2 part, string flangeName, string what, double oldMm, double newMm, Stack<Action> undo)
    {
        if (Math.Abs(newMm - oldMm) < 1e-9)
        {
            return;
        }

        undo.Push(() => Set(oldMm / 1000)); // also when it was only half done
        Set(newMm / 1000);

        void Set(double value)
        {
            var kind = what == "thickness" ? FlangeThickness : what == "radius" ? FlangeRadius : 0;
            double Now() => Find(part, flangeName)?.GetDefinition() is BaseFlangeFeatureData data
                ? kind == FlangeThickness ? data.Thickness : kind == FlangeRadius ? data.BendRadius : data.D1EndConditionDistance
                : double.NaN;

            if (Math.Abs(Now() - value) < SameM)
            {
                return;
            }

            var set = Find(part, flangeName) is { } flange && BusbarBuilder.ModifyFlange(part, flange, data =>
            {
                switch (kind)
                {
                    case FlangeThickness: data.Thickness = value; break;
                    case FlangeRadius: data.BendRadius = value; break;
                    default: data.D1EndConditionDistance = value; break;
                }
            });
            if (set && Math.Abs(Now() - value) < SameM)
            {
                return;
            }

            // Thickness and radius may be held by the part's Sheet-Metal feature instead.
            if (kind != 0)
            {
                foreach (var feature in Features(part).Where(feature => feature.GetTypeName2() == "SheetMetal"))
                {
                    if (feature.GetDefinition() is not SheetMetalFeatureData sheet || !sheet.AccessSelections(part, null))
                    {
                        continue;
                    }

                    if (kind == FlangeThickness)
                    {
                        sheet.Thickness = value;
                    }
                    else
                    {
                        sheet.BendRadius = value;
                    }

                    if (!feature.ModifyDefinition(sheet, part, null))
                    {
                        sheet.ReleaseSelectionAccess();
                    }
                }

                if (Math.Abs(Now() - value) < SameM)
                {
                    return;
                }
            }

            throw new RefusedException($"SOLIDWORKS would not change the {(kind == FlangeRadius ? "bend radius" : what)}");
        }
    }

    /// <summary>A slot cut to a fixed depth (made when Up To Next failed) is cut deeper, so that it still goes through a thicker bar.</summary>
    private static void DeepenBlindCut(ModelDoc2 part, string cutName, double thicknessMm, Stack<Action> undo)
    {
        if (Find(part, cutName)?.GetDefinition() is not ExtrudeFeatureData2 data
            || data.GetEndCondition(true) != (int)swEndConditions_e.swEndCondBlind)
        {
            return;
        }

        var (old, deeper) = (data.GetDepth(true), (thicknessMm + 0.02) / 1000);
        if (old >= deeper)
        {
            return;
        }

        Set(deeper);
        undo.Push(() => Set(old));

        void Set(double depth)
        {
            if (Find(part, cutName) is not { } cut || cut.GetDefinition() is not ExtrudeFeatureData2 now || !now.AccessSelections(part, null))
            {
                throw new RefusedException($"SOLIDWORKS would not change the depth of {cutName}");
            }

            now.SetDepth(true, depth);
            if (!cut.ModifyDefinition(now, part, null))
            {
                now.ReleaseSelectionAccess();
                throw new RefusedException($"SOLIDWORKS would not change the depth of {cutName}");
            }
        }
    }

    private static void ChangePattern(ModelDoc2 part, string name, EditField[] fields)
    {
        if (Find(part, name) is not { } pattern || pattern.GetDefinition() is not LinearPatternFeatureData data || !data.AccessSelections(part, null))
        {
            throw new RefusedException($"SOLIDWORKS would not open {name}");
        }

        foreach (var field in fields)
        {
            switch (field.Key[(field.Key.IndexOf(':') + 1)..])
            {
                case "n1": data.D1TotalInstances = (int)field.Value; break;
                case "s1": data.D1Spacing = field.Value / 1000; break;
                case "n2": data.D2TotalInstances = (int)field.Value; break;
                case "s2": data.D2Spacing = field.Value / 1000; break;
            }
        }

        if (!pattern.ModifyDefinition(data, part, null))
        {
            data.ReleaseSelectionAccess();
            throw new RefusedException($"SOLIDWORKS would not change {name}");
        }
    }

    // ----- Helpers --------------------------------------------------------------------------------------------

    /// <summary>"width, segments A and B, Busbar slot 1": what differs.</summary>
    private static string Describe(BusbarEditInfo before, BusbarEditInfo after)
    {
        static bool Differ(EditField[] a, EditField[] b) => a.Zip(b).Any(pair => Math.Abs(pair.First.Value - pair.Second.Value) > 1e-6);
        var parts = before.Size.Zip(after.Size).Where(pair => Math.Abs(pair.First.Value - pair.Second.Value) > 1e-6)
            .Select(pair => pair.First.Key == "radius" ? "bend radius" : pair.First.Key).ToList();
        var segments = Enumerable.Range(0, before.Route.Length).Where(i => before.Route[i] != after.Route[i]).Select(BusbarEdit.SegmentName).ToArray();
        if (segments.Length > 0)
        {
            parts.Add($"segment {string.Join(", ", segments)}");
        }

        parts.AddRange(before.Slots.Zip(after.Slots).Where(pair => Differ(pair.First.Fields, pair.Second.Fields)).Select(pair => pair.First.Name));
        return parts.Count == 0 ? "no change" : string.Join(", ", parts);
    }

    /// <summary>The features SOLIDWORKS reports an error (not just a warning) for.</summary>
    private static HashSet<string> Errors(ModelDoc2 part)
    {
        var failed = new HashSet<string>();
        foreach (var feature in Features(part))
        {
            if (feature.GetErrorCode2(out var isWarning) != 0 && !isWarning)
            {
                failed.Add(feature.Name);
            }
        }

        return failed;
    }

    private static IEnumerable<Feature> Features(ModelDoc2 part) =>
        ((part.FeatureManager.GetFeatures(false) as object[]) ?? []).OfType<Feature>();

    private static Feature? Find(ModelDoc2 part, string name) => (part as PartDoc)?.FeatureByName(name) as Feature;

    /// <summary>The sketch a feature is made from.</summary>
    private static Feature? SketchOf(Feature feature)
    {
        for (var sub = feature.GetFirstSubFeature() as Feature; sub is not null; sub = sub.GetNextSubFeature() as Feature)
        {
            if (sub.GetTypeName2() == "ProfileFeature")
            {
                return sub;
            }
        }

        return null;
    }

    private static double Mm(double metres) => Math.Round(metres * 1000, 6);

    private Vec3 Transform(Vec3 point, MathTransform? transform) => transform is null
        ? point
        : ComValues.ToVec3(((MathPoint)((MathPoint)math.CreatePoint(point.ToArray())).MultiplyTransform(transform)).ArrayData) ?? point;
}