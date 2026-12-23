using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace BusbarCursorTrackingSample.Services;

/// <summary>What became of a sketch relation.</summary>
internal enum RelationOutcome
{
    /// <summary>It was added.</summary>
    Added,

    /// <summary>What it asks for is already held: it would over-define the sketch, so it was taken back.</summary>
    Redundant,

    /// <summary>SOLIDWORKS refused it, or one of its entities was missing.</summary>
    Failed,
}

/// <summary>An entity picked by its SOLIDWORKS name, such as the part origin's point ("Point1@Origin", EXTSKETCHPOINT).</summary>
internal sealed record NamedEntity(string Name, string Type);

/// <summary>
/// Relations and dimensions for the open sketch, and whether SOLIDWORKS sees it fully defined. Used for the busbar
/// route sketch and the slot sketches. Entities are sketch points and segments, model edges, or
/// <see cref="NamedEntity"/>s.
/// </summary>
internal sealed class SketchConstraints(ModelDoc2 part, Sketch sketch)
{
    /// <summary>
    /// Runs <paramref name="action"/> with dimensions added quietly: SOLIDWORKS does not ask for each value, and a
    /// dimension that would over-define a sketch becomes a driven (reference) one instead of a question. The
    /// user's settings come back afterwards.
    /// </summary>
    public static T Quietly<T>(ISldWorks application, Func<T> action)
    {
        (swUserPreferenceToggle_e Toggle, bool Value)[] toggles =
        [
            (swUserPreferenceToggle_e.swInputDimValOnCreate, false),
            (swUserPreferenceToggle_e.swSketchOverdefiningDimsPromptToSetState, false),
            (swUserPreferenceToggle_e.swSketchOverdefiningDimsSetDrivenByDefault, true),
        ];
        var saved = toggles.Select(setting => application.GetUserPreferenceToggle((int)setting.Toggle)).ToArray();
        foreach (var (toggle, value) in toggles)
        {
            application.SetUserPreferenceToggle((int)toggle, value);
        }

        try
        {
            return action();
        }
        finally
        {
            for (var i = 0; i < toggles.Length; i++)
            {
                application.SetUserPreferenceToggle((int)toggles[i].Toggle, saved[i]);
            }
        }
    }

    public swConstrainedStatus_e Status() => (swConstrainedStatus_e)sketch.GetConstrainedStatus();

    /// <summary>
    /// Closes whatever is still free with SOLIDWORKS Fully Define Sketch (dimensions from the datums, or from the
    /// sketch origin), then returns null when SOLIDWORKS reports the sketch fully defined, otherwise what it is
    /// ("under defined" …). Horizontal dimensions are measured from a vertical datum, vertical ones from a
    /// horizontal datum.
    /// </summary>
    public string? Finish(object? horizontalDatum = null, object? verticalDatum = null)
    {
        var status = Status();
        if (status == swConstrainedStatus_e.swUnderConstrained)
        {
            FullyDefineRest(horizontalDatum, verticalDatum);
            status = Status();
            if (status == swConstrainedStatus_e.swUnderConstrained && (horizontalDatum is not null || verticalDatum is not null))
            {
                FullyDefineRest(null, null);
                status = Status();
            }
        }

        return status switch
        {
            swConstrainedStatus_e.swFullyConstrained => null,
            swConstrainedStatus_e.swUnderConstrained => "under defined",
            swConstrainedStatus_e.swOverConstrained => "over defined",
            swConstrainedStatus_e.swAutosolveOff => "not checked (Automatic Solve is off in SOLIDWORKS)",
            _ => "not fully defined",
        };
    }

    /// <summary>
    /// Adds a sketch relation between the entities. A relation that would over-define the sketch is taken back
    /// (<see cref="RelationOutcome.Redundant"/>).
    /// </summary>
    public RelationOutcome Relate(swConstraintType_e type, params object?[] entities)
    {
        if (entities.Any(entity => entity is null))
        {
            return RelationOutcome.Failed;
        }

        var relations = sketch.RelationManager;
        var wasOverDefined = Status() == swConstrainedStatus_e.swOverConstrained;
        var count = relations.GetRelationsCount((int)swSketchRelationFilterType_e.swAll);
        SketchRelation? added = null;
        if (!entities.Any(entity => entity is NamedEntity))
        {
            try
            {
                added = relations.AddRelation(entities, (int)type);
            }
            catch (Exception exception) when (IsInteropError(exception))
            {
                // Added below by selection instead.
            }
        }

        if (added is null)
        {
            // As the Add Relations command does it: select the entities, then add the relation.
            if (SelectAll(entities.OfType<object>()))
            {
                part.SketchAddConstraints(RelationId(type));
            }

            part.ClearSelection2(true);
            if (relations.GetRelationsCount((int)swSketchRelationFilterType_e.swAll) <= count)
            {
                return RelationOutcome.Failed;
            }
        }

        if (wasOverDefined || Status() != swConstrainedStatus_e.swOverConstrained)
        {
            return RelationOutcome.Added;
        }

        // It conflicts with what already defines the sketch: take it back.
        if (added is not null)
        {
            relations.DeleteRelation(added);
        }
        else
        {
            part.EditUndo2(1);
        }

        return RelationOutcome.Redundant;
    }

