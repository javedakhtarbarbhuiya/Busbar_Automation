using System.Drawing;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;

namespace BusbarCursorTrackingSample.Services;

/// <summary>One straight run of the busbar. Angles are measured in the route plane, counter-clockwise from its horizontal axis.</summary>
public sealed record RouteSegmentInfo(double LengthMm, double AngleDegrees, double? BendDegrees);

public enum RouteState
{
    Idle,
    Drawing,
    Paused,
    Finished
}

public sealed record ModelRouteFrame(
    Rectangle ViewBounds,
    int ViewWidth,
    int ViewHeight,
    bool Drawing,
    RouteState State,
    PointF[] Points,
    PointF? LivePoint,
    PointF? CursorPoint,
    double? AngleDegrees,
    double? LiveLengthMm,
    RouteSegmentInfo[] Segments,
    double TotalLengthMm,
    bool PlaneLocked,
    string? PlaneName,
    bool PickingPlane,
    bool ShowOverlay,
    string Message,
    PointF[][] ThicknessEdges,
    PointF[][] WidthArrows,
    PointF[] LocalPointsMm,
    bool LocalIncludesLive,
    string? PickSelectionName,
    string? SegmentMode,
    PointF[][] GuideLines,
    ReferenceOverlay References,
    bool EditMode,
    double PlaneOffsetMm,
    OverallDimension[]? Dimensions = null,
    ProfileOverlay[]? OtherProfiles = null,
    bool ShowSegmentNames = true,
    bool ShowOverallDimensions = true,
    SlotOverlay[]? Slots = null,
    SlotFaceOverlay? SlotFace = null,
    PointF? SlotHover = null,
    bool PlacingSlots = false,
    PointF[][]? SlotHoverOutlines = null,
    bool SlotHoverCentred = false,
    string? SlotHoverLabel = null);

/// <summary>A stored (inactive) route profile, projected for drawing (view-normalised).</summary>
public sealed record ProfileOverlay(int Id, string Name, PointF[] Points);

/// <summary>What the dashboard lists for each profile.</summary>
public sealed record ProfileInfo(int Id, string Name, string PartNo, int Segments, double TotalLengthMm, bool Active);

/// <summary>
/// An overall extent of the route along the drawing plane's horizontal (H) or vertical (V) axis, drawn as a
/// dimension line from Start to End with extension lines from the extreme route points (view-normalised).
/// </summary>
public sealed record OverallDimension(string Axis, double LengthMm, PointF StartAnchor, PointF EndAnchor, PointF Start, PointF End);

/// <summary>Construction references and the active snap, projected for drawing (view-normalised).</summary>
public sealed record ReferenceOverlay(
    PointF[] Points,
    PointF[][] Lines,
    PointF[][] Axes,
    bool PickingReferences,
    int PointCount,
    int LineCount,
    string? SnapKind,
    PointF? SnapPoint,
    PointF[][] TrackLines,
    ReferenceGroupInfo[] Groups,
    bool PlacingPoints,
    double SnapOffsetMm = 0,
    PointF[]? HoleCentres = null)
{
    public static readonly ReferenceOverlay Empty = new([], [], [], false, 0, 0, null, null, [], [], true);
}

public sealed class RouteSettings
{
    /// <summary>Segment directions snap to multiples of this angle; 0 means free angle.</summary>
    public int AngleStepDegrees { get; set; }

    /// <summary>Segment lengths round to this step in millimetres; 0 means no rounding.</summary>
    public double LengthStepMm { get; set; }

    /// <summary>When true, the route pauses after every point (click again to continue).</summary>
    public bool PauseAfterEachPoint { get; set; }

    /// <summary>Display unit for lengths: inches when true, millimetres when false. Values are always stored in mm.</summary>
    public bool UseInches { get; set; } = true;

    /// <summary>
    /// Left click places a point and makes the next segment straight (horizontal/vertical in the
    /// drawing plane); right click places a point and makes the next segment angled.
    /// </summary>
    public bool MouseModes { get; set; } = true;

    /// <summary>
    /// Straight (horizontal/vertical) follows the model X/Y/Z axes lying in the drawing plane instead of
    /// the screen direction at the moment the plane was picked.
    /// </summary>
    public bool AlignToModelAxes { get; set; } = true;

    /// <summary>Master switch for snapping to reference geometry.</summary>
    public bool SnapToReferences { get; set; } = true;

    /// <summary>
    /// Distance (mm, in the drawing plane) of the busbar line from a reference line. When above zero,
    /// the cursor also snaps onto the parallels at this distance on both sides of every reference line
    /// (OFFSET), and edit mode can move a segment to this distance from its parallel reference line.
    /// </summary>
    public double ReferenceLineOffsetMm { get; set; }

    /// <summary>Label segment lengths with names A, B, C, … in the SOLIDWORKS view and dashboard.</summary>
    public bool ShowSegmentNames { get; set; } = true;

    /// <summary>Draw the Overall H / V dimension lines in the SOLIDWORKS view.</summary>
    public bool ShowOverallDimensions { get; set; } = true;
}

/// <summary>
/// Builds a flat busbar route on one plane. The plane is either chosen first (a selected planar
/// face or reference plane) or taken from the first click. Every point is the cursor ray
/// intersected with that plane. Points are stored as 2D plane coordinates (metres).
/// </summary>
public sealed class SolidWorksModelRouteTracker
{
    private const double MinimumSegmentMetres = 1e-6;

    /// <summary>
    /// A route profile. The active profile lives in the tracker's working fields (_points, _plane, …);
    /// its slot here is refreshed by SaveActiveProfile() before it is read or another profile is loaded.
    /// </summary>
    private sealed class RouteProfile(int id, string name)
    {
        public int Id => id;
        /// <summary>Part number: the file name of the busbar built from this profile. Empty until it is typed.</summary>
        public string PartNo { get; set; } = "";
        /// <summary>What the profile is called on screen: its part number, or "Profile n" while it has none.</summary>
        public string Name => PartNo.Length > 0 ? PartNo : name;
        public List<Vec2> Points { get; set; } = [];
        public RoutePlane? Plane { get; set; }
        public string? PlaneName { get; set; }
        public bool PlaneChosen { get; set; }
        public double PlaneOffsetMm { get; set; }
        public ReferenceSet References { get; set; } = new();
    }

    private readonly List<RouteProfile> _profiles = [new RouteProfile(1, "Profile 1")];
    private int _activeProfileId = 1;
    private int _nextProfileId = 2;

    private readonly List<Vec2> _points = [];
    private ISldWorks? _application;
    private MathUtility? _mathUtility;
    private string? _documentKey;
    private RoutePlane? _plane;
    private string? _planeName;
    private bool _planeChosen;          // plane picked explicitly; survives Clear()
    private bool _pickingPlane;
    private bool _useSelectionRequested;
    private bool _confirmPickRequested;
    private string? _pickSelectionName;  // what is selected while picking (for the status line)
    private long _nextPickSelectionRead;
    private bool _segmentAngled;        // the segment being drawn follows the cursor angle (right click)
    private ReferenceSet _references; // the active profile's references (each profile has its own)
    private bool _pickingReferences;
    private bool _confirmReferencesRequested;
    private bool _resumeAfterReferencePick;
    private bool _resumeSlotsAfterReferencePick; // slots were being placed when reference mode started
    private ReferenceSnap? _snap;
    private bool _placingPoints; // Num * : off by default (clicks only select); turn on to place route points
    private bool _addReferencesRequested;
    private bool _realignRequested = true; // re-orient an existing plane on the first update (and after setting changes)
    private ModelDoc2? _cachedModel;
    private ModelView? _cachedView;
    private nint _cachedViewWindow;
    private bool _drawing;
    private bool _finished;
    private Vec2? _livePoint;
    private string? _notice;
    private bool _editMode;
    private double _planeOffsetMm;
    private (int Index, double X, double Y)? _pendingPointEdit;
    private Vec2? _dragMarker; // route point being dragged in the SOLIDWORKS view (for the snap marker)
    private Vec3? _firstPointMarker; // where the first point would snap while hovering (model space)
    private SlotFace? _slotFace;           // the busbar face slots are placed on (selected in SOLIDWORKS)
    private readonly List<(int Id, SlotFace Face)> _otherSlotFaces = []; // more selected faces: they get the same slots
    private int _nextSlotFaceId = 1;
    private bool _addSlotFacesRequested;   // "Add faces": read the selection on the next update
    private readonly List<FaceSlot> _slots = []; // slots placed on that face, not cut yet
    private readonly Dictionary<int, long> _slotChecksDue = []; // moved slots: when to check they fit (ms, _slotClock)
    private readonly System.Diagnostics.Stopwatch _slotClock = System.Diagnostics.Stopwatch.StartNew();
    private int _nextSlotId = 1;
    private bool _placingSlots;            // clicks on the face add slots instead of route points
    private bool _useSlotFaceRequested;    // Num / or "Use selected face": read the selection on the next update
    private (double U, double V)? _slotHover; // where a click would place the slot (face mm)
    private int? _selectedSlotId;          // the slot the dashboard's Slots card edits
    private int _slotSettingsVersion;      // bumped when the app changes SlotDefaults itself (the card reloads them)

    public RouteSettings Settings { get; } = new();

    public BusbarSettings Busbar { get; } = new();

    public bool EditMode => _editMode;
    public double PlaneOffsetMm => _planeOffsetMm;

    public void SetEditMode(bool enabled)
    {
        _editMode = enabled;
        _pendingPointEdit = null;
        if (enabled)
        {
            _placingSlots = false;
            _resumeSlotsAfterReferencePick = false;
            Pause();
        }
        _notice = enabled
            ? "Edit mode ON: drag route points in the dashboard."
            : "Edit mode OFF.";
    }

    public void RequestPointEdit(int index, double x, double y)
    {
        if (_editMode && double.IsFinite(x) && double.IsFinite(y)
            && x >= 0 && x <= 1 && y >= 0 && y <= 1)
        {
            _pendingPointEdit = (index, x, y);
        }
    }

    public void SetPlaneOffset(double offsetMm)
    {
        if (!double.IsFinite(offsetMm) || Math.Abs(offsetMm) > 100000)
        {
            _notice = "Plane offset must be between -100000 and 100000 mm.";
            return;
        }

        if (_plane is not RoutePlane plane)
        {
            _notice = "Pick a drawing plane before setting its offset.";
            return;
        }

        var deltaMetres = (offsetMm - _planeOffsetMm) / 1000d;
        _plane = plane with { Origin = plane.Origin + plane.Normal * deltaMetres };
        _planeOffsetMm = offsetMm;
        _notice = $"Drawing plane offset: {offsetMm:0.###} mm.";
    }

    // ---------------------------------------------------------------- profiles

    private RouteProfile ActiveProfile => _profiles.First(p => p.Id == _activeProfileId);

    /// <summary>Copies the working route into the active profile's slot.</summary>
    private void SaveActiveProfile()
    {
        var profile = ActiveProfile;
        profile.Points = new List<Vec2>(_points);
        profile.Plane = _plane;
        profile.PlaneName = _planeName;
        profile.PlaneChosen = _planeChosen;
        profile.PlaneOffsetMm = _planeOffsetMm;
        profile.References = _references;
    }

    /// <summary>Makes <paramref name="profile"/> the working route. A stored route is loaded finished (Continue extends it).</summary>
    private void LoadProfile(RouteProfile profile)
    {
        _activeProfileId = profile.Id;
        _points.Clear();
        _points.AddRange(profile.Points);
        _plane = profile.Plane;
        _planeName = profile.PlaneName;
        _planeChosen = profile.PlaneChosen;
        _planeOffsetMm = profile.PlaneOffsetMm;
        _drawing = false;
        _finished = _points.Count > 0;
        _livePoint = null;
        _snap = null;
        _lineOffsetTarget = null;
        _pendingPointEdit = null;
        _segmentAngled = false;

        // Each profile has its own reference geometry; a reference pick in progress is cancelled.
        _references = profile.References;
        _pickingReferences = false;
        _confirmReferencesRequested = false;
        _addReferencesRequested = false;
        _resumeAfterReferencePick = false;
        _resumeSlotsAfterReferencePick = false;
    }

    /// <summary>All profiles for the dashboard (the active one with its current points).</summary>
    public ProfileInfo[] DescribeProfiles() => _profiles.Select(p =>
    {
        var points = p.Id == _activeProfileId ? _points : p.Points;
        var length = 0d;
        for (var i = 1; i < points.Count; i++)
        {
            length += (points[i] - points[i - 1]).Length;
        }

        return new ProfileInfo(p.Id, p.Name, p.PartNo, Math.Max(0, points.Count - 1), length * 1000, p.Id == _activeProfileId);
    }).ToArray();

    /// <summary>
    /// "New profile": keeps the current route (and its references) as a profile and starts an empty one with
    /// no reference geometry. A chosen drawing plane
    /// carries over (Release plane / Num 9 to pick another one).
    /// </summary>
    public void NewProfile()
    {
        if (_points.Count == 0)
        {
            _notice = $"{ActiveProfile.Name} is still empty: draw it first.";
            return;
        }

        SetEditMode(false);
        SaveActiveProfile();
        var profile = new RouteProfile(_nextProfileId, $"Profile {_nextProfileId}");
        _nextProfileId++;
        if (_planeChosen)
        {
            profile.Plane = _plane;
            profile.PlaneName = _planeName;
            profile.PlaneChosen = true;
            profile.PlaneOffsetMm = _planeOffsetMm;
        }

        _profiles.Add(profile);
        LoadProfile(profile);
        _notice = $"{profile.Name} started with no references (Num + to add its own). Click to place its first point.";
    }

    public void SelectProfile(int id)
    {
        if (id == _activeProfileId || _profiles.FirstOrDefault(p => p.Id == id) is not { } profile)
        {
            return;
        }

        _pendingPointEdit = null;
        SaveActiveProfile();
        LoadProfile(profile);
        _notice = $"{profile.Name} is active. Continue (Num 3) extends it, Edit route points changes it.";
    }

    /// <summary>Sets a profile's part number (empty removes it). It must be usable as a file name, and not used twice.</summary>
    public void SetPartNo(int id, string partNo)
    {
        if (_profiles.FirstOrDefault(p => p.Id == id) is not { } profile)
        {
            return;
        }

        partNo = partNo.Trim();
        if (partNo.Length > 0 && PartFile.Problem(partNo) is string problem)
        {
            _notice = problem;
            return;
        }

        if (partNo.Length > 0 && _profiles.Any(p => p.Id != id && p.PartNo.Equals(partNo, StringComparison.OrdinalIgnoreCase)))
        {
            _notice = $"Part No. {partNo} is already used by another profile.";
            return;
        }

        profile.PartNo = partNo;
        _notice = partNo.Length > 0 ? $"Part No. {partNo}: the busbar will be saved as {partNo}.SLDPRT." : null;
    }

    /// <summary>Folder new busbar parts are saved in; null = next to the assembly. Remembered between runs.</summary>
    public string? SaveFolder { get; private set; } = PartFile.LoadFolder();

    public void SetSaveFolder(string? folder)
    {
        SaveFolder = folder;
        PartFile.StoreFolder(folder);
        _notice = folder is null ? "Busbar parts will be saved next to the assembly." : $"Busbar parts will be saved in {folder}.";
    }

