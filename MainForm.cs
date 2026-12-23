using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using BusbarCursorTrackingSample.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace BusbarCursorTrackingSample;

/// <summary>
/// Dashboard window. All SOLIDWORKS work (polling and building) runs on a dedicated STA worker
/// thread: calls into a large SOLIDWORKS session take milliseconds each and can block for seconds
/// while it is busy, which would otherwise freeze this window (no drag, no close). The UI thread
/// only paints the overlay and forwards the newest state to the dashboard.
/// </summary>
public sealed class MainForm : Form
{
    private const int PollIntervalMilliseconds = 40;

    private static readonly JsonSerializerOptions WebJsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly int[] AllowedAngleSteps = [0, 15, 30, 45, 90];

    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private readonly WindowCursorTracker _cursorTracker = new();
    private readonly SolidWorksModelRouteTracker _routeTracker = new(); // worker thread only
    private readonly SolidWorksOverlayForm _overlay = new();

    private readonly ConcurrentQueue<(string Name, Action Run)> _commands = new();
    private readonly ManualResetEventSlim _wake = new();
    private Thread? _worker;
    private volatile bool _stopping;
    private volatile bool _dashboardReady;

    private sealed record UiUpdate(ModelRouteFrame Frame, string Json, bool UseInches);
    private UiUpdate? _pendingUpdate;
    private int _uiUpdateQueued;

    // Activity light on the dashboard: on while a command is queued or running, or SOLIDWORKS holds up an update.
    private const int ActivityCheckMilliseconds = 50;
    private const int SlowUpdateMilliseconds = 250;
    private readonly System.Windows.Forms.Timer _activityTimer = new() { Interval = ActivityCheckMilliseconds };
    private long _commandsQueued;           // UI thread
    private long _commandsDone;             // written by the worker, after the update that follows the command
    private long _workStartedAt;            // written by the worker: tick count of the current pass, 0 while waiting
    private volatile string? _runningCommand; // written by the worker
    private (bool Busy, string? Command) _shownActivity; // UI thread
    private string? _savedPlacementKey; // worker thread: last saved part/assembly sides

