# Changelog

## 1.2.0.1 (2026-12-17)

- Replaces 1.2.0.0, which was never listed in N.I.N.A. Changed after the N.I.N.A. plugin review: remote control is off by default and is turned on per N.I.N.A. profile; settings are stored per profile; only N.I.N.A.'s public plugin interfaces are used; Disconnect all with warming disconnects only after a successful warm-up and with no sequence running; cooling and warming end cleanly when the plugin unloads, and all of N.I.N.A.'s events are released. The full 1.2 list follows.

- Remote control from N.I.N.A. Live Monitoring in PlanAstro, **off by default**: start, pause, resume or stop the sequence, start or stop guiding, cool the camera to a temperature or warm it up (the cooler turns off after warming), or stop cooling or warming part-way (Stop ends the ramp and N.I.N.A. holds the current temperature), move the filter wheel, move the focuser (by steps or to a position), home, park or unpark the mount, and turn tracking on or off. To turn it on, tick "Allow control from PlanAstro" in N.I.N.A. → Plugins → Installed → PlanAstro. Until then, N.I.N.A. Live Monitoring stays view-only. Updating from 1.1 doesn't turn it on.
- Settings are per N.I.N.A. profile: control, live status, framing choices and the polling interval are stored in the active profile, so each profile opts in to control on its own and switching profiles switches them. The pairing with PlanAstro stays on this PC (encrypted for your Windows user) and is not written into profiles, which are often copied and shared.
- Uses only N.I.N.A.'s public plugin interfaces: no access to N.I.N.A.'s internals. Stopping and resetting work on Advanced sequences; a Simple sequence is shown but is stopped in N.I.N.A.
- Equipment in N.I.N.A. Live Monitoring: the same eleven devices as N.I.N.A.'s Equipment tab (Camera, Filter Wheel, Focuser, Rotator, Mount, Guider, Switch, Flat Panel, Weather, Dome, Safety Monitor), each with its connection status, plus Connect all, Disconnect all and Connect or Disconnect for each device. Connect uses the device chosen in N.I.N.A.'s active profile, as N.I.N.A. does; Disconnect is refused while a sequence runs, and Disconnect all can warm the camera first: it disconnects only if the warm-up succeeds and no sequence has started meanwhile, and otherwise reports why it left the equipment connected.
- Start from PlanAstro skips N.I.N.A.'s pre-sequence checklist (the same as pressing OK on it), so the sequence starts without waiting on a dialog at the PC. Reset, with no sequence running, resets the whole sequence so the next Start runs it from the beginning (the same as answering Yes to N.I.N.A.'s "reset the complete sequence run?").
- Pause lets the frame in progress finish and be saved, then stops the sequence; PlanAstro shows it as paused. Resume starts it again, and N.I.N.A. carries on from the first unfinished instruction (N.I.N.A. has no pause of its own; this is the same as Stop, then Start, in N.I.N.A.).
- In PlanAstro, controls are locked until you unlock them, and stay unlocked until you lock them again. Starting, stopping, Home, Park and similar actions ask for confirmation first.
- Safety rules run on this PC, where N.I.N.A.'s state is known: while a sequence runs, nothing that would change the frame is allowed (stop the sequence first); with no sequence but the camera exposing, changes wait for the exposure to end; Home and Park can wait for the frame in progress to be saved, then stop the sequence; Stop everything cancels anything waiting and stops the sequence, any slew and any cooling or warming at once. Commands not picked up within 30 s expire in PlanAstro.
- Cooling and warming run alongside the other controls, so guiding, the focuser, the filter wheel and the mount still respond during a temperature ramp. Commands otherwise run one at a time; one that has to wait says what it is waiting for, and one that waited over a minute is skipped rather than run late.
- Every command shows in N.I.N.A. as a notification ("PlanAstro (from your phone): …") and in the log, and its result (done, waiting, failed and why) is shown in PlanAstro.
- More in N.I.N.A. Live Monitoring: the guiding graph (last 100 steps while the panel is open), the filter wheel's filter list, mount azimuth for the telescope model, cooler and focuser state, and the plugin version (Connect NINA now shows the version each PC runs).
- Reports every 2 s for two minutes after a command, so results and Stop arrive quickly; otherwise unchanged (every 5 s while watched, once a minute otherwise).
- Recent activity in N.I.N.A. Live Monitoring is a fuller session timeline (the last 30 events): frames saved and the sequence starting and finishing, plus guiding started and stopped (with the guiding RMS), each new target, autofocus, slewing and centering, meridian flips, cooling or warming the camera, parking or homing, the filter changing, the focuser's new position once it settles (one line per autofocus run), the camera reaching its temperature, the mount parking, unparking, reaching home, turning tracking on or off and changing pier side, the safety monitor turning safe or unsafe, devices connecting or disconnecting, and every command sent from PlanAstro. Changes are noticed every 3 s, whatever the report pace.

## 1.1.0.0 (2026-12-08)

- N.I.N.A. Live: PlanAstro (the N.I.N.A. Live button on the sky chart) shows the session running on this PC: the latest frame as a small auto-stretched picture you can pinch to zoom, the exposure countdown, guiding, camera, mount, filter, focuser and safety status, and where you are in the Simple or Advanced Sequencer.
- The exposure countdown comes from the camera itself, so it works with Smart Exposure, Target Scheduler and other plugins that take the frames.
- Read-only: the plugin never changes equipment or the sequence. Light frames never leave this PC; only status and a small display copy of the latest frame (under 300 KB) are sent.
- Reports every 5 s, with the latest picture, only while N.I.N.A. Live is open in PlanAstro; otherwise one small report a minute and no pictures. The sequence is sent only when it changes. Turn it off with "Show this session in PlanAstro" on the plugin page.

