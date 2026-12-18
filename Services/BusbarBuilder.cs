using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace BusbarCursorTrackingSample.Services;

public enum WidthPlacement
{
    /// <summary>The bar width is centred on the drawing plane.</summary>
    Centred,
    /// <summary>The whole width is on the plane's front side (towards the viewer when the plane was chosen).</summary>
    OneSide,
    /// <summary>The whole width is on the plane's back side.</summary>
    OtherSide
}

public enum BusbarMaterial
{
    Copper,
    Aluminium
}

/// <summary>Where the thickness goes relative to the drawn line, looking at the plane from its front.</summary>
public enum ThicknessSide
{
    /// <summary>Thickness on the left of the drawing direction; the line is the right face.</summary>
    Left,
    /// <summary>Thickness on the right of the drawing direction; the line is the left face.</summary>
    Right,
    /// <summary>The line is the centreline of the bar.</summary>
    Centred
}

public sealed class BusbarSettings
{
    /// <summary>Allowed bar widths (heights): 3 to 5 in, in 1/2 in steps.</summary>
    public static readonly double[] AllowedWidthsMm = [76.2, 88.9, 101.6, 114.3, 127.0];

    private double _widthMm = AllowedWidthsMm[0];

    /// <summary>
    /// Bar width (height) = Base Flange depth, measured across the drawing plane. Only the
    /// <see cref="AllowedWidthsMm"/> sizes are accepted; anything else snaps to the nearest one. Default 3 in.
    /// </summary>
    public double WidthMm
    {
        get => _widthMm;
        set => _widthMm = AllowedWidthsMm.MinBy(allowed => Math.Abs(allowed - value));
    }

    /// <summary>Bar thickness = sheet-metal thickness, lying in the drawing plane. Fixed at 1/4 in.</summary>
    public double ThicknessMm => 6.35;

    /// <summary>Inside bend radius of every bend (must be greater than zero for sheet metal). Default 1/4 in.</summary>
    public double InnerBendRadiusMm { get; set; } = 6.35;

    /// <summary>K-factor used for the flat pattern (bend allowance).</summary>
    public double KFactor { get; set; } = 0.5;

    /// <summary>
    /// True while the active SOLIDWORKS document is an assembly. The sides used for placing a busbar in an
    /// assembly (aligned with the route / 3D sketch there) are kept apart from the ones used when designing
    /// in a part, so neither has to be changed by hand when switching between the two.
    /// </summary>
    public bool InAssembly { get; set; }

    public WidthPlacement PartWidthPlacement { get; set; } = WidthPlacement.Centred;
    public ThicknessSide PartThicknessSide { get; set; } = ThicknessSide.Left;

    /// <summary>Assembly default: the drawn route is one long edge of the bar (whole width on the back side).</summary>
    public WidthPlacement AssemblyWidthPlacement { get; set; } = WidthPlacement.OtherSide;
    public ThicknessSide AssemblyThicknessSide { get; set; } = ThicknessSide.Right;

    /// <summary>Width placement for the active document type (part or assembly).</summary>
    public WidthPlacement WidthPlacement
    {
        get => InAssembly ? AssemblyWidthPlacement : PartWidthPlacement;
        set
        {
            if (InAssembly) AssemblyWidthPlacement = value;
            else PartWidthPlacement = value;
        }
    }

    /// <summary>Thickness side for the active document type (part or assembly).</summary>
    public ThicknessSide ThicknessSide
    {
        get => InAssembly ? AssemblyThicknessSide : PartThicknessSide;
        set
        {
            if (InAssembly) AssemblyThicknessSide = value;
            else PartThicknessSide = value;
        }
    }

    private static readonly string PlacementFile = Path.Combine(
        System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
        "BusbarCursorTrackingSample", "placement.txt");