    public MainForm()
    {
        Text = "Busbar Route Tracker (.NET 10)";
        Width = 1200;
        Height = 820;
        Controls.Add(_web);
        Shown += InitializeWebView;
        FormClosing += (_, _) => Shutdown();
        _activityTimer.Tick += (_, _) => UpdateActivity(null);
        _activityTimer.Start();

        try
        {
            _cursorTracker.StartInputTracking();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Could not monitor clicks in SOLIDWORKS.\n\n{ex.Message}", "Mouse tracking error");
        }

        _routeTracker.Busbar.LoadPlacement(); // part / assembly sides remembered from the last run
        _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "SOLIDWORKS worker" };
        _worker.SetApartmentState(ApartmentState.STA);
        _worker.Start();
    }

    private async void InitializeWebView(object? sender, EventArgs e)
    {
        var userDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BusbarCursorTrackingSample",
            "WebView2");

        try
        {
            Directory.CreateDirectory(userDataFolder);
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: userDataFolder);
            await _web.EnsureCoreWebView2Async(environment);
            _web.CoreWebView2.WebMessageReceived += OnWebMessage;
            _web.NavigationCompleted += (_, _) => _dashboardReady = true;
            _web.Source = new Uri(Path.Combine(AppContext.BaseDirectory, "wwwroot", "index.html"));
        }
        catch (Exception ex)
        {
            MessageBox.Show($"{ex.Message}\n\nWebView2 profile folder: {userDataFolder}", "WebView2 error");
        }
    }

    private void Shutdown()
    {
        _stopping = true;
        _activityTimer.Dispose();
        _wake.Set();
        _worker?.Join(2000); // a SOLIDWORKS call in progress is abandoned (background thread)
        _cursorTracker.Dispose();
        _overlay.Dispose();
    }

    // ---------------------------------------------------------------- worker thread

    private void WorkerLoop()
    {
        var clock = Stopwatch.StartNew();
        long commandsRun = 0;
        while (!_stopping)
        {
            var started = clock.ElapsedMilliseconds;
            Volatile.Write(ref _workStartedAt, Environment.TickCount64);

            while (_commands.TryDequeue(out var command) && !_stopping)
            {
                _runningCommand = command.Name;
                commandsRun++;
                try
                {
                    command.Run();
                }
                catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or InvalidCastException)
                {
                    // The tracker reports its own errors in the status line; never kill the worker.
                }
            }

            if (_dashboardReady && !_stopping)
            {
                try
                {
                    Poll();
                }
                catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or InvalidCastException)
                {
                }
            }

            // Several commands only leave a request that the update above carries out, so they are done now, not earlier.
            _runningCommand = null;
            Volatile.Write(ref _commandsDone, commandsRun);
            Volatile.Write(ref _workStartedAt, 0);

            var wait = PollIntervalMilliseconds - (int)(clock.ElapsedMilliseconds - started);
            _wake.Wait(Math.Max(5, wait)); // a dashboard command wakes the worker early
            _wake.Reset();
        }
    }

    private void Poll()
    {
        var cursor = _cursorTracker.Read();
        var route = _routeTracker.Update(cursor);
        _cursorTracker.SetGraphicsViewBounds(route.ViewBounds);
        _cursorTracker.CaptureRightClick = _routeTracker.CaptureRightClick;
        _cursorTracker.SetDragHandles(route.EditMode && route.ViewBounds.Width > 0
            ? route.Points.Select(p => new Point(
                route.ViewBounds.Left + (int)Math.Round(p.X * route.ViewWidth),
                route.ViewBounds.Top + (int)Math.Round(p.Y * route.ViewHeight))).ToArray()
            : null);

        var settings = _routeTracker.Settings;
        var busbar = _routeTracker.Busbar;
        var placementKey = $"{busbar.PartWidthPlacement}{busbar.PartThicknessSide}{busbar.AssemblyWidthPlacement}{busbar.AssemblyThicknessSide}";
        if (placementKey != _savedPlacementKey)
        {
            if (_savedPlacementKey is not null) busbar.SavePlacement(); // changed from the dashboard or Num 5 / Num 6
            _savedPlacementKey = placementKey;
        }
        var message = new
        {
            solidWorksWindowDetected = cursor.SolidWorksWindowDetected,
            solidWorksForeground = cursor.SolidWorksForeground,
            cursorInsideSolidWorksWindow = cursor.CursorInsideSolidWorksWindow,
            screenX = cursor.ScreenX,
            screenY = cursor.ScreenY,
            relativeX = cursor.RelativeX,
            relativeY = cursor.RelativeY,
            viewportWidth = cursor.ClientWidth,
            viewportHeight = cursor.ClientHeight,
            modelViewWidth = route.ViewWidth,
            modelViewHeight = route.ViewHeight,
            routePoints = route.Points,
            drawing = route.Drawing,
            livePoint = route.LivePoint,
            cursorPoint = route.CursorPoint,
            angle = route.AngleDegrees,
            liveLengthMm = route.LiveLengthMm,
            segments = route.Segments,
            totalLengthMm = route.TotalLengthMm,
            profiles = _routeTracker.DescribeProfiles(),
            saveFolder = _routeTracker.SaveFolder,
            otherProfiles = route.OtherProfiles,
            overallHorizontalMm = route.Dimensions?.FirstOrDefault(d => d.Axis == "H")?.LengthMm,
            overallVerticalMm = route.Dimensions?.FirstOrDefault(d => d.Axis == "V")?.LengthMm,
            planeLocked = route.PlaneLocked,
            planeName = route.PlaneName,
            pickingPlane = route.PickingPlane,
            pickSelection = route.PickSelectionName,
            segmentMode = route.SegmentMode,
            references = new
            {
                points = route.References.PointCount,
                lines = route.References.LineCount,
                picking = route.References.PickingReferences,
                snap = route.References.SnapKind,
                groups = route.References.Groups
            },
            placingPoints = route.References.PlacingPoints,
            state = route.State.ToString().ToLowerInvariant(),
            localPointsMm = route.LocalPointsMm,
            localIncludesLive = route.LocalIncludesLive,
            editMode = route.EditMode,
            planeOffsetMm = route.PlaneOffsetMm,
            placingSlots = route.PlacingSlots,
            slots = _routeTracker.DescribeSlots(),
            slotFace = _routeTracker.SlotFaceName,
            slotFaceInfo = _routeTracker.SlotFaceInfo,
            slotOtherFaces = _routeTracker.OtherSlotFaces,
            editedBusbar = _routeTracker.EditedBusbar,
            busbarEditAnswer = new { number = _routeTracker.EditAnswer.Number, text = _routeTracker.EditAnswer.Text },
            slotHover = _routeTracker.DescribeSlotHover(),
            slotCardMeasure = _routeTracker.SlotCardMeasure,
            selectedSlotId = _routeTracker.SelectedSlotId,
            slotSettingsVersion = _routeTracker.SlotSettingsVersion,
            settings = new
            {
                angleStep = settings.AngleStepDegrees,
                lengthStepMm = settings.LengthStepMm,
                pauseAfterEachPoint = settings.PauseAfterEachPoint,
                units = settings.UseInches ? "in" : "mm",
                mouseModes = settings.MouseModes,
                snapToReferences = settings.SnapToReferences,
                alignToModelAxes = settings.AlignToModelAxes,
                refLineOffsetMm = settings.ReferenceLineOffsetMm,
                lineOffsetApplied = _routeTracker.HasLineOffsetTarget,
                showSegmentNames = settings.ShowSegmentNames,
                showOverallDimensions = settings.ShowOverallDimensions,
                widthMm = busbar.WidthMm,
                thicknessMm = busbar.ThicknessMm,
                bendRadiusMm = busbar.InnerBendRadiusMm,
                kFactor = busbar.KFactor,
                widthPlacement = busbar.WidthPlacement.ToString(),
                thicknessSide = busbar.ThicknessSide.ToString(),
                inAssembly = busbar.InAssembly,
                material = busbar.Material.ToString(),
                slotShape = _routeTracker.SlotDefaults.Shape.ToString(),
                slotLengthMm = _routeTracker.SlotDefaults.LengthMm,
                slotWidthMm = _routeTracker.SlotDefaults.WidthMm,
                slotAlongBar = _routeTracker.SlotDefaults.AlongBar,
                slotCountAlong = _routeTracker.SlotDefaults.CountAlong,
                slotSpacingAlongMm = _routeTracker.SlotDefaults.SpacingAlongMm,
                slotCountAcross = _routeTracker.SlotDefaults.CountAcross,
                slotSpacingAcrossMm = _routeTracker.SlotDefaults.SpacingAcrossMm,
                slotCentreOnHeight = _routeTracker.SlotDefaults.CentreOnHeight,
                slotUsePattern = _routeTracker.SlotDefaults.UsePattern,
                slotMeasureAlong = _routeTracker.SlotDefaults.MeasureAlong.ToString(),
                slotMeasureAcross = _routeTracker.SlotDefaults.MeasureAcross.ToString()
            },
            message = cursor.Message,
            routeMessage = route.Message
        };

        // Hand the newest state to the UI thread; if it has not drawn the previous one yet,
        // that one is simply replaced (no backlog).
        Volatile.Write(ref _pendingUpdate, new UiUpdate(route, JsonSerializer.Serialize(message, WebJsonOptions), settings.UseInches));
        if (Interlocked.Exchange(ref _uiUpdateQueued, 1) == 0)
        {
            try
            {
                if (IsHandleCreated && !IsDisposed)
                {
                    BeginInvoke(ApplyUiUpdate);
                    return;
                }
            }
            catch (InvalidOperationException)
            {
                // The window is closing.
            }

            Interlocked.Exchange(ref _uiUpdateQueued, 0);
        }
    }

    /// <summary>Queues work for the SOLIDWORKS worker thread and wakes it.</summary>
    private void RunOnWorker(string name, Action action)
    {
        _commandsQueued++;
        _commands.Enqueue((name, action));
        _wake.Set();
        UpdateActivity(name);
    }

    // ---------------------------------------------------------------- UI thread

    /// <summary>
    /// Tells the dashboard when SOLIDWORKS starts and stops working, and on which command. Sent from the UI thread,
    /// because the worker's own updates stop while a SOLIDWORKS call blocks it.
    /// </summary>
    private void UpdateActivity(string? justQueued)
    {
        if (_stopping || !_dashboardReady)
        {
            return;
        }

        var startedAt = Volatile.Read(ref _workStartedAt);
        var commandWaiting = justQueued is not null || Volatile.Read(ref _commandsDone) < _commandsQueued;
        var slowUpdate = startedAt != 0 && Environment.TickCount64 - startedAt > SlowUpdateMilliseconds;
        var busy = commandWaiting || slowUpdate;
        var command = busy ? _runningCommand ?? justQueued ?? _shownActivity.Command : null;
        if (_shownActivity == (busy, command))
        {
            return;
        }

        _shownActivity = (busy, command);
        _web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new { activity = new { busy, command } }, WebJsonOptions));
    }

    private void ApplyUiUpdate()
    {
        Interlocked.Exchange(ref _uiUpdateQueued, 0);
        if (_stopping || Volatile.Read(ref _pendingUpdate) is not UiUpdate update)
        {
            return;
        }

        _overlay.UseInches = update.UseInches;
        _overlay.SetOverlay(update.Frame);
        _web.CoreWebView2?.PostWebMessageAsJson(update.Json);
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        JsonElement root;
        try
        {
            using var json = JsonDocument.Parse(e.WebMessageAsJson);
            root = json.RootElement.Clone(); // the worker uses it after the document is disposed
        }
        catch (JsonException)
        {
            return;
        }

        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("command", out var commandElement)
            || commandElement.ValueKind != JsonValueKind.String)
        {
            return;
        }

        if (commandElement.GetString() == "browseSaveFolder")
        {
            BeginInvoke(BrowseSaveFolder); // a dialog must not open inside a WebView2 event
            return;
        }

        var tracker = _routeTracker;
        Action? action = commandElement.GetString() switch
        {
            "undo" => tracker.Undo,
            "pause" => tracker.Pause,
            "clear" => tracker.Clear,
            "finish" => tracker.Finish,
            "continue" => tracker.Continue,
            "pickPlane" => tracker.TogglePlanePicking,
            "cancelPick" => tracker.CancelPlanePicking,
            "useSelectedPlane" => tracker.UseSelectedPlane,
            "releasePlane" => tracker.ReleasePlane,
            "flipThickness" => tracker.FlipThickness,
            "flipWidth" => tracker.FlipWidth,
            "pickReferences" => tracker.ToggleReferencePicking,
            "cancelReferences" => tracker.CancelReferencePicking,
            "clearReferences" => tracker.ClearReferences,
            "togglePlacing" => tracker.TogglePlacingPoints,
            "editMode" when root.TryGetProperty("enabled", out var editEnabled)
                && editEnabled.ValueKind is JsonValueKind.True or JsonValueKind.False
                => () => tracker.SetEditMode(editEnabled.GetBoolean()),
            "movePoint" when root.TryGetProperty("index", out var pointIndex)
                && pointIndex.TryGetInt32(out var editIndex)
                && root.TryGetProperty("x", out var pointX) && pointX.TryGetDouble(out var normalizedX)
                && root.TryGetProperty("y", out var pointY) && pointY.TryGetDouble(out var normalizedY)
                => () => tracker.RequestPointEdit(editIndex, normalizedX, normalizedY),
            "planeOffset" when root.TryGetProperty("offsetMm", out var offsetElement) && offsetElement.TryGetDouble(out var offsetMm)
                => () => tracker.SetPlaneOffset(offsetMm),
            "offsetSegment" when root.TryGetProperty("index", out var segmentElement) && segmentElement.TryGetInt32(out var segmentIndex)
                => () => tracker.OffsetSegmentFromReference(segmentIndex),
            "lineOffsetRoute" => () =>
            {
                if (root.TryGetProperty("offsetMm", out var lineOffsetElement) && lineOffsetElement.TryGetDouble(out var lineOffsetMm)
                    && lineOffsetMm >= 0 && lineOffsetMm <= 100000)
                {
                    tracker.Settings.ReferenceLineOffsetMm = lineOffsetMm;
                }

                tracker.OffsetRouteFromReference();
            },
            "lineOffsetFlip" => tracker.SwitchLineOffsetDirection,
            "newProfile" => tracker.NewProfile,
            "resetAll" => tracker.ResetAll,
            "createAllBusbars" => tracker.CreateAllBusbars,
            "selectProfile" when root.TryGetProperty("id", out var selectElement) && selectElement.TryGetInt32(out var selectId)
                => () => tracker.SelectProfile(selectId),
            "deleteProfile" when root.TryGetProperty("id", out var deleteElement) && deleteElement.TryGetInt32(out var deleteId)
                => () => tracker.DeleteProfile(deleteId),
            "setPartNo" when root.TryGetProperty("id", out var renameElement) && renameElement.TryGetInt32(out var renameId)
                && root.TryGetProperty("partNo", out var partNoElement) && partNoElement.ValueKind == JsonValueKind.String
                => () => tracker.SetPartNo(renameId, partNoElement.GetString() ?? ""),
            "clearSaveFolder" => () => tracker.SetSaveFolder(null),
            "addReferences" => tracker.AddSelectedReferences,
            "referenceEnabled" when root.TryGetProperty("id", out var idElement) && idElement.TryGetInt32(out var enableId)
                => () => tracker.SetReferenceGroupEnabled(enableId,
                    root.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.True),
            "removeReference" when root.TryGetProperty("id", out var removeElement) && removeElement.TryGetInt32(out var removeId)
                => () => tracker.RemoveReferenceGroup(removeId),
            "slotMode" => tracker.ToggleSlotMode,
            "clearSlots" => tracker.ClearSlots,
            "applySlotsToAll" => tracker.ApplySlotDefaultsToAll,
            "useSlotFace" => tracker.UseSelectedSlotFace,
            "releaseSlotFace" => tracker.ReleaseSlotFace,
            "addSlotFaces" => tracker.AddSelectedSlotFaces,
            "removeSlotFace" when root.TryGetProperty("id", out var removeFace) && removeFace.TryGetInt32(out var removeFaceId)
                => () => tracker.RemoveSlotFace(removeFaceId),
            "cutSlots" => tracker.CutSlots,
            "removeSlot" when root.TryGetProperty("id", out var removeSlot) && removeSlot.TryGetInt32(out var removeSlotId)
                => () => tracker.RemoveSlot(removeSlotId),
            "flipSlot" when root.TryGetProperty("id", out var flipSlot) && flipSlot.TryGetInt32(out var flipSlotId)
                => () => tracker.FlipSlotDirection(flipSlotId),
            "selectSlot" when root.TryGetProperty("id", out var selectSlot) && selectSlot.TryGetInt32(out var selectSlotId)
                => () => tracker.SelectSlot(selectSlotId),
            "slotPosition" when root.TryGetProperty("id", out var moveSlot) && moveSlot.TryGetInt32(out var moveSlotId)
                => CoalescedSlotMove(moveSlotId, TypedMillimetres(root, "alongMm"), TypedMillimetres(root, "acrossMm")),
            "addSlotAt" when TypedMillimetres(root, "alongMm") is double addAlongMm
                => () => tracker.AddSlotAt(addAlongMm, TypedMillimetres(root, "acrossMm")),
            "loadBusbar" => tracker.LoadSelectedBusbar,
            "closeBusbar" => tracker.CloseEditedBusbar,
            "applyBusbar" when root.TryGetProperty("version", out var editVersion) && editVersion.TryGetInt32(out var loadedVersion)
                => () => tracker.ApplyBusbarEdit(loadedVersion, EditedValues(root), EditedRoute(root)),
            "createSketch" => tracker.CreateSketch,
            "createBusbar" => tracker.CreateBusbar,
            "settings" => () => ApplySettings(root),
            _ => null,
        };

        if (action is not null)
        {
            RunOnWorker(commandElement.GetString()!, action);
        }
    }

    private void BrowseSaveFolder()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Folder for new busbar parts",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
        };
        if (_routeTracker.SaveFolder is string current && Directory.Exists(current))
        {
            dialog.InitialDirectory = current;
        }

        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            var folder = dialog.SelectedPath;
            RunOnWorker("setSaveFolder", () => _routeTracker.SetSaveFolder(folder));
        }
    }

    // Slot distances typed or scrolled arrive faster than SOLIDWORKS redraws: only the latest per slot is applied
    // (one queued run takes whatever has arrived by the time the worker gets to it).
    private readonly object _slotMovesLock = new();
    private readonly Dictionary<int, (double? AlongMm, double? AcrossMm)> _slotMoves = [];
    private bool _slotMovesQueued;

    private Action? CoalescedSlotMove(int id, double? alongMm, double? acrossMm)
    {
        lock (_slotMovesLock)
        {
            _slotMoves[id] = _slotMoves.TryGetValue(id, out var waiting)
                ? (alongMm ?? waiting.AlongMm, acrossMm ?? waiting.AcrossMm)
                : (alongMm, acrossMm);
            if (_slotMovesQueued)
            {
                return null;
            }

            _slotMovesQueued = true;
        }

        return () =>
        {
            KeyValuePair<int, (double? AlongMm, double? AcrossMm)>[] moves;
            lock (_slotMovesLock)
            {
                moves = [.. _slotMoves];
                _slotMoves.Clear();
                _slotMovesQueued = false;
            }

            foreach (var (slotId, (along, across)) in moves)
            {
                _routeTracker.MoveSlot(slotId, along, across);
            }
        };
    }

    // ---------------------------------------------------------------- settings (worker thread)

    private void ApplySettings(JsonElement root)
    {
        var busbar = _routeTracker.Busbar;
        if (TryGetMillimetres(root, "widthMm", 1, 1000, out var width))
        {
            busbar.WidthMm = width; // snaps to the allowed 3–5 in sizes; thickness is fixed at 1/4 in
        }

        if (TryGetMillimetres(root, "bendRadiusMm", 0.1, 1000, out var radius))
        {
            busbar.InnerBendRadiusMm = radius;
        }

        if (TryGetMillimetres(root, "kFactor", 0, 1, out var kFactor))
        {
            busbar.KFactor = kFactor;
        }

        if (root.TryGetProperty("widthPlacement", out var placement)
            && Enum.TryParse<WidthPlacement>(placement.GetString(), true, out var widthPlacement))
        {
            busbar.WidthPlacement = widthPlacement;
        }

        if (root.TryGetProperty("material", out var material)
            && Enum.TryParse<BusbarMaterial>(material.GetString(), true, out var busbarMaterial))
        {
            busbar.Material = busbarMaterial;
        }

        if (root.TryGetProperty("thicknessSide", out var side)
            && Enum.TryParse<ThicknessSide>(side.GetString(), true, out var thicknessSide))
        {
            busbar.ThicknessSide = thicknessSide;
        }

        var slots = _routeTracker.SlotDefaults;
        if (root.TryGetProperty("slotShape", out var slotShape) && slotShape.ValueKind == JsonValueKind.String
            && Enum.TryParse<SlotShape>(slotShape.GetString(), true, out var shape))
        {
            slots.Shape = shape;
        }

        if (TryGetMillimetres(root, "slotLengthMm", 0.5, 1000, out var slotLength))
        {
            slots.LengthMm = slotLength;
        }

        if (TryGetMillimetres(root, "slotWidthMm", 0.5, 500, out var slotWidth))
        {
            slots.WidthMm = slotWidth;
        }

        if (root.TryGetProperty("slotAlongBar", out var slotAlong)
            && slotAlong.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            slots.AlongBar = slotAlong.GetBoolean();
        }

        if (root.TryGetProperty("slotCountAlong", out var countAlong) && countAlong.TryGetInt32(out var along) && along is >= 1 and <= 100)
        {
            slots.CountAlong = along;
        }

        if (TryGetMillimetres(root, "slotSpacingAlongMm", -2000, 2000, out var spacingAlong))
        {
            slots.SpacingAlongMm = spacingAlong; // negative: against the ALONG arrow
        }

        if (root.TryGetProperty("slotCountAcross", out var countAcross) && countAcross.TryGetInt32(out var across) && across is >= 1 and <= 20)
        {
            slots.CountAcross = across;
        }

        if (TryGetMillimetres(root, "slotSpacingAcrossMm", -2000, 2000, out var spacingAcross))
        {
            slots.SpacingAcrossMm = spacingAcross; // negative: against the ACROSS arrow
        }

        if (root.TryGetProperty("slotCentreOnHeight", out var centreOnHeight)
            && centreOnHeight.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            slots.CentreOnHeight = centreOnHeight.GetBoolean();
        }

        if (root.TryGetProperty("slotUsePattern", out var usePattern)
            && usePattern.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            slots.UsePattern = usePattern.GetBoolean();
        }

        if (root.TryGetProperty("slotMeasureAlong", out var measureAlong) && measureAlong.ValueKind == JsonValueKind.String
            && Enum.TryParse<SlotAlongDatum>(measureAlong.GetString(), true, out var alongDatum) && Enum.IsDefined(alongDatum))
        {
            slots.MeasureAlong = alongDatum;
        }

        if (root.TryGetProperty("slotMeasureAcross", out var measureAcross) && measureAcross.ValueKind == JsonValueKind.String
            && Enum.TryParse<SlotAcrossDatum>(measureAcross.GetString(), true, out var acrossDatum) && Enum.IsDefined(acrossDatum))
        {
            slots.MeasureAcross = acrossDatum;
        }

        _routeTracker.ApplySlotDefaultsToSelected(); // the card edits the selected slot

        var settings = _routeTracker.Settings;
        if (root.TryGetProperty("mouseModes", out var mouseModes)
            && mouseModes.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            settings.MouseModes = mouseModes.GetBoolean();
        }

        if (root.TryGetProperty("alignToModelAxes", out var alignToModelAxes)
            && alignToModelAxes.ValueKind is JsonValueKind.True or JsonValueKind.False
            && settings.AlignToModelAxes != alignToModelAxes.GetBoolean())
        {
            settings.AlignToModelAxes = alignToModelAxes.GetBoolean();
            _routeTracker.RequestRealign();
        }

        if (root.TryGetProperty("showSegmentNames", out var showNames)
            && showNames.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            settings.ShowSegmentNames = showNames.GetBoolean();
        }

        if (root.TryGetProperty("showOverallDimensions", out var showDimensions)
            && showDimensions.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            settings.ShowOverallDimensions = showDimensions.GetBoolean();
        }

        if (root.TryGetProperty("snapToReferences", out var snapToReferences)
            && snapToReferences.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            settings.SnapToReferences = snapToReferences.GetBoolean();
        }

        if (TryGetMillimetres(root, "refLineOffsetMm", 0, 100000, out var refLineOffset))
        {
            settings.ReferenceLineOffsetMm = refLineOffset;
        }

        if (root.TryGetProperty("units", out var units) && units.ValueKind == JsonValueKind.String)
        {
            settings.UseInches = units.GetString() != "mm";
        }

        if (root.TryGetProperty("angleStep", out var angle) && angle.TryGetInt32(out var step)
            && AllowedAngleSteps.Contains(step))
        {
            settings.AngleStepDegrees = step;
        }

        if (root.TryGetProperty("lengthStepMm", out var length) && length.TryGetDouble(out var lengthStep)
            && lengthStep >= 0 && lengthStep <= 1000)
        {
            settings.LengthStepMm = lengthStep;
        }

        if (root.TryGetProperty("pauseAfterEachPoint", out var pause)
            && pause.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            settings.PauseAfterEachPoint = pause.GetBoolean();
        }
    }

    private static bool TryGetMillimetres(JsonElement root, string name, double min, double max, out double value)
    {
        value = 0;
        return root.TryGetProperty(name, out var element) && element.TryGetDouble(out value)
            && value >= min && value <= max;
    }

    /// <summary>The changed values of the Edit tab by field key (mm, or a count).</summary>
    private static Dictionary<string, double> EditedValues(JsonElement root) =>
        root.TryGetProperty("values", out var values) && values.ValueKind == JsonValueKind.Object
            ? values.EnumerateObject().Where(value => value.Value.ValueKind == JsonValueKind.Number)
                .ToDictionary(value => value.Name, value => value.Value.GetDouble())
            : [];

    /// <summary>The route of the Edit tab, or null when it was not changed.</summary>
    private static EditSegment[]? EditedRoute(JsonElement root)
    {
        try
        {
            return root.TryGetProperty("route", out var route) && route.ValueKind == JsonValueKind.Array
                ? route.Deserialize<EditSegment[]>(WebJsonOptions)
                : null;
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("The dashboard sent an unreadable route.", exception);
        }
    }

    /// <summary>A distance typed in the dashboard (mm): null when it is missing, null, not a number or beyond ±10 m.</summary>
    private static double? TypedMillimetres(JsonElement root, string name) =>
        root.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.Number
        && element.TryGetDouble(out var value) && Math.Abs(value) <= 10000
            ? value
            : null;
}