## 1.0.0.1 (2026-11-19)

- Renamed the plugin from "PlanAstro for NINA" to "PlanAstro". Same plugin and identifier; your pairing and settings carry over.
- Description now names the PlanAstro buttons: Send Target to N.I.N.A. and Send framing to N.I.N.A.
- If you installed 1.0.0.0 by hand, delete the old `PlanAstro for NINA` folder in `%LOCALAPPDATA%\NINA\Plugins\3.0.0\` so NINA doesn't load two copies.

## 1.0.0.0 (2026-11-17)

First public release, submitted to NINA's plugin list.

- Everything from the 0.1.x test builds below (pairing, inbox, Framing Assistant handoff with rig, rotation, mosaic, overlap and field of view).
- Removed the "Add test target (M31)" button used during development; targets now come only from PlanAstro.

## 0.1.8.0

- Fixes "The JSON value could not be converted … panels": PlanAstro sends `panels` as a count; the plugin now accepts a count or a list (it was never used — NINA computes the panels).
- Each target is read on its own: one target in an unexpected shape no longer blocks the queue. It is reported back to PlanAstro as failed and NINA shows a notice.
- Number fields are read tolerantly (numbers as text, decimals for pixel counts, missing values).
- Inbox cards show the full plan: frame-centre RA/Dec (as NINA writes them), rotation, mosaic and overlap (or single frame), field of view, and the rig from My Astro Rig — telescope, reducer or Barlow, effective focal length, camera, pixel size and sensor size.
- No longer sends a "delivered" acknowledgement, which PlanAstro doesn't accept (it marks targets delivered when the plugin fetches them). Targets are acknowledged as imported or failed after opening.

## 0.1.7.0

- Rotation numbers now match between PlanAstro and NINA. PlanAstro's Rotate slider counts counterclockwise from 0 to 360 like NINA (payload `"v": 2`), so the plugin passes the angle straight through: 325° in PlanAstro is 325° in NINA.
- Targets from older PlanAstro builds (`"v": 1`, clockwise) are still converted, so nothing breaks while both are in use.
- The inbox shows rotation in NINA's numbers.

## 0.1.6.0 (2026-11-14)

- Uses the sky image width from PlanAstro's Survey Zoom (`surveyFovDeg`) for NINA's Field of view, widened only if the mosaic wouldn't fit.

## 0.1.5.0

- Rotation now turns the same way as in PlanAstro. PlanAstro's Rotate slider turns the frame clockwise and NINA's turns it counterclockwise, so the plugin opens PlanAstro's angle in NINA as 360° − angle (35° in PlanAstro shows as 325° in NINA, and the frame points the same way in both).
- The test target (M31, 35°) now frames along the galaxy's long axis, as it does in PlanAstro.

## 0.1.4.0

- Rotation now matches the PlanAstro plan: NINA stores the frame rotation as 360 − position angle, so 35° was showing as 325°. The plugin now lets NINA apply the position angle itself, the same way NINA does for its own targets.
- Mosaic overlap fixed: NINA keeps overlap as a fraction (0.15 = 15%), so the earlier value of 15 meant 1500%, which threw the mosaic panel coordinates far off. The overlap box also refreshes to show the new value.
- The sky image loads once instead of twice: the rig, panels and overlap are set before NINA loads the image.
- The field of view widens when needed so the whole mosaic fits in the sky image (it is never narrowed).
- After loading, the plugin checks panels, overlap and rotation against the plan and re-applies them if NINA changed them.

## 0.1.3.0

- Mosaic panels and rotation now stick: the plugin waits for the sky image to finish loading (NINA resets the frame to 1×1 and 0° when it does), applies them, checks they held and re-applies if not.
- Settings read as full sentences: "Open targets in the Framing Assistant when they arrive" and "Frame with PlanAstro My Astro Rig". (NINA shows checkboxes as ON/OFF switches without their text, so the label carries the meaning.)

## 0.1.2.0

- Frames with the rig the target was planned with in PlanAstro by default, so NINA shows exactly what was framed. A setting switches to NINA's own telescope and camera.
- Mosaic overlap now applies correctly (sets NINA's overlap unit to % and its value), instead of staying at NINA's 20% default.
- Rotation is set through the Framing Assistant's rotation slider (RectangleRotation).

## 0.1.1.0

- When NINA has no telescope focal length set, the Framing Assistant uses the rig sent from PlanAstro (focal length, pixel size, sensor size), so the sky image loads instead of showing an error.
- Opening a target now loads the sky image automatically, then applies the mosaic layout and rotation.
- Sent targets can include the camera's resolution (`widthPx`, `heightPx`).
- Writes the Framing Assistant's settable properties to NINA's log once, to pin down rotation in the next version.

## 0.1.0.0

- Pair with a PlanAstro account using a 6-character code.
- PlanAstro inbox on the plugin page: sent targets with coordinates, rotation, mosaic and rig.
- Open in Framing Assistant, by hand or automatically on arrival.
- Add test target (M31) for trying the Framing Assistant handoff without an account.
