# Busbar Route Tracker — .NET 10

Draws a flat busbar route (straight runs and angled bends in one plane) over the SOLIDWORKS 2025 graphics view, and can write it into a 3D sketch.

## Run
1. Run `dotnet restore`, `dotnet build`, then `dotnet run` in this folder.
2. Start SOLIDWORKS 2025 and open a part or assembly.
3. Click a planar face (or empty space) in the graphics view to start.

## Drawing
| Action | Result |
|---|---|
| `Num 7` (or **Pick face / plane**), select in SOLIDWORKS, `Num 7` again (**Confirm plane**) | While selecting, clicks only select in SOLIDWORKS and place no points. The second press locks the selected flat face or reference plane; the next click places the first point. The plane stays chosen after Clear, until **Release**. |
| **Use selected** (dashboard) | Uses the face or reference plane already selected in SOLIDWORKS (graphics area or FeatureManager tree). |
| First click without a chosen plane | Starts the route on the clicked flat face, otherwise on a screen-parallel plane through the click. |
| `Num 0` (cursor over the graphics view) | Finishes the line. Clicks are then ignored until **Continue** or **Clear**. |
| Each next click | Adds a bend point and keeps drawing. Collinear clicks extend the current run. |
| **Left click** while drawing | Places the point; the next segment is **STRAIGHT** (horizontal or vertical in the drawing plane), shown with long dotted crosshairs. A line always starts straight. |
| **Right click** while drawing | Places the point; the next segment is **ANGLE** (follows the cursor, or the angle snap). The SOLIDWORKS context menu is suppressed only while a line is being drawn. Toggle with *Left = straight, Right = angle* in the dashboard. |
| `Esc` (cursor over the graphics view) | Stops the line, same as `Num 0` (while selecting a plane, cancels the selection). `Num 2` pauses instead. |
| `Backspace` (cursor over the graphics view) | Removes the last point. |

The dashboard sets the **angle snap** (0°/90° only, 45°, 30°, 15° or free) and the **length step** (off, 1, 5 or 10 mm), and can pause after every point. Angles are measured in the route plane from its horizontal axis (screen-right when the route was started), counter-clockwise positive. **Bend** is the signed change of direction from the previous segment.

All points lie on the locked plane, so the route stays flat when you rotate, zoom or pan. If the plane turns edge-on to the view, clicks are ignored until you rotate back.

By default the angle and length follow the cursor freely; snapping is optional.

### Several profiles
The **Profiles** card holds any number of routes. Each profile has its **own reference geometry**: a new profile starts with none (Num + to add its own), and switching profiles shows that profile's references again. **+ New profile** keeps the current route (it stays visible in SOLIDWORKS and on the canvas, thinner and muted, with its name) and starts an empty one; a chosen drawing plane carries over (Release plane / Num 9 to pick another). Click a profile to make it active — Continue extends it, Edit route points / line offset change it, **Create sheet-metal busbar** and **Create 3D sketch only** build only the active profile. **Create all busbars** builds one busbar per profile. ✎ renames, ✕ deletes (the last profile is only cleared). Profiles are cleared when you switch documents. **Reset all** (top right) deletes every profile, all references and the drawing plane and ends any edit/selection mode; busbar size and other settings are kept.

**Segment names** (switch off with *Segment names (A, B, C)* in the drawing options): lengths are named from START in order — `A = 3.079 in`, `B = 6.692 in`, `C = …` (after Z: AA, AB, …) — in the SOLIDWORKS view, on the route canvas and in the segment table. The segment being drawn shows its upcoming name at the cursor.

**Overall dimensions** (switch off with *Overall H / V dimensions*): the SOLIDWORKS view shows the route's **Overall H** (horizontal extent, below the route) and **Overall V** (vertical extent, to its right) as blue dimension lines with extension lines from the extreme points, measured along the drawing plane's horizontal/vertical axes. They include the live segment while drawing and update while editing. The dashboard lists them next to Total length.

