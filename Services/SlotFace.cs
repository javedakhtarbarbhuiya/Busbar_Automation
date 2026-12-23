using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace BusbarCursorTrackingSample.Services;

/// <summary>
/// What "Cut slots" did: the ids of the slots that were cut, what to tell the user, and only what went wrong (null: nothing).
/// </summary>
internal sealed record SlotCutResult(IReadOnlyCollection<int> CutIds, string Message, string? Problem = null);

/// <summary>
/// The flat busbar face that slots are placed on, chosen by selecting it in SOLIDWORKS. "Model" space is
/// the active document (the assembly in an assembly); "part" space is the face's own part. Positions on
/// the face are (u, v) in mm from <see cref="Origin"/>, the middle of the face: u along the bar, v across
/// its height.
/// </summary>
internal sealed class SlotFace
{
    private readonly MathUtility _math;
    private readonly MathTransform? _toModel; // component → assembly; null in a part
    private readonly MathTransform? _toPart;
    private readonly Vec3 _partNormal;

    private SlotFace(MathUtility math, Face2 face, Component2? component, string documentKey, string name,
        MathTransform? toModel, Vec3 partNormal, Vec3 origin, Vec3 along, Vec3 height, Vec3 normal, (Vec3 A, Vec3 B)[] edges)
    {
        _math = math;
        Face = face;
        Component = component;
        DocumentKey = documentKey;
        Name = name;
        _toModel = toModel;
        _toPart = toModel?.Inverse() as MathTransform;
        _partNormal = partNormal;
        Origin = origin;
        Along = along;
        Height = height;
        Normal = normal;
        Edges = edges;
    }

    public Face2 Face { get; }
    public Component2? Component { get; }
    public string DocumentKey { get; }
    public string Name { get; }

    /// <summary>Middle of the face (model space).</summary>
    public Vec3 Origin { get; }

    /// <summary>Unit direction along the bar (in the face).</summary>
    public Vec3 Along { get; }

    /// <summary>Unit direction across the bar height (in the face).</summary>
    public Vec3 Height { get; }

    /// <summary>Outward face normal (model space).</summary>
    public Vec3 Normal { get; }

    /// <summary>The face's edges as straight lines (model space), for the overlay.</summary>
    public (Vec3 A, Vec3 B)[] Edges { get; }

    /// <summary>Half the face's extent along the bar (mm), for the ALONG arrow.</summary>
    public double HalfLengthMm { get; private init; }

    /// <summary>Half the face's extent across the bar height (mm), for the ACROSS arrow.</summary>
    public double HalfHeightMm { get; private init; }

    /// <summary>What slot positions on the face are measured from (its ends, with their bends, long edges and centre line).</summary>
    public FaceReferences References { get; private set; } = FaceReferences.None;

    /// <summary>The face, its references and its outline for the dashboard's slot view.</summary>
    public SlotFaceInfo? Info { get; private set; }

    public Vec3 ToModel(double uMm, double vMm) => Origin + Along * (uMm / 1000d) + Height * (vMm / 1000d);

    public (double U, double V) ToFace(Vec3 model)
    {
        var offset = model - Origin;
        return (offset.Dot(Along) * 1000d, offset.Dot(Height) * 1000d);
    }

    /// <summary>
    /// Reads every selected flat face, the last selected first (<paramref name="ignored"/>: how many selected things are
    /// not one). The same face of another instance of the same part is left out (<paramref name="repeated"/>): cutting
    /// the part changes every instance. Null with the reason when there is none.
    /// </summary>
    public static List<SlotFace>? AllFromSelection(ModelDoc2 model, MathUtility math, string documentKey, Vec3? routePlaneNormal,
        Func<Vec3, Vec3>? modelToView, IReadOnlyList<SlotFace> keep, out int ignored, out int repeated, out string error)
    {
        (ignored, repeated, error) = (0, 0, "");
        var selection = (SelectionMgr)model.SelectionManager;
        var count = selection.GetSelectedObjectCount2(-1);
        var faces = new List<SlotFace>();
        for (var i = count; i >= 1; i--)
        {
            if (selection.GetSelectedObject6(i, -1) is not Face2 selected)
            {
                error = error.Length > 0 ? error : "The selection is not a face. Select a flat face of the busbar.";
                ignored++;
            }
            else if (Read(selected, selection.GetSelectedObjectsComponent4(i, -1) as Component2, math, documentKey,
                         routePlaneNormal, modelToView, keep, out var reason) is not { } face)
            {
                error = reason;
                ignored++;
            }
            else if (faces.FindIndex(face.IsSameCut) is >= 0 and var twin)
            {
                repeated++;
                if (keep.Any(face.IsSamePlace))
                {
                    faces[twin] = face; // of two instances, the one the slots are already on
                }
            }
            else
            {
                faces.Add(face);
            }
        }

        if (faces.Count > 0)
        {
            return faces;
        }

        error = count == 0 ? "Select a flat face of the busbar in SOLIDWORKS first." : error;
        return null;
    }

    /// <summary>True for the same face in space.</summary>
    public bool IsSamePlace(SlotFace other) => (other.Origin - Origin).Length < 1e-6 && other.Normal.Dot(Normal) > 0.9999;