    /// <summary>Merges two points into one (a shared corner, or a point on the origin).</summary>
    public void Merge(object? first, object? second)
    {
        if (first is not null && second is not null && SelectAll([first, second]))
        {
            part.SketchAddConstraints("sgMERGEPOINTS");
        }

        part.ClearSelection2(true);
    }

    /// <summary>
    /// A dimension of the given type on the entities (if SOLIDWORKS refuses that type: a horizontal / vertical
    /// or smart dimension), its text at the point (model space). Null if none was added.
    /// </summary>
    public DisplayDimension? Dimension(Vec3 textAt, swDimensionType_e type, params object[] entities)
    {
        DisplayDimension? dimension = null;
        var error = 0;
        if (SelectAll(entities))
        {
            dimension = part.Extension.AddSpecificDimension(textAt.X, textAt.Y, textAt.Z, (int)type, ref error) as DisplayDimension;
            if (dimension is null && SelectAll(entities))
            {
                dimension = type switch
                {
                    swDimensionType_e.swHorLinearDimension => part.AddHorizontalDimension2(textAt.X, textAt.Y, textAt.Z),
                    swDimensionType_e.swVertLinearDimension => part.AddVerticalDimension2(textAt.X, textAt.Y, textAt.Z),
                    _ => part.AddDimension2(textAt.X, textAt.Y, textAt.Z),
                } as DisplayDimension;
            }
        }

        part.ClearSelection2(true);
        return dimension;
    }

    public void Delete(SketchSegment segment)
    {
        part.ClearSelection2(true);
        if (segment.Select4(false, null))
        {
            part.EditDelete();
        }

        part.ClearSelection2(true);
    }

    public bool SelectAll(IEnumerable<object> entities)
    {
        part.ClearSelection2(true);
        foreach (var entity in entities)
        {
            var selected = entity switch
            {
                NamedEntity named => part.Extension.SelectByID2(named.Name, named.Type, 0, 0, 0, true, 0, null, 0),
                SketchSegment segment => segment.Select4(true, null),
                SketchPoint point => point.Select4(true, null),
                Entity modelEntity => modelEntity.Select4(true, null), // an edge of the part
                _ => false,
            };
            if (!selected)
            {
                part.ClearSelection2(true);
                return false;
            }
        }

        return true;
    }

    /// <summary>SOLIDWORKS refused the call, or the arguments could not be passed to it.</summary>
    public static bool IsInteropError(Exception exception) => exception is COMException or ArgumentException
        or InvalidCastException or SafeArrayTypeMismatchException or MarshalDirectiveException;

    /// <summary>SOLIDWORKS Fully Define Sketch: all relation types, baseline dimensions from the datums.</summary>
    private void FullyDefineRest(object? horizontalDatum, object? verticalDatum)
    {
        var allRelations = Enum.GetValues<swSketchFullyDefineRelationType_e>().Aggregate(0, (mask, relation) => mask | (int)relation);
        try
        {
            part.ClearSelection2(true);
            part.SketchManager.FullyDefineSketch(true, true, allRelations, true,
                (int)swAutodimScheme_e.swAutodimSchemeBaseline, horizontalDatum,
                (int)swAutodimScheme_e.swAutodimSchemeBaseline, verticalDatum,
                (int)swAutodimHorizontalPlacement_e.swAutodimHorizontalPlacementAbove,
                (int)swAutodimVerticalPlacement_e.swAutodimVerticalPlacementRight);
        }
        catch (Exception exception) when (IsInteropError(exception))
        {
            // Left as it is: the caller reports the sketch as not fully defined.
        }
        finally
        {
            part.ClearSelection2(true);
        }
    }

    /// <summary>The Add Relations id of a relation type: sgPARALLEL, sgHORIZONTAL2D, sgHORIZPOINTS2D …</summary>
    private static string RelationId(swConstraintType_e type)
    {
        var name = type.ToString()["swConstraintType_".Length..];
        return "sg" + name + (name is "HORIZONTAL" or "VERTICAL" or "HORIZPOINTS" or "VERTPOINTS" ? "2D" : "");
    }
}