    /// <summary>Deletes a profile; deleting the last one only clears it.</summary>
    public void DeleteProfile(int id)
    {
        if (_profiles.FirstOrDefault(p => p.Id == id) is not { } profile)
        {
            return;
        }

        if (_profiles.Count == 1)
        {
            Clear();
            _notice = $"{profile.Name} cleared.";
            return;
        }

        var wasActive = id == _activeProfileId;
        if (!wasActive)
        {
            SaveActiveProfile();
        }

        _profiles.Remove(profile);
        if (wasActive)
        {
            SetEditMode(false);
            LoadProfile(_profiles[^1]);
        }

        _notice = $"{profile.Name} deleted.";
    }

    /// <summary>After a document switch: the stored routes belong to the previous document.</summary>
    private void ResetProfiles()
    {
        _profiles.Clear();
        _profiles.Add(new RouteProfile(1, "Profile 1"));
        _nextProfileId = 2;
        LoadProfile(_profiles[0]);
    }

    public SolidWorksModelRouteTracker()
    {
        _references = _profiles[0].References;
    }

    /// <summary>
    /// "Reset all": deletes every profile, all reference geometry and the chosen drawing plane, and ends
    /// any edit / selection mode. Busbar size, units and other dashboard settings are kept.
    /// </summary>
    public void ResetAll()
    {
        SetEditMode(false);
        CancelPlanePicking();
        ReleasePlane();
        ResetProfiles();
        ReleaseSlotFace();
        _edited = null;
        _placingPoints = false; // back to the default: clicks only select until placing is turned on
        _dragMarker = null;
        _firstPointMarker = null;
        _notice = "Reset: all profiles, references and the drawing plane were cleared. Turn on Placing points (Num *) and click the model to start Profile 1.";
    }

    // ---------------------------------------------------------------- editing an existing busbar

    private BusbarEditor.Loaded? _edited;
    private int _editVersion;
    private bool _loadEditRequested;

    /// <summary>The existing busbar loaded in the dashboard's Edit tab (null when none).</summary>
    public BusbarEditInfo? EditedBusbar => _edited?.Info;

    /// <summary>What the last Load or Apply did, for the Edit tab; the number changes with every answer.</summary>
    public (int Number, string Text) EditAnswer { get; private set; }

    private void AnswerEdit(string text)
    {
        _notice = text;
        EditAnswer = (EditAnswer.Number + 1, text);
    }

    /// <summary>"Load selected busbar": reads the busbar selected in SOLIDWORKS on the next update (that has the view).</summary>
    public void LoadSelectedBusbar() => _loadEditRequested = true;

    public void CloseEditedBusbar() => _edited = null;

    private void LoadEditedBusbar(ISldWorks application, ModelDoc2 model, ViewProjection projection)
    {
        if (new BusbarEditor(application, projection.Math).Load(model, _documentKey ?? "", ++_editVersion, projection.ModelToView, out var error)
            is not { } loaded)
        {
            AnswerEdit(error);
            return;
        }

        _edited = loaded;
        AnswerEdit($"Loaded {loaded.Info.Part}. Change its values in the Edit tab, then press Apply.");
    }

    /// <summary>
    /// "Apply": gives the loaded busbar the new values (by field key) and route. <paramref name="version"/>: the load the
    /// dashboard's values belong to.
    /// </summary>
    public void ApplyBusbarEdit(int version, IReadOnlyDictionary<string, double> values, IReadOnlyList<EditSegment>? route)
    {
        if (_edited is not { } edited || edited.Info.Version != version)
        {
            AnswerEdit("Load the busbar again, then make the change.");
            return;
        }

        try
        {
            var application = GetRunningApplication();
            if (application.ActiveDoc is not ModelDoc2 active || $"{active.GetPathName()}|{active.GetTitle()}" != edited.DocumentKey)
            {
                AnswerEdit("The busbar being edited belongs to a different document. Activate it first.");
                return;
            }

            if (active.SketchManager.ActiveSketch is not null)
            {
                AnswerEdit("Exit the active sketch in SOLIDWORKS, then try again.");
                return;
            }

            var editor = new BusbarEditor(application, _mathUtility ??= (MathUtility)application.GetMathUtility());
            var (changed, message) = editor.Apply(active, edited, values, route);
            var before = edited.Info;
            _edited = editor.Reload(active, edited, before.Version);
            if (changed || _edited is null || !_edited.Info.SameValues(before))
            {
                // New values to start from. Otherwise the version stays, and with it what was typed in the dashboard.
                _edited = _edited is null ? null : _edited with { Info = _edited.Info with { Version = ++_editVersion } };
            }

            if (changed)
            {
                if (_slotFace is not null)
                {
                    ReleaseSlotFace(); // its face may have changed
                    message += " The slot face was released.";
                }

                ShowCuts(active);
            }

            AnswerEdit(message);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException)
        {
            AnswerEdit($"SOLIDWORKS reported an error: {ex.Message} Check the busbar in SOLIDWORKS and load it again.");
            _edited = null;
        }
    }

    // ---------------------------------------------------------------- slots

    /// <summary>
    /// The dashboard's Slots card: shape, size, direction and pattern of the selected slot (the card edits it)
    /// and of slots placed next, and whether the cut uses SOLIDWORKS patterns.
    /// </summary>
    public SlotSettings SlotDefaults { get; } = new();

    public bool PlacingSlots => _placingSlots;

    /// <summary>The slot the card edits; null when the card only holds the settings for new slots.</summary>
    public int? SelectedSlotId => _selectedSlotId;

    /// <summary>Changes whenever the app itself changed <see cref="SlotDefaults"/> (a slot was selected or turned): the card reloads them.</summary>
    public int SlotSettingsVersion => _slotSettingsVersion;

    /// <summary>
    /// Num /: when placing, stops. Otherwise uses the flat face selected in SOLIDWORKS (or, with nothing
    /// selected, the face already chosen) and starts placing slots on it.
    /// </summary>
    public void ToggleSlotMode()
    {
        if (_placingSlots)
        {
            SetSlotMode(false);
            return;
        }

        _useSlotFaceRequested = true; // reading the selection needs the model: done on the next update
    }

    /// <summary>"Use selected face": the face selected in SOLIDWORKS becomes the slot face.</summary>
    public void UseSelectedSlotFace() => _useSlotFaceRequested = true;

    /// <summary>"Add faces": the faces selected in SOLIDWORKS get the same slots as the slot face.</summary>
    public void AddSelectedSlotFaces() => _addSlotFacesRequested = true;

    /// <summary>The other faces that get the same slots, for the dashboard.</summary>
    public SlotOtherFace[] OtherSlotFaces => _otherSlotFaces.Select(other => new SlotOtherFace(other.Id, other.Face.Name)).ToArray();

    public void RemoveSlotFace(int id)
    {
        if (_otherSlotFaces.RemoveAll(other => other.Id == id) > 0)
        {
            RecheckSlots();
            _notice = $"Face removed. The slots will be cut in {1 + _otherSlotFaces.Count} face(s).";
        }
    }

    private void RecheckSlots()
    {
        for (var i = 0; i < _slots.Count; i++)
        {
            _slots[i] = Checked(_slots[i]);
        }
    }

    /// <summary>
    /// Slot placing: clicks on the slot face add slots instead of route points. Drawing pauses and plane /
    /// reference selection and edit mode end.
    /// </summary>
    public void SetSlotMode(bool enabled)
    {
        _slotHover = null;
        if (!enabled)
        {
            if (_placingSlots)
            {
                _placingSlots = false;
                _resumeSlotsAfterReferencePick = false;
                _notice = _slots.Count > 0
                    ? $"Slot placing OFF. {_slots.Count} slot(s) ready: press Cut slots."
                    : "Slot placing OFF.";
            }

            return;
        }

        if (_slotFace is null)
        {
            _notice = "Select a flat face of the busbar in SOLIDWORKS, then press Use selected face (Num /).";
            return;
        }

        if (_editMode)
        {
            SetEditMode(false);
        }

        CancelPlanePicking();
        _resumeSlotsAfterReferencePick = false; // on now
        if (_pickingReferences)
        {
            CancelReferencePicking();
        }

        Pause();
        _placingSlots = true;
        _notice = null;
    }

    /// <summary>Forgets the slot face and the slots not cut yet.</summary>
    public void ReleaseSlotFace()
    {
        var hadFace = _slotFace is not null;
        _slotFace = null;
        _otherSlotFaces.Clear();
        _slots.Clear();
        _selectedSlotId = null;
        _placingSlots = false;
        _resumeSlotsAfterReferencePick = false;
        _slotHover = null;
        if (hadFace)
        {
            _notice = "Slot face released.";
        }
    }

    public void RemoveSlot(int id)
    {
        if (_slots.RemoveAll(slot => slot.Id == id) > 0)
        {
            if (_selectedSlotId == id)
            {
                _selectedSlotId = null;
            }

            _notice = $"Slot removed ({_slots.Count} left).";
        }
    }

    public void ClearSlots()
    {
        _slots.Clear();
        _selectedSlotId = null;
        _notice = "All slots not cut yet were removed.";
    }

    /// <summary>
    /// A slot clicked in the dashboard list: the Slots card shows its values and edits it. Clicking it again
    /// stops editing it (the card keeps the values for the next slots).
    /// </summary>
    public void SelectSlot(int id)
    {
        var index = _slots.FindIndex(slot => slot.Id == id);
        if (index < 0 || _selectedSlotId == id)
        {
            _selectedSlotId = null;
            _notice = "The Slots card now holds the settings for new slots.";
            return;
        }

        var slot = _slots[index];
        var d = SlotDefaults;
        d.Shape = slot.Shape;
        d.AlongBar = slot.AlongBar;
        d.LengthMm = slot.LengthMm;
        d.WidthMm = slot.WidthMm;
        d.CountAlong = slot.CountAlong;
        d.SpacingAlongMm = slot.SpacingAlongMm;
        d.CountAcross = slot.CountAcross;
        d.SpacingAcrossMm = slot.SpacingAcrossMm;
        d.CentreOnHeight = slot.CentreOnHeight;
        d.MeasureAlong = slot.MeasureAlong;
        d.MeasureAcross = slot.MeasureAcross;
        _selectedSlotId = id;
        _slotSettingsVersion++;
        _notice = $"Editing {SlotName(index)}: changes in the Slots card apply to it (click it again to stop).";
    }

    /// <summary>After the card changed: the selected slot takes its shape, size, direction and pattern.</summary>
    public void ApplySlotDefaultsToSelected()
    {
        var index = _slots.FindIndex(slot => slot.Id == _selectedSlotId);
        if (index < 0)
        {
            return;
        }

        var old = _slots[index];
        var updated = WithSettings(old, SlotDefaults);
        if (SameLayout(updated, old))
        {
            return; // another setting changed (or only unit-conversion noise)
        }

        _slots[index] = Checked(updated);
        SortSlots();
        var slot = _slots.First(s => s.Id == old.Id);
        _notice = $"{SlotName(_slots.IndexOf(slot))}: {Describe(slot)}, {DescribePosition(slot)}.{WarningSuffix(slot)}";
    }

    /// <summary>Along the bar ⇄ across the bar height, for one slot.</summary>
    public void FlipSlotDirection(int id)
    {
        var index = _slots.FindIndex(slot => slot.Id == id);
        if (index < 0)
        {
            return;
        }

        var slot = Checked(_slots[index] with { AlongBar = !_slots[index].AlongBar });
        _slots[index] = slot;
        if (_selectedSlotId == id)
        {
            SlotDefaults.AlongBar = slot.AlongBar;
            _slotSettingsVersion++;
        }

        _notice = $"{SlotName(index)} now runs {(slot.AlongBar ? "along" : "across")} the bar.{WarningSuffix(slot)}";
    }

    /// <summary>
    /// Distances typed in the Slots card: moves the slot so its sketch gets them (mm, from the references it is
    /// measured from; <see cref="Positioned"/>). Null keeps that one.
    /// </summary>
    public void MoveSlot(int id, double? alongMm, double? acrossMm)
    {
        var index = _slots.FindIndex(slot => slot.Id == id);
        if (index < 0 || _slotFace is null || (alongMm is null && acrossMm is null))
        {
            return;
        }

        var old = _slots[index];
        var moved = Positioned(old, alongMm, acrossMm);
        if (SameLayout(moved, old))
        {
            return;
        }

        // Whether it still fits asks SOLIDWORKS about many points: done once the distances stop changing.
        _slots[index] = moved;
        _slotChecksDue[id] = _slotClock.ElapsedMilliseconds + 250;
        SortSlots();
        var slot = _slots.First(s => s.Id == id);
        _notice = $"{SlotName(_slots.IndexOf(slot))} moved: {DescribePosition(slot)}."
                  + (acrossMm is not null && slot.CentreOnHeight ? " It is centred on the bar height, so only the distance along the bar applies." : "");
    }

    /// <summary>Checks the slots moved by typed distances once they have stayed put a moment.</summary>
    private void CheckMovedSlots()
    {
        if (_slotChecksDue.Count == 0)
        {
            return;
        }

        var now = _slotClock.ElapsedMilliseconds;
        foreach (var (id, due) in _slotChecksDue.ToArray())
        {
            if (due > now)
            {
                continue;
            }

            _slotChecksDue.Remove(id);
            var index = _slots.FindIndex(slot => slot.Id == id);
            if (index < 0 || _slotFace is null)
            {
                continue;
            }

            var checkedSlot = Checked(_slots[index]);
            _slots[index] = checkedSlot;
            if (checkedSlot.Warning is not null && _notice?.Contains(" moved: ") == true)
            {
                _notice += WarningSuffix(checkedSlot);
            }
        }
    }

    /// <summary>
    /// "Add slot at these distances": a slot with the card's settings whose first cut-out is these distances (mm)
    /// from the references the card measures from; across null puts it on the centre line. It is selected, as a
    /// clicked one is.
    /// </summary>
    public void AddSlotAt(double alongMm, double? acrossMm)
    {
        if (_slotFace is not { } face)
        {
            _notice = "Select a flat face of the busbar in SOLIDWORKS, then press Use selected face (Num /).";
            return;
        }

        AddSlot(Positioned(NewSlot(_nextSlotId++, 0, face.References.CentreLineV ?? 0), alongMm, acrossMm));
    }

    /// <summary>Gives every slot the card's shape, size, direction and pattern (positions stay).</summary>
    public void ApplySlotDefaultsToAll()
    {
        for (var i = 0; i < _slots.Count; i++)
        {
            _slots[i] = Checked(WithSettings(_slots[i], SlotDefaults));
        }

        SortSlots();
        var problems = _slots.Count(slot => slot.Warning is not null);
        _notice = $"Applied the slot settings to {_slots.Count} slot(s)."
                  + (problems > 0 ? $" {problems} do not fit cleanly: see the slot list." : "");
    }

    /// <summary>
    /// "Cut slots": cuts every placed slot through the bar (in the busbar part when in an assembly): each as a
    /// fully defined sketch plus a SOLIDWORKS linear pattern, or all in one sketch and cut. The face is released
    /// once every slot is cut. With several faces the same slots are cut in each of them.
    /// </summary>
    public void CutSlots()
    {
        if (_slotFace is not { } face || _slots.Count == 0)
        {
            _notice = "Select a busbar face and place slots on it first.";
            return;
        }

        try
        {
            var application = GetRunningApplication();
            if (application.ActiveDoc is not ModelDoc2 active || $"{active.GetPathName()}|{active.GetTitle()}" != face.DocumentKey)
            {
                _notice = "The slots belong to a different document. Activate it first.";
                return;
            }

            if (active.SketchManager.ActiveSketch is not null)
            {
                _notice = "Exit the active sketch in SOLIDWORKS, then try again.";
                return;
            }

            _placingSlots = false;
            _resumeSlotsAfterReferencePick = false;
            _slotHover = null;
            if (_otherSlotFaces.Count > 0)
            {
                CutSlotsInAllFaces(application, active, face);
                return;
            }

            var result = face.Cut(application, active, _slots, Busbar.ThicknessMm, usePattern: true); // always one slot + a Linear Pattern
            _notice = result.Message;
            if (result.CutIds.Count > 0)
            {
                ShowCuts(active);
                _slots.RemoveAll(slot => result.CutIds.Contains(slot.Id));
                _selectedSlotId = null;
                if (_slots.Count == 0)
                {
                    _slotFace = null; // the face has changed; select it again for more slots
                }
            }
        }
        catch (COMException ex)
        {
            _notice = $"SOLIDWORKS reported an error: {ex.Message}";
        }
        catch (InvalidCastException ex)
        {
            _notice = $"Unexpected SOLIDWORKS object: {ex.Message}";
        }
    }

