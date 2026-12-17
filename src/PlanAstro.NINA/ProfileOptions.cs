using NINA.Profile;
using NINA.Profile.Interfaces;
using System;

namespace PlanAstro.NINA {

    /// <summary>
    /// Settings stored in the active N.I.N.A. profile (N.I.N.A.'s PluginOptionsAccessor), so each profile
    /// has its own. Switching profiles switches them, and remote control is authorised per profile.
    /// </summary>
    internal sealed class ProfileOptions {
        // The plugin's permanent id ([assembly: Guid] in AssemblyInfo.cs).
        private static readonly Guid PluginId = PluginOptionsAccessor.GetAssemblyGuid(typeof(ProfileOptions))
            ?? Guid.Parse("fd400fc7-093c-4f75-94f4-fc6fda5683ad");

        private readonly IProfileService profileService;
        private readonly PluginOptionsAccessor accessor;
        private readonly PluginSettings legacy;

        public ProfileOptions(IProfileService profileService, PluginSettings legacy) {
            this.profileService = profileService;
            this.legacy = legacy;
            accessor = new PluginOptionsAccessor(profileService, PluginId);
        }

        /// <summary>
        /// Control from PlanAstro. Off unless the owner ticks it for this profile. There is no migration:
        /// a profile used with 1.1 (which had no control) starts with it off too.
        /// </summary>
        public bool AllowControl {
            get => Read(() => accessor.GetValueBoolean(nameof(AllowControl), false), false);
            set => Write(() => accessor.SetValueBoolean(nameof(AllowControl), value));
        }

        public bool ShareLiveStatus {
            get => Read(() => accessor.GetValueBoolean(nameof(ShareLiveStatus), legacy.ShareLiveStatus), false);
            set => Write(() => accessor.SetValueBoolean(nameof(ShareLiveStatus), value));
        }

        public bool UsePlanAstroRig {
            get => Read(() => accessor.GetValueBoolean(nameof(UsePlanAstroRig), legacy.UsePlanAstroRig), legacy.UsePlanAstroRig);
            set => Write(() => accessor.SetValueBoolean(nameof(UsePlanAstroRig), value));
        }

        public bool OpenNewArrivals {
            get => Read(() => accessor.GetValueBoolean(nameof(OpenNewArrivals), legacy.OnArrival == ArrivalAction.OpenInFraming), false);
            set => Write(() => accessor.SetValueBoolean(nameof(OpenNewArrivals), value));
        }

        public int PollSeconds {
            get => Read(() => accessor.GetValueInt32(nameof(PollSeconds), legacy.PollSeconds), legacy.PollSeconds);
            set => Write(() => accessor.SetValueInt32(nameof(PollSeconds), value));
        }

        // While N.I.N.A. switches profiles the active profile can briefly be unavailable: fall back to the
        // safe value (control and live status off) rather than throwing on a background thread.
        private T Read<T>(Func<T> read, T fallback) {
            try { return profileService?.ActiveProfile?.PluginSettings != null ? read() : fallback; } catch { return fallback; }
        }

        private static void Write(Action write) {
            try { write(); } catch (Exception ex) { Log.Error("Could not save a PlanAstro setting to the N.I.N.A. profile", ex); }
        }
    }
}
