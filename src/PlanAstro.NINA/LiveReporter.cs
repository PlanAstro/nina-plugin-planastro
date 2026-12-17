using NINA.Equipment.Equipment.MyCamera;
using NINA.Core.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Profile.Interfaces;
using NINA.Sequencer.Container;
using NINA.Sequencer.Interfaces.Mediator;
using NINA.WPF.Base.Interfaces.Mediator;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PlanAstro.NINA {

    /// <summary>
    /// N.I.N.A. Live: reports what N.I.N.A. is doing to PlanAstro so the paired account can watch the session
    /// (the N.I.N.A. Live Monitoring chart button). Reporting is read-only; optional control commands are run by Controls (off unless the owner allows it).
    /// Light frames never leave this PC. The only picture is a small JPEG of the latest saved frame, made from the
    /// image N.I.N.A. already rendered for display, and replaced by the next one.
    /// Sends every 5 s while the owner has N.I.N.A. Live open in PlanAstro and once a minute otherwise; pictures only while it is open.
    /// Sequencer types are read by name through reflection so a NINA update that moves a class doesn't break the plugin.
    /// </summary>
    internal sealed class LiveReporter {
        private const int MaxNodes = 550;
        private const int PreviewMaxWidth = 1100;

        private readonly ICameraMediator camera;
        private readonly IGuiderMediator guider;
        private readonly ITelescopeMediator telescope;
        private readonly IFilterWheelMediator filterWheel;
        private readonly IFocuserMediator focuser;
        private readonly ISafetyMonitorMediator safety;
        private readonly IImageSaveMediator imageSave;
        private readonly ISequenceMediator sequence;
        private readonly PlanAstroClient client;
        private readonly Func<bool> enabled;

        private readonly object gate = new();
        private string pendingPreview;          // base64 JPEG of the latest frame, waiting to be sent (newer frames replace it)
        // PlanAstro says whether someone has N.I.N.A. Live open. Pictures are uploaded only then,
        // and reports come every 5 s only then (once a minute otherwise), to keep backend use low.
        private volatile bool watched;
        // The sequence tree is most of a report but changes only when a step or frame finishes,
        // so it is sent only when it changed (and every 10 minutes as a refresh).
        private string sentSequence;
        private DateTime sentSequenceAt = DateTime.MinValue;
        private Dictionary<string, object> lastImage;
        private readonly List<Dictionary<string, object>> log = new();
        private string exposureKey;             // which exposure step + frame we last saw running
        private DateTime exposureStartedUtc;
        private int nodeCount;
        private readonly CameraWatch camWatch = new();
        // Controls (1.2): commands from PlanAstro, run by Controls; and what the panel needs to show them.
        private readonly IProfileService profile;
        private readonly Func<bool> allowControls;
        private readonly string version;
        internal Controls Controls { get; set; }
        internal Equipment Equipment { get; set; }
        private readonly List<double[]> guideSteps = new();   // last guide steps [RA, Dec], arcsec (px if unknown)
        private bool? guiding;

        public LiveReporter(PlanAstroClient client, Func<bool> enabled, ICameraMediator camera, IGuiderMediator guider,
            ITelescopeMediator telescope, IFilterWheelMediator filterWheel, IFocuserMediator focuser,
            ISafetyMonitorMediator safety, IImageSaveMediator imageSave, ISequenceMediator sequence,
            IProfileService profile, Func<bool> allowControls, string version) {
            this.client = client;
            this.profile = profile;
            this.allowControls = allowControls;
            this.version = version;
            this.enabled = enabled;
            this.camera = camera;
            this.guider = guider;
            this.telescope = telescope;
            this.filterWheel = filterWheel;
            this.focuser = focuser;
            this.safety = safety;
            this.imageSave = imageSave;
            this.sequence = sequence;
            try { if (imageSave != null) imageSave.ImageSaved += OnImageSaved; } catch (Exception ex) { Log.Error("Live: could not watch saved images", ex); }
            // The camera says when each exposure starts and ends, whatever runs it (Smart Exposure,
            // Target Scheduler, other plugins), so the countdown doesn't depend on the sequence tree.
            try { camera?.RegisterConsumer(camWatch); } catch (Exception ex) { Log.Error("Live: could not watch the camera", ex); }
            try {
                if (guider != null) {
                    guider.GuideEvent += OnGuideStep;
                    guider.GuidingStarted += OnGuidingStarted;
                    guider.GuidingStopped += OnGuidingStopped;
                }
            } catch (Exception ex) { Log.Error("Live: could not watch guiding", ex); }
            try {
                if (sequence != null) {
                    sequence.SequenceStarting += OnSequenceStarting;
                    sequence.SequenceFinished += OnSequenceFinished;
                }
            } catch (Exception ex) { Log.Error("Live: could not watch the sequence", ex); }
            activity = what => AddLog("From PlanAstro: " + what);
            global::PlanAstro.NINA.Controls.Activity = activity;
        }

        private Action<string> activity;
        private Task OnGuidingStarted(object sender, EventArgs e) { guiding = true; AddLog("Guiding started"); return Task.CompletedTask; }
        private Task OnGuidingStopped(object sender, EventArgs e) { guiding = false; AddLog("Guiding stopped" + GuideRms()); return Task.CompletedTask; }
        private Task OnSequenceStarting(object sender, EventArgs e) { AddLog("Sequence started"); return Task.CompletedTask; }
        private Task OnSequenceFinished(object sender, EventArgs e) { AddLog("Sequence finished"); return Task.CompletedTask; }

        /// <summary>Removes every handler this reporter added to N.I.N.A., so nothing calls into an unloaded plugin.</summary>
        public void Detach() {
            try { if (imageSave != null) imageSave.ImageSaved -= OnImageSaved; } catch { }
            try { camera?.RemoveConsumer(camWatch); } catch { }
            try {
                if (guider != null) {
                    guider.GuideEvent -= OnGuideStep;
                    guider.GuidingStarted -= OnGuidingStarted;
                    guider.GuidingStopped -= OnGuidingStopped;
                }
            } catch { }
            try {
                if (sequence != null) {
                    sequence.SequenceStarting -= OnSequenceStarting;
                    sequence.SequenceFinished -= OnSequenceFinished;
                }
            } catch { }
            if (global::PlanAstro.NINA.Controls.Activity == activity) global::PlanAstro.NINA.Controls.Activity = null;
        }

        private void OnGuideStep(object sender, IGuideStep step) {
            try {
                double scale = 1; string unit = "px";
                try { var ps = guider.GetInfo()?.PixelScale ?? 0; if (ps > 0 && !double.IsNaN(ps)) { scale = ps; unit = "arcsec"; } } catch { }
                lock (guideSteps) {
                    guideUnit = unit;
                    guideSteps.Add(new[] { Math.Round(Clamp(step.RADistanceRaw * scale), 3), Math.Round(Clamp(step.DECDistanceRaw * scale), 3) });
                    if (guideSteps.Count > 100) guideSteps.RemoveRange(0, guideSteps.Count - 100);
                }
                guiding = true;
            } catch { }
        }
        private string guideUnit = "arcsec";
        private static double Clamp(double v) => double.IsNaN(v) || double.IsInfinity(v) ? 0 : Math.Max(-999, Math.Min(999, v));

        /// <summary>For Controls: is a sequence running, is the camera exposing, stop the sequence.</summary>
        internal bool SequenceRunning() => IsRunning();
        internal bool CameraExposing() => camWatch.Read().exposing;
        /// <summary>
        /// Resets the Advanced sequence so the next Start runs it from the beginning: what N.I.N.A.'s Reset
        /// button does after "Do you want to reset the complete sequence run?" is answered Yes. Uses only
        /// public API: the root is found from the sequence's targets (ISequenceMediator) through each item's
        /// Parent, and reset with ISequenceContainer.ResetAll(). Returns null when done, or why it couldn't.
        /// </summary>
        internal string ResetSequence() {
            try {
                if (IsRunning()) return "A sequence is running. Stop it before resetting.";
                var root = AdvancedRoot();
                if (root == null) return "There's no Advanced sequence with a target loaded in N.I.N.A.";
                var app = System.Windows.Application.Current;
                if (app?.Dispatcher != null) app.Dispatcher.Invoke(root.ResetAll); else root.ResetAll();
                return null;
            } catch (Exception ex) {
                Log.Error("Live: reset sequence", ex);
                return "N.I.N.A. couldn't reset the sequence: " + ex.Message;
            }
        }

        /// <summary>
        /// Stops the running Advanced sequence through ISequenceMediator. Returns false when only a Simple
        /// sequence is running: N.I.N.A. has no public call to stop that one, so it is stopped at the PC.
        /// </summary>
        internal bool CancelSequence() {
            try {
                if (sequence != null && sequence.IsAdvancedSequenceRunning()) { sequence.CancelAdvancedSequence(); return true; }
            } catch (Exception ex) { Log.Error("Live: cancel advanced sequence", ex); }
            return !SimpleRunning();
        }

        /// <summary>Runs until cancelled. Waits for the next report time PlanAstro asks for.</summary>
        public async Task Loop(Func<bool> paired, CancellationToken ct) {
            try { await Task.Delay(TimeSpan.FromSeconds(10), ct); } catch (OperationCanceledException) { return; }
            var wait = 60;
            Dictionary<string, object> lastBody = null;
            while (!ct.IsCancellationRequested) {
                lastBody = null;
                if (paired() && enabled()) {
                    try {
                        var body = Build();
                        lastBody = body;
                        string seqJson = null;
                        if (body.TryGetValue("sequence", out var seq)) {
                            seqJson = JsonSerializer.Serialize(seq, Json);
                            if (seqJson == sentSequence && DateTime.UtcNow - sentSequenceAt < TimeSpan.FromMinutes(10)) body.Remove("sequence");
                        }
                        var (next, isWatched, commands) = await client.PostLive(body, ct);
                        if (next < 0) {            // PlanAstro didn't store it (N.I.N.A. Live not available for this account)
                            sentSequence = null;
                            wait = 300;
                        } else {
                            watched = isWatched;
                            lock (gate) {
                                // Clear only the picture that was sent; a newer frame saved meanwhile stays queued.
                                if (body.TryGetValue("preview", out var pv) && pv is Dictionary<string, object> pd && ReferenceEquals(pd["jpeg"], pendingPreview)) pendingPreview = null;
                            }
                            if (body.ContainsKey("sequence")) { sentSequence = seqJson; sentSequenceAt = DateTime.UtcNow; }
                            if (commands.Count > 0) Controls?.Accept(commands);
                            wait = Math.Clamp(next, 2, 300);
                            // Results waiting to go back, or a command running: report quickly.
                            if (Controls?.Active == true) wait = Math.Min(wait, 2);
                        }
                    } catch (OperationCanceledException) { return;
                    } catch (NotPairedException) { wait = 120;
                    } catch (Exception ex) {
                        Log.Error("Live status not sent", ex);
                        // Command results go out with the next report instead of being lost.
                        if (lastBody != null && lastBody.TryGetValue("acks", out var a) && a is List<Dictionary<string, object>> al) Controls?.Requeue(al);
                        wait = Controls?.Active == true ? 5 : 60;
                    }
                } else {
                    wait = 60;
                }
                // PlanAstro decides the pace: every 5 s while N.I.N.A. Live is open, once a minute otherwise.
                try { await Task.Delay(TimeSpan.FromSeconds(wait), ct); } catch (OperationCanceledException) { return; }
            }
        }

        // ---------- status ----------

        private Dictionary<string, object> Build() {
            var running = IsRunning();
            if (running && Controls != null) Controls.Paused = false; // started again, here or from PlanAstro
            var (root, mode, name) = ActiveSequence(running);
            nodeCount = 0;
            var tree = root != null ? NodeFor(root, 0, null) : null;
            var step = tree != null ? RunningLeaf(tree) : null;

            var status = new Dictionary<string, object> {
                ["v"] = 1,
                ["at"] = Iso(DateTime.UtcNow),
                ["plugin"] = version,
                // 1 = this PC takes control commands (the owner allowed it in the plugin options).
                ["controls"] = allowControls() ? 1 : 0,
                // Equipment tab: N.I.N.A.'s eleven devices, connected or not.
                ["equipment"] = Equipment?.Snapshot(),
                ["state"] = running ? "running" : Controls?.Paused == true ? "paused" : (tree != null && (string)tree["s"] == "failed" ? "error" : "idle"),
            };
            if (step != null) {
                status["activity"] = Activity(step);
                if (step.TryGetValue("d", out var d) && d != null) status["detail"] = d;
                if ((string)step["k"] == "exposure") status["exposure"] = Exposure(step);
            } else if (running) {
                status["activity"] = "Running";
            }
            var target = RunningTarget(tree);
            if (target != null) status["target"] = target;
            NoteSequence(target?["name"] as string, step != null && running ? Activity(step) : null);
            // null clears the sequence in PlanAstro when none is loaded any more.
            status["sequence"] = tree != null ? new Dictionary<string, object> { ["mode"] = mode, ["name"] = name, ["tree"] = tree } : null;

            Try(() => {
                var c = camera?.GetInfo();
                if (c != null) status["camera"] = new Dictionary<string, object> {
                    ["connected"] = c.Connected, ["name"] = Trim(c.Name, 80), ["tempC"] = N(c.Temperature),
                    ["setpointC"] = N(c.TemperatureSetPoint), ["coolerPct"] = N(c.CoolerPower), ["state"] = c.CameraState.ToString(),
                    ["coolerOn"] = c.CoolerOn, ["canSetTemp"] = c.CanSetTemperature
                };
            });
            Try(() => {
                var g = guider?.GetInfo();
                if (g != null) {
                    var rms = g.RMSError;
                    var gd = new Dictionary<string, object> {
                        ["connected"] = g.Connected,
                        ["rmsTotal"] = rms != null ? N(rms.Total.Arcseconds) : null,
                        ["rmsRa"] = rms != null ? N(rms.RA.Arcseconds) : null,
                        ["rmsDec"] = rms != null ? N(rms.Dec.Arcseconds) : null,
                        ["guiding"] = g.Connected ? guiding : null,
                    };
                    lock (guideSteps) {
                        if (watched && guideSteps.Count > 0) { gd["steps"] = guideSteps.Select(x => x.ToArray()).ToList(); gd["unit"] = guideUnit; }
                    }
                    status["guider"] = gd;
                }
            });
            Try(() => {
                var t = telescope?.GetInfo();
                if (t != null) status["mount"] = new Dictionary<string, object> {
                    ["connected"] = t.Connected, ["tracking"] = t.TrackingEnabled, ["parked"] = t.AtPark, ["atHome"] = t.AtHome,
                    ["slewing"] = t.Slewing, ["altDeg"] = N(t.Altitude), ["pier"] = t.SideOfPier.ToString().Replace("pier", ""),
                    ["flipInHours"] = N(t.TimeToMeridianFlip),
                    ["azDeg"] = N(t.Azimuth), ["canHome"] = t.CanFindHome, ["canPark"] = t.CanPark, ["canTrack"] = t.CanSetTrackingEnabled,
                    ["name"] = Trim(t.Name, 80)
                };
            });
            Try(() => {
                var f = filterWheel?.GetInfo();
                if (f != null) {
                    var fd = new Dictionary<string, object> {
                        ["connected"] = f.Connected, ["name"] = Trim(f.SelectedFilter?.Name, 40), ["moving"] = f.IsMoving
                    };
                    if (f.SelectedFilter != null) fd["position"] = (int)f.SelectedFilter.Position;
                    var list = profile?.ActiveProfile?.FilterWheelSettings?.FilterWheelFilters;
                    if (list != null) fd["wheel"] = list.Take(20).Select(x => new Dictionary<string, object> { ["position"] = (int)x.Position, ["name"] = Trim(x.Name, 40) ?? "" }).ToList();
                    status["filter"] = fd;
                }
            });
            Try(() => {
                var f = focuser?.GetInfo();
                if (f != null) status["focuser"] = new Dictionary<string, object> { ["connected"] = f.Connected, ["position"] = f.Position, ["tempC"] = N(f.Temperature), ["moving"] = f.IsMoving };
            });
            Try(() => {
                var s = safety?.GetInfo();
                if (s != null) status["safety"] = new Dictionary<string, object> { ["connected"] = s.Connected, ["safe"] = s.IsSafe };
            });
            // Exposure timing from the camera: exact start and length of the exposure in progress.
            var (camExposing, camStartUtc, camSeconds) = camWatch.Read();
            if (camExposing && camSeconds > 0) {
                var ex = status.TryGetValue("exposure", out var e0) && e0 is Dictionary<string, object> ed ? ed : new Dictionary<string, object>();
                ex["startedAt"] = Iso(camStartUtc);
                ex["seconds"] = camSeconds;
                if (!ex.TryGetValue("filter", out var ef) || ef == null)
                    ex["filter"] = status.TryGetValue("filter", out var fw) && fw is Dictionary<string, object> fd ? fd.GetValueOrDefault("name") : null;
                status["exposure"] = ex;
                if (!status.TryGetValue("activity", out var act) || act as string is null or "Running") status["activity"] = "Exposing";
            }
            var acks = Controls?.TakeAcks();
            if (acks != null && acks.Count > 0) status["acks"] = acks;
            lock (gate) {
                if (lastImage != null) status["lastImage"] = lastImage;
                status["log"] = log.ToList();
                if (watched && pendingPreview != null) status["preview"] = new Dictionary<string, object> { ["jpeg"] = pendingPreview, ["at"] = lastImage?["at"] ?? Iso(DateTime.UtcNow) };
            }
            return status;
        }

        private bool IsRunning() {
            try { if (sequence != null && sequence.IsAdvancedSequenceRunning()) return true; } catch { }
            return SimpleRunning();
        }

        private bool SimpleRunning() => IsRunningStatus(SimpleRoot());
        private static bool IsRunningStatus(ISequenceContainer root) {
            try { return root != null && string.Equals(root.Status.ToString(), "RUNNING", StringComparison.OrdinalIgnoreCase); } catch { return false; }
        }

        // The sequence roots, reached through public API only: a running instruction or a target from
        // ISequenceMediator, then up through each item's Parent to the top.
        private ISequenceContainer AdvancedRoot() {
            if (sequence == null) return null;
            try {
                if (sequence.IsAdvancedSequenceRunning()) {
                    var item = sequence.GetAdvancedSequencerCurrentRunningItems()?.FirstOrDefault();
                    var fromRunning = RootOf(item?.Parent ?? item as ISequenceContainer);
                    if (fromRunning != null) return fromRunning;
                }
            } catch { }
            try { return RootOf(sequence.GetAllTargetsInAdvancedSequence()?.FirstOrDefault()); } catch { return null; }
        }
        private ISequenceContainer SimpleRoot() {
            if (sequence == null) return null;
            try { return RootOf(sequence.GetAllTargetsInSimpleSequence()?.FirstOrDefault()); } catch { return null; }
        }
        private static ISequenceContainer RootOf(ISequenceContainer node) {
            for (var guard = 0; node != null && guard < 64; guard++) {
                if (node.Parent == null) return node;
                node = node.Parent;
            }
            return null;
        }

        /// <summary>The sequence N.I.N.A. is running (Simple or Advanced), or the loaded Advanced sequence when idle.</summary>
        private (object root, string mode, string name) ActiveSequence(bool running) {
            try {
                var advRunning = sequence != null && sequence.IsAdvancedSequenceRunning();
                var simpleRoot = advRunning ? null : SimpleRoot();
                var simpleRunning = IsRunningStatus(simpleRoot);
                object root = simpleRunning ? simpleRoot : AdvancedRoot();
                if (root == null) return (null, null, null);
                if (!running && !HasItems(root)) return (null, null, null);
                var title = Get(root, "SequenceTitle") as string;
                return (root, simpleRunning && !advRunning ? "simple" : "advanced", Trim(string.IsNullOrWhiteSpace(title) ? Get(root, "Name") as string : title, 120));
            } catch (Exception ex) {
                Log.Error("Live: could not read the sequence", ex);
                return (null, null, null);
            }
        }

        private static bool HasItems(object container) {
            if (Get(container, "Items") is not IList items) return false;
            foreach (var area in items) if (Get(area, "Items") is IList inner && inner.Count > 0) return true;
            return false;
        }

        // ---------- sequence tree ----------

        private Dictionary<string, object> NodeFor(object item, int depth, string parentKind) {
            nodeCount++;
            var type = item.GetType().Name;
            var kind = depth == 0 ? "root"
                : type is "StartAreaContainer" or "TargetAreaContainer" or "EndAreaContainer" or "SimpleStartContainer" or "SimpleEndContainer" ? "area"
                : Implements(item, "IDeepSkyObjectContainer") || type == "SimpleDSOContainer" ? "target"
                : IsExposure(item, type) ? "exposure"
                : Get(item, "Items") is IList ? "container"
                : "instruction";
            var node = new Dictionary<string, object> {
                ["n"] = Trim(NameOf(item, kind, type), 100),
                ["k"] = kind,
                ["s"] = StatusOf(item)
            };
            if (kind == "target") node["d"] = TargetDetail(item);
            if (kind == "exposure") ExposureDetail(item, node);
            if (kind == "instruction") { var d = Detail(item); if (d != null) node["d"] = d; }

            var children = new List<Dictionary<string, object>>();
            if (kind is "root" or "area" or "target" or "container" && depth < 8) {
                if (Get(item, "Items") is IList items)
                    foreach (var child in items) { if (child == null || nodeCount >= MaxNodes) break; children.Add(NodeFor(child, depth + 1, kind)); }
                if (type == "SimpleDSOContainer") children.InsertRange(0, SimpleTargetOptions(item, (string)node["s"]));
                if (type == "SimpleStartContainer") children.AddRange(SimpleOptions(item, (string)node["s"], ("CoolCameraAtSequenceStart", "Cool camera"), ("UnparkMountAtSequenceStart", "Unpark mount")));
                if (type == "SimpleEndContainer") children.AddRange(SimpleOptions(item, (string)node["s"], ("WarmCamAtSequenceEnd", "Warm camera"), ("ParkMountAtSequenceEnd", "Park mount")));
                foreach (var t in List(item, "Triggers")) { if (nodeCount >= MaxNodes) break; nodeCount++; children.Add(Leaf(t, "trigger")); }
                foreach (var c in List(item, "Conditions")) { if (nodeCount >= MaxNodes) break; nodeCount++; children.Add(Leaf(c, "condition")); }
            }
            if (children.Count > 0) node["c"] = children;
            return node;
        }

        private static bool IsExposure(object item, string type) =>
            type is "SmartExposure" or "TakeManyExposures" or "SimpleExposure" or "TakeExposure" or "TakeSubframeExposure";

        private static string NameOf(object item, string kind, string type) {
            if (kind == "target") {
                var t = Get(item, "Target");
                var n = Get(t, "TargetName") as string;
                if (!string.IsNullOrWhiteSpace(n)) return n;
            }
            if (type == "SimpleExposure") return "Exposure";
            if (kind == "area") return type.StartsWith("Start") || type == "SimpleStartContainer" ? "Start" : type.StartsWith("End") || type == "SimpleEndContainer" ? "End" : "Targets";
            return Get(item, "Name") as string ?? type;
        }

        private static string StatusOf(object item) {
            var s = Get(item, "Status")?.ToString()?.ToLowerInvariant();
            return s is "created" or "running" or "finished" or "failed" or "skipped" or "disabled" ? s : "created";
        }

        private static Dictionary<string, object> Leaf(object item, string kind) {
            var node = new Dictionary<string, object> { ["n"] = Trim(Get(item, "Name") as string ?? item.GetType().Name, 100), ["k"] = kind, ["s"] = StatusOf(item) };
            var d = Detail(item);
            if (d != null) node["d"] = d;
            return node;
        }

        private static string TargetDetail(object item) {
            var t = Get(item, "Target");
            var coords = Get(Get(t, "InputCoordinates"), "Coordinates");
            var ra = Get(coords, "RAString") as string;
            var dec = Get(coords, "DecString") as string;
            var pa = Get(t, "PositionAngle") is double p ? $" · PA {p.ToString("0.#", CultureInfo.InvariantCulture)}°" : "";
            return ra != null && dec != null ? Trim($"RA {ra} · Dec {dec}{pa}", 160) : null;
        }

        /// <summary>Exposure steps: filter, exposure settings and progress from the loop condition.</summary>
        private static void ExposureDetail(object item, Dictionary<string, object> node) {
            object take = item.GetType().Name is "TakeExposure" or "TakeSubframeExposure" ? item : Descendant(item, "TakeExposure", "TakeSubframeExposure");
            var sw = Descendant(item, "SwitchFilter");
            var filter = Get(Get(sw, "Filter"), "Name") as string;
            if (filter != null) node["f"] = Trim(filter, 40);
            var parts = new List<string>();
            if (Get(take, "ExposureTime") is double secs) parts.Add($"{secs.ToString("0.##", CultureInfo.InvariantCulture)} s");
            if (Get(take, "Gain") is int gain && gain >= 0) parts.Add($"gain {gain}");
            if (Get(take, "Offset") is int offset && offset >= 0) parts.Add($"offset {offset}");
            var bin = Get(take, "Binning");
            var binName = Get(bin, "Name") as string;
            if (!string.IsNullOrEmpty(binName)) parts.Add(binName.Replace("x", "×"));
            if (parts.Count > 0) node["d"] = Trim(string.Join(" · ", parts), 160);
            var loop = List(item, "Conditions").FirstOrDefault(c => c.GetType().Name == "LoopCondition");
            if (loop != null && Get(loop, "Iterations") is int total && Get(loop, "CompletedIterations") is int done)
                node["p"] = new[] { Math.Max(0, done), Math.Max(0, total) };
            else if (Get(take, "ExposureCount") is int count && count > 0 && item == take)
                node["p"] = new[] { count, count };
        }

        private static readonly string[] DetailProps = { "AfterExposures", "Amount", "Temperature", "Iterations", "Time", "Hours", "Minutes", "Altitude", "Offset", "Duration", "MinutesAfterMeridian", "SampleSize" };
        private static string Detail(object item) {
            var parts = new List<string>();
            foreach (var p in DetailProps) {
                var v = Get(item, p);
                if (v == null || v is bool) continue;
                if (v is double d) { if (double.IsNaN(d)) continue; parts.Add($"{Words(p)} {d.ToString("0.##", CultureInfo.InvariantCulture)}"); }
                else if (v is int i) parts.Add($"{Words(p)} {i}");
                else if (v is DateTime dt) parts.Add($"{Words(p)} {dt:h:mm tt}");
                else if (v is TimeSpan ts) parts.Add($"{Words(p)} {ts:hh\\:mm}");
                if (parts.Count >= 3) break;
            }
            return parts.Count > 0 ? Trim(string.Join(" · ", parts), 160) : null;
        }
        private static string Words(string prop) =>
            string.Concat(prop.Select((ch, i) => i > 0 && char.IsUpper(ch) ? " " + char.ToLowerInvariant(ch) : (i == 0 ? ch.ToString() : ch.ToString())));

        private static IEnumerable<Dictionary<string, object>> SimpleTargetOptions(object target, string status) =>
            SimpleOptions(target, status, ("SlewToTarget", "Slew to target"), ("CenterTarget", "Center target"), ("RotateTarget", "Rotate target"),
                ("StartGuiding", "Start guiding"), ("AutoFocusOnStart", "Autofocus at start"), ("AutoFocusOnFilterChange", "Autofocus on filter change"));

        private static IEnumerable<Dictionary<string, object>> SimpleOptions(object owner, string ownerStatus, params (string prop, string label)[] options) {
            foreach (var (prop, label) in options) {
                if (Get(owner, prop) is not bool on) continue;
                var s = !on ? "disabled" : ownerStatus is "running" or "finished" ? "finished" : "created";
                yield return new Dictionary<string, object> { ["n"] = label, ["k"] = "instruction", ["s"] = s };
            }
        }

        private static Dictionary<string, object> RunningLeaf(Dictionary<string, object> node) {
            Dictionary<string, object> found = null;
            void Walk(Dictionary<string, object> n) {
                if ((string)n["s"] == "running" && ((string)n["k"] is "exposure" or "instruction")) found = n;
                if (n.TryGetValue("c", out var c) && c is List<Dictionary<string, object>> kids) foreach (var k in kids) Walk(k);
            }
            Walk(node);
            return found;
        }

        private static Dictionary<string, object> RunningTarget(Dictionary<string, object> tree) {
            if (tree == null) return null;
            Dictionary<string, object> found = null;
            void Walk(Dictionary<string, object> n) {
                if ((string)n["k"] == "target" && (string)n["s"] == "running") found = n;
                if (n.TryGetValue("c", out var c) && c is List<Dictionary<string, object>> kids) foreach (var k in kids) Walk(k);
            }
            Walk(tree);
            return found == null ? null : new Dictionary<string, object> { ["name"] = found["n"] };
        }

        private static string Activity(Dictionary<string, object> step) {
            if ((string)step["k"] == "exposure") return "Exposing";
            var n = ((string)step["n"]).ToLowerInvariant();
            if (n.Contains("dither")) return "Dithering";
            if (n.Contains("autofocus") || n.Contains("auto focus")) return "Autofocus";
            if (n.Contains("meridian")) return "Meridian flip";
            if (n.Contains("slew") || n.Contains("center")) return "Slewing and centering";
            if (n.Contains("guid")) return "Starting guiding";
            if (n.Contains("cool")) return "Cooling camera";
            if (n.Contains("warm")) return "Warming camera";
            if (n.Contains("wait")) return "Waiting";
            if (n.Contains("park") || n.Contains("home")) return "Moving mount";
            return Trim((string)step["n"], 80);
        }

        private Dictionary<string, object> Exposure(Dictionary<string, object> step) {
            int done = 0, total = 0;
            if (step.TryGetValue("p", out var p) && p is int[] pr) { done = pr[0]; total = pr[1]; }
            var key = $"{step["n"]}|{step.GetValueOrDefault("f")}|{step.GetValueOrDefault("d")}|{done}";
            if (key != exposureKey) { exposureKey = key; exposureStartedUtc = DateTime.UtcNow; }
            double? secs = null;
            var d = step.GetValueOrDefault("d") as string;
            if (d != null) {
                var first = d.Split('·')[0].Trim().Replace(" s", "");
                if (double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out var s)) secs = s;
            }
            return new Dictionary<string, object> {
                ["filter"] = step.GetValueOrDefault("f"), ["seconds"] = secs, ["startedAt"] = Iso(exposureStartedUtc),
                ["frame"] = total > 0 ? Math.Min(done + 1, total) : (int?)null, ["total"] = total > 0 ? total : (int?)null
            };
        }

        // ---------- saved images ----------

        private void OnImageSaved(object sender, ImageSavedEventArgs e) {
            try { Controls?.OnFrameSaved(); } catch { }
            try {
                var meta = e.MetaData;
                var img = new Dictionary<string, object> {
                    ["at"] = Iso(DateTime.UtcNow),
                    ["target"] = Trim(meta?.Target?.Name, 120),
                    ["filter"] = Trim(e.Filter, 40),
                    ["seconds"] = N(e.Duration),
                    ["hfr"] = e.StarDetectionAnalysis != null ? N(e.StarDetectionAnalysis.HFR) : null,
                    ["stars"] = e.StarDetectionAnalysis?.DetectedStars
                };
                string jpeg = null;
                if (enabled()) jpeg = Encode(e.Image);
                lock (gate) {
                    lastImage = img;
                    if (jpeg != null) pendingPreview = jpeg;
                }
                var hfr = img["hfr"] is double h ? $" · HFR {h.ToString("0.00", CultureInfo.InvariantCulture)}″" : "";
                AddLog($"Frame saved{(img["filter"] is string f && f.Length > 0 ? " · " + f : "")}{hfr}");
            } catch (Exception ex) { Log.Error("Live: could not read the saved image", ex); }
        }

        /// <summary>Small JPEG of the image N.I.N.A. shows for this frame (display copy only).</summary>
        private static string Encode(BitmapSource source) {
            if (source == null) return null;
            string Run() {
                BitmapSource src = source;
                if (src.PixelWidth > PreviewMaxWidth) {
                    var scale = (double)PreviewMaxWidth / src.PixelWidth;
                    src = new TransformedBitmap(src, new ScaleTransform(scale, scale));
                }
                if (src.Format != PixelFormats.Bgr24 && src.Format != PixelFormats.Gray8) src = new FormatConvertedBitmap(src, PixelFormats.Bgr24, null, 0);
                var enc = new JpegBitmapEncoder { QualityLevel = 72 };
                enc.Frames.Add(BitmapFrame.Create(src));
                using var ms = new System.IO.MemoryStream();
                enc.Save(ms);
                if (ms.Length > 290_000) return null;
                return Convert.ToBase64String(ms.ToArray());
            }
            try {
                if (source.IsFrozen || source.Dispatcher == null || source.Dispatcher.CheckAccess()) return Run();
                return source.Dispatcher.Invoke(Run);
            } catch (Exception ex) {
                Log.Error("Live: could not make the preview", ex);
                return null;
            }
        }

        private void AddLog(string text) {
            lock (gate) {
                log.Insert(0, new Dictionary<string, object> { ["t"] = Iso(DateTime.UtcNow), ["text"] = Trim(text, 160) });
                if (log.Count > 30) log.RemoveRange(30, log.Count - 30);
            }
        }

        // ---------- activity timeline ----------
        // "Recent activity" in PlanAstro: what happened in the session, newest first. Frames, sequence start and
        // finish and guiding come from N.I.N.A.'s events; the rest is noticed by comparing the equipment every 3 s.
        // Nothing is logged for the state found at start-up, only for changes after it.

        private sealed class Seen {
            public bool? camConn, cooler, atTemp, mountConn, tracking, parked, home, guiderConn, fwConn, focConn, safetyConn, safe;
            public string pier, filter, target, step;
            public int? focPos, focLogged;
            public int focStill;
        }
        private readonly Seen seen = new();
        private bool seenReady;

        /// <summary>Runs until cancelled: notices equipment changes for the activity timeline.</summary>
        public async Task Watch(CancellationToken ct) {
            try { await Task.Delay(TimeSpan.FromSeconds(10), ct); } catch (OperationCanceledException) { return; }
            while (!ct.IsCancellationRequested) {
                try { if (enabled()) WatchOnce(); } catch (Exception ex) { Log.Error("Live: activity timeline", ex); }
                try { await Task.Delay(TimeSpan.FromSeconds(3), ct); } catch (OperationCanceledException) { return; }
            }
        }

        private void WatchOnce() {
            var log0 = seenReady;
            void Flag(ref bool? last, bool? now, string on, string off) {
                if (now == null) return;
                if (log0 && last != null && last != now) { var t = now.Value ? on : off; if (t != null) AddLog(t); }
                last = now;
            }

            Try(() => {
                var c = camera?.GetInfo();
                if (c == null) return;
                Flag(ref seen.camConn, c.Connected, "Camera connected", "Camera disconnected");
                if (!c.Connected) return;
                Flag(ref seen.cooler, c.CoolerOn, "Cooler on", "Cooler off");
                bool? atTemp = c.CoolerOn && c.CanSetTemperature && !double.IsNaN(c.Temperature) && !double.IsNaN(c.TemperatureSetPoint)
                    ? Math.Abs(c.Temperature - c.TemperatureSetPoint) <= 0.5 : false;
                Flag(ref seen.atTemp, atTemp, $"Camera reached {c.TemperatureSetPoint.ToString("0.#", CultureInfo.InvariantCulture)} °C", null);
            });
            Try(() => {
                var t = telescope?.GetInfo();
                if (t == null) return;
                Flag(ref seen.mountConn, t.Connected, "Mount connected", "Mount disconnected");
                if (!t.Connected) return;
                Flag(ref seen.parked, t.AtPark, "Mount parked", "Mount unparked");
                Flag(ref seen.home, t.AtHome, "Mount at home", null);
                Flag(ref seen.tracking, t.TrackingEnabled, "Tracking on", "Tracking off");
                var pier = t.SideOfPier.ToString().Replace("pier", "");
                if (pier is "East" or "West") {
                    if (log0 && seen.pier != null && seen.pier != pier) AddLog($"Meridian flip · pier side {pier}");
                    seen.pier = pier;
                }
            });
            Try(() => {
                var g = guider?.GetInfo();
                if (g != null) Flag(ref seen.guiderConn, g.Connected, "Guider connected", "Guider disconnected");
            });
            Try(() => {
                var f = filterWheel?.GetInfo();
                if (f == null) return;
                Flag(ref seen.fwConn, f.Connected, "Filter wheel connected", "Filter wheel disconnected");
                if (!f.Connected || f.IsMoving) return;
                var name = Trim(f.SelectedFilter?.Name, 40);
                if (string.IsNullOrEmpty(name)) return;
                if (log0 && seen.filter != null && seen.filter != name) AddLog($"Filter changed to {name}");
                seen.filter = name;
            });
            Try(() => {
                var f = focuser?.GetInfo();
                if (f == null) return;
                Flag(ref seen.focConn, f.Connected, "Focuser connected", "Focuser disconnected");
                if (!f.Connected) return;
                // One entry once the focuser has settled (12 s still), so an autofocus run is one line, not twenty.
                if (f.IsMoving || seen.focPos != f.Position) { seen.focPos = f.Position; seen.focStill = 0; return; }
                if (++seen.focStill < 4) return;
                if (seen.focLogged == null) { seen.focLogged = f.Position; return; }
                if (seen.focLogged != f.Position) {
                    var d = f.Position - seen.focLogged.Value;
                    AddLog($"Focuser at {f.Position.ToString("N0", CultureInfo.InvariantCulture)} ({(d > 0 ? "+" : "−")}{Math.Abs(d).ToString("N0", CultureInfo.InvariantCulture)})");
                    seen.focLogged = f.Position;
                }
            });
            Try(() => {
                var sm = safety?.GetInfo();
                if (sm == null) return;
                Flag(ref seen.safetyConn, sm.Connected, "Safety monitor connected", "Safety monitor disconnected");
                if (sm.Connected) Flag(ref seen.safe, sm.IsSafe, "Safety: safe", "Safety: unsafe");
            });
            seenReady = true;
        }

        /// <summary>From each report: a new target, and steps worth a line (autofocus, centering, meridian flip…).</summary>
        private void NoteSequence(string target, string activity) {
            lock (seen) {
                if (!string.IsNullOrEmpty(target) && target != seen.target) {
                    if (seen.target != null || seenReady) AddLog($"Target: {target}");
                    seen.target = target;
                }
                var notable = activity is "Autofocus" or "Meridian flip" or "Slewing and centering" or "Cooling camera" or "Warming camera" or "Moving mount" or "Starting guiding";
                var step = notable ? activity : null;
                if (step != null && step != seen.step) AddLog(step == "Autofocus" ? "Autofocus started" : step);
                seen.step = step;
            }
        }

        private string GuideRms() {
            try {
                var r = guider?.GetInfo()?.RMSError;
                if (r == null || double.IsNaN(r.Total.Arcseconds) || r.Total.Arcseconds <= 0) return "";
                return $" · RMS {r.Total.Arcseconds.ToString("0.00", CultureInfo.InvariantCulture)}″";
            } catch { return ""; }
        }

        // ---------- helpers ----------

        private static object Get(object owner, string property) {
            if (owner == null) return null;
            try { return owner.GetType().GetProperty(property, BindingFlags.Public | BindingFlags.Instance)?.GetValue(owner); } catch { return null; }
        }
        private static IEnumerable<object> List(object owner, string property) =>
            Get(owner, property) is IEnumerable e ? e.Cast<object>().Where(x => x != null).ToList() : Enumerable.Empty<object>();
        private static bool Implements(object o, string iface) => o.GetType().GetInterfaces().Any(i => i.Name == iface);
        private static object Descendant(object owner, params string[] types) {
            if (owner == null) return null;
            if (Get(owner, "Items") is not IList items) return null;
            foreach (var i in items) {
                if (i == null) continue;
                if (types.Contains(i.GetType().Name)) return i;
                var deeper = Descendant(i, types);
                if (deeper != null) return deeper;
            }
            return null;
        }
        private static double? N(double v) => double.IsNaN(v) || double.IsInfinity(v) ? null : Math.Round(v, 3);
        private static string Trim(string s, int max) => string.IsNullOrEmpty(s) ? s : (s.Length > max ? s.Substring(0, max) : s);
        private static string Iso(DateTime utc) => utc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        private static void Try(Action a) { try { a(); } catch (Exception ex) { Log.Error("Live: device read failed", ex); } }

        /// <summary>Follows the camera's own exposure state (pushed by N.I.N.A. as it changes).</summary>
        private sealed class CameraWatch : ICameraConsumer {
            private readonly object sync = new();
            private bool exposing;
            private DateTime endLocal;
            private DateTime startUtc;
            private double seconds;

            public void UpdateDeviceInfo(CameraInfo info) {
                if (info == null) return;
                lock (sync) {
                    var end = info.ExposureEndTime;
                    if (info.IsExposing && (!exposing || end != endLocal)) {
                        // A new exposure: N.I.N.A. sets the end time to start + exposure length.
                        startUtc = DateTime.UtcNow;
                        var left = Math.Max(0, (end - DateTime.Now).TotalSeconds);
                        // Seen right after it starts this is the full length (e.g. 299.97 -> 300).
                        seconds = Math.Abs(left - Math.Round(left)) < 0.3 ? Math.Round(left) : Math.Round(left, 1);
                        endLocal = end;
                    }
                    exposing = info.IsExposing;
                }
            }

            public (bool exposing, DateTime startUtc, double seconds) Read() { lock (sync) return (exposing, startUtc, seconds); }

            public void Dispose() { }
        }

        internal static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    }
}