    /// <summary>The assembly takes over the changed busbar parts.</summary>
    private static void ShowCuts(ModelDoc2 active)
    {
        if (active is AssemblyDoc)
        {
            active.EditRebuild3();
            active.GraphicsRedraw2();
        }
    }

    /// <summary>
    /// Cuts the slots in the slot face and in every other selected face. A face where something goes wrong does not
    /// stop the rest. Faces where nothing was cut stay selected with their slots, so Cut slots can be tried again
    /// without cutting the finished ones twice.
    /// </summary>
    private void CutSlotsInAllFaces(ISldWorks application, ModelDoc2 active, SlotFace first)
    {
        var problems = new List<string>();
        var jobs = new List<(int Id, SlotFace Face, List<FaceSlot> Slots)> { (0, first, _slots.ToList()) };
        foreach (var (id, other) in _otherSlotFaces)
        {
            var copies = new List<FaceSlot>();
            for (var i = 0; i < _slots.Count; i++)
            {
                if (first.CopyTo(other, _slots[i], out var problem) is { } copy)
                {
                    copies.Add(copy);
                }
                else
                {
                    problems.Add($"{other.Name}: {SlotName(i)} was not cut, {problem}.");
                }
            }

            jobs.Add((id, other, copies));
        }

        var left = new List<(int Id, SlotFace Face, List<FaceSlot> Slots)>();
        var slotsCut = 0;
        foreach (var job in jobs)
        {
            SlotCutResult result;
            try
            {
                result = job.Slots.Count == 0
                    ? new SlotCutResult([], "")
                    : job.Face.Cut(application, active, job.Slots, Busbar.ThicknessMm, usePattern: true);
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException)
            {
                // Part of it may have been cut: not offered again, so nothing is cut twice.
                problems.Add($"{job.Face.Name}: SOLIDWORKS reported an error ({ex.Message}). Check this busbar.");
                continue;
            }

            slotsCut += result.CutIds.Count;
            if (result.CutIds.Count == 0)
            {
                left.Add(job);
            }

            var note = result.CutIds.Count == 0 ? result.Problem ?? result.Message : result.Problem;
            if (!string.IsNullOrEmpty(note))
            {
                problems.Add($"{job.Face.Name}: {note}");
            }
        }

        ShowCuts(active); // once for all of them
        var retry = left.Where(job => job.Slots.Count > 0).ToList();
        _notice = $"Cut {slotsCut} slot(s) in {jobs.Count - left.Count} of {jobs.Count} faces, each with its pattern."
                  + (problems.Count > 0 ? $" {string.Join(" ", problems)}" : "")
                  + (retry.Count > 0 ? $" {retry.Count} face(s) without slots stay selected." : "");

        // Nothing was cut anywhere: everything stays as it was.
        if (left.Count == jobs.Count)
        {
            return;
        }

        _slots.Clear();
        _otherSlotFaces.Clear();
        _selectedSlotId = null;
        _slotFace = retry.Count > 0 ? retry[0].Face : null; // cut faces have changed; select them again for more slots
        if (retry.Count > 0)
        {
            _slots.AddRange(retry[0].Slots);
            _otherSlotFaces.AddRange(retry.Skip(1).Select(job => (job.Id > 0 ? job.Id : _nextSlotFaceId++, job.Face)));
            RecheckSlots();
            SortSlots();
        }
    }

    /// <summary>
    /// The slots for the dashboard (with a warning when one does not fit), each with where its sketch will measure
    /// it from and its outlines.
    /// </summary>
    public SlotInfo[] DescribeSlots() => _slots.Select((slot, index) => Info(slot, SlotName(index), slot.Id == _selectedSlotId)).ToArray();

    /// <summary>While placing: the slot a click would add, for the dashboard's slot view (null otherwise).</summary>
    public SlotInfo? DescribeSlotHover() =>
        _placingSlots && _slotFace is not null && _slotHover is { } hover ? Info(NewSlot(0, hover.U, hover.V), "+", false) : null;

    /// <summary>What a slot with the Slots card's settings is measured from (null without a slot face).</summary>
    public SlotMeasure? SlotCardMeasure => _slotFace is null ? null : Measure(NewSlot(0, 0, 0));

    /// <summary>The face slots are placed on, for the dashboard (null when none).</summary>
    public string? SlotFaceName => _slotFace?.Name;

    /// <summary>The slot face with its references and outline, for the dashboard's slot view (null when none).</summary>
    public SlotFaceInfo? SlotFaceInfo => _slotFace?.Info;

    private SlotInfo Info(FaceSlot slot, string name, bool selected) => new(slot.Id, name, slot.U, slot.V,
        slot.Shape.ToString(), slot.AlongBar, slot.LengthMm, slot.WidthMm, slot.CountAlong, slot.SpacingAlongMm,
        slot.CountAcross, slot.SpacingAcrossMm, selected, slot.Warning, slot.CentreOnHeight, slot.MeasureAlong.ToString(),
        slot.MeasureAcross.ToString(), Measure(slot),
        SlotGeometry.FaceOutlines(slot, 12)
            .Select(outline => outline.SelectMany(p => new[] { Math.Round(p.U, 3), Math.Round(p.V, 3) }).ToArray())
            .ToArray());

    /// <summary>
    /// Where the slot's sketch will measure its first cut-out from, and the two distances: from the same
    /// <see cref="FaceReferences"/> that <see cref="SlotSketch"/> dimensions it from.
    /// </summary>
    private SlotMeasure Measure(FaceSlot slot)
    {
        var seed = SlotGeometry.Instances(slot)[0];
        var (extentAlong, extentAcross) = SlotGeometry.Extent(slot);
        var references = _slotFace?.References ?? FaceReferences.None;
        var end = references.AlongDatum(slot.MeasureAlong);
        var across = references.AcrossDatum(slot.MeasureAcross);
        var onCentreLine = across is { Datum: SlotAcrossDatum.CentreLine } centreLine
                           && Math.Abs(seed.V - centreLine.V) < FaceReferences.OnCentreLineMm;
        return new SlotMeasure(seed.U, seed.V, extentAlong, extentAcross,
            end is null ? null : end.Side < 0 ? "start" : "end", end?.AtBend ?? false, end?.CornerU,
            end is null ? null : Math.Abs(seed.U - end.CornerU),
            across?.Datum.ToString(), across?.V, across is { } datum ? Math.Abs(seed.V - datum.V) : null, onCentreLine);
    }

    /// <summary>
    /// The slot moved so that its first cut-out is <paramref name="alongMm"/> from the end of the face it is measured
    /// from (into the face; from the middle of the face when it has no such end) and <paramref name="acrossMm"/> from
    /// its long edge (into the face) or centre line (on the side it is on now; a negative distance puts it on the other
    /// side). Null keeps that coordinate; a slot centred on the bar height stays centred. The inverse of <see cref="Measure"/>.
    /// </summary>
    private FaceSlot Positioned(FaceSlot slot, double? alongMm, double? acrossMm)
    {
        var references = _slotFace?.References ?? FaceReferences.None;
        var u = slot.U; // the first cut-out is at U along the bar …
        if (alongMm is double along)
        {
            u = references.AlongDatum(slot.MeasureAlong) is { } end ? end.CornerU - end.Side * along : along;
        }

        var v = slot.V; // … and, unless centred, at V across it
        if (acrossMm is double across && !slot.CentreOnHeight)
        {
            v = references.AcrossDatum(slot.MeasureAcross) is not { } datum ? across : datum.Datum switch
            {
                SlotAcrossDatum.LowerEdge => datum.V + across,
                SlotAcrossDatum.UpperEdge => datum.V - across,
                _ => datum.V + (slot.V < datum.V - FaceReferences.OnCentreLineMm ? -across : across),
            };
        }

        return slot with { U = u, V = v };
    }

    /// <summary>"2 in from the bend corner (start of the face), on the centre line", for messages.</summary>
    private string DescribePosition(FaceSlot slot)
    {
        var measure = Measure(slot);
        var along = measure.AlongMm is double alongMm
            ? $"{FormatLength(alongMm)} from the {(measure.AlongAtBend ? "bend corner" : "bar end")} ({measure.AlongEnd} of the face)"
            : $"{FormatLength(slot.U)} along the face from its middle";
        var across = measure.OnCentreLine ? "on the centre line"
            : measure.AcrossMm is double acrossMm ? $"{FormatLength(acrossMm)} from the {AcrossName(measure.AcrossFrom)}"
            : null;
        return across is null ? along : $"{along}, {across}";
    }

    private static string AcrossName(string? datum) => datum switch
    {
        nameof(SlotAcrossDatum.LowerEdge) => "lower edge",
        nameof(SlotAcrossDatum.UpperEdge) => "upper edge",
        _ => "centre line",
    };

    /// <summary>
    /// Reads the selected faces (Num / or Use selected face) and starts placing slots on it. The dashboard's slot view
    /// shows the face turned as it looks in SOLIDWORKS now. With several faces, slots are placed on the one that
    /// already has them, else the last selected, and the others get the same slots.
    /// </summary>
    private void LockSlotFace(ModelDoc2 model, ViewProjection projection)
    {
        var selection = (SelectionMgr)model.SelectionManager;
        if (selection.GetSelectedObjectCount2(-1) == 0 && _slotFace is not null)
        {
            _slotFace.NoteScreenDirections(projection.ModelToView);
            SetSlotMode(true); // nothing selected: carry on with the face already chosen
            return;
        }

        // ACROSS up the screen as it is now (upper edge = the one that looks higher), unless this is the face the
        // slots are already on: that keeps its directions.
        var old = _slotFace;
        var faces = SlotFace.AllFromSelection(model, projection.Math, _documentKey ?? "", _plane?.Normal, projection.ModelToView,
            _slots.Count > 0 && old is not null ? [old] : [], out var ignored, out var repeated, out var error);
        if (faces is null)
        {
            _notice = error;
            return;
        }

        var face = old is null ? faces[0] : faces.FirstOrDefault(old.IsSamePlace) ?? faces[0];
        var same = old is not null && old.IsSamePlace(face);
        var dropped = same ? 0 : _slots.Count;
        if (!same)
        {
            _slots.Clear();
            _selectedSlotId = null;
        }

        foreach (var each in faces)
        {
            each.NoteScreenDirections(projection.ModelToView);
        }

        _slotFace = face;
        _otherSlotFaces.Clear();
        _otherSlotFaces.AddRange(faces.Where(other => other != face).Select(other => (_nextSlotFaceId++, other)));
        RecheckSlots();
        model.ClearSelection2(true);
        SetSlotMode(true);
        _notice = $"Placing slots on the {face.Name}"
                  + (_otherSlotFaces.Count > 0 ? $" (the one with the arrows); {_otherSlotFaces.Count} more face(s) get the same slots" : "")
                  + (dropped > 0 ? $" ({dropped} slot(s) on the previous face were discarded)" : "") + "."
                  + SelectionNote(ignored, repeated);
    }

    /// <summary>"Add faces": the selected faces get the same slots too; the slot face and its slots stay.</summary>
    private void AddSlotFaces(ModelDoc2 model, ViewProjection projection)
    {
        if (_slotFace is not { } main)
        {
            LockSlotFace(model, projection);
            return;
        }

        var faces = SlotFace.AllFromSelection(model, projection.Math, _documentKey ?? "", _plane?.Normal, projection.ModelToView,
            [], out var ignored, out var repeated, out var error);
        if (faces is null)
        {
            _notice = error;
            return;
        }

        var added = 0;
        foreach (var face in faces)
        {
            if (main.IsSameCut(face) || _otherSlotFaces.Any(other => other.Face.IsSameCut(face)))
            {
                repeated++;
                continue;
            }

            face.NoteScreenDirections(projection.ModelToView);
            _otherSlotFaces.Add((_nextSlotFaceId++, face));
            added++;
        }

        RecheckSlots();
        model.ClearSelection2(true);
        _notice = $"Added {added} face(s): the slots will be cut in {1 + _otherSlotFaces.Count} face(s)." + SelectionNote(ignored, repeated);
    }

    private static string SelectionNote(int ignored, int repeated) =>
        (repeated > 0 ? $" {repeated} left out: already selected, or another copy of the same part (cutting one changes every copy)." : "")
        + (ignored > 0 ? $" {ignored} selected item(s) ignored: not a flat face." : "");

    /// <summary>
    /// The face position (mm from the middle of the face) under the cursor, along the bar and across its height:
    /// snapped to reference geometry (bolt-hole centres, edges …) like route points, else onto the face's centre
    /// line when within a few pixels of it, else rounded to the length step. With Centre on the bar height only
    /// the position along the bar follows the cursor. Raw is the unsnapped position.
    /// </summary>
    private (double U, double V, double RawU, double RawV)? SlotPosition(ViewProjection projection, double px, double py,
        out ReferenceSnap? snap)
    {
        const double centreLinePixels = 10; // a little under the reference snap radius (12 px)
        snap = null;
        if (_slotFace is not { } face)
        {
            return null;
        }

        var plane = new RoutePlane(face.Origin, face.Along, face.Height, face.Normal);
        if (IntersectPlane(projection, px, py, plane) is not Vec2 raw)
        {
            return null;
        }

        var point = SnapToReferences(projection, px, py, raw, out snap, plane);
        var (u, v) = (point.X * 1000, point.Y * 1000);
        if (snap is null)
        {
            var onCentreLine = projection.ModelToView(face.ToModel(u, 0));
            if (Math.Sqrt((onCentreLine.X - px) * (onCentreLine.X - px) + (onCentreLine.Y - py) * (onCentreLine.Y - py)) <= centreLinePixels)
            {
                v = 0;
            }

            if (Settings.LengthStepMm > 0)
            {
                u = Math.Round(u / Settings.LengthStepMm) * Settings.LengthStepMm;
                v = Math.Round(v / Settings.LengthStepMm) * Settings.LengthStepMm;
            }
        }

        if (SlotDefaults.CentreOnHeight)
        {
            v = 0;
        }

        return (u, v, raw.X * 1000, raw.Y * 1000);
    }

    private void AddSlot(double u, double v) => AddSlot(NewSlot(_nextSlotId++, u, v));

    private void AddSlot(FaceSlot newSlot)
    {
        var slot = Checked(newSlot);
        _slots.Add(slot);
        SortSlots();
        _selectedSlotId = slot.Id; // the card edits the new slot: set its pattern next
        _notice = $"Added {SlotName(_slots.IndexOf(slot))} ({Describe(slot)}), {DescribePosition(slot)}"
                  + (slot.CentreOnHeight ? " (centred on the height)" : "")
                  + ". The Slots card now edits it." + WarningSuffix(slot);
    }