    /// <summary>True when cutting one also cuts the other: the same face, or that face in another instance of the same part.</summary>
    public bool IsSameCut(SlotFace other) => IsSamePlace(other)
        || (Component is { } mine && other.Component is { } theirs
            && mine.GetPathName() is { Length: > 0 } path // unsaved parts have none: never taken for the same
            && string.Equals(path, theirs.GetPathName(), StringComparison.OrdinalIgnoreCase)
            && (other.ToPart(0, 0) - ToPart(0, 0)).Length < 1e-6 && other._partNormal.Dot(_partNormal) > 0.9999);

    /// <summary>The slot of this face at the same place on another one (<see cref="SlotCopy"/>), or null with the reason.</summary>
    public FaceSlot? CopyTo(SlotFace other, FaceSlot slot, out string? problem) => SlotCopy.To(slot, References, other.References,
        other.Along.Dot(Along) < -0.5 ? -1 : 1, other.Height.Dot(Height) < -0.5 ? -1 : 1, out problem);

    /// <summary>
    /// Reads a selected flat face. The "along" direction is the drawing plane's direction lying in the face
    /// when the face stands on the drawing plane (a busbar built from the route), otherwise the face's
    /// longest straight edge. Which way it points is chosen so that ACROSS (along × normal) points up the SOLIDWORKS
    /// screen as the face is picked (<paramref name="modelToView"/>: view pixels, y down): the upper edge is then the
    /// long edge that looks higher. A face of <paramref name="keep"/> picked again keeps its directions instead,
    /// so the slots on it stay where they are.
    /// </summary>
    private static SlotFace? Read(Face2 face, Component2? component, MathUtility math, string documentKey, Vec3? routePlaneNormal,
        Func<Vec3, Vec3>? modelToView, IReadOnlyList<SlotFace> keep, out string error)
    {
        error = "";
        if (face.GetSurface() is not Surface surface || !surface.IsPlane()
            || ComValues.ToVec3(face.Normal) is not Vec3 rawNormal || rawNormal.Length < 1e-9)
        {
            error = "The selected face is not flat. Select a flat face of the busbar.";
            return null;
        }

        var toModel = component?.Transform2 as MathTransform;
        Vec3 PartToModel(Vec3 p) => TransformPoint(math, toModel, p);

        var partNormal = rawNormal.Normalized();
        var normal = TransformVector(math, toModel, partNormal).Normalized();

        var edges = new List<(Vec3, Vec3)>();
        foreach (var edge in ((face.GetEdges() as object[]) ?? []).OfType<Edge>())
        {
            if (edge.GetStartVertex() is Vertex start && edge.GetEndVertex() is Vertex end
                && ComValues.ToVec3(start.GetPoint()) is Vec3 a && ComValues.ToVec3(end.GetPoint()) is Vec3 b)
            {
                edges.Add((PartToModel(a), PartToModel(b)));
            }
        }

        // Along the bar.
        Vec3? along = null;
        if (routePlaneNormal is Vec3 planeNormal && Math.Abs(normal.Dot(planeNormal.Normalized())) < 0.1)
        {
            along = normal.Cross(planeNormal).Normalized();
        }
        else
        {
            var longest = 0d;
            foreach (var (a, b) in edges)
            {
                var direction = b - a;
                direction = direction - normal * direction.Dot(normal);
                if (direction.Length > longest)
                {
                    longest = direction.Length;
                    along = direction.Normalized();
                }
            }
        }

        if (along is not Vec3 alongDirection)
        {
            var helper = Math.Abs(normal.X) < 0.9 ? new Vec3(1, 0, 0) : new Vec3(0, 1, 0);
            alongDirection = helper.Cross(normal).Normalized();
        }

        var height = alongDirection.Cross(normal).Normalized();

        // Middle of the face: centre of the edge points' extent in (along, height).
        var anchor = edges.Count > 0 ? edges[0].Item1 : PartToModel(new Vec3(0, 0, 0));
        double uMin = 0, uMax = 0, vMin = 0, vMax = 0;
        foreach (var point in edges.SelectMany(e => new[] { e.Item1, e.Item2 }))
        {
            var u = (point - anchor).Dot(alongDirection);
            var v = (point - anchor).Dot(height);
            uMin = Math.Min(uMin, u); uMax = Math.Max(uMax, u);
            vMin = Math.Min(vMin, v); vMax = Math.Max(vMax, v);
        }

        var origin = anchor + alongDirection * ((uMin + uMax) / 2) + height * ((vMin + vMax) / 2);

        // ACROSS up the screen (ALONG reversed with it), or as before on the same face picked again. Reversing both
        // leaves the middle and the extents as they are.
        var reverse = keep.FirstOrDefault(old => (old.Origin - origin).Length < 1e-6 && old.Normal.Dot(normal) > 0.9999) is { } kept
            ? kept.Height.Dot(height) < 0
            : modelToView is not null && modelToView(origin).Y < modelToView(origin + height * 0.01).Y; // view y runs down
        if (reverse)
        {
            alongDirection = -alongDirection;
            height = -height;
        }

        var name = component is null ? "selected face" : $"face of {component.Name2}";
        var slotFace = new SlotFace(math, face, component, documentKey, name, toModel, partNormal, origin,
            alongDirection, height, normal, edges.ToArray())
        {
            HalfLengthMm = (uMax - uMin) * 500d,
            HalfHeightMm = (vMax - vMin) * 500d,
        };

        // The same references the slot sketch will use (read again there, from the part's own face).
        slotFace.References = FaceReferences.Of(face, slotFace.FaceOfPart);
        slotFace.Info = slotFace.Describe(FaceReferences.Outline(face, slotFace.FaceOfPart));
        return slotFace;
    }

