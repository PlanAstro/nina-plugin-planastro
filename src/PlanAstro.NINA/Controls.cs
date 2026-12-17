using NINA.Equipment.Interfaces.Mediator;
using NINA.Profile.Interfaces;
using NINA.Sequencer.Interfaces.Mediator;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PlanAstro.NINA {

    /// <summary>
    /// N.I.N.A. Live Monitoring controls: runs commands sent from the owner's PlanAstro account.
    ///
    /// Off by default. It runs only after the owner ticks "Allow control from PlanAstro" in the plugin
    /// options on this PC (N.I.N.A. → Plugins → Installed → PlanAstro). The setting belongs to the active
    /// N.I.N.A. profile, so each profile opts in on its own.
    /// Commands arrive in the replies to live reports, run one at a time, and their results go back
    /// in later reports (waiting / done / failed). Rules that protect the session:
    ///  - While a sequence runs, nothing that would change the frame is allowed (guiding, cooling,
    ///    filter, focuser, tracking): stop the sequence first.
    ///  - With no sequence but the camera exposing, those wait for the exposure to finish.
    ///  - Home and Park may wait for the frame in progress to be saved, then stop the sequence.
    ///  - "Stop everything" jumps the queue: it cancels whatever is waiting, stops the sequence and any slew.
    /// Every command is also shown in N.I.N.A. as a notification and written to its log.
    /// </summary>
    internal sealed class Controls {
        private readonly ICameraMediator camera;
        private readonly IGuiderMediator guider;
        private readonly ITelescopeMediator telescope;
        private readonly IFilterWheelMediator filterWheel;
        private readonly IFocuserMediator focuser;
        private readonly ISequenceMediator sequence;
        private readonly IProfileService profile;
        private readonly Func<bool> allowed;
        private readonly Func<bool> running;
        private readonly Func<bool> exposing;
        private readonly Func<bool> cancelSequence;

        private readonly ConcurrentQueue<JsonElement> queue = new();
        private readonly ConcurrentQueue<Dictionary<string, object>> acks = new();
        private readonly HashSet<string> seen = new();
        private readonly SemaphoreSlim signal = new(0);
        private CancellationTokenSource current = new();
        // The command running now (to say what a queued command is waiting for).
        private volatile string runningCmd;
        // When each queued command arrived: one that waited too long is skipped, not run late.
        private readonly Dictionary<string, DateTime> received = new();
        private static readonly TimeSpan MaxQueueWait = TimeSpan.FromSeconds(60);
        private TaskCompletionSource<bool> frameSaved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool busy;

        public Controls(Func<bool> allowed, Func<bool> running, Func<bool> exposing, Func<bool> cancelSequence,
            ICameraMediator camera, IGuiderMediator guider, ITelescopeMediator telescope, IFilterWheelMediator filterWheel,
            IFocuserMediator focuser, ISequenceMediator sequence, IProfileService profile) {
            this.allowed = allowed; this.running = running; this.exposing = exposing; this.cancelSequence = cancelSequence;
            this.camera = camera; this.guider = guider; this.telescope = telescope; this.filterWheel = filterWheel;
            this.focuser = focuser; this.sequence = sequence; this.profile = profile;
        }

        /// <summary>True while a command is queued or running, so the reporter keeps reporting quickly.</summary>
        public bool Active => busy || !queue.IsEmpty || !acks.IsEmpty;
        /// <summary>
        /// True after "Pause" from PlanAstro stopped the sequence, until it runs again. N.I.N.A. has no
        /// sequence pause: finished instructions stay finished, so Start (Resume) carries on from the
        /// first unfinished one, as it does after Stop in N.I.N.A.
        /// </summary>
        public bool Paused { get; set; }
        /// <summary>Equipment tab: connect and disconnect N.I.N.A.'s devices.</summary>
        internal Equipment Equipment { get; set; }
        /// <summary>Resets the Advanced sequence (null when done, else why not).</summary>
        internal Func<string> ResetSequence { get; set; }

        /// <summary>Called by the reporter when N.I.N.A. saves a frame.</summary>
        public void OnFrameSaved() { var t = frameSaved; frameSaved = new(TaskCreationOptions.RunContinuationsAsynchronously); t.TrySetResult(true); }

        /// <summary>Results to send with the next report.</summary>
        public List<Dictionary<string, object>> TakeAcks() {
            var list = new List<Dictionary<string, object>>();
            while (list.Count < 20 && acks.TryDequeue(out var a)) list.Add(a);
            return list;
        }

        /// <summary>Results whose report failed to send go out with the next one.</summary>
        public void Requeue(List<Dictionary<string, object>> list) { foreach (var a in list) acks.Enqueue(a); }

        /// <summary>New commands from PlanAstro's reply. Stop everything runs at once; the rest queue.</summary>
        public void Accept(IEnumerable<JsonElement> commands) {
            foreach (var c in commands) {
                var id = Str(c, "id"); var cmd = Str(c, "cmd");
                if (id == null || cmd == null) continue;
                lock (seen) { if (!seen.Add(id)) continue; if (seen.Count > 500) seen.Clear(); }
                if (!allowed()) { Ack(id, "failed", OffMessage); continue; }
                if (cmd == "controls.ping") { Ack(id, "done", null); continue; }
                if (cmd == "stop.all") { _ = Task.Run(() => StopEverything(id)); continue; }
                if (cmd == "camera.stop") { StopTemperatureChange(id); continue; }
                var ahead = runningCmd;
                if (busy && ahead != null) Ack(id, "waiting", $"Queued: waiting for \"{Label(ahead)}\" to finish");
                lock (received) received[id] = DateTime.UtcNow;
                queue.Enqueue(c.Clone());
                signal.Release();
            }
        }

        private const string OffMessage = "Control from PlanAstro is off for this N.I.N.A. profile. Turn it on in N.I.N.A. → Plugins → Installed → PlanAstro.";
        // The plugin's shutdown token: background work (cooling, warming) ends when N.I.N.A. unloads the plugin.
        private CancellationToken shutdown;

        /// <summary>Runs queued commands one at a time until cancelled.</summary>
        public async Task Loop(CancellationToken ct) {
            shutdown = ct;
            while (!ct.IsCancellationRequested) {
                try { await signal.WaitAsync(ct); } catch (OperationCanceledException) { return; }
                if (!queue.TryDequeue(out var c)) continue;
                busy = true;
                var id = Str(c, "id"); var cmd = Str(c, "cmd");
                DateTime got; lock (received) { if (!received.Remove(id, out got)) got = DateTime.UtcNow; }
                if (DateTime.UtcNow - got > MaxQueueWait) {
                    Ack(id, "failed", "Skipped: it waited over a minute behind another command. Send it again if you still want it.");
                    busy = false;
                    continue;
                }
                // Checked again here: the setting (or the active profile) may have changed while it waited.
                if (!allowed()) {
                    Ack(id, "failed", OffMessage);
                    busy = false;
                    continue;
                }
                try {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, current.Token);
                    runningCmd = cmd;
                    var result = await Run(id, cmd, c, linked.Token);
                    Ack(id, "done", result);
                    Log.Info($"PlanAstro control {cmd}: {result}");
                } catch (AckedLaterException) {
                    // result is reported when the background work ends
                } catch (OperationCanceledException) {
                    Ack(id, "failed", "Cancelled");
                } catch (RefusedException ex) {
                    Ack(id, "failed", ex.Message);
                } catch (Exception ex) {
                    Log.Error($"PlanAstro control {cmd} failed", ex);
                    Ack(id, "failed", Short("N.I.N.A.: " + ex.Message));
                } finally { busy = false; runningCmd = null; }
            }
        }

        private async Task<string> Run(string id, string cmd, JsonElement c, CancellationToken ct) {
            var progress = new Progress<global::NINA.Core.Model.ApplicationStatus>();
            switch (cmd) {
                case "sequence.start": {
                    if (running()) throw new RefusedException("A sequence is already running.");
                    Notify(Bool(c, "resume") ? "resuming the sequence" : "starting the sequence");
                    // true = skip N.I.N.A.'s pre-sequence checklist (the same as pressing OK on it), so a start
                    // from PlanAstro doesn't wait on a dialog at the PC.
                    _ = Task.Run(async () => { try { await sequence.StartAdvancedSequence(true); } catch (Exception ex) { Log.Error("PlanAstro: sequence start failed", ex); } });
                    await Task.Delay(1500, ct);
                    if (running()) Paused = false;
                    return running() ? (Bool(c, "resume") ? "Sequence resumed" : "Sequence started") : "Start sent to N.I.N.A. Check the sequence if it doesn't begin.";
                }
                case "sequence.pause": {
                    if (!running()) return Paused ? "The sequence is already paused" : "No sequence was running";
                    await StopSequence(id, true, ct, "pausing the sequence");
                    Paused = true;
                    return "Sequence paused. Resume carries on from where it stopped.";
                }
                case "sequence.reset": {
                    if (running()) throw new RefusedException("A sequence is running. Stop it before resetting.");
                    if (ResetSequence == null) throw new RefusedException("Not available.");
                    Notify("resetting the sequence");
                    var why = ResetSequence();
                    if (why != null) throw new RefusedException(why);
                    Paused = false;
                    return "Sequence reset. Start runs it from the beginning.";
                }
                case "sequence.stop": {
                    Paused = false;
                    if (!running()) return "No sequence was running";
                    await StopSequence(id, Bool(c, "afterFrame"), ct);
                    return "Sequence stopped";
                }
                case "guider.start": {
                    await FrameGuard(id, ct);
                    Notify("starting guiding");
                    var ok = await guider.StartGuiding(Bool(c, "calibrate"), progress, ct);
                    if (!ok) throw new RefusedException("Guiding didn't start. Check PHD2 on the PC.");
                    return "Guiding";
                }
                case "guider.stop": {
                    await FrameGuard(id, ct);
                    Notify("stopping guiding");
                    await guider.StopGuiding(ct);
                    return "Guiding stopped";
                }
                case "camera.cool": {
                    await FrameGuard(id, ct);
                    var t = Num(c, "tempC") ?? throw new RefusedException("No temperature given.");
                    var min = Num(c, "minutes") ?? 10;
                    Notify($"cooling the camera to {t:0.#} °C");
                    StartTemperatureChange(id, "camera.cool", $"Cooling to {t:0.#} °C over {min:0} min",
                        tok => camera.CoolCamera(t, TimeSpan.FromMinutes(min), new Progress<global::NINA.Core.Model.ApplicationStatus>(), tok),
                        $"Camera at {t:0.#} °C", $"Cooling to {t:0.#} °C didn't finish");
                    throw new AckedLaterException();
                }
                case "camera.warm": {
                    await FrameGuard(id, ct);
                    var min = Num(c, "minutes") ?? 10;
                    Notify("warming the camera");
                    StartTemperatureChange(id, "camera.warm", $"Warming up over {min:0} min, then the cooler turns off",
                        tok => camera.WarmCamera(TimeSpan.FromMinutes(min), new Progress<global::NINA.Core.Model.ApplicationStatus>(), tok),
                        "Camera warmed up, cooler off", "Warm-up didn't finish");
                    throw new AckedLaterException();
                }
                case "filter.set": {
                    await FrameGuard(id, ct);
                    var pos = (short)(Num(c, "position") ?? -1);
                    var f = profile?.ActiveProfile?.FilterWheelSettings?.FilterWheelFilters?.FirstOrDefault(x => x.Position == pos)
                        ?? throw new RefusedException("That filter position isn't in N.I.N.A.'s filter list.");
                    Notify($"moving the filter wheel to {f.Name}");
                    var got = await filterWheel.ChangeFilter(f, ct, progress);
                    return $"Filter {got?.Name ?? f.Name} in place";
                }
                case "focuser.move": {
                    await FrameGuard(id, ct);
                    var pos = (int)(Num(c, "position") ?? throw new RefusedException("No position given."));
                    Notify($"moving the focuser to {pos}");
                    var now = await focuser.MoveFocuser(pos, ct);
                    return $"Focuser at {now:N0}";
                }
                case "focuser.step": {
                    await FrameGuard(id, ct);
                    var steps = (int)(Num(c, "steps") ?? 0);
                    if (steps == 0) throw new RefusedException("No steps given.");
                    Notify($"moving the focuser {(steps > 0 ? "out" : "in")} {Math.Abs(steps)}");
                    var now = await focuser.MoveFocuserRelative(steps, ct);
                    return $"Moved {(steps > 0 ? "out" : "in")} {Math.Abs(steps):N0} · now {now:N0}";
                }
                case "mount.home": {
                    if (telescope.GetInfo()?.CanFindHome != true) throw new RefusedException("This mount can't find home in N.I.N.A.");
                    if (running()) await StopSequence(id, Bool(c, "afterFrame"), ct);
                    else await FrameGuard(id, ct);
                    Notify("homing the mount");
                    await StopGuidingQuietly(ct);
                    var ok = await telescope.FindHome(progress, ct);
                    return ok ? "Mount is home" : "Homing didn't finish";
                }
                case "mount.park": {
                    if (telescope.GetInfo()?.CanPark != true) throw new RefusedException("This mount can't park in N.I.N.A.");
                    if (running()) await StopSequence(id, Bool(c, "afterFrame"), ct);
                    else await FrameGuard(id, ct);
                    Notify("parking the mount");
                    await StopGuidingQuietly(ct);
                    var ok = await telescope.ParkTelescope(progress, ct);
                    return ok ? "Mount parked" : "Parking didn't finish";
                }
                case "mount.unpark": {
                    if (running()) throw new RefusedException("A sequence is running.");
                    Notify("unparking the mount");
                    var ok = await telescope.UnparkTelescope(progress, ct);
                    return ok ? "Mount unparked" : "Unpark didn't finish";
                }
                case "equipment.connect": {
                    var key = Str(c, "device");
                    if (Equipment == null || !Equipment.IsKey(key)) throw new RefusedException("Unknown device.");
                    Notify($"connecting the {Equipment.LabelOf(key).ToLowerInvariant()}");
                    Ack(id, "waiting", $"Connecting the {Equipment.LabelOf(key).ToLowerInvariant()}");
                    return await Equipment.Connect(key, ct);
                }
                case "equipment.connectAll": {
                    if (Equipment == null) throw new RefusedException("Not available.");
                    Notify("connecting all equipment");
                    return await Equipment.ConnectAll(msg => Ack(id, "waiting", msg), ct);
                }
                case "equipment.disconnect": {
                    var key = Str(c, "device");
                    if (Equipment == null || !Equipment.IsKey(key)) throw new RefusedException("Unknown device.");
                    if (running()) throw new RefusedException("A sequence is running. Stop it before disconnecting equipment.");
                    Notify($"disconnecting the {Equipment.LabelOf(key).ToLowerInvariant()}");
                    return await Equipment.Disconnect(key);
                }
                case "equipment.disconnectAll": {
                    if (Equipment == null) throw new RefusedException("Not available.");
                    if (running()) throw new RefusedException("A sequence is running. Stop it before disconnecting equipment.");
                    if (Bool(c, "warmFirst") && camera.GetInfo()?.Connected == true) {
                        Notify("warming the camera, then disconnecting all equipment");
                        StartTemperatureChange(id, "camera.warm", "Warming the camera, then disconnecting all equipment",
                            async tok => {
                                var ok = await camera.WarmCamera(TimeSpan.FromMinutes(10), new Progress<global::NINA.Core.Model.ApplicationStatus>(), tok);
                                if (!ok) return false;
                                // The warm-up takes minutes beside the command queue: check again before disconnecting.
                                if (!allowed()) throw new RefusedException("Camera warmed up, but control was turned off, so equipment was left connected.");
                                if (running()) throw new RefusedException("Camera warmed up, but a sequence started, so equipment was left connected.");
                                await Equipment.DisconnectAll();
                                return true;
                            },
                            "Camera warmed up; all equipment disconnected", "Warm-up didn't finish, so equipment was left connected",
                            ifStopped: "Equipment was left connected.");
                        throw new AckedLaterException();
                    }
                    Notify("disconnecting all equipment");
                    return await Equipment.DisconnectAll();
                }
                case "mount.tracking": {
                    var on = Bool(c, "on");
                    if (!on) await FrameGuard(id, ct);
                    Notify(on ? "starting tracking" : "stopping tracking");
                    var ok = telescope.SetTrackingEnabled(on);
                    return ok ? (on ? "Tracking on" : "Tracking off") : "The mount didn't accept that";
                }
                default:
                    throw new RefusedException("This plugin version doesn't know that command. Update the PlanAstro plugin.");
            }
        }

        /// <summary>Equipment changes never happen under a running sequence, and wait for a manual exposure to end.</summary>
        private async Task FrameGuard(string id, CancellationToken ct) {
            if (running()) throw new RefusedException("A sequence is running. Stop it first, so the sequence isn't disturbed.");
            if (!exposing()) return;
            Ack(id, "waiting", "Waiting for the exposure to finish");
            var until = DateTime.UtcNow.AddMinutes(30);
            while (exposing()) {
                if (DateTime.UtcNow > until) throw new RefusedException("The exposure didn't finish within 30 minutes.");
                await Task.Delay(1000, ct);
            }
        }

        private async Task StopSequence(string id, bool afterFrame, CancellationToken ct, string what = "stopping the sequence") {
            if (afterFrame && exposing()) {
                Ack(id, "waiting", "Waiting for the frame in progress to be saved");
                var saved = frameSaved.Task;
                var done = await Task.WhenAny(saved, Task.Delay(TimeSpan.FromHours(2), ct));
                ct.ThrowIfCancellationRequested();
                if (done != saved) throw new RefusedException("The frame wasn't saved within 2 hours.");
            }
            Notify(what);
            if (!cancelSequence()) throw new RefusedException("A Simple sequence is running. PlanAstro can stop Advanced sequences only; stop this one in N.I.N.A.");
            var until = DateTime.UtcNow.AddSeconds(90);
            while (running()) {
                if (DateTime.UtcNow > until) throw new RefusedException("The sequence didn't stop within 90 seconds.");
                await Task.Delay(500, ct);
            }
        }

        private async Task StopGuidingQuietly(CancellationToken ct) {
            try { if (guider.GetInfo()?.Connected == true) await guider.StopGuiding(ct); } catch (Exception ex) { Log.Error("PlanAstro: stop guiding before mount move", ex); }
        }

        /// <summary>
        /// "Stop" in the camera sheet: cancels cooling or warming in progress, as N.I.N.A.'s own Cancel does.
        /// N.I.N.A. then holds the sensor at its current temperature with the cooler on. (The camera mediator
        /// has no call to switch the cooler off; a full warm-up ends with the cooler off.)
        /// </summary>
        private void StopTemperatureChange(string id) {
            TempOp op;
            lock (tempLock) op = tempOp;
            if (op == null) {
                Ack(id, "done", "The camera wasn't cooling or warming");
                return;
            }
            Notify(op.Cmd == "camera.cool" ? "stopping cooling" : "stopping the warm-up");
            Ack(id, "waiting", op.Cmd == "camera.cool" ? "Stopping cooling" : "Stopping the warm-up");
            CancelTemperatureChange(op.Cmd == "camera.cool"
                ? "Cooling stopped. N.I.N.A. holds the camera at its current temperature."
                : "Warm-up stopped. N.I.N.A. holds the camera at its current temperature.", stopId: id);
        }

        // Cooling and warming take minutes, so they run beside the command queue: guiding, the
        // focuser and the rest keep working meanwhile. One at a time; a new one replaces the old.
        // Each run has its own TempOp, so a newer one can't overwrite how an older one ended.
        private sealed class TempOp {
            public string Id;
            public string Cmd;
            public CancellationTokenSource Cts;
            public volatile string StoppedAs;
            public volatile string StopId;
        }
        private readonly object tempLock = new();
        private TempOp tempOp;

        private void CancelTemperatureChange(string why, string stopId = null) {
            lock (tempLock) {
                var op = tempOp;
                if (op == null) { if (stopId != null) Ack(stopId, "done", "The camera wasn't cooling or warming"); return; }
                op.StoppedAs = why; op.StopId = stopId;
                try { op.Cts.Cancel(); } catch { }
            }
        }

        /// <param name="ifStopped">Set when a stop leaves the command's goal undone (warm, then disconnect): reported as failed with this note.</param>
        private void StartTemperatureChange(string id, string cmd, string waiting, Func<CancellationToken, Task<bool>> run, string doneMsg, string notDoneMsg, string ifStopped = null) {
            CancelTemperatureChange("Replaced by a newer temperature command");
            // Linked to the plugin's shutdown, so unloading the plugin also ends a ramp in progress.
            var op = new TempOp { Id = id, Cmd = cmd, Cts = CancellationTokenSource.CreateLinkedTokenSource(shutdown) };
            lock (tempLock) tempOp = op;
            Ack(id, "waiting", waiting);
            _ = Task.Run(async () => {
                try {
                    var ok = await run(op.Cts.Token);
                    Ack(id, ok ? "done" : "failed", ok ? doneMsg : notDoneMsg);
                    Log.Info($"PlanAstro control {cmd}: {(ok ? doneMsg : notDoneMsg)}");
                } catch (OperationCanceledException) {
                    var why = op.StoppedAs ?? (shutdown.IsCancellationRequested ? "Stopped: N.I.N.A. closed the plugin" : "Stopped");
                    if (ifStopped != null) Ack(id, "failed", why + " " + ifStopped);
                    else Ack(id, "done", why);
                    if (op.StopId != null) Ack(op.StopId, "done", why);
                } catch (RefusedException ex) {
                    Ack(id, "failed", ex.Message);
                } catch (Exception ex) {
                    Log.Error($"PlanAstro control {cmd} failed", ex);
                    Ack(id, "failed", Short("N.I.N.A.: " + ex.Message));
                } finally {
                    lock (tempLock) { if (tempOp == op) tempOp = null; }
                    op.Cts.Dispose();
                }
            });
        }

        /// <summary>Thrown by a command that reports its own result later (cooling, warming).</summary>
        private sealed class AckedLaterException : Exception { }

        private void StopEverything(string id) {
            try {
                // Cancel whatever is waiting or running, then stop the sequence and the mount.
                var old = current; current = new CancellationTokenSource(); try { old.Cancel(); } catch { }
                while (queue.TryDequeue(out var q)) { var qid = Str(q, "id"); if (qid != null) Ack(qid, "failed", "Cancelled by Stop everything"); }
                Paused = false;
                CancelTemperatureChange("Stopped by Stop everything");
                Notify("stop everything: stopping the sequence and the mount");
                var stopped = true;
                try { stopped = cancelSequence(); } catch (Exception ex) { Log.Error("PlanAstro: stop sequence", ex); }
                try { telescope.StopSlew(); } catch (Exception ex) { Log.Error("PlanAstro: stop slew", ex); }
                Ack(id, "done", stopped ? "Stopped the sequence and any mount movement"
                    : "Stopped any mount movement. A Simple sequence is running: stop it in N.I.N.A.");
            } catch (Exception ex) {
                Log.Error("PlanAstro: stop everything", ex);
                Ack(id, "failed", Short("N.I.N.A.: " + ex.Message));
            }
        }

        private void Ack(string id, string state, string message) =>
            acks.Enqueue(new Dictionary<string, object> { ["id"] = id, ["state"] = state, ["message"] = message == null ? null : Short(message) });

        /// <summary>Set by the reporter: each command also goes into the activity timeline.</summary>
        internal static Action<string> Activity;

        private static void Notify(string what) {
            Log.Info("PlanAstro control: " + what);
            try { Activity?.Invoke(char.ToUpperInvariant(what[0]) + what.Substring(1)); } catch { }
            try { global::NINA.Core.Utility.Notification.Notification.ShowInformation("PlanAstro (from your phone): " + what); } catch { }
        }

        private static string Short(string s) => s.Length > 190 ? s.Substring(0, 190) : s;
        private static string Label(string cmd) => cmd switch {
            "sequence.start" => "Start the sequence", "sequence.pause" => "Pause", "sequence.stop" => "Stop the sequence",
            "guider.start" => "Start guiding", "guider.stop" => "Stop guiding",
            "filter.set" => "Change filter", "focuser.move" => "Move focuser", "focuser.step" => "Move focuser",
            "mount.home" => "Home", "mount.park" => "Park", "mount.unpark" => "Unpark", "mount.tracking" => "Tracking",
            "camera.cool" => "Cool", "camera.warm" => "Warm up", "sequence.reset" => "Reset the sequence",
            "equipment.connect" => "Connect", "equipment.connectAll" => "Connect all", "equipment.disconnect" => "Disconnect", "equipment.disconnectAll" => "Disconnect all", _ => cmd
        };
        private static string Str(JsonElement e, string p) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        private static bool Bool(JsonElement e, string p) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.True;
        private static double? Num(JsonElement e, string p) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

        internal sealed class RefusedException : Exception { public RefusedException(string m) : base(m) { } }
    }
}
