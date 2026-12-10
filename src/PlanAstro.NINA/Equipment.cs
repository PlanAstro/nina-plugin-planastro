using NINA.Core.Utility;
using NINA.Equipment.Equipment;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Profile.Interfaces;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PlanAstro.NINA {

    /// <summary>
    /// N.I.N.A. Live Monitoring "Equipment" tab: the same eleven devices as N.I.N.A.'s Equipment tab, in the
    /// same order and with the same names, and connecting or disconnecting them the way N.I.N.A. does.
    /// Connect uses the device chosen in the active profile (after a rescan, as N.I.N.A.'s "Connect all
    /// equipment" instruction does); a device with no device chosen in the profile can't be connected.
    /// </summary>
    internal sealed class Equipment {

        private sealed class Dev {
            public string Key, Label;
            public Func<DeviceInfo> Info;
            public Func<Task<IList<string>>> Rescan;
            public Func<Task<bool>> Connect;
            public Func<Task> Disconnect;
            public Func<string> ProfileId;
        }

        private readonly List<Dev> devices;
        // N.I.N.A.'s own "Disconnect all" order (ApplicationDeviceConnectionVM).
        private static readonly string[] DisconnectOrder = { "guider", "dome", "flatpanel", "camera", "mount", "filterwheel", "focuser", "rotator", "switch", "weather", "safety" };
        // Last name seen while connected, so a disconnected device still shows a readable name.
        private readonly ConcurrentDictionary<string, string> lastName = new();
        // Shown while a connect is under way or after one failed: (state, message, until).
        private readonly ConcurrentDictionary<string, (string state, string message, DateTime until)> transient = new();

        public Equipment(IProfileService profile, ICameraMediator camera, IFilterWheelMediator filterWheel, IFocuserMediator focuser,
            IRotatorMediator rotator, ITelescopeMediator telescope, IGuiderMediator guider, ISwitchMediator sw,
            IFlatDeviceMediator flat, IWeatherDataMediator weather, IDomeMediator dome, ISafetyMonitorMediator safety) {
            var p = new Func<IProfile>(() => profile.ActiveProfile);
            // Order and names exactly as N.I.N.A.'s Equipment tab (NINA/View/Equipment/TabPage.xaml).
            devices = new List<Dev> {
                new() { Key = "camera", Label = "Camera", Info = () => camera.GetInfo(), Rescan = camera.Rescan, Connect = camera.Connect, Disconnect = camera.Disconnect, ProfileId = () => p().CameraSettings.Id },
                new() { Key = "filterwheel", Label = "Filter Wheel", Info = () => filterWheel.GetInfo(), Rescan = filterWheel.Rescan, Connect = filterWheel.Connect, Disconnect = filterWheel.Disconnect, ProfileId = () => p().FilterWheelSettings.Id },
                new() { Key = "focuser", Label = "Focuser", Info = () => focuser.GetInfo(), Rescan = focuser.Rescan, Connect = focuser.Connect, Disconnect = focuser.Disconnect, ProfileId = () => p().FocuserSettings.Id },
                new() { Key = "rotator", Label = "Rotator", Info = () => rotator.GetInfo(), Rescan = rotator.Rescan, Connect = rotator.Connect, Disconnect = rotator.Disconnect, ProfileId = () => p().RotatorSettings.Id },
                new() { Key = "mount", Label = "Mount", Info = () => telescope.GetInfo(), Rescan = telescope.Rescan, Connect = telescope.Connect, Disconnect = telescope.Disconnect, ProfileId = () => p().TelescopeSettings.Id },
                new() { Key = "guider", Label = "Guider", Info = () => guider.GetInfo(), Rescan = guider.Rescan, Connect = guider.Connect, Disconnect = guider.Disconnect, ProfileId = () => p().GuiderSettings.GuiderName },
                new() { Key = "switch", Label = "Switch", Info = () => sw.GetInfo(), Rescan = sw.Rescan, Connect = sw.Connect, Disconnect = sw.Disconnect, ProfileId = () => p().SwitchSettings.Id },
                new() { Key = "flatpanel", Label = "Flat Panel", Info = () => flat.GetInfo(), Rescan = flat.Rescan, Connect = flat.Connect, Disconnect = flat.Disconnect, ProfileId = () => p().FlatDeviceSettings.Id },
                new() { Key = "weather", Label = "Weather", Info = () => weather.GetInfo(), Rescan = weather.Rescan, Connect = weather.Connect, Disconnect = weather.Disconnect, ProfileId = () => p().WeatherDataSettings.Id },
                new() { Key = "dome", Label = "Dome", Info = () => dome.GetInfo(), Rescan = dome.Rescan, Connect = dome.Connect, Disconnect = dome.Disconnect, ProfileId = () => p().DomeSettings.Id },
                new() { Key = "safety", Label = "Safety Monitor", Info = () => safety.GetInfo(), Rescan = safety.Rescan, Connect = safety.Connect, Disconnect = safety.Disconnect, ProfileId = () => p().SafetyMonitorSettings.Id },
            };
        }

        private static bool Chosen(string id) => !string.IsNullOrEmpty(id) && id != "No_Device" && id != "No_Guider";

        private Dev Find(string key) => devices.FirstOrDefault(d => d.Key == key) ?? throw new Controls.RefusedException("Unknown device.");

        private static bool IsConnected(Dev d) { try { return d.Info()?.Connected == true; } catch { return false; } }

        /// <summary>For the live report: all eleven devices, in N.I.N.A.'s order.</summary>
        public List<Dictionary<string, object>> Snapshot() {
            var list = new List<Dictionary<string, object>>();
            foreach (var d in devices) {
                string id = null; try { id = d.ProfileId(); } catch { }
                DeviceInfo info = null; try { info = d.Info(); } catch { }
                var connected = info?.Connected == true;
                var name = connected ? (string.IsNullOrWhiteSpace(info.DisplayName) ? info.Name : info.DisplayName) : null;
                if (connected && !string.IsNullOrWhiteSpace(name)) lastName[d.Key] = name;
                if (name == null && Chosen(id)) name = lastName.TryGetValue(d.Key, out var n) ? n : Pretty(id);
                var e = new Dictionary<string, object> { ["k"] = d.Key, ["label"] = d.Label, ["chosen"] = Chosen(id), ["connected"] = connected };
                if (name != null) e["name"] = Short(name);
                if (transient.TryGetValue(d.Key, out var t)) {
                    if (DateTime.UtcNow > t.until || (t.state == "connecting" && connected)) transient.TryRemove(d.Key, out _);
                    else { e["state"] = t.state; if (t.message != null) e["message"] = Short(t.message); }
                }
                list.Add(e);
            }
            return list;
        }

        /// <summary>Connect one device, like its Connect button in N.I.N.A.</summary>
        public async Task<string> Connect(string key, CancellationToken ct) {
            var d = Find(key);
            if (IsConnected(d)) return $"{d.Label} is already connected";
            var id = d.ProfileId();
            if (!Chosen(id)) throw new Controls.RefusedException($"No {d.Label.ToLowerInvariant()} is chosen in N.I.N.A.'s profile. Choose one in N.I.N.A.'s Equipment tab first.");
            transient[key] = ("connecting", null, DateTime.UtcNow.AddMinutes(3));
            try {
                var found = await d.Rescan();
                ct.ThrowIfCancellationRequested();
                if (found != null && !found.Contains(id)) throw new Controls.RefusedException($"Couldn't connect: {d.Label.ToLowerInvariant()} not found on the PC");
                var ok = await d.Connect();
                ok = ok && IsConnected(d);
                if (!ok) throw new Controls.RefusedException($"Couldn't connect the {d.Label.ToLowerInvariant()}. Check it in N.I.N.A.");
                transient.TryRemove(key, out _);
                return $"{d.Label} connected";
            } catch (Controls.RefusedException ex) {
                transient[key] = ("error", ex.Message, DateTime.UtcNow.AddMinutes(10));
                throw;
            } catch (OperationCanceledException) {
                transient.TryRemove(key, out _);
                throw;
            } catch (Exception ex) {
                Logger.Error($"PlanAstro: connect {d.Label}", ex);
                transient[key] = ("error", "Couldn't connect: " + ex.Message, DateTime.UtcNow.AddMinutes(10));
                throw new Controls.RefusedException("Couldn't connect: " + ex.Message);
            }
        }

        /// <summary>Connect everything that's chosen and not connected, in N.I.N.A.'s order. Failures don't stop the rest.</summary>
        public async Task<string> ConnectAll(Action<string> progress, CancellationToken ct) {
            var todo = devices.Where(d => { string id = null; try { id = d.ProfileId(); } catch { } return Chosen(id) && !IsConnected(d); }).ToList();
            if (todo.Count == 0) return "Everything chosen in the profile is already connected";
            foreach (var d in todo) transient[d.Key] = ("connecting", null, DateTime.UtcNow.AddMinutes(5));
            int ok = 0; var failed = new List<string>();
            foreach (var d in todo) {
                ct.ThrowIfCancellationRequested();
                progress($"Connecting {d.Label.ToLowerInvariant()} ({ok + failed.Count + 1} of {todo.Count})");
                try { await Connect(d.Key, ct); ok++; } catch (Controls.RefusedException) { failed.Add(d.Label); }
            }
            return failed.Count == 0 ? $"Connected {ok} of {todo.Count}" : $"Connected {ok} of {todo.Count}. Couldn't connect: {string.Join(", ", failed)}";
        }

        /// <summary>Disconnect one device.</summary>
        public async Task<string> Disconnect(string key) {
            var d = Find(key);
            if (!IsConnected(d)) return $"{d.Label} was already off";
            transient.TryRemove(key, out _);
            await d.Disconnect();
            return $"{d.Label} disconnected";
        }

        /// <summary>Disconnect everything, in N.I.N.A.'s own "Disconnect all" order.</summary>
        public async Task<string> DisconnectAll() {
            int n = 0;
            foreach (var key in DisconnectOrder) {
                var d = Find(key);
                if (!IsConnected(d)) continue;
                try { await d.Disconnect(); n++; } catch (Exception ex) { Logger.Error($"PlanAstro: disconnect {d.Label}", ex); }
            }
            foreach (var k in transient.Keys) transient.TryRemove(k, out _);
            return n == 0 ? "Nothing was connected" : $"Disconnected {n} device{(n == 1 ? "" : "s")}";
        }

        public static bool IsKey(string key) => key is "camera" or "filterwheel" or "focuser" or "rotator" or "mount" or "guider" or "switch" or "flatpanel" or "weather" or "dome" or "safety";

        public string LabelOf(string key) => devices.FirstOrDefault(d => d.Key == key)?.Label ?? key;

        // A profile id is often a driver id such as "ASCOM.EFW.FilterWheel"; show its readable part.
        private static string Pretty(string id) {
            var s = id.Trim();
            if (s.StartsWith("ASCOM.", StringComparison.OrdinalIgnoreCase)) s = s.Substring(6);
            return s;
        }
        private static string Short(string s) => s.Length > 60 ? s.Substring(0, 60) : s;
    }
}