    /// <summary>
    /// Notes which way the ALONG and ACROSS arrows point on the SOLIDWORKS screen now, so the dashboard's slot view
    /// shows the face turned the same way. <paramref name="modelToView"/> gives view pixels (y down).
    /// </summary>
    public void NoteScreenDirections(Func<Vec3, Vec3> modelToView)
    {
        if (Info is not { } info)
        {
            return;
        }

        var origin = modelToView(Origin);
        double[]? Direction(double uMm, double vMm)
        {
            var tip = modelToView(ToModel(uMm, vMm));
            var (x, y) = (tip.X - origin.X, origin.Y - tip.Y); // screen y up
            var length = Math.Sqrt(x * x + y * y);
            return length < 1e-6 ? null : [Math.Round(x / length, 3), Math.Round(y / length, 3)];
        }

        Info = info with { ScreenAlong = Direction(10, 0), ScreenAcross = Direction(0, 10) };
    }

    /// <summary>The face for the dashboard: its outline and holes, ends (with their bends), long edges and centre line.</summary>
    private SlotFaceInfo Describe(SlotFaceLoop[] loops)
    {
        static SlotFaceEnd? End(FaceEnd? end) => end is null
            ? null
            : new SlotFaceEnd(end.U, end.LowV, end.HighV, end.CornerU, end.Bend?.AngleDegrees, end.Bend?.RadiusMm,
                end.Bend?.SetbackMm, end.Bend?.TowardNormal ?? false);

        return new SlotFaceInfo(Name, HalfLengthMm, HalfHeightMm, loops, End(References.Start), End(References.End),
            References.Lower?.V, References.Upper?.V, References.CentreLineV);
    }

    /// <summary>True when the face point (u, v) lies on the face (not off its edges or in an existing hole).</summary>
    public bool Contains(double uMm, double vMm)
    {
        var part = ToPart(uMm, vMm);
        return ComValues.ToVec3(Face.GetClosestPointOn(part.X, part.Y, part.Z)) is Vec3 closest
               && (closest - part).Length < 1e-5;
    }

    /// <summary>Why the slot (with its pattern) will not come out cleanly (null when it fits).</summary>
    public string? Check(FaceSlot slot)
    {
        var (along, across) = SlotGeometry.Extent(slot);
        if (slot.CountAlong > 1 && Math.Abs(slot.SpacingAlongMm) < along - 1e-6)
        {
            return "the copies along the bar overlap (increase the spacing along)";
        }

        if (slot.CountAcross > 1 && Math.Abs(slot.SpacingAcrossMm) < across - 1e-6)
        {
            return "the rows across the height overlap (increase the spacing across)";
        }

        try
        {
            // Every instance of a small pattern, the four corner instances of a large one (each point asks SOLIDWORKS).
            var outlines = SlotGeometry.FaceOutlines(slot, 6);
            var columns = Math.Max(1, slot.CountAlong);
            var toCheck = outlines.Length <= 12
                ? outlines
                : new[] { 0, columns - 1, outlines.Length - columns, outlines.Length - 1 }.Distinct().Select(i => outlines[i]);
            return toCheck.SelectMany(outline => outline).All(p => Contains(p.U, p.V))
                ? null
                : "it runs off the face (or into a hole)";
        }
        catch (COMException)
        {
            return null; // cannot check (the face changed); the cut will tell
        }
    }

    /// <summary>
    /// Cuts the slots through the bar. With <paramref name="usePattern"/> each slot is cut once and repeated by a
    /// SOLIDWORKS Linear Pattern, so count and spacing stay editable; otherwise every cut-out goes into one sketch
    /// and one cut. Every sketch is fully defined (size, direction, and position from the references each slot
    /// chose: the bend corner or bar end, and the centre line or a long edge; <see cref="SlotSketch"/>). In an
    /// assembly the cut is made in the busbar part, which is saved. That is done in the background, in the part as the
    /// assembly has it loaded, without a window; only if SOLIDWORKS does not manage it cleanly that way is it undone and
    /// made in the part's window. The caller rebuilds the assembly.
    /// </summary>
    public SlotCutResult Cut(ISldWorks application, ModelDoc2 active, IReadOnlyList<FaceSlot> slots, double thicknessMm,
        bool usePattern)
    {
        if (slots.Count == 0)
        {
            return new SlotCutResult([], "Place at least one slot first.");
        }

        if (Component is not Component2 component)
        {
            return CutInPart(application, active, slots, thicknessMm, usePattern, redraw: true);
        }

        if (component.GetSuppression2() is (int)swComponentSuppressionState_e.swComponentLightweight
            or (int)swComponentSuppressionState_e.swComponentFullyLightweight)
        {
            component.SetSuppression2((int)swComponentSuppressionState_e.swComponentFullyResolved);
        }

        if (component.GetModelDoc2() is not ModelDoc2 part)
        {
            return new SlotCutResult([], $"Could not open the part of {component.Name2}. Resolve the component and try again.");
        }

        if (part.SketchManager.ActiveSketch is not null)
        {
            return new SlotCutResult([], "Exit the active sketch in SOLIDWORKS, then try again.");
        }

        return CutInBackground(application, active, part, slots, thicknessMm, usePattern) is { } result
            ? Saved(part, result)
            : CutInWindow(application, active, part, slots, thicknessMm, usePattern);
    }