    /// <summary>A slot at (u, v) with the card's settings.</summary>
    private FaceSlot NewSlot(int id, double u, double v)
    {
        var d = SlotDefaults;
        return new FaceSlot(id, u, d.CentreOnHeight ? 0 : v, d.Shape, d.AlongBar, d.LengthMm, d.WidthMm,
            Math.Max(1, d.CountAlong), d.SpacingAlongMm, Math.Max(1, d.CountAcross), d.SpacingAcrossMm, d.CentreOnHeight)
        {
            MeasureAlong = d.MeasureAlong,
            MeasureAcross = d.MeasureAcross,
        };
    }

    /// <summary>The slot with the card's shape, size, direction and pattern (its position stays).</summary>
    private static FaceSlot WithSettings(FaceSlot slot, SlotSettings d)
    {
        // Centring puts the rows in the middle of the face height; turning it off keeps the first row where it is.
        var v = d.CentreOnHeight ? 0 : slot.CentreOnHeight ? SlotGeometry.Instances(slot)[0].V : slot.V;
        return slot with
        {
            V = v,
            Shape = d.Shape,
            AlongBar = d.AlongBar,
            LengthMm = d.LengthMm,
            WidthMm = d.WidthMm,
            CountAlong = Math.Max(1, d.CountAlong),
            SpacingAlongMm = d.SpacingAlongMm,
            CountAcross = Math.Max(1, d.CountAcross),
            SpacingAcrossMm = d.SpacingAcrossMm,
            CentreOnHeight = d.CentreOnHeight,
            MeasureAlong = d.MeasureAlong,
            MeasureAcross = d.MeasureAcross,
        };
    }

    /// <summary>
    /// True when both have the same shape, size, direction, pattern, position and references (lengths within
    /// 1e-6 mm).
    /// </summary>
    private static bool SameLayout(FaceSlot a, FaceSlot b)
    {
        static bool Near(double x, double y) => Math.Abs(x - y) < 1e-6;
        return a.Shape == b.Shape && a.AlongBar == b.AlongBar && a.CentreOnHeight == b.CentreOnHeight
               && a.MeasureAlong == b.MeasureAlong && a.MeasureAcross == b.MeasureAcross
               && a.CountAlong == b.CountAlong && a.CountAcross == b.CountAcross
               && Near(a.U, b.U) && Near(a.V, b.V) && Near(a.LengthMm, b.LengthMm) && Near(a.WidthMm, b.WidthMm)
               && Near(a.SpacingAlongMm, b.SpacingAlongMm) && Near(a.SpacingAcrossMm, b.SpacingAcrossMm);
    }

    /// <summary>The slot with why it does not fit, if so, on the slot face or on any other face that gets it.</summary>
    private FaceSlot Checked(FaceSlot slot)
    {
        var warning = _slotFace?.Check(slot);
        foreach (var (_, other) in _otherSlotFaces)
        {
            if (warning is not null || _slotFace is null)
            {
                break;
            }

            var problem = _slotFace.CopyTo(other, slot, out var reason) is { } copy ? other.Check(copy) : reason;
            warning = problem is null ? null : $"on the {other.Name}, {problem}";
        }

        return slot with { Warning = warning };
    }

    private void SortSlots() => _slots.Sort((a, b) => a.U != b.U ? a.U.CompareTo(b.U) : a.V.CompareTo(b.V));

    /// <summary>Slots are named S1, S2, … along the face.</summary>
    private static string SlotName(int index) => $"S{index + 1}";

    private static string WarningSuffix(FaceSlot slot) => slot.Warning is string warning ? $" Check it: {warning}." : "";

    /// <summary>"3/4 in × 7/16 in slot along the bar, 4 along @ 1.5 in", for messages.</summary>
    private string Describe(FaceSlot slot)
    {
        var direction = slot.AlongBar ? "along" : "across";
        var text = slot.Shape switch
        {
            _ when SlotGeometry.IsRound(slot) => $"Ø {FormatLength(slot.WidthMm)} hole",
            SlotShape.Slot => $"{FormatLength(slot.LengthMm)} × {FormatLength(slot.WidthMm)} slot {direction} the bar",
            SlotShape.Rectangle => $"{FormatLength(slot.LengthMm)} × {FormatLength(slot.WidthMm)} rectangle {direction} the bar",
            _ => $"{FormatLength(slot.WidthMm)} square",
        };
        if (slot.CountAlong > 1)
        {
            text += $", {slot.CountAlong} along @ {FormatLength(Math.Abs(slot.SpacingAlongMm))}"
                    + (slot.SpacingAlongMm < 0 ? " (flipped)" : "");
        }

        if (slot.CountAcross > 1)
        {
            text += $", {slot.CountAcross} across @ {FormatLength(Math.Abs(slot.SpacingAcrossMm))}"
                    + (slot.SpacingAcrossMm < 0 && !slot.CentreOnHeight ? " (flipped)" : "");
        }

        return text;
    }

    /// <summary>
    /// Slot outlines (every pattern instance), the slot face with what the Slots card's slot is measured from
    /// (red) and, while placing, the slot a click would add (whether it sits on the face's centre line, and its
    /// distances from those references).
    /// </summary>
    private (SlotOverlay[] Slots, SlotFaceOverlay? Face, PointF? Hover, PointF[][]? HoverOutlines, bool HoverCentred, string? HoverLabel)
        BuildSlotOverlays(ViewProjection projection)
    {
        if (_slotFace is not { } face)
        {
            return ([], null, null, null, false, null);
        }

        PointF[][] OutlinesOn(SlotFace on, FaceSlot slot) => SlotGeometry.FaceOutlines(slot, 6)
            .Select(outline => outline.Select(p => projection.Normalize(on.ToModel(p.U, p.V))).ToArray())
            .ToArray();
        PointF[][] Outlines(FaceSlot slot) => OutlinesOn(face, slot);

        var slots = _slots.Select((slot, index) =>
        {
            var seed = SlotGeometry.Instances(slot)[0];
            return new SlotOverlay(slot.Id, SlotName(index), projection.Normalize(face.ToModel(seed.U, seed.V)),
                Outlines(slot), slot.Warning is not null, slot.Id == _selectedSlotId);
        }).Concat(_otherSlotFaces.SelectMany(other => _slots.Select((slot, index) =>
        {
            // The same slots on the other faces.
            if (face.CopyTo(other.Face, slot, out _) is not { } copy)
            {
                return null;
            }

            var seed = SlotGeometry.Instances(copy)[0];
            return new SlotOverlay(slot.Id, SlotName(index), projection.Normalize(other.Face.ToModel(seed.U, seed.V)),
                OutlinesOn(other.Face, copy), slot.Warning is not null, slot.Id == _selectedSlotId);
        })).OfType<SlotOverlay>()).ToArray();

        var edges = face.Edges.Concat(_otherSlotFaces.SelectMany(other => other.Face.Edges)).Select(edge => new[] { projection.Normalize(edge.A), projection.Normalize(edge.B) }).ToArray();
        var origin = projection.Normalize(face.Origin);
        var faceOverlay = new SlotFaceOverlay(edges,
            [origin, projection.Normalize(face.ToModel(Math.Max(5, face.HalfLengthMm * 0.5), 0))],
            [origin, projection.Normalize(face.ToModel(0, Math.Max(5, face.HalfHeightMm * 0.6)))],
            [projection.Normalize(face.ToModel(-face.HalfLengthMm, 0)), projection.Normalize(face.ToModel(face.HalfLengthMm, 0))],
            DatumLines(face, projection));
        if (!_placingSlots || _slotHover is not { } hover)
        {
            return (slots, faceOverlay, null, null, false, null);
        }

        var hoverSlot = NewSlot(0, hover.U, hover.V);
        return (slots, faceOverlay, projection.Normalize(face.ToModel(hover.U, hover.V)),
            [.. Outlines(hoverSlot), .. _otherSlotFaces.SelectMany(other =>
                face.CopyTo(other.Face, hoverSlot, out _) is { } copy ? OutlinesOn(other.Face, copy) : [])],
            Math.Abs(hover.V) < 1e-9, HoverLabel(hoverSlot));
    }

    /// <summary>
    /// What a slot with the Slots card's settings is measured from, as red lines over SOLIDWORKS: the bend corner
    /// (virtual sharp, where the face's plane meets the next leg) or bar end across the bar, and the centre line or
    /// long edge along it.
    /// </summary>
    private SlotDatumLine[] DatumLines(SlotFace face, ViewProjection projection)
    {
        PointF[] Line(double u1, double v1, double u2, double v2) =>
            [projection.Normalize(face.ToModel(u1, v1)), projection.Normalize(face.ToModel(u2, v2))];

        var references = face.References;
        var lines = new List<SlotDatumLine>();
        if (references.AlongDatum(SlotDefaults.MeasureAlong) is { } end)
        {
            lines.Add(new SlotDatumLine(Line(end.CornerU, end.LowV - 3, end.CornerU, end.HighV + 3), false,
                end.AtBend ? "FROM BEND CORNER" : "FROM BAR END"));
        }

        if (references.AcrossDatum(SlotDefaults.MeasureAcross) is { } across)
        {
            var (from, to) = (references.Start?.U ?? -face.HalfLengthMm, references.End?.U ?? face.HalfLengthMm);
            lines.Add(new SlotDatumLine(Line(from, across.V, to, across.V), across.Datum == SlotAcrossDatum.CentreLine,
                $"FROM {AcrossName(across.Datum.ToString()).ToUpperInvariant()}"));
        }

        return lines.ToArray();
    }

    /// <summary>"+ SLOT · 2 in from bend corner · on centre line": the slot a click would add, and where it would be measured from.</summary>
    private string HoverLabel(FaceSlot slot)
    {
        var measure = Measure(slot);
        var label = "+ SLOT";
        if (measure.AlongMm is double alongMm)
        {
            label += $" · {FormatLength(alongMm)} from {(measure.AlongAtBend ? "bend corner" : "bar end")}";
        }

        if (measure.OnCentreLine)
        {
            label += " · on centre line";
        }
        else if (measure.AcrossMm is double acrossMm)
        {
            label += $" · {FormatLength(acrossMm)} from {AcrossName(measure.AcrossFrom)}";
        }

        return label;
    }

    private string FormatLength(double millimetres) => Settings.UseInches
        ? $"{(millimetres / 25.4).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} in"
        : $"{millimetres.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)} mm";

    /// <summary>What the last line offset was applied to, so Switch direction can mirror it.</summary>
    private sealed record LineOffsetTarget(int Segment, bool WholeRoute, ReferenceLine Line);

    private LineOffsetTarget? _lineOffsetTarget;

    /// <summary>True once a line offset was applied (Switch direction is then available).</summary>
    public bool HasLineOffsetTarget => _lineOffsetTarget is not null;

    /// <summary>
    /// Edit mode (click a segment): moves segment <paramref name="index"/> sideways so it lies at the
    /// line offset from the nearest parallel reference line, on the side it is already on. Its two end
    /// points move; the neighbouring segments stretch.
    /// </summary>
    public void OffsetSegmentFromReference(int index)
    {
        if (!_editMode)
        {
            _notice = "Turn on edit mode to offset a segment from a reference line.";
            return;
        }

        ApplyLineOffset(index, null, wholeRoute: false, flip: false);
    }

    /// <summary>
    /// "Apply to route": moves the whole route sideways (in the drawing plane) so its run that is
    /// parallel and closest to a reference line lies at the line offset from it. Applying again keeps
    /// the same run and line, so a changed offset value is easy to try.
    /// </summary>
    public void OffsetRouteFromReference()
    {
        if (_plane is not RoutePlane plane || _points.Count < 2)
        {
            _notice = "Draw a route first.";
            return;
        }

        if (_lineOffsetTarget is { WholeRoute: true } last && last.Segment + 1 < _points.Count)
        {
            ApplyLineOffset(last.Segment, last.Line, wholeRoute: true, flip: false);
            return;
        }

        // The route run and reference line that are parallel and closest to each other.
        int? bestSegment = null;
        var bestDistance = double.MaxValue;
        for (var i = 0; i + 1 < _points.Count; i++)
        {
            if (FindParallelLine(plane, i, null) is { } found && Math.Abs(found.Signed) < bestDistance)
            {
                bestDistance = Math.Abs(found.Signed);
                bestSegment = i;
            }
        }

        if (bestSegment is not int segment)
        {
            _notice = _references.Lines.Count == 0
                ? "Add a reference line (edge, axis or sketch line) first."
                : "No route segment is parallel to a reference line.";
            return;
        }

        ApplyLineOffset(segment, null, wholeRoute: true, flip: false);
    }

    /// <summary>"Switch direction": puts the last offset segment / route on the other side of its reference line.</summary>
    public void SwitchLineOffsetDirection()
    {
        if (_lineOffsetTarget is not { } last || last.Segment + 1 >= _points.Count)
        {
            _notice = "Apply a line offset first (Apply to route, or click a segment in edit mode).";
            return;
        }

        ApplyLineOffset(last.Segment, last.Line, last.WholeRoute, flip: true);
    }

    private void ApplyLineOffset(int index, ReferenceLine? preferredLine, bool wholeRoute, bool flip)
    {
        if (_plane is not RoutePlane plane || index < 0 || index + 1 >= _points.Count)
        {
            return;
        }

        if (FindParallelLine(plane, index, preferredLine) is not { } found)
        {
            _notice = _references.Lines.Count == 0
                ? "Add a reference line (edge, axis or sketch line) first."
                : $"No reference line is parallel to segment {index + 1}.";
            return;
        }

        var offset = Settings.ReferenceLineOffsetMm / 1000d;
        var side = found.Signed < 0 ? -1d : 1d;
        if (flip)
        {
            side = -side;
        }

        var amount = side * offset - found.Signed;
        var shift = new Vec2(found.Normal.X * amount, found.Normal.Y * amount);
        if (wholeRoute)
        {
            for (var i = 0; i < _points.Count; i++)
            {
                _points[i] = _points[i] + shift;
            }
        }
        else
        {
            var movedA = _points[index] + shift;
            var movedB = _points[index + 1] + shift;
            if ((index > 0 && (movedA - _points[index - 1]).Length < MinimumSegmentMetres)
                || (index + 2 < _points.Count && (movedB - _points[index + 2]).Length < MinimumSegmentMetres))
            {
                _notice = "That offset would make a route point overlap its neighbour.";
                return;
            }

            _points[index] = movedA;
            _points[index + 1] = movedB;
        }

        _livePoint = _drawing ? _points[^1] : null;
        _lineOffsetTarget = new LineOffsetTarget(index, wholeRoute, found.Line);
        var what = wholeRoute ? "Route" : $"Segment {index + 1}";
        _notice = $"{what} is {Settings.ReferenceLineOffsetMm:0.###} mm from the reference line"
            + (flip ? " (direction switched)." : ".");
    }

    /// <summary>
    /// The reference line parallel to segment <paramref name="index"/> (in the drawing plane) that is
    /// closest to it, or <paramref name="preferred"/> when it is still active and parallel. Signed is the
    /// segment midpoint's distance along Normal (the line's left normal in the plane).
    /// </summary>
    private (ReferenceLine Line, Vec2 Normal, double Signed)? FindParallelLine(RoutePlane plane, int index, ReferenceLine? preferred)
    {
        var a = _points[index];
        var b = _points[index + 1];
        var direction = b - a;
        if (direction.Length < MinimumSegmentMetres)
        {
            return null;
        }

        direction = new Vec2(direction.X / direction.Length, direction.Y / direction.Length);
        var middle = new Vec2((a.X + b.X) / 2, (a.Y + b.Y) / 2);
        var parallelTolerance = Math.Sin(1 * Math.PI / 180);

        (ReferenceLine Line, Vec2 Normal, double Signed)? best = null;
        foreach (var line in _references.Lines)
        {
            if (!TryProjectLine(plane, line, out var start, out var lineDirection)
                || Math.Abs(Cross(direction, lineDirection)) > parallelTolerance)
            {
                continue;
            }

            var normal = new Vec2(-lineDirection.Y, lineDirection.X);
            var signed = Dot(normal, middle - start);
            if (preferred is ReferenceLine wanted && line == wanted)
            {
                return (line, normal, signed);
            }

            if (best is null || Math.Abs(signed) < Math.Abs(best.Value.Signed))
            {
                best = (line, normal, signed);
            }
        }

        return best;
    }

