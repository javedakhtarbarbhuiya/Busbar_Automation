namespace BusbarCursorTrackingSample.Services;

/// <summary>Repeats a slot placed on one busbar face on another one, at the same distances from the same references.</summary>
internal static class SlotCopy
{
    /// <summary>
    /// The slot on the other face, or null with the reason when that face has nothing to measure it from.
    /// <paramref name="alongSign"/> and <paramref name="acrossSign"/> are −1 when the other face's ALONG / ACROSS arrow
    /// points the opposite way, so that start, end, lower and upper mean the same side in space on both.
    /// With Auto each face is measured from its own bend, also when that is at its other end; the copies of a pattern
    /// then run the same way relative to the bend.
    /// </summary>
    public static FaceSlot? To(FaceSlot slot, FaceReferences from, FaceReferences to, int alongSign, int acrossSign, out string? problem)
    {
        problem = null;
        var (u, alongDirection, measureAlong) = (slot.U * alongSign, alongSign, slot.MeasureAlong);
        if (from.AlongDatum(slot.MeasureAlong) is { } end)
        {
            var target = end.Side * alongSign < 0 ? to.Start : to.End;
            if (slot.MeasureAlong == SlotAlongDatum.Auto && target?.AtBend != end.AtBend)
            {
                target = to.AlongDatum(SlotAlongDatum.Auto);
            }

            if (target is null)
            {
                problem = "it has no straight end to measure from";
                return null;
            }

            if (target.AtBend != end.AtBend)
            {
                problem = end.AtBend ? "it has no bend at that end to measure from" : "that end is at a bend, not a bar end";
                return null;
            }

            u = target.CornerU - target.Side * (end.CornerU - slot.U) * end.Side;
            alongDirection = target.Side * end.Side;
            measureAlong = target.Side < 0 ? SlotAlongDatum.Start : SlotAlongDatum.End;
        }

        var (v, measureAcross) = (slot.V * acrossSign, slot.MeasureAcross);
        if (from.AcrossDatum(slot.MeasureAcross) is { } datum)
        {
            measureAcross = acrossSign > 0 ? datum.Datum : datum.Datum switch
            {
                SlotAcrossDatum.LowerEdge => SlotAcrossDatum.UpperEdge,
                SlotAcrossDatum.UpperEdge => SlotAcrossDatum.LowerEdge,
                _ => SlotAcrossDatum.CentreLine,
            };
            if (to.AcrossV(measureAcross) is double targetV)
            {
                v = targetV + acrossSign * (slot.V - datum.V);
            }
            else if (!slot.CentreOnHeight)
            {
                problem = $"it has no {(measureAcross == SlotAcrossDatum.CentreLine ? "centre line" : "straight long edge there")} to measure from";
                return null;
            }
        }

        return slot with
        {
            U = u,
            V = slot.CentreOnHeight ? 0 : v,
            SpacingAlongMm = slot.SpacingAlongMm * alongDirection,
            SpacingAcrossMm = slot.SpacingAcrossMm * acrossSign,
            MeasureAlong = measureAlong,
            MeasureAcross = measureAcross,
            Warning = null,
        };
    }
}