    /// <summary>
    /// Cuts in the loaded part without opening or activating a window. Null when that did not come out cleanly and the
    /// part is as it was before, so that it can be done in its window instead.
    /// </summary>
    private SlotCutResult? CutInBackground(ISldWorks application, ModelDoc2 assembly, ModelDoc2 part,
        IReadOnlyList<FaceSlot> slots, double thicknessMm, bool usePattern)
    {
        var before = Features(part).Select(feature => feature.Name).ToHashSet();
        if (before.Count == 0)
        {
            return null; // without the list of what was there, it could not be told what to undo
        }

        SlotCutResult result;
        try
        {
            result = CutInPart(application, part, slots, thicknessMm, usePattern, redraw: part.Visible);
            if (result.CutIds.Count == slots.Count && result.Problem is null)
            {
                return result;
            }
        }
        catch (Exception exception) when (exception is COMException or InvalidCastException or InvalidOperationException)
        {
            result = new SlotCutResult([], "", $"SOLIDWORKS reported an error: {exception.Message}");
        }

        // A sketch may have been left open, here or (had SOLIDWORKS put it in the active document) in the assembly,
        // where none was open before.
        foreach (var document in new[] { part, assembly })
        {
            if (document.SketchManager.ActiveSketch is not null)
            {
                document.SketchManager.InsertSketch(true);
            }
        }

        // What it did make goes: patterns, then cuts, then sketches (what depends on another first). Nothing else is
        // touched, such as the cut list or flat pattern SOLIDWORKS keeps up to date itself.
        static int UndoOrder(Feature feature) => feature.GetTypeName2() switch
        {
            "LPattern" => 0,
            "Cut" or "ICE" => 1,
            "ProfileFeature" => 2,
            _ => -1,
        };
        while (Features(part).Where(feature => !before.Contains(feature.Name) && UndoOrder(feature) >= 0)
                   .Reverse().MinBy(UndoOrder) is { } added)
        {
            if (!DeleteFeature(part, added))
            {
                // Not undone: never made a second time. Reported as it is.
                return result with
                {
                    CutIds = slots.Select(slot => slot.Id).ToArray(),
                    Problem = $"{result.Problem} The slots may be incomplete: check this busbar.".Trim(),
                    Message = $"{result.Message} The slots may be incomplete: check this busbar.".Trim(),
                };
            }
        }

        return null;
    }

    /// <summary>Cuts in the part's own window, which is closed again unless it was open already.</summary>
    private SlotCutResult CutInWindow(ISldWorks application, ModelDoc2 assembly, ModelDoc2 part, IReadOnlyList<FaceSlot> slots,
        double thicknessMm, bool usePattern) => InWindow(application, assembly, part, () =>
    {
        var result = CutInPart(application, part, slots, thicknessMm, usePattern, redraw: true);
        return result.CutIds.Count > 0 ? Saved(part, result) : result; // before its window closes
    });

    /// <summary>Runs the action with the part in its own window, which is closed again unless it was open already.</summary>
    internal static T InWindow<T>(ISldWorks application, ModelDoc2 assembly, ModelDoc2 part, Func<T> action)
    {
        var assemblyTitle = assembly.GetTitle();
        var closeAfter = !part.Visible;
        int errors = 0, warnings = 0;
        var path = part.GetPathName();
        if (!string.IsNullOrEmpty(path))
        {
            application.OpenDoc6(path, (int)swDocumentTypes_e.swDocPART, (int)swOpenDocOptions_e.swOpenDocOptions_Silent,
                "", ref errors, ref warnings);
        }

        application.ActivateDoc3(part.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref errors);
        var partTitle = part.GetTitle();
        try
        {
            return action();
        }
        finally
        {
            if (closeAfter)
            {
                application.CloseDoc(partTitle); // stays loaded in the assembly
            }

            application.ActivateDoc3(assemblyTitle, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref errors);
        }
    }

    /// <summary>Saves the part the slots were cut in, and adds how that went to the message.</summary>
    private static SlotCutResult Saved(ModelDoc2 part, SlotCutResult result)
    {
        if (string.IsNullOrEmpty(part.GetPathName()))
        {
            return result;
        }

        int errors = 0, warnings = 0;
        var file = Path.GetFileName(part.GetPathName());
        if (part.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings))
        {
            return result with { Message = $"{result.Message} Saved {file}." };
        }