    /// <summary>
    /// Moves route point <paramref name="index"/> to the cursor (view pixels) on the drawing plane.
    /// Reference snaps apply; otherwise the point lines up horizontally / vertically with its
    /// neighbours when within the snap radius, so straight runs stay straight. Returns the index if moved.
    /// </summary>
    private int? DragPoint(ViewProjection projection, int index, double viewX, double viewY)
    {
        if (_plane is not RoutePlane plane || index < 0 || index >= _points.Count
            || IntersectPlane(projection, viewX, viewY) is not Vec2 raw)
        {
            return null;
        }

        var moved = SnapToReferences(projection, viewX, viewY, raw, out _snap);
        if (_snap is null or { Kind: "track" })
        {
            var metresPerPixel = (projection.ViewToModel(1, 0, 0) - projection.ViewToModel(0, 0, 0)).Length;
            var tolerance = 12 * metresPerPixel;
            var alignedX = _snap is not null && Math.Abs(moved.X - raw.X) > 1e-12;
            var alignedY = _snap is not null && Math.Abs(moved.Y - raw.Y) > 1e-12;
            var trackFrom = new List<Vec3>(_snap?.TrackFrom ?? []);
            foreach (var neighbour in new[] { index - 1, index + 1 })
            {
                if (neighbour < 0 || neighbour >= _points.Count)
                {
                    continue;
                }

                var other = _points[neighbour];
                if (!alignedX && Math.Abs(other.X - moved.X) < tolerance)
                {
                    moved = moved with { X = other.X };
                    alignedX = true;
                    trackFrom.Add(plane.ToModel(other));
                }

                if (!alignedY && Math.Abs(other.Y - moved.Y) < tolerance)
                {
                    moved = moved with { Y = other.Y };
                    alignedY = true;
                    trackFrom.Add(plane.ToModel(other));
                }
            }

            if (trackFrom.Count > 0)
            {
                _snap = new ReferenceSnap("track", plane.ToModel(moved), trackFrom.ToArray());
            }
        }

        if ((index > 0 && (moved - _points[index - 1]).Length < MinimumSegmentMetres)
            || (index + 1 < _points.Count && (moved - _points[index + 1]).Length < MinimumSegmentMetres))
        {
            return null;
        }

        _points[index] = moved;
        _livePoint = null;
        return index;
    }

    /// <summary>A reference line projected onto the drawing plane: a point on it and its unit direction.</summary>
    private static bool TryProjectLine(RoutePlane plane, ReferenceLine line, out Vec2 start, out Vec2 direction)
    {
        start = plane.ToPlane(line.Start);
        var delta = plane.ToPlane(line.End) - start;
        var length = delta.Length;
        direction = length > 1e-9 ? new Vec2(delta.X / length, delta.Y / length) : default;
        return length > 1e-9; // a line normal to the plane has no in-plane direction
    }

    private static double Cross(Vec2 a, Vec2 b) => a.X * b.Y - a.Y * b.X;

    private static double Dot(Vec2 a, Vec2 b) => a.X * b.X + a.Y * b.Y;

    /// <summary>The segment being drawn is limited to horizontal/vertical.</summary>
    private bool StraightSegmentActive => Settings.MouseModes && !_segmentAngled;

    /// <summary>Right clicks are taken from SOLIDWORKS only while a line is being drawn.</summary>
    public bool CaptureRightClick => Settings.MouseModes && _drawing && PlacingPointsActive && !_editMode;

    /// <summary>Clicks place route points only when the switch is on and nothing is being selected.</summary>
    private bool PlacingPointsActive => _placingPoints && !_pickingPlane && !_pickingReferences && !_editMode && !_placingSlots;

    /// <summary>
    /// Num * / "Placing points": turn point placing off to click freely in SOLIDWORKS. When placing is
    /// off for any reason (switch, reference mode, plane picking, edit mode), it turns placing back on
    /// and leaves that mode: reference mode finishes (adding anything still selected), plane picking is
    /// cancelled and edit mode ends.
    /// </summary>
    public void TogglePlacingPoints()
    {
        if (PlacingPointsActive)
        {
            _placingPoints = false;
            _notice = "Placing points OFF: clicks only select in SOLIDWORKS. Num * turns it back on.";
            return;
        }

        _placingPoints = true;
        if (_pickingPlane)
        {
            CancelPlanePicking();
        }

        if (_editMode)
        {
            SetEditMode(false);
        }

        _placingSlots = false;
        _resumeSlotsAfterReferencePick = false;
        _slotHover = null;

        if (_pickingReferences)
        {
            _confirmReferencesRequested = true; // finished on the next update (needs the model)
        }

        _notice = _finished
            ? "Placing points ON. The line is finished: press Continue (Num 3) to add points, or Clear (Num 4) to start a new one."
            : "Placing points ON: clicks add route points.";
    }

    public void SetReferenceGroupEnabled(int id, bool enabled) => _references.SetEnabled(id, enabled);

    /// <summary>Re-orients the current plane's horizontal/vertical (after the axis setting changes).</summary>
    public void RequestRealign() => _realignRequested = true;

    /// <summary>
    /// Rebuilds the plane axes (same plane, same points in space) and re-expresses the route in the
    /// new axes, so an existing route keeps its geometry.
    /// </summary>
    private void RealignPlane(ViewProjection projection)
    {
        if (_plane is not RoutePlane old)
        {
            return;
        }

        var aligned = BuildPlane(projection, old.Origin, old.Normal, projection.Width / 2, projection.Height / 2);
        if (aligned is null || (aligned.Horizontal - old.Horizontal).Length < 1e-9 && (aligned.Vertical - old.Vertical).Length < 1e-9)
        {
            return;
        }

        for (var i = 0; i < _points.Count; i++)
        {
            _points[i] = aligned.ToPlane(old.ToModel(_points[i]));
        }

        if (_livePoint is Vec2 live)
        {
            _livePoint = aligned.ToPlane(old.ToModel(live));
        }

        _plane = aligned;
    }

    /// <summary>ADD (Num Enter / button): adds the current SOLIDWORKS selection as a new reference group.</summary>
    public void AddSelectedReferences() => _addReferencesRequested = true;

    /// <summary>Adds the selection as a group and clears the SOLIDWORKS selection for the next one.</summary>
    private bool AddSelectionAsReferenceGroup(ModelDoc2 model, MathUtility math, bool quietWhenEmpty)
    {
        var (added, ignored) = _references.AddSelection(model, math);
        if (added == 0)
        {
            if (!quietWhenEmpty)
            {
                _notice = ignored > 0
                    ? "The selection has no usable geometry (use vertices, edges, axes, points or sketch entities)."
                    : "Select reference geometry in SOLIDWORKS first, then press ADD.";
            }

            return false;
        }

        model.ClearSelection2(true);
        _notice = $"Added Ref {_references.Describe()[^1].Id} ({added} item(s){(ignored > 0 ? $", {ignored} ignored" : "")}). " +
                  (_pickingReferences ? "Select more and press ADD again, or Num + when done." : "The cursor snaps to it.");
        return true;
    }

    public void RemoveReferenceGroup(int id)
    {
        _references.Remove(id);
        _snap = null;
    }

    /// <summary>
    /// Num + / "Pick references": the first press starts selecting construction geometry
    /// (clicks only select in SOLIDWORKS, no points); the second press adds the selection.
    /// </summary>
    public void ToggleReferencePicking()
    {
        if (_pickingReferences)
        {
            _confirmReferencesRequested = true;
            return;
        }

        CancelPlanePicking();
        _resumeSlotsAfterReferencePick = _placingSlots;
        _placingSlots = false;
        _pickingReferences = true;
        _resumeAfterReferencePick = _drawing;
        _notice = null;
        Pause();
    }

    public void CancelReferencePicking()
    {
        _pickingReferences = false;
        _confirmReferencesRequested = false;
        _notice = null;
        if (_resumeAfterReferencePick)
        {
            Continue();
        }

        ResumeSlotPlacing();
    }

    /// <summary>After reference mode: back to placing slots if that was going on (keeps the message shown).</summary>
    private void ResumeSlotPlacing()
    {
        if (_resumeSlotsAfterReferencePick && _slotFace is not null)
        {
            var notice = _notice;
            SetSlotMode(true);
            _notice = notice;
        }

        _resumeSlotsAfterReferencePick = false;
    }

    /// <summary>Num − : forget all construction references.</summary>
    public void ClearReferences()
    {
        _references.Clear();
        _snap = null;
        _notice = "Reference geometry cleared.";
    }