**Units**: lengths are shown and entered in **inches** by default (switch to mm in the dashboard). Length snap steps are 1/16, 1/8, 1/4, 1/2 and 1 in. Busbar height (width across the plane) is chosen from a dropdown: 3, 3 1/2, 4, 4 1/2 or 5 in (default 3 in). Thickness is fixed at 1/4 in for every busbar. Inner bend radius default 1/4 in. A new busbar part is set to IPS (inch) units.

### Editing the route
In the dashboard, click **Edit route points**. Route points get blue rings in the SOLIDWORKS view: press on one with the **left or right** button and drag it — the press is hidden from SOLIDWORKS, so nothing is selected or moved there. While dragging, the point stays on the drawing plane, snaps to references (ON POINT / ON LINE / OFFSET / ALIGNED) and lines up horizontally/vertically with its neighbouring points within 12 px, so straight runs stay straight. You can also drag a vertex on the route canvas. SOLIDWORKS clicks are disabled while edit mode is active; click **Done editing** to resume normal drawing. Use **Plane offset** to move the entire route parallel to its drawing/reference plane; positive and negative values move in opposite plane-normal directions. The offset uses the selected units and is included in the SOLIDWORKS build and 3D preview.

### Numpad hotkeys
Active while the mouse is over the SOLIDWORKS graphics view (NumLock on or off); the keys are not passed to SOLIDWORKS there.

| Key | Action | Key | Action |
|---|---|---|---|
| Num 0 | Finish line | Num 7 | Pick face / plane |
| Num 1 | Undo point | Num 8 | Use selected face / plane |
| Num 2 | Pause | Num 9 | Release plane |
| Num 3 | Continue | | |
| Num 4 | Clear route | | |
| Num 5 | Flip thickness side (left → right → centred) | Num 6 | Flip width (centred → front → back) |

### Reference geometry (construction snapping)
`Num +` (or **Reference mode**) starts selecting: clicks only select in SOLIDWORKS (Ctrl for several, no route points). **ADD** (`Num Enter` or the button) adds the current selection as a new group and clears the SOLIDWORKS selection — repeat for as many groups as needed. `Num +` again = **Done** (adds anything still selected); `Esc` cancels; `Num −` clears all references. ADD also works outside reference mode. Supported: vertices, edges (straight edges as lines; arcs/circles add their centre; other curves as chords), reference axes (infinite), reference points, sketch points/lines/arc centres — including inside assembly components. References are drawn in magenta in SOLIDWORKS.

The **first point** snaps too: before the first click the marker and label already show where it will land (without a chosen plane the preview uses a screen-facing plane, and the click then snaps on the plane taken from the clicked face).

While drawing (live cursor and clicks), within 12 px:
1. **ON POINT** — snaps onto a reference point (projected onto the drawing plane).
2. **ON LINE** — slides along the nearest reference line/edge/axis.
3. **ALIGNED** — otherwise lines up horizontally and/or vertically (in the drawing plane) with a reference point, with dotted green tracking lines.

**Line offset from ref** (edit toolbar under the route canvas, in the chosen units): the busbar line keeps this distance from a reference line, measured in the drawing plane (unlike *Plane offset*, which moves along the plane normal).
- **Apply to route**: moves the whole route sideways so its run that is parallel and closest to a reference line sits at that distance. Change the value and press it again to adjust.
- **⇄ Switch direction**: puts the last offset route or segment on the other side of the same reference line, at the same distance.
- *While drawing*: besides ON LINE, the cursor snaps onto the parallels at that distance on both sides of each reference line/edge/axis (**OFFSET** label, dotted line back to the reference). Finite edges snap only alongside their length.
- *In edit mode*: click a **segment** (not a vertex) on the route canvas to move it sideways to that distance from the nearest parallel reference line, on the side it is already on. Its two end points move; neighbouring segments stretch. With offset 0 it moves onto the line.