        var unsaved = $"Could not save {file} (error {errors}): save it in SOLIDWORKS.";
        return result with { Message = $"{result.Message} {unsaved}", Problem = $"{result.Problem} {unsaved}".Trim() };
    }

    private static IEnumerable<Feature> Features(ModelDoc2 part) =>
        ((part.FeatureManager.GetFeatures(false) as object[]) ?? []).OfType<Feature>();

    private SlotCutResult CutInPart(ISldWorks application, ModelDoc2 part, IReadOnlyList<FaceSlot> slots, double thicknessMm,
        bool usePattern, bool redraw)
    {
        if (part.SketchManager.ActiveSketch is not null)
        {
            return new SlotCutResult([], "Exit the active sketch in SOLIDWORKS, then try again.");
        }

        try
        {
            return SketchConstraints.Quietly(application,
                () => usePattern ? CutPatterned(part, slots, thicknessMm) : CutCombined(part, slots, thicknessMm));
        }
        finally
        {
            part.SketchManager.AddToDB = false;
            part.ClearSelection2(true);
            if (redraw)
            {
                part.GraphicsRedraw2();
            }
        }
    }

    /// <summary>Every cut-out of every slot in one fully defined sketch and one cut.</summary>
    private SlotCutResult CutCombined(ModelDoc2 part, IReadOnlyList<FaceSlot> slots, double thicknessMm)
    {
        var shapes = slots.SelectMany(slot => SlotGeometry.Instances(slot).Select(centre => (slot, centre.U, centre.V))).ToArray();
        var name = FreeName(part, n => n == 1 ? "Busbar slots" : $"Busbar slots {n}");
        if (SketchAndCut(part, shapes, name, thicknessMm, out var error, out var definition) is null)
        {
            return new SlotCutResult([], error);
        }

        return new SlotCutResult(slots.Select(slot => slot.Id).ToArray(),
            $"Cut {shapes.Length} cut-out(s) through the busbar in one feature ({name}). "
            + (definition is null
                ? "Its sketch is fully defined: edit a cut-out's size, or its distances from the references shown in the dashboard's slot view, there."
                : $"\"{name} sketch\" is {definition}: check it in SOLIDWORKS."));
    }

    /// <summary>
    /// Per slot: the seed cut-out (a fully defined sketch, cut through the bar), then a Linear Pattern of that cut
    /// for the copies (never a plain sketch of copies: if no pattern can be made, only the seed is cut and the message
    /// says so).
    /// </summary>
    private SlotCutResult CutPatterned(ModelDoc2 part, IReadOnlyList<FaceSlot> slots, double thicknessMm)
    {
        var cutIds = new List<int>();
        var features = new List<string>();
        var notes = new List<string>();
        var allDefined = true;
        var cutOuts = 0;
        var patterns = 0;
        for (var index = 0; index < slots.Count; index++)
        {
            var slot = slots[index];
            var label = $"S{index + 1}";
            var instances = SlotGeometry.Instances(slot);
            var seed = instances[0];
            var name = FreeName(part, n => $"Busbar slot {n}");
            if (SketchAndCut(part, [(slot, seed.U, seed.V)], name, thicknessMm, out var error, out var definition) is not Feature cut)
            {
                notes.Add($"{label}: {error}");
                continue;
            }

            if (definition is not null)
            {
                allDefined = false;
                notes.Add($"{label}: \"{name} sketch\" is {definition}, check it in SOLIDWORKS.");
            }

            cutIds.Add(slot.Id);
            features.Add(name);
            cutOuts++;
            if (instances.Length == 1)
            {
                continue;
            }

            if (PatternCut(part, cut, slot, seed, out var patternNote) is Feature pattern)
            {
                TryRename(pattern, $"{name} pattern");
                patterns++;
                cutOuts += instances.Length - 1;
                if (patternNote is not null)
                {
                    notes.Add($"{label}: {patternNote}.");
                }

                continue;
            }

            // No pattern: the copies are never cut as a plain sketch (always a pattern); say so, so it can be added by hand.
            notes.Add($"{label}: {patternNote ?? "the linear pattern failed"}, so only its first cut-out was cut. "
                      + $"Add a Linear Pattern of \"{name}\" in SOLIDWORKS ({instances.Length - 1} more).");
        }

        var patternEdit = patterns > 0 ? ", and the count or spacing in its pattern." : ".";
        var message = cutIds.Count == 0
            ? "Nothing was cut."
            : $"Cut {cutOuts} cut-out(s): {string.Join(", ", features)}"
              + (patterns > 0 ? $", {patterns} with a linear pattern. " : ". ")
              + (allDefined
                  ? "Every sketch is fully defined: change a cut-out's size, or its distances from the references shown in the dashboard's slot view, in its sketch"
                  : "To change one later, edit the dimensions in its sketch")
              + patternEdit;
        if (notes.Count > 0)
        {
            message += " " + string.Join(" ", notes);
        }

        return new SlotCutResult(cutIds, message, notes.Count > 0 ? string.Join(" ", notes) : null);
    }

    /// <summary>
    /// Sketches the cut-outs (centres in face mm) on the face, fully defines the sketch (<see cref="SlotSketch"/>)
    /// and cuts them through the bar: Up To Next (through the bar thickness and no further), falling back to a
    /// blind cut of the bar thickness. Returns the cut, or null with the reason. <paramref name="definition"/> is
    /// null when SOLIDWORKS reports the sketch fully defined, otherwise what it is ("under defined" …).
    /// </summary>
    private Feature? SketchAndCut(ModelDoc2 part, IReadOnlyList<(FaceSlot Slot, double U, double V)> shapes, string name,
        double thicknessMm, out string error, out string? definition)
    {
        error = "";
        definition = null;
        if (FindPartFace(part, ToPart(shapes[0].U, shapes[0].V)) is not Face2 face)
        {
            error = "Could not find the face in its part any more. Select it again and press Use selected face.";
            return null;
        }

        part.ClearSelection2(true);
        if (!((Entity)face).Select4(false, null))
        {
            error = "Could not select the face for the slot sketch.";
            return null;
        }

        var sketchManager = part.SketchManager;
        sketchManager.InsertSketch(true);
        if (sketchManager.ActiveSketch is not Sketch sketch)
        {
            part.ClearSelection2(true);
            error = "Could not open a sketch on the face.";
            return null;
        }

        var toSketch = sketch.ModelToSketchTransform;
        var slotSketch = new SlotSketch(part, sketch,
            (u, v) => TransformPoint(_math, toSketch, ToPart(u, v)) with { Z = 0 },
            ToPart, FaceOfPart);
        int drawn;
        try
        {
            drawn = slotSketch.Draw(shapes);
            if (drawn > 0)
            {
                definition = slotSketch.FullyDefine(face);
            }
        }
        catch (Exception exception) when (exception is COMException or InvalidCastException)
        {
            // What is drawn is at its exact size and position: it is cut without the missing relations or dimensions.
            drawn = slotSketch.Count;
            definition = "not fully defined (SOLIDWORKS refused a relation or dimension)";
        }

        sketchManager.InsertSketch(true); // close the sketch
        part.ClearSelection2(true);
        var sketchFeature = (Feature)sketch;
        if (drawn == 0)
        {
            DeleteFeature(part, sketchFeature);
            error = "SOLIDWORKS rejected the slot shapes; nothing was cut.";
            return null;
        }

        TryRename(sketchFeature, $"{name} sketch");
        if (CutThrough(part, sketchFeature, thicknessMm) is not Feature cut)
        {
            error = $"SOLIDWORKS could not cut the slots. The sketch was kept (\"{name} sketch\") so you can cut it by hand.";
            return null;
        }

        TryRename(cut, name);
        return cut;
    }

    /// <summary>Cut-Extrude of the sketch through the bar: Up To Next, else blind by the bar thickness (either direction).</summary>
    private static Feature? CutThrough(ModelDoc2 part, Feature sketchFeature, double thicknessMm)
    {
        // Dir reverses the cut direction if SOLIDWORKS picks the side away from the material.
        var depth = (thicknessMm + 0.02) / 1000d;
        (int EndCondition, bool Reverse)[] attempts =
        [
            ((int)swEndConditions_e.swEndCondUpToNext, false),
            ((int)swEndConditions_e.swEndCondUpToNext, true),
            ((int)swEndConditions_e.swEndCondBlind, false),
            ((int)swEndConditions_e.swEndCondBlind, true),
        ];
        foreach (var (endCondition, reverse) in attempts)
        {
            part.ClearSelection2(true);
            sketchFeature.Select2(false, 0);
            if (part.FeatureManager.FeatureCut4(
                    true, false, reverse,
                    endCondition, (int)swEndConditions_e.swEndCondBlind,
                    depth, 0,
                    false, false, false, false, 0, 0,
                    false, false, false, false,
                    false,          // NormalCut
                    false, true,    // no feature scope: the body the cut reaches
                    false, false, false,
                    (int)swStartConditions_e.swStartSketchPlane, 0, false, false) is Feature cut)
            {
                part.ClearSelection2(true);
                return cut;
            }
        }

        part.ClearSelection2(true);
        return null;
    }

    /// <summary>
    /// Repeats the seed cut with a Linear Pattern along the bar and / or across its height. Each direction is a
    /// straight edge of the bar parallel to it; if the first copy lands on the wrong side of the seed (its hole is
    /// missing where the spacing puts it) that direction is reversed. Returns the pattern, or null with the reason.
    /// </summary>
    private Feature? PatternCut(ModelDoc2 part, Feature seedCut, FaceSlot slot, (double U, double V) seed, out string? note)
    {
        note = null;
        var directions = new List<(Vec3 Direction, int Count, double SpacingMm, double StepU, double StepV, string Name)>();
        if (slot.CountAlong > 1 && Math.Abs(slot.SpacingAlongMm) > 1e-6)
        {
            directions.Add((PartVector(Along), slot.CountAlong, slot.SpacingAlongMm, slot.SpacingAlongMm, 0, "along the bar"));
        }

        if (slot.CountAcross > 1 && Math.Abs(slot.SpacingAcrossMm) > 1e-6)
        {
            directions.Add((PartVector(Height), slot.CountAcross, slot.SpacingAcrossMm, 0, slot.SpacingAcrossMm, "across the height"));
        }

        if (directions.Count == 0)
        {
            note = "its pattern spacing is zero";
            return null;
        }

        foreach (var direction in directions)
        {
            if (FindDirectionEdge(part, direction.Direction) is null)
            {
                note = $"no straight edge of the bar runs {direction.Name} to give the pattern its direction";
                return null;
            }
        }

        Feature? Create(bool flip1, bool flip2)
        {
            part.ClearSelection2(true);
            var selectionManager = (SelectionMgr)part.SelectionManager;
            for (var i = 0; i < directions.Count; i++)
            {
                // Found again each time: edges change when the model rebuilds.
                var data = selectionManager.CreateSelectData();
                data.Mark = i + 1; // direction 1 / direction 2
                if (FindDirectionEdge(part, directions[i].Direction) is not Edge edge || !((Entity)edge).Select4(true, data))
                {
                    part.ClearSelection2(true);
                    return null;
                }
            }

            if (!seedCut.Select2(true, 4)) // the feature to pattern
            {
                part.ClearSelection2(true);
                return null;
            }

            var first = directions[0];
            var second = directions.Count > 1 ? directions[1] : first;
            var pattern = part.FeatureManager.FeatureLinearPattern5(
                first.Count, Math.Abs(first.SpacingMm) / 1000d,
                directions.Count > 1 ? second.Count : 1, Math.Abs(second.SpacingMm) / 1000d,
                flip1, flip2, "NULL", "NULL",
                false, false,                    // solve every instance; no varying sketch
                false, false, false, false,      // no offsets; not controlled by number (spacing and instances)
                false, false, false, false, 0, 0,
                false, false) as Feature;
            part.ClearSelection2(true);
            return pattern ?? CreateFromDefinition(flip1, flip2);
        }

        // The same pattern made the other way SOLIDWORKS offers: a feature definition with its directions set.
        Feature? CreateFromDefinition(bool flip1, bool flip2)
        {
            try
            {
                part.ClearSelection2(true);
                if (part.FeatureManager.CreateDefinition((int)swFeatureNameID_e.swFmLPattern) is not LinearPatternFeatureData data
                    || FindDirectionEdge(part, directions[0].Direction) is not Edge edge1)
                {
                    return null;
                }

                data.D1Axis = edge1;
                data.D1EndCondition = (int)swPatternEndCondition_e.swPatternEndCondition_SpacingAndInstances;
                data.D1TotalInstances = directions[0].Count;
                data.D1Spacing = Math.Abs(directions[0].SpacingMm) / 1000d;
                data.D1ReverseDirection = flip1;
                if (directions.Count > 1)
                {
                    if (FindDirectionEdge(part, directions[1].Direction) is not Edge edge2)
                    {
                        return null;
                    }

                    data.D2Axis = edge2;
                    data.D2EndCondition = (int)swPatternEndCondition_e.swPatternEndCondition_SpacingAndInstances;
                    data.D2TotalInstances = directions[1].Count;
                    data.D2Spacing = Math.Abs(directions[1].SpacingMm) / 1000d;
                    data.D2ReverseDirection = flip2;
                }

                data.PatternFeatureArray = new object[] { seedCut };
                data.GeometryPattern = false;
                return part.FeatureManager.CreateFeature(data) as Feature;
            }
            catch (Exception exception) when (exception is COMException or InvalidCastException or ArgumentException)
            {
                return null;
            }
            finally
            {
                part.ClearSelection2(true);
            }
        }

        bool Wrong(int i) => i < directions.Count && PointsWrongWay(part, seed, directions[i].StepU, directions[i].StepV);

        // Every way round until one makes the copies on the side the spacing puts them; SOLIDWORKS may also refuse
        // copies that run off the bar the wrong way. A pattern that may be the wrong way round is still kept.
        var tries = directions.Count == 1
            ? new[] { (false, false), (true, false) }
            : new[] { (false, false), (true, false), (false, true), (true, true) };
        (bool, bool)? madeWith = null; // the first way round SOLIDWORKS made, if none comes out clearly right
        foreach (var (flip1, flip2) in tries)
        {
            if (Create(flip1, flip2) is not Feature attempt)
            {
                continue;
            }

            var wrong1 = Wrong(0);
            var wrong2 = Wrong(1);
            if ((!wrong1 && !wrong2) || (ReverseDirections(part, attempt, wrong1, wrong2) && !Wrong(0) && !Wrong(1)))
            {
                return attempt;
            }

            madeWith ??= (flip1, flip2);
            if (!DeleteFeature(part, attempt)) // the next try starts clean; if it will not go, keep this one
            {
                note = "its pattern may run the wrong way: check the pattern direction in SOLIDWORKS";
                return attempt;
            }
        }

        if (madeWith is (bool first1, bool first2) && Create(first1, first2) is Feature fallback)
        {
            note = "its pattern may run the wrong way: check the pattern direction in SOLIDWORKS";
            return fallback;
        }

        note = "SOLIDWORKS could not create the linear pattern";
        return null;
    }

    /// <summary>
    /// True when the pattern's first copy in a direction went to the opposite side of the seed: material where
    /// the spacing puts it, a hole on the mirrored side.
    /// </summary>
    private bool PointsWrongWay(ModelDoc2 part, (double U, double V) seed, double stepU, double stepV) =>
        MaterialAt(part, ToPart(seed.U + stepU, seed.V + stepV)) && !MaterialAt(part, ToPart(seed.U - stepU, seed.V - stepV));

    /// <summary>Flips the pattern's direction(s) in place. False if SOLIDWORKS would not change it.</summary>
    private static bool ReverseDirections(ModelDoc2 part, Feature pattern, bool first, bool second)
    {
        if (pattern.GetDefinition() is not LinearPatternFeatureData data || !data.AccessSelections(part, null))
        {
            return false;
        }

        if (first)
        {
            data.D1ReverseDirection = !data.D1ReverseDirection;
        }

        if (second)
        {
            data.D2ReverseDirection = !data.D2ReverseDirection;
        }

        if (pattern.ModifyDefinition(data, part, null))
        {
            return true;
        }

        data.ReleaseSelectionAccess();
        return false;
    }

    private static bool DeleteFeature(ModelDoc2 part, Feature feature)
    {
        part.ClearSelection2(true);
        var deleted = feature.Select2(false, 0) && part.Extension.DeleteSelection2(0);
        part.ClearSelection2(true);
        return deleted;
    }

    /// <summary>The longest straight edge of the part parallel to the direction (part space), or null.</summary>
    private static Edge? FindDirectionEdge(ModelDoc2 part, Vec3 direction)
    {
        Edge? best = null;
        var bestLength = 0d;
        foreach (var body in SolidBodies(part))
        {
            foreach (var edge in ((body.GetEdges() as object[]) ?? []).OfType<Edge>())
            {
                if (edge.GetCurve() is not Curve curve || !curve.IsLine()
                    || edge.GetStartVertex() is not Vertex start || edge.GetEndVertex() is not Vertex end
                    || ComValues.ToVec3(start.GetPoint()) is not Vec3 a || ComValues.ToVec3(end.GetPoint()) is not Vec3 b)
                {
                    continue;
                }

                var span = b - a;
                if (span.Length > bestLength && Math.Abs(span.Normalized().Dot(direction)) > 0.9999)
                {
                    best = edge;
                    bestLength = span.Length;
                }
            }
        }

        return best;
    }

    /// <summary>The part's flat face in the selected face's plane nearest the point (part space), or null.</summary>
    private Face2? FindPartFace(ModelDoc2 part, Vec3 point)
    {
        Face2? best = null;
        var bestDistance = double.MaxValue;
        foreach (var (face, closest) in CoplanarFaces(part, point))
        {
            var distance = (closest - point).Length;
            if (distance < bestDistance)
            {
                best = face;
                bestDistance = distance;
            }
        }

        return best;
    }

    /// <summary>True when the point (part space, in the face's plane) is on material, not in a hole or off the face.</summary>
    private bool MaterialAt(ModelDoc2 part, Vec3 point) => CoplanarFaces(part, point).Any(face => (face.Closest - point).Length < 1e-6);

    /// <summary>The part's flat faces lying in the selected face's plane (the point is on that plane), with each one's point nearest it.</summary>
    private IEnumerable<(Face2 Face, Vec3 Closest)> CoplanarFaces(ModelDoc2 part, Vec3 point)
    {
        foreach (var face in SolidBodies(part).SelectMany(body => ((body.GetFaces() as object[]) ?? []).OfType<Face2>()))
        {
            if (ComValues.ToVec3(face.Normal) is not Vec3 normal || normal.Length < 1e-9
                || normal.Normalized().Dot(_partNormal) < 0.9999
                || face.GetSurface() is not Surface surface || !surface.IsPlane())
            {
                continue;
            }

            if (ComValues.ToVec3(face.GetClosestPointOn(point.X, point.Y, point.Z)) is Vec3 closest
                && Math.Abs((closest - point).Dot(_partNormal)) < 1e-6)
            {
                yield return (face, closest);
            }
        }
    }

    private static IEnumerable<Body2> SolidBodies(ModelDoc2 part) => part is PartDoc partDoc
        ? ((partDoc.GetBodies2((int)swBodyType_e.swSolidBody, false) as object[]) ?? []).OfType<Body2>()
        : [];

    /// <summary>The first free feature name: "{name}", "{name} sketch" and "{name} pattern" all unused.</summary>
    private static string FreeName(ModelDoc2 part, Func<int, string> format)
    {
        bool Used(string name) => part is PartDoc partDoc && partDoc.FeatureByName(name) is not null;
        for (var n = 1; n < 1000; n++)
        {
            var name = format(n);
            if (!Used(name) && !Used($"{name} sketch") && !Used($"{name} pattern"))
            {
                return name;
            }
        }

        return format(1000);
    }

    private static void TryRename(Feature feature, string name)
    {
        try
        {
            feature.Name = name;
        }
        catch (COMException)
        {
            // Keeps the name SOLIDWORKS gave it.
        }
    }

    private Vec3 ToPart(double uMm, double vMm) => TransformPoint(_math, _toPart, ToModel(uMm, vMm));

    /// <summary>Face position (u, v in mm) of a point in part space.</summary>
    private (double U, double V) FaceOfPart(Vec3 partPoint) => ToFace(TransformPoint(_math, _toModel, partPoint));

    private Vec3 PartVector(Vec3 modelVector) => TransformVector(_math, _toPart, modelVector).Normalized();

    private static Vec3 TransformPoint(MathUtility math, MathTransform? transform, Vec3 point)
    {
        if (transform is null)
        {
            return point;
        }

        var mathPoint = (MathPoint)math.CreatePoint(point.ToArray());
        return ComValues.ToVec3(((MathPoint)mathPoint.MultiplyTransform(transform)).ArrayData) ?? point;
    }

    private static Vec3 TransformVector(MathUtility math, MathTransform? transform, Vec3 vector)
    {
        if (transform is null)
        {
            return vector;
        }

        var mathVector = (MathVector)math.CreateVector(vector.ToArray());
        return ComValues.ToVec3(((MathVector)mathVector.MultiplyTransform(transform)).ArrayData) ?? vector;
    }
}
