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
The **Profiles** card holds any number of routes. Each profile has its **own reference geometry**: a new profile starts with none (Num + to add its own), and switching profiles shows that profile's references again. **+ New profile** keeps the current route (it stays visible in SOLIDWORKS and on the canvas, thinner and muted, with its name) and starts an empty one; a chosen drawing plane carries over (Release plane / Num 9 to pick another). Click a profile to make it active — Continue extends it, Edit route points / line offset change it, **Create sheet-metal busbar** and **Create 3D sketch only** build only the active profile. **Create all busbars** builds one busbar per profile. ✕ deletes (the last profile is only cleared). Profiles are cleared when you switch documents. **Reset all** (top right) deletes every profile, all references and the drawing plane and ends any edit/selection mode; busbar size and other settings are kept.

**Part No.**: type each profile's part number in its row. In an assembly the busbar is saved under it, e.g. `12-3456.SLDPRT`; a profile without one gets an automatic name (`Busbar_…_<timestamp>`). A part number can be used by only one profile and cannot contain `\ / : * ? " < > |`. **Save folder** (**Browse…**) sets where the parts go and is remembered between runs; ✕ returns to saving next to the assembly. If the file already exists, or a part of that name is open in SOLIDWORKS, nothing is created or overwritten.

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
| Num / | Place slots on the selected face (on / off) | | |

### Reference geometry (construction snapping)
`Num +` (or **Reference mode**) starts selecting: clicks only select in SOLIDWORKS (Ctrl for several, no route points). **ADD** (`Num Enter` or the button) adds the current selection as a new group and clears the SOLIDWORKS selection — repeat for as many groups as needed. `Num +` again = **Done** (adds anything still selected); `Esc` cancels; `Num −` clears all references. ADD also works outside reference mode. The **Reference geometry** card is on both the **Setup** and the **Slots** tab; if you were placing slots when reference mode started, *Done* or *Cancel* goes back to placing them. Supported: vertices, edges (straight edges as lines; arcs/circles add their centre; other curves as chords), reference axes (infinite), reference points, sketch points/lines/arc centres — including inside assembly components. References are drawn in magenta in SOLIDWORKS.

**Hole centres** are added automatically, so a slot (or a route point) can go exactly on a hole of other geometry, such as a breaker's base bracket. ADD any of these and the hole's centre becomes a snap point, drawn as a green circle with a cross:
- an edge of the hole: one edge is enough, it finds the rest; round, square, rectangular and slot-shaped holes;
- the flat face the holes are cut in: the centre of every hole in it;
- a hole's wall (a cylinder): its centre;
- sketch lines / arcs drawn round a hole that join up into a closed outline: the outline's centre.

The group's summary in the list counts them (for example "4 edges, 1 hole centre"). When placing slots the cursor snaps onto the centre (ON POINT), projected straight onto the busbar face.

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