**Multiple references**: every `Num +` add becomes its own group (*Ref 1*, *Ref 2*, … with a summary such as "2 vertices, 1 axis"). In the dashboard each group can be switched on/off or removed; *Snap to references* turns all snapping off without deleting anything.

**Placing points ON/OFF** (`Num *` or the toolbar button): when OFF, clicks never place route points, so you can select freely in SOLIDWORKS. It is **OFF when the app starts** (and after Reset all) — turn it on to draw. It is also OFF automatically while selecting references or a plane; a red badge in the corner of the SOLIDWORKS view shows when points are off.

Snapping works together with STRAIGHT/ANGLE mode, and a snapped length is not rounded by the length step. References are cleared when you switch documents.

### Preview before building
- **Dashboard 3D preview** (three.js, bundled in `wwwroot/lib`): the busbar with its real width, thickness, bend radius and sides, plus the drawing plane and its front direction (blue arrow). Front / Iso / Top views; drag to rotate.
- **In SOLIDWORKS**: a dotted line shows the bar's other face (thickness side) and the **W** arrow shows the width direction. Num 5 / Num 6 flip them live.
- After **Create sheet-metal busbar**, the Base Flange is probed in the middle of its longest run; if SOLIDWORKS put the thickness or width on the other side than the preview, the feature is flipped (`ReverseThickness` / `ReverseDirection`, `SymmetricThickness` for centred).

## Creating the busbar (sheet metal)
Choose the **busbar height** (3–5 in; thickness is always 1/4 in), set the **inner bend radius**, **K-factor**, **width placement** and **flip thickness side** in the dashboard, then click **Create sheet-metal busbar**:
1. A reference plane is created on the drawing plane (through three helper points in a hidden 3D sketch).
2. The route is drawn on it as an open 2D sketch (`Busbar WxT route`).
3. A sheet-metal **Base Flange** is made from that sketch: thickness = bar thickness, depth = bar width, bends at every corner with the inner radius and K-factor.

The drawn line is one face of the bar; the thickness goes to one side of it (**Flip thickness side** for the other). The width is centred on the drawing plane or placed fully on one side. Because it is real sheet metal, **Flatten** and the flat pattern give the cut length and bend positions, and you can edit the sketch, thickness or radius afterwards in SOLIDWORKS.

**Material**: Copper (SOLIDWORKS library *Copper*, copper colour) or Aluminium (*1060 Alloy*, light silver). A new busbar part gets the library material (correct mass) and colour; inside an existing part only the busbar body is coloured. Names and files carry `Cu` / `Al`, e.g. `Busbar_Cu_2x0.25in_<timestamp>.SLDPRT`. The 3D preview uses the same colours.

**Part vs assembly sides**: *Thickness side* and *Width placement* are remembered separately for parts and for assemblies and switch automatically with the active document (the 2. Busbar card says which set you are editing). Assemblies default to *Back side* width (the route is one long edge of the bar, aligned with the route / 3D sketch) and *Right of line* thickness; set them once and they are kept, also between runs (`%LocalAppData%BusbarCursorTrackingSampleplacement.txt`). Num 5 / Num 6 change the set of the active document.

In an **assembly**, this is built in a new part (default part template), saved next to the assembly as `Busbar_<W>x<T>_<timestamp>.SLDPRT` (in Documents if the assembly is unsaved), inserted with its origin on the assembly origin and fixed. In a **part**, the busbar is added as a separate body.

**Create 3D sketch only** writes just the drawn polyline into the active document.

## Limitations
- The preview assumes an orthographic view (turn off Perspective).
- The plane is taken from the face SOLIDWORKS selects on the first click; if nothing planar is selected, the screen plane is used.
- The project references the SOLIDWORKS API under `C:\Program Files\SOLIDWORKS Corp 2025 SP5.0\SOLIDWORKS\api\redist`; update `SolidWorksApiRedist` in the project file if SOLIDWORKS is installed elsewhere.