    /// <summary>Remembers the part and assembly sides between runs (one "name=value" per line).</summary>
    public void SavePlacement()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PlacementFile)!);
            File.WriteAllLines(PlacementFile,
            [
                $"PartWidthPlacement={PartWidthPlacement}",
                $"PartThicknessSide={PartThicknessSide}",
                $"AssemblyWidthPlacement={AssemblyWidthPlacement}",
                $"AssemblyThicknessSide={AssemblyThicknessSide}",
            ]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not remembered this time; the current values still apply.
        }
    }

    public void LoadPlacement()
    {
        try
        {
            if (!File.Exists(PlacementFile))
            {
                return;
            }

            foreach (var line in File.ReadAllLines(PlacementFile))
            {
                var parts = line.Split('=', 2);
                if (parts.Length != 2) continue;
                switch (parts[0])
                {
                    case nameof(PartWidthPlacement) when Enum.TryParse<WidthPlacement>(parts[1], out var w): PartWidthPlacement = w; break;
                    case nameof(PartThicknessSide) when Enum.TryParse<ThicknessSide>(parts[1], out var t): PartThicknessSide = t; break;
                    case nameof(AssemblyWidthPlacement) when Enum.TryParse<WidthPlacement>(parts[1], out var aw): AssemblyWidthPlacement = aw; break;
                    case nameof(AssemblyThicknessSide) when Enum.TryParse<ThicknessSide>(parts[1], out var at): AssemblyThicknessSide = at; break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public BusbarMaterial Material { get; set; } = BusbarMaterial.Copper;

    public void CycleThicknessSide() =>
        ThicknessSide = ThicknessSide switch
        {
            ThicknessSide.Left => ThicknessSide.Right,
            ThicknessSide.Right => ThicknessSide.Centred,
            _ => ThicknessSide.Left,
        };

    public void CycleWidthPlacement() =>
        WidthPlacement = WidthPlacement switch
        {
            WidthPlacement.Centred => WidthPlacement.OneSide,
            WidthPlacement.OneSide => WidthPlacement.OtherSide,
            _ => WidthPlacement.Centred,
        };
}

/// <summary>
/// Turns a planar polyline (model coordinates, metres) into SOLIDWORKS geometry: either a plain
/// 3D sketch, or a sheet-metal busbar (Base Flange from an open 2D sketch on the route plane).
/// In an assembly the busbar is built as a new part, saved next to the assembly and inserted
/// at the assembly origin so its geometry lands exactly on the drawn route.
/// </summary>
internal sealed class BusbarBuilder(ISldWorks application, MathUtility math)
{
    public string CreatePathSketch(ModelDoc2 model, IReadOnlyList<Vec3> points)
    {
        EnsureNoActiveSketch(model);
        var sketchManager = model.SketchManager;
        model.ClearSelection2(true);
        sketchManager.Insert3DSketch(true);
        try
        {
            DrawConnectedLines(model, points);
        }
        finally
        {
            sketchManager.Insert3DSketch(true);
        }

        model.ClearSelection2(true);
        model.GraphicsRedraw2();
        return $"Created a 3D sketch with {points.Count - 1} line(s).";
    }

    public string CreateBusbar(ModelDoc2 target, IReadOnlyList<Vec3> points, Vec3 horizontal, Vec3 vertical,
        BusbarSettings settings, bool useInches)
    {
        if (settings.WidthMm <= 0 || settings.ThicknessMm <= 0 || settings.InnerBendRadiusMm <= 0)
        {
            return "Width, thickness and inner bend radius must all be greater than zero.";
        }

        var size = useInches
            ? $"{Format(settings.WidthMm / 25.4, 4)}x{Format(settings.ThicknessMm / 25.4, 4)}in"
            : $"{Format(settings.WidthMm)}x{Format(settings.ThicknessMm)}mm";
        var metal = settings.Material == BusbarMaterial.Aluminium ? "Al" : "Cu";
        var name = $"Busbar {metal} {size}";

        if (target is not AssemblyDoc assembly)
        {
            EnsureNoActiveSketch(target);
            var note = BuildBaseFlange(target, points, horizontal, vertical, settings, merge: false, name);
            return $"Created sheet-metal {name} in this part.{note}";
        }

        var template = application.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplatePart);
        if (string.IsNullOrWhiteSpace(template))
        {
            return "Set a default part template in SOLIDWORKS (Options > Default Templates) and try again.";
        }

        var assemblyTitle = target.GetTitle();
        var assemblyPath = target.GetPathName();
        if (application.NewDocument(template, 0, 0, 0) is not ModelDoc2 part)
        {
            return "SOLIDWORKS could not create a new part for the busbar.";
        }

        var partTitle = part.GetTitle();
        try
        {
            // The new busbar part shows its dimensions in the chosen unit (geometry is unit-independent).
            part.Extension.SetUserPreferenceInteger((int)swUserPreferenceIntegerValue_e.swUnitSystem, 0,
                (int)(useInches ? swUnitSystem_e.swUnitSystem_IPS : swUnitSystem_e.swUnitSystem_MMGS));

            var sideNote = BuildBaseFlange(part, points, horizontal, vertical, settings, merge: true, name);

            var folder = string.IsNullOrEmpty(assemblyPath)
                ? System.Environment.GetFolderPath(System.Environment.SpecialFolder.MyDocuments)
                : Path.GetDirectoryName(assemblyPath)!;
            var filePath = UniquePath(folder, $"Busbar_{metal}_{size}");
            int errors = 0, warnings = 0;
            if (!part.Extension.SaveAs3(filePath, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                    (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref errors, ref warnings))
            {
                return $"The busbar part was created but could not be saved (error {errors}). " +
                       $"It is still open in the background as {partTitle}.";
            }

            partTitle = part.GetTitle();
            ActivateAssembly(assemblyTitle, assemblyPath);

            var component = assembly.AddComponent5(filePath,
                (int)swAddComponentConfigOptions_e.swAddComponentConfigOptions_CurrentSelectedConfig, "", false, "", 0, 0, 0);
            if (component is null)
            {
                return $"Saved {Path.GetFileName(filePath)}, but could not insert it into the assembly. " +
                       $"It is still open in the background as {partTitle}.";
            }

            // Part origin on the assembly origin: the part was modelled in assembly coordinates.
            double[] identity = [1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0];
            component.Transform2 = (MathTransform)math.CreateTransform(identity);
            target.ClearSelection2(true);
            if (component.Select4(false, null, false))
            {
                assembly.FixComponent();
            }
            target.ClearSelection2(true);

            application.CloseDoc(partTitle); // the busbar window; the part stays loaded in the assembly
            return $"Inserted sheet-metal {name} as {Path.GetFileName(filePath)} (fixed at the assembly origin).{sideNote}";
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException($"{ex.Message} The busbar part is still open in the background as {partTitle}.", ex);
        }
        finally
        {
            // Whatever happened, finish with the assembly on screen.
            ActivateAssembly(assemblyTitle, assemblyPath);
            target.GraphicsRedraw2();
        }
    }

    /// <summary>Brings the assembly window back to the front (by title, falling back to its path).</summary>
    private void ActivateAssembly(string title, string path)
    {
        try
        {
            var errors = 0;
            var rebuild = (int)swRebuildOnActivation_e.swDontRebuildActiveDoc;
            if (application.ActivateDoc3(title, false, rebuild, ref errors) is null && !string.IsNullOrEmpty(path))
            {
                application.ActivateDoc3(path, false, rebuild, ref errors);
            }
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // Leave the windows as they are rather than hiding the original error.
        }
    }

    /// <summary>Builds the Base Flange and returns a note about side corrections (empty when none).</summary>
    private string BuildBaseFlange(ModelDoc2 part, IReadOnlyList<Vec3> points, Vec3 horizontal, Vec3 vertical,
        BusbarSettings settings, bool merge, string name)
    {
        var plane = CreateRoutePlane(part, points[0], horizontal, vertical, name);

        // Open profile on the route plane.
        part.ClearSelection2(true);
        plane.Select2(false, 0);
        var sketchManager = part.SketchManager;
        sketchManager.InsertSketch(true);
        if (sketchManager.ActiveSketch is not Sketch profileSketch)
        {
            throw new InvalidOperationException("Could not open the busbar sketch.");
        }

        var toSketch = profileSketch.ModelToSketchTransform;
        try
        {
            DrawConnectedLines(part, points.Select(point => ToSketch(point, toSketch)).ToList());
        }
        finally
        {
            sketchManager.InsertSketch(true);
        }

        var profile = (Feature)profileSketch;
        profile.Name = $"{name} route";

        var featureManager = part.FeatureManager;
        var bendAllowance = featureManager.CreateCustomBendAllowance();
        bendAllowance.Type = (int)swBendAllowanceTypes_e.swBendAllowanceKFactor;
        bendAllowance.KFactor = settings.KFactor;

        // InsertSheetMetalBaseFlange2 silently returns null in SOLIDWORKS 2025, so the feature is
        // built from a feature definition instead (verified against a live session). Base Flange
        // depth uses swFlangeOffsetTypes_e (Blind = 1, MidPlane = 5), not swEndConditions_e.
        if (featureManager.CreateDefinition((int)swFeatureNameID_e.swFmBaseFlange) is not BaseFlangeFeatureData definition)
        {
            throw new InvalidOperationException("This SOLIDWORKS version cannot create a Base Flange definition.");
        }

        definition.Initialize(false, true, bendAllowance, false,
            (int)swSheetMetalReliefTypes_e.swSheetMetalReliefRectangular, true, 0.5, 0, 0);
        definition.Thickness = settings.ThicknessMm / 1000d;
        definition.BendRadius = settings.InnerBendRadiusMm / 1000d;
        definition.SymmetricThickness = settings.ThicknessSide == ThicknessSide.Centred;
        definition.D1EndConditionType = settings.WidthPlacement == WidthPlacement.Centred
            ? (int)swFlangeOffsetTypes_e.swFlangeOffsetMidPlane
            : (int)swFlangeOffsetTypes_e.swFlangeOffsetBlind;
        definition.D1EndConditionDistance = settings.WidthMm / 1000d;

        part.ClearSelection2(true);
        profile.Select2(false, 0);
        var flange = featureManager.CreateFeature(definition) as Feature;
        part.ClearSelection2(true);

        if (flange is null)
        {
            throw new InvalidOperationException(
                "SOLIDWORKS could not create the Base Flange. Segments may be too short for the bend radius " +
                "and thickness, or two segments fold back on each other. The route sketch was kept.");
        }

        flange.Name = name;
        var note = EnforceSides(part, flange, points, horizontal, vertical, settings);
        note += ApplyMaterial(part, flange, settings, wholePart: merge);

        plane.Select2(false, 0);
        part.BlankRefGeom();
        part.ClearSelection2(true);
        part.GraphicsRedraw2();
        return note;
    }

    /// <summary>
    /// SOLIDWORKS decides the thickness and depth direction of a Base Flange from the sketch
    /// orientation, so the result is checked against the requested sides (the same convention as
    /// the dashboard preview) and the feature is flipped where it differs.
    /// </summary>
    private static string EnforceSides(ModelDoc2 part, Feature flange, IReadOnlyList<Vec3> points,
        Vec3 horizontal, Vec3 vertical, BusbarSettings settings)
    {
        var thickness = settings.ThicknessMm / 1000d;
        var width = settings.WidthMm / 1000d;
        var normal = horizontal.Cross(vertical).Normalized();

        // Test in the middle of the longest straight run, away from the bends.
        var index = 0;
        for (var i = 1; i < points.Count - 1; i++)
        {
            if ((points[i + 1] - points[i]).Length > (points[index + 1] - points[index]).Length)
            {
                index = i;
            }
        }

        var middle = (points[index] + points[index + 1]) * 0.5;
        var left = normal.Cross((points[index + 1] - points[index]).Normalized());
        var wantSymmetric = settings.ThicknessSide == ThicknessSide.Centred;
        var wantThicknessSign = settings.ThicknessSide == ThicknessSide.Right ? -1 : 1;
        var wantDepthSign = settings.WidthPlacement switch
        {
            WidthPlacement.OneSide => 1,
            WidthPlacement.OtherSide => -1,
            _ => 0,
        };

        var changes = new List<string>();
        var faces = (flange.GetFaces() as object[])?.OfType<Face2>().ToArray() ?? [];
        if (faces.Length == 0)
        {
            return " Could not verify the busbar sides; check them in SOLIDWORKS.";
        }

        // Which side did SOLIDWORKS put the material on? Probe the centre of each candidate position.
        int? foundThickness = null;
        int? foundDepth = null;
        foreach (var thicknessSign in wantSymmetric ? new[] { 0 } : new[] { 1, -1 })
        {
            foreach (var depthSign in wantDepthSign == 0 ? new[] { 0 } : new[] { 1, -1 })
            {
                var probe = middle + left * (thicknessSign * thickness / 2) + normal * (depthSign * width / 2);
                if (IsInside(faces, probe) == true)
                {
                    foundThickness = thicknessSign;
                    foundDepth = depthSign;
                }
            }
        }

        if (foundThickness is null || foundDepth is null)
        {
            return changes.Count > 0
                ? $" Adjusted: {string.Join(", ", changes)}. Check the sides in SOLIDWORKS."
                : " Could not verify the busbar sides; check them in SOLIDWORKS.";
        }

        var flipThickness = !wantSymmetric && foundThickness != wantThicknessSign;
        var flipDepth = wantDepthSign != 0 && foundDepth != wantDepthSign;
        if ((flipThickness || flipDepth) && ModifyFlange(part, flange, data =>
            {
                if (flipThickness) data.ReverseThickness = !data.ReverseThickness;
                if (flipDepth) data.ReverseDirection = !data.ReverseDirection;
            }))
        {
            if (flipThickness) changes.Add("flipped the thickness side");
            if (flipDepth) changes.Add("flipped the width direction");
        }

        return changes.Count > 0 ? $" Matched the preview ({string.Join(", ", changes)})." : "";
    }

    /// <summary>
    /// Busbar material and colour. A new busbar part gets the SOLIDWORKS library material (correct
    /// density and mass) plus the busbar colour; inside an existing part only the busbar body is
    /// coloured so the part's own material is left alone.
    /// </summary>
    private static string ApplyMaterial(ModelDoc2 part, Feature flange, BusbarSettings settings, bool wholePart)
    {
        var (libraryName, rgb) = settings.Material == BusbarMaterial.Aluminium
            ? ("1060 Alloy", new[] { 0.78, 0.80, 0.83 })   // aluminium: light silver
            : ("Copper", new[] { 0.72, 0.45, 0.20 });      // copper: warm copper
        // [R, G, B, ambient, diffuse, specular, shininess, transparency, emission]
        double[] appearance = [rgb[0], rgb[1], rgb[2], 1, 1, 0.6, 0.45, 0, 0];

        try
        {
            if (wholePart && part is PartDoc partDoc)
            {
                var configuration = part.ConfigurationManager.ActiveConfiguration?.Name ?? "";
                partDoc.SetMaterialPropertyName2(configuration, "SOLIDWORKS Materials", libraryName);
                part.Extension.SetMaterialPropertyValues(appearance, (int)swInConfigurationOpts_e.swAllConfiguration, null);
            }
            else
            {
                var bodies = ((flange.GetFaces() as object[]) ?? [])
                    .OfType<Face2>()
                    .Select(face => face.GetBody() as Body2)
                    .OfType<Body2>()
                    .Distinct();
                foreach (var body in bodies)
                {
                    body.MaterialPropertyValues2 = appearance;
                }
            }

            part.GraphicsRedraw2();
            return "";
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            return $" Could not apply the {settings.Material.ToString().ToLowerInvariant()} material; set it in SOLIDWORKS.";
        }
    }

    private static bool ModifyFlange(ModelDoc2 part, Feature flange, Action<BaseFlangeFeatureData> change)
    {
        if (flange.GetDefinition() is not BaseFlangeFeatureData data || !data.AccessSelections(part, null))
        {
            return false;
        }

        change(data);
        if (flange.ModifyDefinition(data, part, null))
        {
            return true;
        }

        data.ReleaseSelectionAccess();
        return false;
    }

    /// <summary>Inside test: the probe is behind the outward normal of the nearest (planar) face.</summary>
    private static bool? IsInside(IEnumerable<Face2> faces, Vec3 probe)
    {
        Face2? nearest = null;
        Vec3 nearestPoint = default;
        var best = double.MaxValue;
        foreach (var face in faces)
        {
            if (ComValues.ToVec3(face.GetClosestPointOn(probe.X, probe.Y, probe.Z)) is not Vec3 point)
            {
                continue;
            }

            var distance = (point - probe).Length;
            if (distance < best)
            {
                best = distance;
                nearest = face;
                nearestPoint = point;
            }
        }

        if (nearest is null || best < 1e-7 || ComValues.ToVec3(nearest.Normal) is not Vec3 outward || outward.Length < 1e-9)
        {
            return null; // not planar, or the probe is on the surface
        }

        return (probe - nearestPoint).Dot(outward) < 0;
    }

    /// <summary>A reference plane through three points of the route plane (from a helper 3D sketch).</summary>
    private Feature CreateRoutePlane(ModelDoc2 part, Vec3 origin, Vec3 horizontal, Vec3 vertical, string name)
    {
        var sketchManager = part.SketchManager;
        var size = 0.05;
        Vec3[] corners = [origin, origin + horizontal * size, origin + vertical * size];

        part.ClearSelection2(true);
        sketchManager.Insert3DSketch(true);
        if (sketchManager.ActiveSketch is not Sketch helper)
        {
            throw new InvalidOperationException("Could not open a 3D sketch for the busbar plane.");
        }

        var sketchPoints = new List<SketchPoint>();
        sketchManager.AddToDB = true;
        try
        {
            foreach (var corner in corners)
            {
                sketchPoints.Add(sketchManager.CreatePoint(corner.X, corner.Y, corner.Z)
                    ?? throw new InvalidOperationException("Could not create the busbar plane points."));
            }
        }
        finally
        {
            sketchManager.AddToDB = false;
            sketchManager.Insert3DSketch(true);
        }

        var helperFeature = (Feature)helper;
        helperFeature.Name = $"{name} plane points";

        var selection = (SelectionMgr)part.SelectionManager;
        part.ClearSelection2(true);
        for (var i = 0; i < sketchPoints.Count; i++)
        {
            var data = selection.CreateSelectData();
            data.Mark = i;
            sketchPoints[i].Select4(i > 0, data);
        }

        var coincident = (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_Coincident;
        if (part.FeatureManager.InsertRefPlane(coincident, 0, coincident, 0, coincident, 0) is not Feature plane)
        {
            throw new InvalidOperationException("Could not create the busbar plane.");
        }

        plane.Name = $"{name} plane";
        part.ClearSelection2(true);
        helperFeature.Select2(false, 0);
        part.BlankSketch();
        part.ClearSelection2(true);
        return plane;
    }

    /// <summary>Draws a polyline into the active sketch and merges the shared end points.</summary>
    private static void DrawConnectedLines(ModelDoc2 model, IReadOnlyList<Vec3> points)
    {
        var sketchManager = model.SketchManager;
        var lines = new List<SketchLine>();
        sketchManager.AddToDB = true;
        try
        {
            for (var i = 1; i < points.Count; i++)
            {
                var start = points[i - 1];
                var end = points[i];
                if (sketchManager.CreateLine(start.X, start.Y, start.Z, end.X, end.Y, end.Z) is not SketchLine line)
                {
                    throw new InvalidOperationException("SOLIDWORKS rejected a route line.");
                }
                lines.Add(line);
            }

            for (var i = 1; i < lines.Count; i++)
            {
                if (lines[i - 1].GetEndPoint2() is SketchPoint previous && lines[i].GetStartPoint2() is SketchPoint next)
                {
                    model.ClearSelection2(true);
                    if (previous.Select4(false, null) && next.Select4(true, null))
                    {
                        model.SketchAddConstraints("sgMERGEPOINTS");
                    }
                }
            }
        }
        finally
        {
            sketchManager.AddToDB = false;
            model.ClearSelection2(true);
        }
    }

    private static void EnsureNoActiveSketch(ModelDoc2 model)
    {
        if (model.SketchManager.ActiveSketch is not null)
        {
            throw new InvalidOperationException("Exit the active sketch in SOLIDWORKS, then try again.");
        }
    }

    private Vec3 ToSketch(Vec3 modelPoint, MathTransform modelToSketch)
    {
        var point = (MathPoint)math.CreatePoint(modelPoint.ToArray());
        var sketchPoint = ComValues.ToVec3(((MathPoint)point.MultiplyTransform(modelToSketch)).ArrayData)
            ?? throw new InvalidOperationException("Could not map the route into its sketch.");
        return sketchPoint with { Z = 0 };
    }

    private static string UniquePath(string folder, string baseName)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var path = Path.Combine(folder, $"{baseName}_{stamp}.SLDPRT");
        for (var i = 2; File.Exists(path); i++)
        {
            path = Path.Combine(folder, $"{baseName}_{stamp}_{i}.SLDPRT");
        }
        return path;
    }

    private static string Format(double value, int decimals = 2) =>
        Math.Round(value, decimals).ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);
}
