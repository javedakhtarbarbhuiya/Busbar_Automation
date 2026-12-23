using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.Windows.Forms;
using BusbarCursorTrackingSample.Services;

namespace BusbarCursorTrackingSample;

/// <summary>
/// Click-through, always-on-top window over the SOLIDWORKS graphics view that draws the route.
/// Drawing is not anti-aliased: with a colour-key transparent window, blended edge pixels
/// would show as a coloured fringe.
/// </summary>
internal sealed class SolidWorksOverlayForm : Form
{
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExLayered = 0x00080000;
    private const int WsExNoActivate = 0x08000000;

    private static readonly Color KeyColor = Color.FromArgb(255, 0, 255);
    private static readonly Color RouteColor = Color.FromArgb(255, 230, 150, 20);
    private static readonly Color StartColor = Color.FromArgb(255, 30, 170, 90);
    private static readonly Color CursorColor = Color.FromArgb(255, 30, 140, 230);
    private static readonly Color LabelBack = Color.FromArgb(255, 32, 40, 52);

    private ModelRouteFrame? _frame;

    public SolidWorksOverlayForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = KeyColor;
        TransparencyKey = KeyColor;
        TopMost = true;
        DoubleBuffered = true;
        AutoScaleMode = AutoScaleMode.None;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= WsExLayered | WsExTransparent | WsExToolWindow | WsExNoActivate;
            return parameters;
        }
    }

    public void SetOverlay(ModelRouteFrame frame)
    {
        if (IsDisposed)
        {
            return;
        }

        _frame = frame;
        var bounds = frame.ViewBounds;
        if (!frame.ShowOverlay || bounds.Width <= 0 || bounds.Height <= 0)
        {
            if (Visible)
            {
                Hide();
            }
            return;
        }

        if (Bounds != bounds)
        {
            Bounds = bounds;
        }

        if (!Visible)
        {
            Show();
        }

        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (_frame is not ModelRouteFrame frame)
        {
            return;
        }

        var graphics = e.Graphics;
        graphics.SmoothingMode = SmoothingMode.None;
        graphics.TextRenderingHint = TextRenderingHint.SingleBitPerPixelGridFit;

        using var routePen = new Pen(RouteColor, 4f);
        using var livePen = new Pen(RouteColor, 3f) { DashStyle = DashStyle.Dash };
        using var pointBrush = new SolidBrush(RouteColor);
        using var startBrush = new SolidBrush(StartColor);
        using var cursorPen = new Pen(CursorColor, 2f);
        using var labelBackBrush = new SolidBrush(LabelBack);
        using var labelTextBrush = new SolidBrush(Color.White);
        using var labelFont = new Font("Segoe UI", 9f, FontStyle.Bold);

        var points = frame.Points.Select(Map).ToArray();

        DrawReferences(graphics, frame.References, labelFont, labelBackBrush, labelTextBrush);

        // Badge in the corner whenever clicks do NOT place points.
        if (!frame.References.PlacingPoints)
        {
            var badge = frame.PlacingSlots ? "SLOT MODE - click on the outlined face to add a slot (Num / or Esc = done)"
                : frame.References.PickingReferences ? "REFERENCE MODE - points off (select, Num Enter = ADD, Num + = done)"
                : frame.PickingPlane ? "SELECTING PLANE - points off (Num 7 to confirm)"
                : frame.EditMode ? "EDIT MODE - drag the blue points (Num * = done editing)"
                : "POINTS OFF - clicks only select (Num * to turn on)";
            using var badgeBack = new SolidBrush(Color.FromArgb(255, 150, 40, 40));
            DrawLabel(graphics, badge, 12, 12, labelFont, badgeBack, labelTextBrush);
        }

        // Straight mode: long dotted crosshairs along the plane's horizontal/vertical, edge to edge.
        using (var guidePen = new Pen(Color.FromArgb(255, 60, 120, 200), 1f) { DashStyle = DashStyle.Dot })
        {
            var reach = (ClientSize.Width + ClientSize.Height) * 2f;
            foreach (var guide in frame.GuideLines)
            {
                if (guide.Length < 2)
                {
                    continue;
                }

                var a = Map(guide[0]);
                var b = Map(guide[1]);
                var dx = b.X - a.X;
                var dy = b.Y - a.Y;
                var length = MathF.Sqrt(dx * dx + dy * dy);
                if (length < 1e-3f)
                {
                    continue; // axis points straight at the viewer
                }

                dx /= length;
                dy /= length;
                graphics.DrawLine(guidePen, a.X - dx * reach, a.Y - dy * reach, a.X + dx * reach, a.Y + dy * reach);
            }
        }

        // Busbar side preview: the bar's other face (thickness side) and the width direction.
        using (var edgePen = new Pen(Color.FromArgb(255, 200, 110, 10), 2f) { DashStyle = DashStyle.Dot })
        {
            foreach (var edge in frame.ThicknessEdges)
            {
                if (edge.Length >= 2)
                {
                    graphics.DrawLines(edgePen, edge.Select(Map).ToArray());
                }
            }
        }

        using (var arrowPen = new Pen(Color.FromArgb(255, 0, 170, 200), 3f) { CustomEndCap = new AdjustableArrowCap(5, 6) })
        {
            foreach (var arrow in frame.WidthArrows)
            {
                if (arrow.Length < 2)
                {
                    continue;
                }

                var from = Map(arrow[0]);
                var to = Map(arrow[1]);
                if (Math.Abs(to.X - from.X) + Math.Abs(to.Y - from.Y) >= 6)
                {
                    graphics.DrawLine(arrowPen, from, to);
                    DrawLabel(graphics, "W", to.X + 6, to.Y - 8, labelFont, labelBackBrush, labelTextBrush);
                }
            }
        }

        // Other (stored) profiles: thinner, muted, with their name at the start.
        if (frame.OtherProfiles is { Length: > 0 } others)
        {
            using var otherPen = new Pen(Color.FromArgb(255, 170, 120, 70), 2.5f);
            using var otherBack = new SolidBrush(Color.FromArgb(255, 110, 80, 50));
            foreach (var other in others)
            {
                var otherPoints = other.Points.Select(Map).ToArray();
                for (var i = 1; i < otherPoints.Length; i++)
                {
                    graphics.DrawLine(otherPen, otherPoints[i - 1], otherPoints[i]);
                }

                if (otherPoints.Length > 0)
                {
                    DrawLabel(graphics, other.Name, otherPoints[0].X + 8, otherPoints[0].Y - 22, labelFont, otherBack, labelTextBrush);
                }
            }
        }

        for (var i = 1; i < points.Length; i++)
        {
            graphics.DrawLine(routePen, points[i - 1], points[i]);
        }

        PointF? live = frame.LivePoint is PointF livePoint ? Map(livePoint) : null;
        if (frame.Drawing && points.Length > 0 && live is PointF liveMapped)
        {
            graphics.DrawLine(livePen, points[^1], liveMapped);
        }

        for (var i = 1; i < points.Length; i++)
        {
            graphics.FillRectangle(pointBrush, points[i].X - 4, points[i].Y - 4, 8, 8);
        }

        if (frame.EditMode)
        {
            // Drag handles: press on a point (left or right button) and drag it in the view.
            using var handlePen = new Pen(Color.FromArgb(255, 0, 170, 255), 2f);
            foreach (var point in points)
            {
                graphics.DrawEllipse(handlePen, point.X - 9, point.Y - 9, 18, 18);
            }
        }

        DrawSlots(graphics, frame, labelFont, labelTextBrush);

        if (points.Length > 0)
        {
            graphics.FillRectangle(startBrush, points[0].X - 6, points[0].Y - 6, 12, 12);
            DrawLabel(graphics, "START", points[0].X + 10, points[0].Y + 6, labelFont, labelBackBrush, labelTextBrush);
        }

        for (var i = 1; i < points.Length && i - 1 < frame.Segments.Length; i++)
        {
            var middle = new PointF((points[i - 1].X + points[i].X) / 2, (points[i - 1].Y + points[i].Y) / 2);
            DrawLabel(graphics, (frame.ShowSegmentNames ? $"{SegmentName(i - 1)} = " : "") + FormatLength(frame.Segments[i - 1].LengthMm), middle.X + 8, middle.Y - 10,
                labelFont, labelBackBrush, labelTextBrush);
        }

        // Overall horizontal / vertical extents of the route.
        if (frame.ShowOverallDimensions && frame.Dimensions is { Length: > 0 } dimensions)
        {
            var dimensionColor = Color.FromArgb(255, 0, 140, 200);
            using var extensionPen = new Pen(dimensionColor, 1f) { DashStyle = DashStyle.Dash };
            using var dimensionPen = new Pen(dimensionColor, 1.5f);
            dimensionPen.CustomStartCap = new AdjustableArrowCap(4, 6);
            dimensionPen.CustomEndCap = new AdjustableArrowCap(4, 6);
            using var dimensionBack = new SolidBrush(dimensionColor);
            foreach (var dimension in dimensions)
            {
                var start = Map(dimension.Start);
                var end = Map(dimension.End);
                graphics.DrawLine(extensionPen, Map(dimension.StartAnchor), start);
                graphics.DrawLine(extensionPen, Map(dimension.EndAnchor), end);
                if (Math.Abs(end.X - start.X) + Math.Abs(end.Y - start.Y) > 4)
                {
                    graphics.DrawLine(dimensionPen, start, end);
                }

                var text = $"{(dimension.Axis == "H" ? "Overall H" : "Overall V")} {FormatLength(dimension.LengthMm)}";
                var size = graphics.MeasureString(text, labelFont);
                DrawLabel(graphics, text, (start.X + end.X) / 2 - size.Width / 2, (start.Y + end.Y) / 2 - size.Height / 2,
                    labelFont, dimensionBack, labelTextBrush);
            }
        }

        if (frame.Drawing && frame.CursorPoint is PointF cursorPoint)
        {
            var cursor = Map(cursorPoint);
            graphics.DrawLine(cursorPen, cursor.X - 9, cursor.Y, cursor.X + 9, cursor.Y);
            graphics.DrawLine(cursorPen, cursor.X, cursor.Y - 9, cursor.X, cursor.Y + 9);

            var mode = frame.SegmentMode switch { "straight" => "STRAIGHT  ", "angle" => "ANGLE  ", _ => "" };
            if (frame.LiveLengthMm is double length && frame.AngleDegrees is double angle)
            {
                DrawLabel(graphics, (frame.ShowSegmentNames ? $"{SegmentName(frame.Segments.Length)} = " : "") + $"{mode}{FormatLength(length)}  @ {angle.ToString("0.#", CultureInfo.InvariantCulture)}°",
                    cursor.X + 14, cursor.Y + 12, labelFont, labelBackBrush, labelTextBrush);
            }
            else if (mode.Length > 0)
            {
                DrawLabel(graphics, mode.Trim(), cursor.X + 14, cursor.Y + 12, labelFont, labelBackBrush, labelTextBrush);
            }
        }
    }

    /// <summary>Show lengths in inches (true) or millimetres (false).</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool UseInches { get; set; } = true;

    /// <summary>Construction references (magenta) and the active snap (green marker, dotted tracking lines).</summary>
    private void DrawReferences(Graphics graphics, ReferenceOverlay references, Font font, Brush back, Brush fore)
    {
        var colour = Color.FromArgb(255, 190, 30, 160);
        using var linePen = new Pen(colour, 1.5f);
        using var axisPen = new Pen(colour, 1f) { DashStyle = DashStyle.DashDot };
        using var pointPen = new Pen(colour, 1.5f);

        foreach (var line in references.Lines)
        {
            if (line.Length == 2)
            {
                graphics.DrawLine(linePen, Map(line[0]), Map(line[1]));
            }
        }

        var reach = (ClientSize.Width + ClientSize.Height) * 2f;
        foreach (var axis in references.Axes)
        {
            if (axis.Length != 2)
            {
                continue;
            }

            var a = Map(axis[0]);
            var b = Map(axis[1]);
            var dx = b.X - a.X;
            var dy = b.Y - a.Y;
            var length = MathF.Sqrt(dx * dx + dy * dy);
            if (length > 1e-3f)
            {
                dx /= length;
                dy /= length;
                graphics.DrawLine(axisPen, a.X - dx * reach, a.Y - dy * reach, a.X + dx * reach, a.Y + dy * reach);
            }
        }

        foreach (var point in references.Points)
        {
            var p = Map(point);
            graphics.DrawPolygon(pointPen, [new PointF(p.X, p.Y - 5), new PointF(p.X + 5, p.Y), new PointF(p.X, p.Y + 5), new PointF(p.X - 5, p.Y)]);
        }

        // Hole centres (worked out from the hole's edges): a circle with a cross, to put a slot on.
        using (var centrePen = new Pen(Color.FromArgb(230, 55, 210, 125), 1.6f))
        {
            foreach (var centre in references.HoleCentres ?? [])
            {
                var c = Map(centre);
                graphics.DrawEllipse(centrePen, c.X - 6, c.Y - 6, 12, 12);
                graphics.DrawLine(centrePen, c.X - 9, c.Y, c.X + 9, c.Y);
                graphics.DrawLine(centrePen, c.X, c.Y - 9, c.X, c.Y + 9);
            }
        }

        if (references.SnapPoint is PointF snap)
        {
            var s = Map(snap);
            using var trackPen = new Pen(Color.FromArgb(255, 20, 160, 70), 1f) { DashStyle = DashStyle.Dot };
            foreach (var track in references.TrackLines)
            {
                if (track.Length == 2)
                {
                    graphics.DrawLine(trackPen, Map(track[0]), s);
                }
            }

            using var snapPen = new Pen(Color.FromArgb(255, 20, 160, 70), 2f);
            graphics.DrawEllipse(snapPen, s.X - 8, s.Y - 8, 16, 16);
            var label = references.SnapKind switch
            {
                "point" => "ON POINT",
                "line" => "ON LINE",
                "offset" => $"OFFSET {FormatLength(references.SnapOffsetMm)}",
                "track" => "ALIGNED",
                _ => ""
            };
            if (label.Length > 0)
            {
                DrawLabel(graphics, label, s.X + 12, s.Y - 26, font, back, fore);
            }
        }
    }

    /// <summary>
    /// Slots: the chosen face (dashed outline with ALONG / ACROSS arrows, and red lines on what slots are
    /// measured from), each slot's outlines and name (the seed solid, its pattern copies dashed; amber when the
    /// dashboard edits it, red when it does not fit) and, while placing, the slot a click would add with its
    /// distances.
    /// </summary>
    private void DrawSlots(Graphics graphics, ModelRouteFrame frame, Font font, Brush fore)
    {
        var normal = Color.FromArgb(255, 25, 95, 120);
        var selected = Color.FromArgb(255, 217, 138, 43);
        var warning = Color.FromArgb(255, 200, 40, 40);
        if (frame.SlotFace is { } face)
        {
            var faceColour = Color.FromArgb(255, 0, 150, 220);
            using var facePen = new Pen(faceColour, 2f) { DashStyle = DashStyle.Dash };
            foreach (var edge in face.Edges)
            {
                if (edge.Length == 2)
                {
                    graphics.DrawLine(facePen, Map(edge[0]), Map(edge[1]));
                }
            }

            // While placing: the face's centre line (the slot snaps onto it near it), brighter when it does.
            if (frame.PlacingSlots && face.CentreLine.Length == 2)
            {
                using var centrePen = frame.SlotHoverCentred
                    ? new Pen(Color.FromArgb(255, 20, 160, 70), 1.5f) { DashStyle = DashStyle.Dot }
                    : new Pen(Color.FromArgb(160, 0, 150, 220), 1f) { DashStyle = DashStyle.Dot };
                graphics.DrawLine(centrePen, Map(face.CentreLine[0]), Map(face.CentreLine[1]));
            }

            // What the Slots card's slot is measured from: the bend corner (virtual sharp) or bar end, and the
            // centre line or a long edge, as in its SOLIDWORKS sketch.
            var datumColour = Color.FromArgb(255, 230, 40, 40);
            using var datumPen = new Pen(datumColour, 2.5f);
            using var datumDotted = new Pen(datumColour, 2f) { DashStyle = DashStyle.DashDot };
            using var datumBack = new SolidBrush(Color.FromArgb(255, 160, 25, 25));
            foreach (var datum in face.Datums ?? [])
            {
                if (datum.Points.Length != 2)
                {
                    continue;
                }

                var (from, to) = (Map(datum.Points[0]), Map(datum.Points[1]));
                graphics.DrawLine(datum.Dotted ? datumDotted : datumPen, from, to);
                DrawLabel(graphics, datum.Label, to.X + 6, to.Y - 8, font, datumBack, fore);
            }

            using var arrowPen = new Pen(faceColour, 2f) { CustomEndCap = new AdjustableArrowCap(4, 5) };
            using var arrowBack = new SolidBrush(faceColour);
            foreach (var (arrow, label) in new[] { (face.AlongArrow, "ALONG"), (face.AcrossArrow, "ACROSS") })
            {
                if (arrow.Length != 2)
                {
                    continue;
                }

                var from = Map(arrow[0]);
                var to = Map(arrow[1]);
                if (Math.Abs(to.X - from.X) + Math.Abs(to.Y - from.Y) >= 8)
                {
                    graphics.DrawLine(arrowPen, from, to);
                    DrawLabel(graphics, label, to.X + 6, to.Y - 8, font, arrowBack, fore);
                }
            }
        }

        foreach (var slot in frame.Slots ?? [])
        {
            var colour = slot.Warning ? warning : slot.Selected ? selected : normal;
            using var seedPen = new Pen(colour, slot.Selected ? 3f : 2f);
            using var copyPen = new Pen(colour, 1.5f) { DashStyle = DashStyle.Dash };
            using var back = new SolidBrush(colour);
            for (var i = 0; i < slot.Outlines.Length; i++)
            {
                if (slot.Outlines[i].Length >= 3)
                {
                    graphics.DrawPolygon(i == 0 ? seedPen : copyPen, slot.Outlines[i].Select(Map).ToArray());
                }
            }

            var anchor = Map(slot.Anchor);
            var name = slot.Outlines.Length > 1 ? $"{slot.Name} ×{slot.Outlines.Length}" : slot.Name;
            DrawLabel(graphics, slot.Warning ? $"{name} !" : name, anchor.X + 10, anchor.Y + 8, font, back, fore);
        }

        if (frame.PlacingSlots && frame.SlotHover is PointF hover)
        {
            var point = Map(hover);
            var hoverColour = Color.FromArgb(255, 20, 160, 70);
            using var hoverPen = new Pen(hoverColour, 2f);
            using var previewPen = new Pen(hoverColour, 1.5f) { DashStyle = DashStyle.Dash };
            using var hoverBack = new SolidBrush(Color.FromArgb(255, 20, 120, 60));
            foreach (var outline in frame.SlotHoverOutlines ?? [])
            {
                if (outline.Length >= 3)
                {
                    graphics.DrawPolygon(previewPen, outline.Select(Map).ToArray());
                }
            }

            graphics.DrawLine(hoverPen, point.X - 5, point.Y, point.X + 5, point.Y);
            graphics.DrawLine(hoverPen, point.X, point.Y - 5, point.X, point.Y + 5);
            DrawLabel(graphics, frame.SlotHoverLabel ?? (frame.SlotHoverCentred ? "+ SLOT · centred" : "+ SLOT"),
                point.X + 12, point.Y + 10, font, hoverBack, fore);
        }
    }

    private string FormatLength(double millimetres) => UseInches
        ? $"{(millimetres / 25.4).ToString("0.###", CultureInfo.InvariantCulture)} in"
        : $"{millimetres.ToString("0.#", CultureInfo.InvariantCulture)} mm";

    private void DrawLabel(Graphics graphics, string text, float x, float y, Font font, Brush back, Brush fore)
    {
        var size = graphics.MeasureString(text, font);
        // Keep labels inside the view (near the right/bottom edge they flip to the other side).
        if (x + size.Width + 2 > ClientSize.Width)
        {
            x = Math.Max(3, x - size.Width - 28);
        }
        if (y + size.Height + 2 > ClientSize.Height)
        {
            y = Math.Max(1, y - size.Height - 24);
        }
        graphics.FillRectangle(back, x - 3, y - 1, size.Width + 4, size.Height + 1);
        graphics.DrawString(text, font, fore, x, y);
    }

    /// <summary>Segment names from START: A, B, C, … Z, AA, AB, …</summary>
    public static string SegmentName(int index) =>
        (index >= 26 ? SegmentName(index / 26 - 1) : "") + (char)('A' + index % 26);

    private PointF Map(PointF point) => new(point.X * ClientSize.Width, point.Y * ClientSize.Height);
}