### Slots
The **3. Slots** card cuts slots, rectangular, square and round holes into a busbar face you select in SOLIDWORKS — typically a busbar that is already built — each one optionally repeated by a SOLIDWORKS linear pattern.
1. Select a **flat face** of the busbar in SOLIDWORKS.
2. Press **Use selected face** (`Num /`). The face is outlined in blue with an **ALONG** arrow (the bar direction: the drawing-plane direction in the face when the face stands on the drawing plane, otherwise its longest straight edge) and an **ACROSS** arrow (across the bar height). ACROSS points up the screen as you pick the face (ALONG turns with it), so the upper edge is the long edge that looks higher; the same face picked again while it has slots keeps its arrows. **Red lines** show what slots are measured from (*FROM BEND CORNER* / *FROM BAR END*, and *FROM CENTRE LINE* / *FROM LOWER EDGE* / *FROM UPPER EDGE*; see *Position measured from* below). Drawing pauses and clicks no longer place route points.
3. **Click on the face** to place a slot — anywhere along the bar and up / down its height. A green dashed preview shows it, with its pattern, where the next click puts it, and its label gives the distances its sketch would get (*+ SLOT · 2 in from bend corner · on centre line*). Clicks snap to reference geometry like route points (add the bolt-hole edges with `Num +` to snap onto their centres — ON POINT / ON LINE / ALIGNED); near the face's dotted centre line they snap onto it; otherwise the position rounds to the *Length step*. A click off the face is ignored. `Num /` or `Esc` stops placing; `Num /` again (with nothing selected) carries on with the same face.
4. The new slot is **selected** (amber in SOLIDWORKS and in the list): the card now edits it, so set its shape, size, pattern and what it is measured from, and **type its exact distances** (see *Position measured from* below) to move it there. Watch the outlines and the **Slot positions** view update. Click another slot in the list to edit that one; click the selected one again to stop editing (the card then holds the settings for the next slots, which start from the card's values). Instead of clicking on the face, you can also type the distances with no slot selected and press **Add slot at these distances**.
5. Press **Cut slots**. In an **assembly** the cut is made in the busbar part in the background, without opening it in a window; the part is saved and the assembly is rebuilt. If SOLIDWORKS cannot make the cut cleanly that way, it is undone and that busbar is cut in its own window instead, which closes afterwards. Once every slot is cut the face is released: select it again to add more.

**The same slots in several busbars**: Ctrl+click a flat face on each busbar before **Use selected face**, or select more faces later and press **+ Add selected faces**. You place and edit the slots on one face, the one with the arrows; every other face shows the same slots and gets them when you press **Cut slots**. Each busbar is measured from **its own** bend corner or bar end and its own centre line or edge, at the same distances, so busbars of different lengths work. With *Auto*, a busbar bent at its other end is measured from that bend. Start, End, Lower and Upper mean the same side in space on every face.
- A slot that does not fit on one of the faces is marked ⚠, with the name of that face. A face without the reference a slot is measured from (e.g. no bend) does not get that slot, and the message says so.
- Two instances of the same part count once: cutting the part changes both.
- Faces where nothing could be cut stay selected with their slots, so you can press **Cut slots** again without cutting the finished ones twice.
- ✕ in the list takes a face out.

The card:
- **Shape**: *Slot* (round ends), *Rectangle*, *Square* or *Circle*. A slot no longer than it is wide is cut as a round hole.
- **Size**: *Length* (end to end) and *Width* for a slot or rectangle, *Side* for a square, *Diameter* for a circle, in the chosen units. **Bolt size** (1/4–5/8 in or M6–M12) sets the width / side / diameter to that bolt's clearance.
- **Direction** (slot and rectangle): the long side *Along the bar* or *Across the height* (**⇄** in the list switches one slot).
- **Always centre on the bar height** (off by default): on, a click sets only the position along the bar, and the slot (or its rows) is centred on the face height. Off, the first slot is centred where you click and the rows go from there.
- **Position measured from**, per slot: what its sketch dimensions it from.
  - *Along the bar*: **Auto** (default: the end of the face at a bend, so its bend corner; the start when both ends, or neither, are at a bend), **Start** (the end at the tail of the ALONG arrow) or **End**. Each option says what that end is on the chosen face (*bend corner* or *bar end*), and its arrow (◀ ▶ ▲ ▼) where that end is in the *Slot positions* view.
  - *Across the height*: **Centre line** (default), **Lower edge** or **Upper edge** (the long edge that looked lower / higher in SOLIDWORKS when you picked the face: the tail / head of the ACROSS arrow), with their arrows the same way.
  - A reference the face does not have is replaced by the next one it has (no centre line: a long edge; only one end edge: that end).
  - **The distances** (*From bend corner ◀*, *From lower edge ▼* …): for the selected slot, the two dimensions its sketch will get, from the centre of its first cut-out. Type a value to move the slot there: it moves as you type, in SOLIDWORKS and in the Slot positions view. Click into any length box and scroll the mouse wheel to step it by 0.01 in (0.1 mm; hold Shift for 0.1 in / 1 mm). From the centre line a slot stays on the side it is on (a negative value puts it on the other side; 0 puts it on the line). With **Always centre on the bar height** only the distance along the bar can be typed. With no slot selected, type them and press **Add slot at these distances**: a new slot with the card's settings goes there (across left empty: on the centre line).
- **Pattern**: *Number along the bar* and *Spacing along*, *Rows across the height* and *Spacing across* (centre to centre, the first one included in the count). Once a count is above 1, **Flip direction** appears under its spacing: the copies (or rows) go the other way from the first slot, which stays where it is, and its label shows which way they go (*copies go ◀*). In SOLIDWORKS that is the pattern's *Reverse Direction*. Typing a negative spacing also flips it. Rows centred on the bar height have nothing to flip.
- **Always one slot + a SOLIDWORKS linear pattern (editable)**: each slot becomes its own features in the part —
  - **Busbar slot N sketch**: the first cut-out, **fully defined** (see below).
  - **Busbar slot N**: the Cut-Extrude *Up To Next* (through the bar thickness and no further; a blind cut of the bar thickness is the fallback).
  - **Busbar slot N pattern**: a Linear Pattern of that cut, its directions taken from straight edges of the bar along / across it, and reversed automatically when a copy would land on the wrong side. Edit it to change the count or spacing, or edit a sketch dimension to resize or move every copy.
  
  The copies are always a Linear Pattern, never a plain sketch of copies. The app tries the pattern both ways SOLIDWORKS offers and every direction; if no straight edge of the bar runs in a pattern direction, or SOLIDWORKS still refuses, only the first cut-out is cut and the message says to add the Linear Pattern by hand.

**Every slot sketch is fully defined**, so each size and position is a dimension you can edit:
- **Size**: the diameter; the width and overall length (end to end) of a slot; the width and length, or side, of a rectangle / square (kept square by parallel / perpendicular / equal relations). In a sketch holding several copies of one slot, only the first copy has size dimensions; the others are Equal to it.
- **Direction**: a slot's or rectangle's long axis is parallel to the bar's centre line, or perpendicular to it for *Across the height*.
- **Position**: the centre of each cut-out is dimensioned from the references its slot chose (*Position measured from*).
  - Along the bar, from an end of the face. Where the face ends at a bend, that is the bend's **corner** (the virtual sharp, where the face's plane meets the next leg's face on the same side), not the bend line. At a 90° bend the dimension goes to the next leg's edge, which the sketch sees exactly on that corner, so it follows the bar if it changes. At other bend angles a construction line on the corner is set back from the bend line by R·tan(angle/2), R being the bend radius on the face's side. At a bar end it is the end edge.
  - Across the height, from the bar's centre line or a long edge. A slot on the centre line lies on it instead (a Coincident relation). The centre line is a construction line between the middles of the face's two end edges, so a slot on it stays centred if the bar height changes.

If SOLIDWORKS refuses any of these, its *Fully Define Sketch* closes what is left (measured from the same edges), and the message names any sketch that is still not fully defined.

**Slot positions** (under the 3D busbar preview) shows the chosen face in three.js, from outside the bar (as *Normal To* its sketch looks at it), turned the way it looked in SOLIDWORKS when you pressed *Use selected face*, so a bend on the left in SOLIDWORKS is on the left here too:
- the face's real outline and holes, with the bar thickness behind it;
- at each bend, the bend and the start of the next leg, the face's plane and the next leg's face extended (dashed) to the bend corner, and how far that corner is past the bend line;
- in **red**, what the slots are measured from;
- each slot (the one being edited amber, the one a click would add green) with the two distances its sketch will get, and its pattern pitch (copies dashed).

The distances are worked out from the same face edges the sketch uses. **Face** looks straight at the face; **Iso** tilts it, from the end being measured from, to show the bend and its corner in 3D. The ALONG / ACROSS arrows below the face match the blue ones over SOLIDWORKS. If you turn the SOLIDWORKS view a long way, press `Num /` again (nothing selected) and the view follows.

**Apply to all slots** gives every placed slot the card's shape, size, direction, references and pattern (positions stay). Slots are named S1, S2, … along the face and listed with the distances their sketch will get (*2 in from bend corner ◀, on centre line*). **⚠** (red) means the slot or its pattern runs off the face (or into an existing hole), or its copies overlap. **✕** removes a slot, **Clear slots** removes all, **Release face** forgets the face. The face is released when you switch documents or press Reset all.

### Preview before building
- **Dashboard 3D preview** (three.js, bundled in `wwwroot/lib`): the busbar with its real width, thickness, bend radius and sides, plus the drawing plane and its front direction (blue arrow). Front / Iso / Top views; drag to rotate.
- **In SOLIDWORKS**: a dotted line shows the bar's other face (thickness side) and the **W** arrow shows the width direction. Num 5 / Num 6 flip them live.
- After **Create sheet-metal busbar**, the Base Flange is probed in the middle of its longest run; if SOLIDWORKS put the thickness or width on the other side than the preview, the feature is flipped (`ReverseThickness` / `ReverseDirection`, `SymmetricThickness` for centred).

## Creating the busbar (sheet metal)
Choose the **busbar height** (3–5 in; thickness is always 1/4 in), set the **inner bend radius**, **K-factor**, **width placement** and **flip thickness side** in the dashboard, then click **Create sheet-metal busbar**:
1. The sketch plane, which is always fully defined:
   - **Route on Front, Top or Right Plane**: that plane is used. A busbar part made in an assembly starts on its own origin (see below), so this covers every route parallel to one of them.
   - **Route parallel to one of them, away from it** (a busbar in a part): a plane at a distance from it is created (`Busbar WxT plane`, hidden). Edit that distance to move the whole busbar.
   - **Drawing plane at an angle to all three** (for example the screen plane in a rotated view): a plane through three helper points in a hidden 3D sketch (`Busbar WxT plane points`). Each point is *Fixed*.
2. The route is drawn on that plane as an open 2D sketch (`Busbar WxT route`), **fully defined** so the busbar can be reshaped through its dimensions:
   - **Length**: every segment has a length dimension.
   - **Direction**: horizontal and vertical segments get that relation. An angled segment gets its angle to the next segment; if no segment is horizontal or vertical, the first one is measured from a horizontal construction line.
   - **Position**: in a busbar part made in an assembly, the start point lies on the part origin (*Coincident*, no offset to dimension). In a part, where the busbar stays where you drew it, the start point is dimensioned horizontally and vertically from the origin (or lies on it).
   SOLIDWORKS *Fully Define Sketch* closes anything still free. If the sketch is still not fully defined, the message says so.
3. A sheet-metal **Base Flange** is made from that sketch: thickness = bar thickness, depth = bar width, bends at every corner with the inner radius and K-factor.

The drawn line is one face of the bar; the thickness goes to one side of it (**Flip thickness side** for the other). The width is centred on the drawing plane or placed fully on one side. Because it is real sheet metal, **Flatten** and the flat pattern give the cut length and bend positions, and you can edit the sketch, thickness or radius afterwards in SOLIDWORKS.

**Material**: Copper (SOLIDWORKS library *Copper*, copper colour) or Aluminium (*1060 Alloy*, light silver). A new busbar part gets the library material (correct mass) and colour; inside an existing part only the busbar body is coloured. Names and files carry `Cu` / `Al`, e.g. `Busbar_Cu_2x0.25in_<timestamp>.SLDPRT`. The 3D preview uses the same colours.

**Part vs assembly sides**: *Thickness side* and *Width placement* are remembered separately for parts and for assemblies and switch automatically with the active document (the 2. Busbar card says which set you are editing). Assemblies default to *Back side* width (the route is one long edge of the bar, aligned with the route / 3D sketch) and *Right of line* thickness; set them once and they are kept, also between runs (`%LocalAppData%BusbarCursorTrackingSampleplacement.txt`). Num 5 / Num 6 change the set of the active document.

In an **assembly**, this is built in a new part (default part template) that starts at its own origin: the route's first point is the part origin. The part is saved as `<Part No.>.SLDPRT` in the **Save folder** (default: next to the assembly, or in Documents if the assembly is unsaved; without a part number: `Busbar_<metal>_<W>x<T>_<timestamp>.SLDPRT`), then inserted with its origin on the route's first point (axes as the assembly's) and fixed. In a **part**, the busbar is added as a separate body where you drew it.

**Create 3D sketch only** writes just the drawn polyline into the active document.

## Editing an existing busbar
The **Edit** tab changes a busbar that is already in SOLIDWORKS, also after restarting the app:
1. Click a face of the busbar in SOLIDWORKS and press **Load selected busbar**.
2. Change its values. The preview shows the new shape over the old one (dashed). The **3D** view shows the whole bar with its slots cut through while the Edit tab is open: thin lines are the bar as it is now, changed slots are outlined blue, and slots that run off the flat face or into another cut-out are red. *Front* looks at it as SOLIDWORKS did when it was loaded.
   - **Shape**: each segment's length and direction (0° right, 90° up, as in the preview). The start stays where it is. Segments cannot be added or removed.
   - **Size**: width, thickness and inner bend radius.
   - **Slots**: the dimensions of each slot already cut, and the number and spacing of its pattern. Distances are measured from the references the slot was cut with. A slot on the centre line has no distance across.
3. Press **Apply**. The part is changed in the background (in its own window only if SOLIDWORKS refuses that), rebuilt, checked and saved. In a part document it is not saved for you.

It changes the busbar's own dimensions and features, so everything stays editable in SOLIDWORKS. A new direction moves the corners of the route sketch, which is then fully defined afresh. If SOLIDWORKS reports a new error, or the busbar did not get exactly the new values, everything is put back and nothing is saved. If the busbar was changed in SOLIDWORKS after it was loaded, nothing is applied and its values are loaded again. Every copy of the part in the assembly changes with it.

## Limitations
- The preview assumes an orthographic view (turn off Perspective).
- The plane is taken from the face SOLIDWORKS selects on the first click; if nothing planar is selected, the screen plane is used.
- The project references the SOLIDWORKS API under `C:\Program Files\SOLIDWORKS Corp 2025 SP5.0\SOLIDWORKS\api\redist`; update `SolidWorksApiRedist` in the project file if SOLIDWORKS is installed elsewhere.