    public ModelRouteFrame Update(CursorFrame cursor)
    {
        CheckMovedSlots();
        if (!cursor.SolidWorksWindowDetected)
        {
            return EmptyFrame("Start SOLIDWORKS and open a model to start drawing.");
        }

        try
        {
            var application = GetRunningApplication();
            var model = application.ActiveDoc as ModelDoc2;
            if (model is null)
            {
                return EmptyFrame("Open a model in SOLIDWORKS to start drawing.");
            }

            var view = model.ActiveView as ModelView;
            if (view is null)
            {
                return EmptyFrame("The active SOLIDWORKS model view is unavailable.");
            }

            // Every COM call into a large SOLIDWORKS session costs milliseconds, so per-document and
            // per-view values are only re-read when the document or view object changes.
            if (!ReferenceEquals(model, _cachedModel))
            {
                _cachedModel = model;
                // Thickness side / width placement are remembered separately for parts and assemblies.
                Busbar.InAssembly = model is AssemblyDoc;
                var documentKey = $"{model.GetPathName()}|{model.GetTitle()}";
                if (_documentKey is not null && _documentKey != documentKey)
                {
                    ReleasePlane();
                    ResetProfiles();     // stored profiles are in the previous document's coordinates
                    ReleaseSlotFace();   // the slot face belongs to the previous document
                    _edited = null;      // so does the busbar being edited
                    _references.Clear(); // references are in the previous document's coordinates
                }
                _documentKey = documentKey;
            }

            if (!ReferenceEquals(view, _cachedView) || !IsWindow(_cachedViewWindow))
            {
                _cachedView = view;
                _cachedViewWindow = new IntPtr(view.GetViewHWndx64());
            }

            var viewWindow = _cachedViewWindow;
            if (viewWindow == IntPtr.Zero || !GetClientRect(viewWindow, out var clientRect))
            {
                return EmptyFrame("Could not read the SOLIDWORKS graphics view.");
            }

            var viewWidth = Math.Max(1, clientRect.Right - clientRect.Left);
            var viewHeight = Math.Max(1, clientRect.Bottom - clientRect.Top);
            var viewOrigin = new NativePoint { X = clientRect.Left, Y = clientRect.Top };
            if (!ClientToScreen(viewWindow, ref viewOrigin))
            {
                return EmptyFrame("Could not locate the SOLIDWORKS graphics view.");
            }

            var viewBounds = new Rectangle(viewOrigin.X, viewOrigin.Y, viewWidth, viewHeight);
            // One COM round trip for the view matrix; all projection maths is then done locally.
            var mathUtility = _mathUtility ??= (MathUtility)application.GetMathUtility();
            var projection = new ViewProjection(mathUtility, ToDoubleArray(view.Transform.ArrayData), viewWidth, viewHeight);

            var cursorInView = cursor.SolidWorksForeground && cursor.CursorInsideSolidWorksWindow
                && Contains(viewBounds, cursor.ScreenX, cursor.ScreenY);

            // The input hook only reports keys pressed while the cursor is over the graphics
            // view, so typing in PropertyManager boxes never edits the route.
            foreach (var key in cursor.Keys)
            {
                switch (key)
                {
                    case RouteKey.Undo: Undo(); break;
                    case RouteKey.Pause: Pause(); break;
                    case RouteKey.Escape:
                        // Esc: leave plane/reference selection, otherwise stop drawing (same as Num 0).
                        if (_pickingPlane) CancelPlanePicking();
                        else if (_pickingReferences) CancelReferencePicking();
                        else if (_placingSlots) SetSlotMode(false);
                        else Finish();
                        break;
                    case RouteKey.ToggleSlots: ToggleSlotMode(); break;
                    case RouteKey.PickReferences: ToggleReferencePicking(); break;
                    case RouteKey.ClearReferences: ClearReferences(); break;
                    case RouteKey.TogglePlacing: TogglePlacingPoints(); break;
                    case RouteKey.AddReferences: AddSelectedReferences(); break;
                    case RouteKey.Finish: Finish(); break;
                    case RouteKey.Continue: Continue(); break;
                    case RouteKey.Clear: Clear(); break;
                    case RouteKey.PickPlane: TogglePlanePicking(); break;
                    case RouteKey.UseSelectedPlane: UseSelectedPlane(); break;
                    case RouteKey.ReleasePlane: ReleasePlane(); break;
                    case RouteKey.FlipThickness: FlipThickness(); break;
                    case RouteKey.FlipWidth: FlipWidth(); break;
                }
            }

            // Clicks queued while picking (even ones made just before the confirming key) never become points.
            var wasPicking = _pickingPlane || _pickingReferences;
            if (_realignRequested)
            {
                _realignRequested = false;
                RealignPlane(projection);
            }

            if (_pendingPointEdit is { } edit)
            {
                _pendingPointEdit = null;
                if (_editMode && _plane is not null && edit.Index >= 0 && edit.Index < _points.Count
                    && IntersectPlane(projection, edit.X * projection.Width, edit.Y * projection.Height) is Vec2 moved)
                {
                    var previous = edit.Index > 0 ? _points[edit.Index - 1] : (Vec2?)null;
                    var next = edit.Index + 1 < _points.Count ? _points[edit.Index + 1] : (Vec2?)null;
                    if ((previous is null || (moved - previous.Value).Length >= MinimumSegmentMetres)
                        && (next is null || (moved - next.Value).Length >= MinimumSegmentMetres))
                    {
                        _points[edit.Index] = moved;
                        _livePoint = null;
                        _notice = $"Moved route point {edit.Index + 1}.";
                    }
                    else
                    {
                        _notice = "A route point cannot overlap an adjacent point.";
                    }
                }
            }

            if (_addReferencesRequested)
            {
                // ADD (Num Enter / button): current selection becomes a new group; stay in the current mode.
                _addReferencesRequested = false;
                AddSelectionAsReferenceGroup(model, projection.Math, quietWhenEmpty: false);
            }

            if (_confirmReferencesRequested)
            {
                // Second Num + = Done: add anything still selected, then return to drawing.
                _confirmReferencesRequested = false;
                var addedNow = AddSelectionAsReferenceGroup(model, projection.Math, quietWhenEmpty: true);
                _pickingReferences = false;
                if (!addedNow)
                {
                    _notice = _references.GroupCount == 0
                        ? "No reference geometry was added."
                        : $"Reference geometry ready: {_references.GroupCount} group(s). The cursor snaps to them.";
                }

                if (_resumeAfterReferencePick)
                {
                    Continue();
                }

                ResumeSlotPlacing();
            }

            if (_confirmPickRequested)
            {
                // Second Num 7: lock whatever is selected now. Stay in picking mode if it is not flat.
                _confirmPickRequested = false;
                if (LockPlaneFromSelection(model, projection, viewWidth / 2, viewHeight / 2))
                {
                    _pickingPlane = false;
                }
            }
            else if (_useSelectionRequested)
            {
                _useSelectionRequested = false;
                LockPlaneFromSelection(model, projection, viewWidth / 2, viewHeight / 2);
            }

            if (_loadEditRequested)
            {
                _loadEditRequested = false;
                try
                {
                    LoadEditedBusbar(application, model, projection);
                }
                catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException)
                {
                    AnswerEdit($"Could not read the busbar: {ex.Message}");
                }
            }

            if (_addSlotFacesRequested)
            {
                _addSlotFacesRequested = false;
                AddSlotFaces(model, projection);
            }

            if (_useSlotFaceRequested)
            {
                _useSlotFaceRequested = false;
                LockSlotFace(model, projection);
            }

            // While picking, clicks belong to SOLIDWORKS selection only: no route points.
            if (_pickingPlane)
            {
                // Reading the selection costs several COM calls: a few times per second is enough.
                if (System.Environment.TickCount64 >= _nextPickSelectionRead)
                {
                    _nextPickSelectionRead = System.Environment.TickCount64 + 300;
                    var selected = TryGetSelection(model, projection.Math);
                    _pickSelectionName = selected.Plane is null
                        ? (selected.Point is null ? null : "not flat")
                        : selected.Name;
                }
            }
            else if (!wasPicking && PlacingPointsActive && !_editMode)
            {
                foreach (var click in cursor.LeftClicks)
                {
                    if (Contains(viewBounds, click.X, click.Y))
                    {
                        HandleClick(model, projection, click.X - viewOrigin.X, click.Y - viewOrigin.Y, click.Right);
                    }
                }
            }
            else if (!wasPicking && _placingSlots && _slotFace is { } slotFace)
            {
                // Slot placing: a left click on the face adds a slot there (right clicks stay with SOLIDWORKS).
                foreach (var click in cursor.LeftClicks)
                {
                    if (click.Right || !Contains(viewBounds, click.X, click.Y))
                    {
                        continue;
                    }

                    if (SlotPosition(projection, click.X - viewOrigin.X, click.Y - viewOrigin.Y, out _) is { } position
                        && slotFace.Contains(position.RawU, position.RawV))
                    {
                        AddSlot(position.U, position.V);
                    }
                    else
                    {
                        _notice = $"Click on the {slotFace.Name} (outlined) to place a slot.";
                    }
                }
            }

            _snap = null;
            if (_drawing && _points.Count > 0 && cursorInView
                && IntersectPlane(projection, cursor.ScreenX - viewOrigin.X, cursor.ScreenY - viewOrigin.Y) is Vec2 raw)
            {
                var snapped = SnapToReferences(projection, cursor.ScreenX - viewOrigin.X, cursor.ScreenY - viewOrigin.Y, raw, out _snap);
                _livePoint = Snap(_points[^1], snapped, keepLength: _snap is not null);
            }

            // Before the first point: show where it would snap (ON POINT / ON LINE / OFFSET / ALIGNED).
            _firstPointMarker = null;
            if (!_drawing && _points.Count == 0 && cursorInView && PlacingPointsActive && !_references.IsEmpty)
            {
                var vx = cursor.ScreenX - viewOrigin.X;
                var vy = cursor.ScreenY - viewOrigin.Y;
                // No plane yet: preview on a screen-parallel plane (same screen position for the marker).
                var previewPlane = _plane ?? ScreenPlane(projection, vx, vy);
                if (IntersectPlane(projection, vx, vy, previewPlane) is Vec2 firstRaw)
                {
                    var firstSnapped = SnapToReferences(projection, vx, vy, firstRaw, out _snap, previewPlane);
                    _firstPointMarker = _snap is null ? null : previewPlane.ToModel(firstSnapped);
                }
            }

            // Slot placing: where a click would put the slot (with the reference snap marker).
            _slotHover = null;
            if (_placingSlots && cursorInView && _slotFace is { } hoverFace
                && SlotPosition(projection, cursor.ScreenX - viewOrigin.X, cursor.ScreenY - viewOrigin.Y, out var slotSnap) is { } hover)
            {
                _slotHover = (hover.U, hover.V);
                _snap = slotSnap;
                _firstPointMarker = slotSnap is null ? null : hoverFace.ToModel(hover.U, hover.V);
            }

            // Edit mode: route points dragged directly in the SOLIDWORKS view.
            _dragMarker = null;
            if (_editMode && _plane is not null)
            {
                foreach (var release in cursor.DragReleases ?? [])
                {
                    if (DragPoint(projection, release.Index, release.X - viewOrigin.X, release.Y - viewOrigin.Y) is int moved)
                    {
                        _notice = $"Moved route point {moved + 1}.";
                    }
                }

                if (cursor.DragIndex >= 0)
                {
                    DragPoint(projection, cursor.DragIndex, cursor.ScreenX - viewOrigin.X, cursor.ScreenY - viewOrigin.Y);
                    _dragMarker = cursor.DragIndex < _points.Count ? _points[cursor.DragIndex] : null;
                }
            }

            return BuildFrame(projection, viewBounds, cursorInView, cursor.SolidWorksForeground);
        }
        catch (COMException ex)
        {
            _application = null;
            _cachedModel = null;
            _cachedView = null;
            _mathUtility = null;
            return EmptyFrame($"SOLIDWORKS model tracking failed: {ex.Message}");
        }
        catch (InvalidCastException ex)
        {
            _application = null;
            _cachedModel = null;
            _cachedView = null;
            _mathUtility = null;
            return EmptyFrame($"Could not connect to the SOLIDWORKS API: {ex.Message}");
        }
        catch (Exception ex)
        {
            return EmptyFrame($"Model view unavailable: {ex.Message}");
        }
    }

    /// <summary>
    /// Num 7 / "Pick face / plane": the first press starts plane selection (clicks only select in
    /// SOLIDWORKS, no points are placed); the second press confirms the selected face or plane.
    /// </summary>
    public void TogglePlanePicking()
    {
        if (_pickingPlane)
        {
            _confirmPickRequested = true;
            return;
        }

        _pickingPlane = true;
        _placingSlots = false;
        _resumeSlotsAfterReferencePick = false;
        _pickSelectionName = null;
        _notice = null;
        Pause();
    }

    /// <summary>Leaves plane selection without changing the plane.</summary>
    public void CancelPlanePicking()
    {
        _pickingPlane = false;
        _confirmPickRequested = false;
        _notice = null;
    }

    /// <summary>Uses the face or plane currently selected in SOLIDWORKS as the drawing plane.</summary>
    public void UseSelectedPlane()
    {
        _pickingPlane = false;
        _useSelectionRequested = true;
    }

    /// <summary>Forgets the route and the plane; the next first click chooses a plane again.</summary>
    public void ReleasePlane()
    {
        _planeChosen = false;
        _pickingPlane = false;
        Clear();
        _plane = null;
        _planeName = null;
        _planeOffsetMm = 0;
        _pendingPointEdit = null;
    }

    public void Undo()
    {
        if (_points.Count <= 1)
        {
            Clear();
            return;
        }

        _points.RemoveAt(_points.Count - 1);
        _livePoint = _drawing ? _points[^1] : null;
        _notice = null;
    }

    public void Pause()
    {
        _drawing = false;
        _livePoint = null;
    }

    /// <summary>Stops the line. Clicks are ignored until Continue or Clear.</summary>
    public void Finish()
    {
        if (_points.Count == 0)
        {
            return;
        }

        Pause();
        _finished = true;
        _notice = null;
    }

    /// <summary>Continues a finished or paused route from its last point.</summary>
    public void Continue()
    {
        if (_points.Count == 0)
        {
            return;
        }

        _finished = false;
        _drawing = true;
        _placingSlots = false; // drawing again: clicks place route points
        _slotHover = null;
        _livePoint = _points[^1];
        _notice = null;
    }

    /// <summary>Removes the route. A plane picked explicitly is kept for the next route.</summary>
    public void Clear()
    {
        _points.Clear();
        _lineOffsetTarget = null;
        _drawing = false;
        _finished = false;
        _livePoint = null;
        _notice = null;
        if (!_planeChosen)
        {
            _plane = null;
            _planeName = null;
        }
    }

    /// <summary>Thickness side: left → right → centred on the line.</summary>
    public void FlipThickness()
    {
        Busbar.CycleThicknessSide();
        _notice = Busbar.ThicknessSide switch
        {
            ThicknessSide.Left => "Thickness: left of the line.",
            ThicknessSide.Right => "Thickness: right of the line.",
            _ => "Thickness: centred on the line.",
        };
    }

    /// <summary>Width: centred → front side → back side of the plane.</summary>
    public void FlipWidth()
    {
        Busbar.CycleWidthPlacement();
        _notice = Busbar.WidthPlacement switch
        {
            WidthPlacement.OneSide => "Width: front side of the plane.",
            WidthPlacement.OtherSide => "Width: back side of the plane.",
            _ => "Width: centred on the plane.",
        };
    }

    /// <summary>Writes the active profile's route (with bend arcs) into a new 3D sketch in the active document.</summary>
    public void CreateSketch() => Build(createBusbar: false, allProfiles: false);

    /// <summary>Creates a sheet-metal busbar along the active profile's route.</summary>
    public void CreateBusbar() => Build(createBusbar: true, allProfiles: false);

    /// <summary>Creates one sheet-metal busbar for every profile that has at least one segment.</summary>
    public void CreateAllBusbars() => Build(createBusbar: true, allProfiles: true);

    private void Build(bool createBusbar, bool allProfiles)
    {
        SaveActiveProfile();
        var targets = (allProfiles ? _profiles : [ActiveProfile])
            .Where(p => p.Plane is not null && p.Points.Count >= 2)
            .ToList();
        if (targets.Count == 0)
        {
            _notice = allProfiles ? "No profile has a segment yet." : "Draw at least one segment first.";
            return;
        }

        ISldWorks application;
        ModelDoc2 model;
        try
        {
            application = GetRunningApplication();
            if (application.ActiveDoc is not ModelDoc2 active || $"{active.GetPathName()}|{active.GetTitle()}" != _documentKey)
            {
                _notice = "The route belongs to a different document. Activate it first.";
                return;
            }

            model = active;
            if (model.SketchManager.ActiveSketch is not null)
            {
                _notice = "Exit the active sketch in SOLIDWORKS, then try again.";
                return;
            }
        }
        catch (COMException ex)
        {
            _notice = $"SOLIDWORKS reported an error: {ex.Message}";
            return;
        }

        if (targets.Any(p => p.Id == _activeProfileId))
        {
            Finish();
        }

        var mathUtility = _mathUtility ??= (MathUtility)application.GetMathUtility();
        var builder = new BusbarBuilder(application, mathUtility);
        var results = new List<string>();
        foreach (var profile in targets)
        {
            var plane = profile.Plane!;
            var points = profile.Points.Select(plane.ToModel).ToList();
            string result;
            try
            {
                result = createBusbar
                    ? builder.CreateBusbar(model, points, plane.Horizontal, plane.Vertical, Busbar, Settings.UseInches, profile.PartNo, SaveFolder)
                    : builder.CreatePathSketch(model, points);
            }
            catch (COMException ex)
            {
                result = $"SOLIDWORKS reported an error: {ex.Message}";
            }
            catch (InvalidOperationException ex)
            {
                result = ex.Message;
            }
            catch (InvalidCastException ex)
            {
                result = $"Unexpected SOLIDWORKS object: {ex.Message}";
            }

            results.Add(targets.Count > 1 ? $"{profile.Name}: {result}" : result);
        }

        _notice = string.Join("  |  ", results);
    }

    /// <summary>Locks the drawing plane to the selected flat face or reference plane. Returns false if nothing flat is selected.</summary>
    private bool LockPlaneFromSelection(ModelDoc2 model, ViewProjection projection, int viewX, int viewY)
    {
        var selection = TryGetSelection(model, projection.Math);
        if (selection.Plane is not (Vec3 normal, Vec3 root))
        {
            _notice = "Nothing flat is selected. Select a flat face or a reference plane in SOLIDWORKS.";
            return false;
        }

        var (rayOrigin, rayDirection) = projection.Ray(viewX, viewY);
        var origin = root;
        var facing = Math.Abs(normal.Dot(rayDirection));
        if (selection.Point is Vec3 picked)
        {
            // Plane origin at the selection point keeps coordinates small and readable.
            origin = picked - normal * (picked - root).Dot(normal);
        }
        else if (facing > 1e-6)
        {
            var t = (root - rayOrigin).Dot(normal) / rayDirection.Dot(normal);
            origin = rayOrigin + rayDirection * t;
        }

        var plane = BuildPlane(projection, origin, normal, viewX, viewY);
        if (plane is null)
        {
            return false;
        }

        ReleasePlane();
        _plane = plane;
        _planeChosen = true;
        _planeName = selection.Name;
        _planeOffsetMm = 0;
        _notice = facing < 0.2
            ? $"Drawing plane set to {selection.Name}. It is almost edge-on: rotate the view to face it."
            : $"Drawing plane set to {selection.Name}.";
        return true;
    }

    private void HandleClick(ModelDoc2 model, ViewProjection projection, int viewX, int viewY, bool rightClick)
    {
        if (_finished)
        {
            return; // line finished (Esc / Num 0): clicks are free for normal SOLIDWORKS work
        }

        if (rightClick && !_drawing)
        {
            return; // right clicks only place points while a line is being drawn
        }

        if (!_drawing)
        {
            _segmentAngled = false; // a line starts (or continues) with a straight segment
        }

        if (_plane is null)
        {
            var plane = CreatePlaneFromClick(model, projection, viewX, viewY);
            if (plane is null)
            {
                return;
            }

            _plane = plane;
            _planeOffsetMm = 0;
            _points.Clear();
            // The first point snaps to nearby reference geometry, like every later point.
            _points.Add(SnapToReferences(projection, viewX, viewY, plane.ToPlane(plane.Origin), out _));
            _drawing = true;
            _livePoint = _points[0];
            return;
        }

        if (IntersectPlane(projection, viewX, viewY) is not Vec2 raw)
        {
            _notice = "The drawing plane is edge-on to the view. Rotate the view to face it.";
            return;
        }

        // A click near reference geometry lands exactly on it (same as the live cursor).
        raw = SnapToReferences(projection, viewX, viewY, raw, out var clickSnap);

        _notice = null;
        if (_points.Count == 0)
        {
            _points.Add(raw);
            _drawing = true;
            _livePoint = raw;
            return;
        }

        if (!_drawing)
        {
            _drawing = true;
            _livePoint = _points[^1];
            return;
        }

        AddPoint(Snap(_points[^1], raw, keepLength: clickSnap is not null));

        // Left click → next segment straight; right click → next segment angled.
        _segmentAngled = Settings.MouseModes && rightClick;

        if (Settings.PauseAfterEachPoint)
        {
            Pause();
        }
        else
        {
            _livePoint = _points[^1];
        }
    }

    private void AddPoint(Vec2 point)
    {
        var last = _points[^1];
        var direction = point - last;
        if (direction.Length < MinimumSegmentMetres)
        {
            return;
        }

        if (_points.Count >= 2)
        {
            // Continuing straight on: extend the previous run instead of adding a zero-angle bend.
            var previous = last - _points[^2];
            var cross = previous.X * direction.Y - previous.Y * direction.X;
            var dot = previous.X * direction.X + previous.Y * direction.Y;
            if (dot > 0 && Math.Abs(cross) <= 1e-6 * previous.Length * direction.Length)
            {
                _points[^1] = point;
                return;
            }
        }

        _points.Add(point);
    }

    /// <summary>What the cursor snapped to (for the overlay).</summary>
    private sealed record ReferenceSnap(string Kind, Vec3 Target, Vec3[] TrackFrom);

    /// <summary>
    /// Snaps a plane point to construction references near the cursor: a reference point within
    /// the pick radius wins, then the nearest reference line, and otherwise the X and/or Y of the
    /// point is aligned (tracked) with a reference point in the drawing plane.
    /// </summary>
    private Vec2 SnapToReferences(ViewProjection projection, double px, double py, Vec2 raw, out ReferenceSnap? snap,
        RoutePlane? planeOverride = null)
    {
        snap = null;
        if ((planeOverride ?? _plane) is not RoutePlane plane || _references.IsEmpty || !Settings.SnapToReferences)
        {
            return raw;
        }

        const double radius = 12; // pixels

        // 1. Points.
        Vec3? bestPoint = null;
        var bestDistance = radius;
        foreach (var point in _references.Points)
        {
            var view = projection.ModelToView(point);
            var distance = Math.Sqrt((view.X - px) * (view.X - px) + (view.Y - py) * (view.Y - py));
            if (distance < bestDistance)
            {
                bestDistance = distance;
                bestPoint = point;
            }
        }

        if (bestPoint is Vec3 hit)
        {
            snap = new ReferenceSnap("point", hit, []);
            return plane.ToPlane(hit);
        }

        // 2. Lines (edges, axes, sketch lines).
        Vec3? bestOnLine = null;
        bestDistance = radius;
        foreach (var line in _references.Lines)
        {
            var a = projection.ModelToView(line.Start);
            var b = projection.ModelToView(line.End);
            var dx = b.X - a.X;
            var dy = b.Y - a.Y;
            var lengthSquared = dx * dx + dy * dy;
            if (lengthSquared < 1e-9)
            {
                continue; // seen end-on
            }

            var t = ((px - a.X) * dx + (py - a.Y) * dy) / lengthSquared;
            if (!line.Infinite)
            {
                t = Math.Clamp(t, 0, 1);
            }

            var cx = a.X + dx * t - px;
            var cy = a.Y + dy * t - py;
            var distance = Math.Sqrt(cx * cx + cy * cy);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                bestOnLine = line.Start + (line.End - line.Start) * t; // view projection is affine
            }
        }

        var metresPerPixel = (projection.ViewToModel(1, 0, 0) - projection.ViewToModel(0, 0, 0)).Length;

        // 2b. Offset parallels: the lines at the reference-line offset on both sides of each reference
        // line (in the drawing plane). Taken when the cursor is closer to one than to any reference line.
        var offset = Settings.ReferenceLineOffsetMm / 1000d;
        Vec2? bestOffsetPoint = null;
        Vec2 bestOffsetFoot = default;
        if (offset > 1e-9 && metresPerPixel > 0)
        {
            foreach (var line in _references.Lines)
            {
                if (!TryProjectLine(plane, line, out var start, out var direction))
                {
                    continue;
                }

                var along = Dot(raw - start, direction);
                if (!line.Infinite)
                {
                    var lineLength = (plane.ToPlane(line.End) - start).Length;
                    if (along < 0 || along > lineLength)
                    {
                        continue; // beside a finite edge only
                    }
                }

                var normal = new Vec2(-direction.Y, direction.X);
                var signed = Dot(normal, raw - start);
                var side = signed < 0 ? -1d : 1d;
                var distance = Math.Abs(Math.Abs(signed) - offset) / metresPerPixel;
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    bestOffsetFoot = start + new Vec2(direction.X * along, direction.Y * along);
                    bestOffsetPoint = bestOffsetFoot + new Vec2(normal.X * side * offset, normal.Y * side * offset);
                }
            }
        }

        if (bestOffsetPoint is Vec2 offsetPoint)
        {
            snap = new ReferenceSnap("offset", plane.ToModel(offsetPoint), [plane.ToModel(bestOffsetFoot)]);
            return offsetPoint;
        }

        if (bestOnLine is Vec3 onLine)
        {
            snap = new ReferenceSnap("line", onLine, []);
            return plane.ToPlane(onLine);
        }

        // 3. Tracking: line up horizontally / vertically with a reference point.
        var tolerance = radius * metresPerPixel;
        Vec3? alignX = null, alignY = null;
        double bestX = tolerance, bestY = tolerance;
        foreach (var point in _references.Points)
        {
            var local = plane.ToPlane(point);
            if (Math.Abs(local.X - raw.X) < bestX)
            {
                bestX = Math.Abs(local.X - raw.X);
                alignX = point;
            }

            if (Math.Abs(local.Y - raw.Y) < bestY)
            {
                bestY = Math.Abs(local.Y - raw.Y);
                alignY = point;
            }
        }

        if (alignX is null && alignY is null)
        {
            return raw;
        }

        var aligned = new Vec2(
            alignX is Vec3 ax ? plane.ToPlane(ax).X : raw.X,
            alignY is Vec3 ay ? plane.ToPlane(ay).Y : raw.Y);
        snap = new ReferenceSnap("track", plane.ToModel(aligned),
            new[] { alignX, alignY }.OfType<Vec3>().ToArray());
        return aligned;
    }

    private Vec2 Snap(Vec2 anchor, Vec2 raw, bool keepLength = false)
    {
        var delta = raw - anchor;
        var length = delta.Length;
        if (length < 1e-12)
        {
            return anchor;
        }

        var angle = Math.Atan2(delta.Y, delta.X);
        var stepDegrees = StraightSegmentActive ? 90 : Settings.AngleStepDegrees;
        if (stepDegrees > 0)
        {
            var step = stepDegrees * Math.PI / 180d;
            angle = Math.Round(angle / step) * step;
            length = Math.Max(0, delta.X * Math.Cos(angle) + delta.Y * Math.Sin(angle));
        }

        if (Settings.LengthStepMm > 0 && !keepLength) // a reference snap wins over length rounding
        {
            var stepMetres = Settings.LengthStepMm / 1000d;
            length = Math.Round(length / stepMetres) * stepMetres;
        }

        return anchor + new Vec2(Math.Cos(angle) * length, Math.Sin(angle) * length);
    }

    /// <summary>A plane facing the screen through the cursor ray (axes: screen right / screen up).</summary>
    private static RoutePlane ScreenPlane(ViewProjection projection, double viewX, double viewY)
    {
        var (origin, direction) = projection.Ray(viewX, viewY);
        var right = (projection.ViewToModel(viewX + 100, viewY, 0) - projection.ViewToModel(viewX, viewY, 0)).Normalized();
        var normal = direction.Normalized();
        var up = normal.Cross(right).Normalized();
        return new RoutePlane(origin, right, up, normal);
    }

    private Vec2? IntersectPlane(ViewProjection projection, double viewX, double viewY, RoutePlane? planeOverride = null)
    {
        if ((planeOverride ?? _plane) is not RoutePlane plane)
        {
            return null;
        }

        var (origin, direction) = projection.Ray(viewX, viewY);
        var denominator = direction.Dot(plane.Normal);
        if (Math.Abs(denominator) < 0.05)
        {
            return null; // plane is (nearly) edge-on; intersection would be unstable
        }

        var t = (plane.Origin - origin).Dot(plane.Normal) / denominator;
        return plane.ToPlane(origin + direction * t);
    }

    /// <summary>Automatic plane for a first click without a chosen plane: the clicked flat face, else the screen plane.</summary>
    private RoutePlane? CreatePlaneFromClick(ModelDoc2 model, ViewProjection projection, int viewX, int viewY)
    {
        var (rayOrigin, rayDirection) = projection.Ray(viewX, viewY);
        var origin = rayOrigin;
        var normal = rayDirection;
        var selection = TryGetSelection(model, projection.Math);
        _notice = null;
        _planeName = "screen plane";

        if (selection.Plane is (Vec3 planeNormal, Vec3 planeRoot) && Math.Abs(planeNormal.Dot(rayDirection)) >= 0.2)
        {
            normal = planeNormal;
            var t = (planeRoot - rayOrigin).Dot(planeNormal) / rayDirection.Dot(planeNormal);
            origin = rayOrigin + rayDirection * t;
            _planeName = selection.Name;
        }
        else if (selection.Point is Vec3 point)
        {
            origin = point; // screen-parallel plane through the clicked geometry
        }

        return BuildPlane(projection, origin, normal, viewX, viewY);
    }

    /// <summary>Plane axes: horizontal = screen-right projected into the plane, vertical points screen-up.</summary>
    private RoutePlane? BuildPlane(ViewProjection projection, Vec3 origin, Vec3 normal, int viewX, int viewY)
    {
        normal = normal.Normalized();
        var screenRight = projection.ViewToModel(viewX + 100, viewY, 0) - projection.ViewToModel(viewX, viewY, 0);
        var horizontal = screenRight - normal * screenRight.Dot(normal);
        if (horizontal.Length < 0.05 * Math.Max(1e-12, screenRight.Length))
        {
            var screenUp = projection.ViewToModel(viewX, viewY - 100, 0) - projection.ViewToModel(viewX, viewY, 0);
            horizontal = (screenUp - normal * screenUp.Dot(normal)).Cross(normal);
        }

        if (horizontal.Length < 1e-12)
        {
            _notice = "Could not orient the drawing plane. Rotate the view and try again.";
            return null;
        }

        horizontal = horizontal.Normalized();

        // "Horizontal" follows the model: of the model X/Y/Z axes that lie in the plane, take the one
        // closest to the screen's left-right direction. Straight runs then stay parallel to the part
        // edges whatever the view orientation. Oblique planes (no axis in the plane) keep the screen
        // direction.
        if (Settings.AlignToModelAxes)
        {
            Vec3? best = null;
            var bestScore = -1d;
            foreach (var axis in new[] { new Vec3(1, 0, 0), new Vec3(0, 1, 0), new Vec3(0, 0, 1) })
            {
                var inPlane = axis - normal * axis.Dot(normal);
                if (inPlane.Length < 0.985)
                {
                    continue; // more than ~10° out of the plane
                }

                var direction = inPlane.Normalized();
                var score = Math.Abs(direction.Dot(horizontal));
                if (score > bestScore)
                {
                    bestScore = score;
                    best = direction.Dot(horizontal) >= 0 ? direction : -direction;
                }
            }

            if (best is Vec3 modelAxis)
            {
                horizontal = modelAxis;
            }
        }

        var vertical = normal.Cross(horizontal).Normalized();
        var reference = projection.ModelToView(origin);
        var upProbe = projection.ModelToView(origin + vertical * Math.Max(screenRight.Length, 1e-6));
        if (upProbe.Y > reference.Y)
        {
            vertical = -vertical; // view Y grows downward
        }

        return new RoutePlane(origin, horizontal, vertical, horizontal.Cross(vertical).Normalized());
    }

    private static (Vec3? Point, (Vec3 Normal, Vec3 Root)? Plane, string Name) TryGetSelection(ModelDoc2 model, MathUtility math)
    {
        try
        {
            var selection = (SelectionMgr)model.SelectionManager;
            var count = selection.GetSelectedObjectCount2(-1);
            if (count < 1)
            {
                return (null, null, "");
            }

            var point = ToVec3(selection.GetSelectionPoint2(count, -1));
            var selected = selection.GetSelectedObject6(count, -1);
            Vec3 normal;
            Vec3 root;
            string name;

            if (selected is Face2 face)
            {
                if (face.GetSurface() is not Surface surface || !surface.IsPlane())
                {
                    return (point, null, "");
                }

                var parameters = ToDoubleArray(surface.PlaneParams);
                if (parameters.Length < 6)
                {
                    return (point, null, "");
                }

                normal = new Vec3(parameters[0], parameters[1], parameters[2]);
                root = new Vec3(parameters[3], parameters[4], parameters[5]);
                name = "selected face";
            }
            else if (GetRefPlane(selected, out var featureName) is RefPlane refPlane)
            {
                // The plane's own coordinate system: its Z axis is the plane normal.
                var transform = refPlane.Transform;
                var zAxis = (MathVector)math.CreateVector(new[] { 0d, 0d, 1d });
                var originPoint = (MathPoint)math.CreatePoint(new[] { 0d, 0d, 0d });
                normal = ToVec3(((MathVector)zAxis.MultiplyTransform(transform)).ArrayData) ?? default;
                root = ToVec3(((MathPoint)originPoint.MultiplyTransform(transform)).ArrayData) ?? default;
                name = featureName;
            }
            else
            {
                return (point, null, "");
            }

            // In an assembly, geometry of a component is in component space.
            if (selection.GetSelectedObjectsComponent4(count, -1) is Component2 component
                && component.Transform2 is MathTransform componentTransform)
            {
                var vector = (MathVector)math.CreateVector(normal.ToArray());
                normal = ToVec3(((MathVector)vector.MultiplyTransform(componentTransform)).ArrayData) ?? normal;
                var rootPoint = (MathPoint)math.CreatePoint(root.ToArray());
                root = ToVec3(((MathPoint)rootPoint.MultiplyTransform(componentTransform)).ArrayData) ?? root;
            }

            return normal.Length < 1e-12 ? (point, null, "") : (point, (normal.Normalized(), root), name);
        }
        catch (COMException)
        {
            return (null, null, "");
        }
        catch (InvalidCastException)
        {
            return (null, null, "");
        }
    }

    private static RefPlane? GetRefPlane(object? selected, out string name)
    {
        name = "reference plane";
        switch (selected)
        {
            case RefPlane plane:
                if (plane is Feature planeFeature)
                {
                    name = planeFeature.Name;
                }
                return plane;
            case Feature feature when feature.GetTypeName2() == "RefPlane":
                name = feature.Name;
                return feature.GetSpecificFeature2() as RefPlane;
            default:
                return null;
        }
    }

    private RouteState CurrentState =>
        _finished ? RouteState.Finished
        : _drawing ? RouteState.Drawing
        : _points.Count > 0 ? RouteState.Paused
        : RouteState.Idle;

    private ModelRouteFrame BuildFrame(ViewProjection projection, Rectangle viewBounds, bool cursorInView, bool foreground)
    {
        var plane = _plane;
        var projected = plane is RoutePlane p
            ? _points.Select(point => projection.Normalize(p.ToModel(point))).ToArray()
            : Array.Empty<PointF>();
        PointF? livePoint = _drawing && plane is RoutePlane lp && _livePoint is Vec2 live
            ? projection.Normalize(lp.ToModel(live))
            : null;
        var cursorPoint = _drawing && cursorInView ? livePoint : null;

        var segments = new RouteSegmentInfo[Math.Max(0, _points.Count - 1)];
        for (var i = 1; i < _points.Count; i++)
        {
            var delta = _points[i] - _points[i - 1];
            var angle = AngleOf(delta);
            double? bend = i > 1 ? NormalizeDegrees(angle - segments[i - 2].AngleDegrees) : null;
            segments[i - 1] = new RouteSegmentInfo(delta.Length * 1000d, angle, bend);
        }

        double? liveLength = null;
        double? liveAngle = null;
        if (_drawing && _livePoint is Vec2 current && _points.Count > 0)
        {
            var delta = current - _points[^1];
            if (delta.Length >= MinimumSegmentMetres)
            {
                liveLength = delta.Length * 1000d;
                liveAngle = AngleOf(delta);
            }
        }

        var state = CurrentState;
        var message = _editMode
            ? "Edit mode: drag the route points (blue rings) in SOLIDWORKS or on this canvas. Clicks place no points until editing is done (Done editing or Num *)."
            : _placingSlots
            ? $"Placing slots: click on the {_slotFace?.Name ?? "face"} (outlined) to add a {Describe(NewSlot(0, 0, 0))} " +
              (SlotDefaults.CentreOnHeight
                  ? "centred on the bar height (untick Centre on the bar height to place it higher or lower). "
                  : "where you click (it snaps onto the dotted centre line near it). ") +
              "Num / or Esc = done, then Cut slots."
            : _pickingReferences
            ? $"Reference mode ({_references.GroupCount} group(s)): select vertices, edges, axes, points or sketch entities (Ctrl for several; no points are placed), press ADD (Num Enter) for each group. Num + = done, Esc = cancel."
            : _pickingPlane
            ? _pickSelectionName switch
            {
                null => "Selecting the drawing plane: click a flat face or a reference plane (no points are placed). Then press Num 7 to confirm.",
                "not flat" => "The selection is not flat. Select a flat face or a reference plane, then press Num 7.",
                var name => $"Selected: {name}. Press Num 7 to confirm it as the drawing plane (or keep clicking to change).",
            }
            : state switch
            {
                RouteState.Drawing => Settings.MouseModes
                    ? $"Drawing ({(StraightSegmentActive ? "STRAIGHT" : "ANGLE")}): left click = point + straight next, right click = point + angle next. Esc / Num 0 stops, Backspace undoes."
                    : "Drawing: click to add a bend point. Esc or Num 0 stops the line, Num 2 pauses, Backspace undoes.",
                RouteState.Paused => "Paused. Click the graphics view to continue from the last point.",
                RouteState.Finished => "Line finished. Create the busbar, or press Continue / Clear.",
                _ => plane is not null
                    ? $"Click on {_planeName} to start the busbar."
                    : "Pick a face/plane first, or click in the model view to start on the clicked face.",
            };
        if (_notice is not null)
        {
            message = $"{_notice} {message}";
        }

        // Busbar preview: committed points plus the live point while drawing.
        var preview = new List<Vec2>(_points);
        var includesLive = false;
        if (_drawing && _livePoint is Vec2 livePreview && _points.Count > 0
            && (livePreview - _points[^1]).Length >= MinimumSegmentMetres)
        {
            preview.Add(livePreview);
            includesLive = true;
        }

        var thicknessEdges = Array.Empty<PointF[]>();
        var widthArrows = Array.Empty<PointF[]>();
        if (plane is RoutePlane bp && preview.Count >= 2)
        {
            var thickness = Busbar.ThicknessMm / 1000d;
            double[] offsets = Busbar.ThicknessSide switch
            {
                ThicknessSide.Left => [thickness],
                ThicknessSide.Right => [-thickness],
                _ => [thickness / 2, -thickness / 2],
            };
            thicknessEdges = offsets
                .Select(offset => OffsetPolyline(preview, offset).Select(p => projection.Normalize(bp.ToModel(p))).ToArray())
                .ToArray();

            var start = bp.ToModel(preview[0]);
            var width = Busbar.WidthMm / 1000d;
            Vec3[] tips = Busbar.WidthPlacement switch
            {
                WidthPlacement.OneSide => [start + bp.Normal * width],
                WidthPlacement.OtherSide => [start - bp.Normal * width],
                _ => [start + bp.Normal * (width / 2), start - bp.Normal * (width / 2)],
            };
            widthArrows = tips.Select(tip => new[] { projection.Normalize(start), projection.Normalize(tip) }).ToArray();
        }

        var localPoints = preview.Select(p => new PointF((float)(p.X * 1000), (float)(p.Y * 1000))).ToArray();

        // Straight mode: long dotted crosshairs along the plane's horizontal and vertical axes,
        // through the last point (where the segment starts) and through the live point.
        string? segmentMode = Settings.MouseModes && _drawing ? (StraightSegmentActive ? "straight" : "angle") : null;
        var guideLines = new List<PointF[]>();
        if (_drawing && StraightSegmentActive && plane is RoutePlane gp && _points.Count > 0)
        {
            var step = Math.Max(1e-4, (projection.ViewToModel(1, 0, 0) - projection.ViewToModel(0, 0, 0)).Length * 50);
            foreach (var through in _livePoint is Vec2 live2 ? new[] { _points[^1], live2 } : new[] { _points[^1] })
            {
                var centre = gp.ToModel(through);
                guideLines.Add([projection.Normalize(centre), projection.Normalize(centre + gp.Horizontal * step)]);
                guideLines.Add([projection.Normalize(centre), projection.Normalize(centre + gp.Vertical * step)]);
            }
        }

        var slotOverlays = BuildSlotOverlays(projection);
        return new ModelRouteFrame(viewBounds, projection.Width, projection.Height, _drawing, state, projected,
            livePoint, cursorPoint, liveAngle ?? (segments.Length > 0 ? segments[^1].AngleDegrees : null),
            liveLength, segments, segments.Sum(segment => segment.LengthMm), plane is not null, _planeName,
            _pickingPlane, foreground && (projected.Length > 0 || _profiles.Count > 1 || !_references.IsEmpty || !PlacingPointsActive || _slotFace is not null), message,
            thicknessEdges, widthArrows, localPoints, includesLive, _pickingPlane ? _pickSelectionName : null,
            segmentMode, guideLines.ToArray(), BuildReferenceOverlay(projection), _editMode, _planeOffsetMm,
            BuildOverallDimensions(projection),
            _profiles.Where(other => other.Id != _activeProfileId && other.Plane is not null && other.Points.Count > 0)
                .Select(other => new ProfileOverlay(other.Id, other.Name,
                    other.Points.Select(point => projection.Normalize(other.Plane!.ToModel(point))).ToArray()))
                .ToArray(),
            Settings.ShowSegmentNames,
            Settings.ShowOverallDimensions,
            slotOverlays.Slots,
            slotOverlays.Face,
            slotOverlays.Hover,
            _placingSlots,
            slotOverlays.HoverOutlines,
            slotOverlays.HoverCentred,
            slotOverlays.HoverLabel);
    }

    /// <summary>
    /// Overall horizontal and vertical extents of the route (plus the live point while drawing),
    /// along the drawing plane axes. H is placed below the route, V to its right, 30 px away.
    /// </summary>
    private OverallDimension[] BuildOverallDimensions(ViewProjection projection)
    {
        if (_plane is not RoutePlane plane)
        {
            return [];
        }

        var points = new List<Vec2>(_points);
        if (_drawing && _livePoint is Vec2 live && _points.Count > 0 && (live - _points[^1]).Length >= MinimumSegmentMetres)
        {
            points.Add(live);
        }

        if (points.Count < 2)
        {
            return [];
        }

        var metresPerPixel = (projection.ViewToModel(1, 0, 0) - projection.ViewToModel(0, 0, 0)).Length;
        var gap = 30 * metresPerPixel;
        var minX = points.MinBy(p => p.X);
        var maxX = points.MaxBy(p => p.X);
        var minY = points.MinBy(p => p.Y);
        var maxY = points.MaxBy(p => p.Y);
        PointF N(Vec2 p) => projection.Normalize(plane.ToModel(p));

        var dimensions = new List<OverallDimension>();
        var width = maxX.X - minX.X;
        if (width > 1e-6)
        {
            var y = minY.Y - gap;
            dimensions.Add(new OverallDimension("H", width * 1000, N(minX), N(maxX),
                N(new Vec2(minX.X, y)), N(new Vec2(maxX.X, y))));
        }

        var height = maxY.Y - minY.Y;
        if (height > 1e-6)
        {
            var x = maxX.X + gap;
            dimensions.Add(new OverallDimension("V", height * 1000, N(minY), N(maxY),
                N(new Vec2(x, minY.Y)), N(new Vec2(x, maxY.Y))));
        }

        return dimensions.ToArray();
    }

    private ReferenceOverlay BuildReferenceOverlay(ViewProjection projection)
    {
        if (_references.GroupCount == 0 && !_pickingReferences)
        {
            return ReferenceOverlay.Empty with { PlacingPoints = PlacingPointsActive };
        }

        var points = _references.Points.Select(projection.Normalize).ToArray();
        var lines = _references.Lines.Where(l => !l.Infinite)
            .Select(l => new[] { projection.Normalize(l.Start), projection.Normalize(l.End) }).ToArray();
        var axes = _references.Lines.Where(l => l.Infinite)
            .Select(l => new[] { projection.Normalize(l.Start), projection.Normalize(l.End) }).ToArray();

        PointF? snapPoint = null;
        var trackLines = Array.Empty<PointF[]>();
        Vec3? marker = _plane is RoutePlane plane && (_drawing ? _livePoint : _dragMarker) is Vec2 live
            ? plane.ToModel(live)
            : _firstPointMarker; // hovering before the first point
        if (_snap is not null && marker is Vec3 target)
        {
            snapPoint = projection.Normalize(target);
            trackLines = _snap.TrackFrom
                .Select(from => new[] { projection.Normalize(from), snapPoint.Value })
                .ToArray();
        }

        return new ReferenceOverlay(points, lines, axes, _pickingReferences,
            _references.Points.Count, _references.Lines.Count, _snap?.Kind, snapPoint, trackLines,
            _references.Describe(), PlacingPointsActive, Settings.ReferenceLineOffsetMm,
            _references.HoleCentres.Select(projection.Normalize).ToArray());
    }

    /// <summary>Offsets a 2D polyline to its left (positive) or right (negative) with mitred corners.</summary>
    private static List<Vec2> OffsetPolyline(IReadOnlyList<Vec2> points, double offset)
    {
        static Vec2 LeftNormal(Vec2 a, Vec2 b)
        {
            var d = b - a;
            var length = d.Length;
            return length < 1e-12 ? new Vec2(0, 0) : new Vec2(-d.Y / length, d.X / length);
        }

        var result = new List<Vec2>(points.Count);
        for (var i = 0; i < points.Count; i++)
        {
            Vec2 shift;
            if (i == 0)
            {
                var n = LeftNormal(points[0], points[1]);
                shift = new Vec2(n.X * offset, n.Y * offset);
            }
            else if (i == points.Count - 1)
            {
                var n = LeftNormal(points[i - 1], points[i]);
                shift = new Vec2(n.X * offset, n.Y * offset);
            }
            else
            {
                var n1 = LeftNormal(points[i - 1], points[i]);
                var n2 = LeftNormal(points[i], points[i + 1]);
                var denominator = 1 + n1.X * n2.X + n1.Y * n2.Y;
                shift = denominator < 0.05
                    ? new Vec2(n2.X * offset, n2.Y * offset) // hairpin: avoid a huge miter
                    : new Vec2((n1.X + n2.X) * offset / denominator, (n1.Y + n2.Y) * offset / denominator);
            }

            result.Add(points[i] + shift);
        }

        return result;
    }

    private ISldWorks GetRunningApplication()
    {
        if (_application is not null)
        {
            return _application;
        }

        var result = CLSIDFromProgID("SldWorks.Application", out var classId);
        Marshal.ThrowExceptionForHR(result);
        result = GetActiveObject(ref classId, IntPtr.Zero, out var runningObject);
        Marshal.ThrowExceptionForHR(result);
        _application = (ISldWorks)runningObject;
        return _application;
    }

    private static double AngleOf(Vec2 delta)
    {
        var degrees = Math.Atan2(delta.Y, delta.X) * 180d / Math.PI;
        degrees = Math.Round(degrees, 6);
        return degrees <= -180 ? degrees + 360 : degrees + 0d; // "+ 0d" turns -0 into 0
    }

    private static double NormalizeDegrees(double degrees)
    {
        while (degrees > 180) degrees -= 360;
        while (degrees <= -180) degrees += 360;
        return Math.Round(degrees, 6) + 0d;
    }

    private ModelRouteFrame EmptyFrame(string message)
    {
        return new ModelRouteFrame(Rectangle.Empty, 0, 0, false, CurrentState, Array.Empty<PointF>(), null, null, null, null,
            Array.Empty<RouteSegmentInfo>(), 0, _plane is not null, _planeName, _pickingPlane, false, message,
            Array.Empty<PointF[]>(), Array.Empty<PointF[]>(),
            _points.Select(p => new PointF((float)(p.X * 1000), (float)(p.Y * 1000))).ToArray(), false, null,
            null, Array.Empty<PointF[]>(), ReferenceOverlay.Empty with { PlacingPoints = PlacingPointsActive }, _editMode, _planeOffsetMm);
    }

    private static bool Contains(Rectangle rectangle, int x, int y)
    {
        return x >= rectangle.Left && x < rectangle.Right && y >= rectangle.Top && y < rectangle.Bottom;
    }

    private static Vec3? ToVec3(object? value) => ComValues.ToVec3(value);

    private static double[] ToDoubleArray(object value) => ComValues.ToDoubleArray(value);

    /// <summary>
    /// Converts between model space and graphics-view pixels using the ModelView.Transform matrix,
    /// computed locally. SOLIDWORKS stores it as [R(3x3, row-major), T(3), scale, 0, 0, 0] and applies
    /// p' = scale · (p · R) + T (verified against MathPoint.MultiplyTransform in a live session).
    /// R is orthonormal, so the inverse is p = Rᵀ-applied (p' − T) / scale.
    /// </summary>
    private sealed class ViewProjection(MathUtility math, double[] m, int width, int height)
    {
        private readonly double _scale = m[12] == 0 ? 1 : m[12];

        public MathUtility Math => math;
        public int Width => width;
        public int Height => height;

        public Vec3 ModelToView(Vec3 p) => new(
            _scale * (p.X * m[0] + p.Y * m[3] + p.Z * m[6]) + m[9],
            _scale * (p.X * m[1] + p.Y * m[4] + p.Z * m[7]) + m[10],
            _scale * (p.X * m[2] + p.Y * m[5] + p.Z * m[8]) + m[11]);

        public Vec3 ViewToModel(double x, double y, double z)
        {
            var qx = (x - m[9]) / _scale;
            var qy = (y - m[10]) / _scale;
            var qz = (z - m[11]) / _scale;
            return new Vec3(
                qx * m[0] + qy * m[1] + qz * m[2],
                qx * m[3] + qy * m[4] + qz * m[5],
                qx * m[6] + qy * m[7] + qz * m[8]);
        }

        public PointF Normalize(Vec3 modelPoint)
        {
            var view = ModelToView(modelPoint);
            return new PointF((float)(view.X / width), (float)(view.Y / height));
        }

        public (Vec3 Origin, Vec3 Direction) Ray(double x, double y)
        {
            var near = ViewToModel(x, y, 0);
            var far = ViewToModel(x, y, 1);
            return (near, (far - near).Normalized());
        }
    }

    private sealed record RoutePlane(Vec3 Origin, Vec3 Horizontal, Vec3 Vertical, Vec3 Normal)
    {
        public Vec3 ToModel(Vec2 point) => Origin + Horizontal * point.X + Vertical * point.Y;

        public Vec2 ToPlane(Vec3 point)
        {
            var offset = point - Origin;
            return new Vec2(offset.Dot(Horizontal), offset.Dot(Vertical));
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("ole32.dll", CharSet = CharSet.Unicode)]
    private static extern int CLSIDFromProgID(string programId, out Guid classId);

    [DllImport("oleaut32.dll", PreserveSig = true)]
    private static extern int GetActiveObject(ref Guid classId, nint reserved,
        [MarshalAs(UnmanagedType.IUnknown)] out object runningObject);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetClientRect(nint windowHandle, out NativeRect rect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ClientToScreen(nint windowHandle, ref NativePoint point);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint windowHandle);
}
