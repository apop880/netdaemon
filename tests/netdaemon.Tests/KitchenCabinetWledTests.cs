using System.Net;
using System.Net.Http;
using System.Reactive.Concurrency;
using System.Reactive.Subjects;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomeAssistantApps;
using HomeAssistantApps.modules;
using HomeAssistantGenerated;
using Microsoft.Extensions.Logging.Abstractions;
using NetDaemon.HassModel;
using NetDaemon.HassModel.Entities;
using Occurify.Astro;

namespace netdaemon.Tests;

public class KitchenCabinetWledTests
{
    private const string NightModeEntityId = "input_boolean.night_mode";
    private const string PlaylistEntityId = "input_boolean.kitchen_cabinets_playlist";
    private const string NextPresetEntityId = "input_button.kitchen_cabinets_next_preset";
    private const string PresetSelectEntityId = "select.kitchen_cabinets_preset";
    private const string NetDaemonUserId = "netdaemon-user-id";
    private const string HumanUserId = "human-user-id";

    private static DateTimeOffset LocalTime(int year, int month, int day, int hour, int minute = 0)
    {
        var local = new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Local);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    private static DateTime LocalToUtc(int year, int month, int day, int hour = 19, int minute = 0) =>
        LocalTime(year, month, day, hour, minute).UtcDateTime;

    [Fact]
    public void ParseTaggedPresets_FiltersTagIgnoresSlotZeroAndPlaylists_AndSortsById()
    {
        var presetsJson = JsonNode.Parse("""
        {
            "0": { "n": "Christmas - Should Be Ignored" },
            "12": { "n": "christmas - Crimson Candle", "bri": 255, "seg": [{ "fx": 102 }] },
            "5": { "n": "Christmas - Vintage C9", "bri": 255, "seg": [{ "fx": 80 }] },
            "8": { "n": "Christmas Playlist", "playlist": { "ps": [5, 12] } },
            "9": { "n": "Evening - Warm Hearth", "bri": 255, "seg": [{ "fx": 67 }] },
            "bad": { "n": "Christmas - Non Numeric" },
            "14": { "n": "" }
        }
        """);

        var christmas = KitchenCabinetWled.ParseTaggedPresets(presetsJson, "Christmas");
        Assert.Equal(2, christmas.Count);
        Assert.Equal(5, christmas[0].Id);
        Assert.Equal("Christmas - Vintage C9", christmas[0].Name);
        Assert.Equal(12, christmas[1].Id);
        Assert.Equal("christmas - Crimson Candle", christmas[1].Name);

        var evening = KitchenCabinetWled.ParseTaggedPresets(presetsJson, "Evening");
        Assert.Single(evening);
        Assert.Equal(9, evening[0].Id);
    }

    [Fact]
    public void ResolveActivePresets_UsesNativeTaggedOrFallsBackCleanly()
    {
        var calendar = new HolidayCalendar();
        var presetsWithChristmasAndEvening = JsonNode.Parse("""
        {
            "1": { "n": "Evening - Warm Hearth", "bri": 255 },
            "2": { "n": "Christmas - Holly Drift", "bri": 255 }
        }
        """);
        var presetsWithOnlyEvening = JsonNode.Parse("""
        {
            "1": { "n": "Evening - Warm Hearth", "bri": 255 }
        }
        """);
        var presetsWithHalloweenAndEvening = JsonNode.Parse("""
        {
            "1": { "n": "Evening - Warm Hearth", "bri": 255 },
            "3": { "n": "Halloween - Spooky Ember", "bri": 255 }
        }
        """);

        // Christmas with native Christmas presets -> uses native Christmas
        var xmasNative = KitchenCabinetWled.ResolveActivePresets(
            calendar, LocalToUtc(2026, 12, 15, 19), presetsWithChristmasAndEvening);
        Assert.Single(xmasNative);
        Assert.Equal(2, xmasNative[0].DevicePresetId);

        // Christmas without native Christmas presets -> falls back to built-in ChristmasPresets
        var xmasFallback = KitchenCabinetWled.ResolveActivePresets(
            calendar, LocalToUtc(2026, 12, 15, 19), presetsWithOnlyEvening);
        Assert.Equal(KitchenCabinetWled.ChristmasPresets.Length, xmasFallback.Count);
        Assert.All(xmasFallback, entry => Assert.NotNull(entry.FallbackPreset));

        // Halloween with native Halloween presets -> uses native Halloween
        var halloweenNative = KitchenCabinetWled.ResolveActivePresets(
            calendar, LocalToUtc(2026, 10, 31, 19), presetsWithHalloweenAndEvening);
        Assert.Single(halloweenNative);
        Assert.Equal(3, halloweenNative[0].DevicePresetId);

        // Halloween without native Halloween presets -> falls back to native Evening presets
        var halloweenEvening = KitchenCabinetWled.ResolveActivePresets(
            calendar, LocalToUtc(2026, 10, 31, 19), presetsWithOnlyEvening);
        Assert.Single(halloweenEvening);
        Assert.Equal(1, halloweenEvening[0].DevicePresetId);

        // Regular evening with native Evening presets -> uses native Evening
        var standardNative = KitchenCabinetWled.ResolveActivePresets(
            calendar, LocalToUtc(2026, 5, 10, 21), presetsWithOnlyEvening);
        Assert.Single(standardNative);
        Assert.Equal(1, standardNative[0].DevicePresetId);

        // Regular evening with null/empty presets -> falls back to built-in EveningPresets
        var standardFallback = KitchenCabinetWled.ResolveActivePresets(
            calendar, LocalToUtc(2026, 5, 10, 21), null);
        Assert.Equal(KitchenCabinetWled.EveningPresets.Length, standardFallback.Count);
        Assert.All(standardFallback, entry => Assert.NotNull(entry.FallbackPreset));
    }

    [Fact]
    public void BuildNativePresetState_IncludesCrossfadeAndVerboseResponse()
    {
        var payload = KitchenCabinetWled.BuildNativePresetState(7);

        Assert.True(payload["on"]!.GetValue<bool>());
        Assert.Equal(7, payload["ps"]!.GetValue<int>());
        Assert.Equal(KitchenCabinetWled.TransitionDuration, payload["tt"]!.GetValue<int>());
        Assert.True(payload["v"]!.GetValue<bool>());
    }

    [Fact]
    public void HasManualDivergence_DetectsExternalChangesForNativeAndFallbackPresets()
    {
        var nativeExpected = new KitchenCabinetWled.WledStateFingerprint(
            IsOn: true, PresetId: 5, Brightness: 255, EffectId: 67, PaletteId: 4, Speed: 32, Intensity: 110, PrimaryColor: [255, 168, 76]);

        Assert.False(KitchenCabinetWled.HasManualDivergence(nativeExpected, nativeExpected));
        Assert.True(KitchenCabinetWled.HasManualDivergence(nativeExpected, nativeExpected with { IsOn = false }));
        Assert.True(KitchenCabinetWled.HasManualDivergence(nativeExpected, nativeExpected with { PresetId = -1 }));
        Assert.True(KitchenCabinetWled.HasManualDivergence(nativeExpected, nativeExpected with { PresetId = 6 }));
        Assert.True(KitchenCabinetWled.HasManualDivergence(nativeExpected, nativeExpected with { Brightness = 180 }));

        var fallbackExpected = new KitchenCabinetWled.WledStateFingerprint(
            IsOn: true, PresetId: -1, Brightness: 255, EffectId: 102, PaletteId: 0, Speed: 75, Intensity: 175, PrimaryColor: [255, 138, 28]);

        Assert.False(KitchenCabinetWled.HasManualDivergence(fallbackExpected, fallbackExpected));
        Assert.True(KitchenCabinetWled.HasManualDivergence(fallbackExpected, fallbackExpected with { EffectId = 0 }));
        Assert.True(KitchenCabinetWled.HasManualDivergence(fallbackExpected, fallbackExpected with { PrimaryColor = [255, 0, 0] }));
    }

    [Fact]
    public void StartupAndCycle_AppliesNativeChristmasPresetsWithCrossfade()
    {
        var harness = new TestHarness(startTime: LocalTime(2026, 12, 15, 19, 0));
        using var app = harness.CreateApp();

        Assert.Single(harness.Wled.PostedPayloads);
        var first = harness.Wled.PostedPayloads[0];
        Assert.True(first["on"]!.GetValue<bool>());
        Assert.Contains(first["ps"]!.GetValue<int>(), new[] { 10, 11 });
        Assert.Equal(KitchenCabinetWled.TransitionDuration, first["tt"]!.GetValue<int>());
        Assert.True(first["v"]!.GetValue<bool>());

        harness.AdvanceBy(TimeSpan.FromMinutes(KitchenCabinetWled.EffectCycleIntervalMinutes));
        Assert.Equal(2, harness.Wled.PostedPayloads.Count);
        Assert.NotEqual(first["ps"]!.GetValue<int>(), harness.Wled.PostedPayloads[1]["ps"]!.GetValue<int>());
    }

    [Fact]
    public void PresetSelectChangedExternally_AutoPausesPlaylist_WhileOwnEchoDoesNot()
    {
        var harness = new TestHarness(startTime: LocalTime(2026, 12, 15, 19, 0));
        using var app = harness.CreateApp();

        var initialPresetId = harness.Wled.PostedPayloads[0]["ps"]!.GetValue<int>();
        var initialPresetName = harness.Wled.GetPresetName(initialPresetId)!;

        // Own echo within grace window does NOT auto-pause
        harness.AdvanceBy(TimeSpan.FromSeconds(2));
        harness.SetPresetSelect(initialPresetName, userId: null);
        Assert.Empty(harness.PlaylistTurnOffCalls);

        // External selection of a different preset immediately auto-pauses
        harness.AdvanceBy(TimeSpan.FromSeconds(20));
        var otherName = initialPresetId == 10 ? "Christmas - Crimson Candle" : "Christmas - Vintage C9";
        harness.SetPresetSelect(otherName, userId: HumanUserId);

        Assert.Equal(["turn_off"], harness.PlaylistTurnOffCalls);
        Assert.Equal("off", harness.GetEntityState(PlaylistEntityId));

        // 12-minute tick must NOT overwrite while auto-paused
        var countBeforeCycle = harness.Wled.PostedPayloads.Count;
        harness.AdvanceBy(TimeSpan.FromMinutes(KitchenCabinetWled.EffectCycleIntervalMinutes));
        Assert.Equal(countBeforeCycle, harness.Wled.PostedPayloads.Count);
    }

    [Fact]
    public void Watchdog_DetectsManualWledUiEdit_AndIgnoresTransientErrors()
    {
        var harness = new TestHarness(startTime: LocalTime(2026, 12, 15, 19, 0));
        using var app = harness.CreateApp();

        // Advance past grace window with transient HTTP error -> must NOT auto-pause
        harness.Wled.SimulateNextGetError = true;
        harness.AdvanceBy(TimeSpan.FromSeconds(KitchenCabinetWled.ManualEditPollSeconds));
        Assert.Empty(harness.PlaylistTurnOffCalls);

        // User tweaks color in WLED app -> WLED drops ps to -1
        harness.Wled.CurrentPresetId = -1;
        harness.AdvanceBy(TimeSpan.FromSeconds(KitchenCabinetWled.ManualEditPollSeconds));

        Assert.Equal(["turn_off"], harness.PlaylistTurnOffCalls);
        Assert.Equal("off", harness.GetEntityState(PlaylistEntityId));
    }

    [Fact]
    public void TurningPlaylistOn_RefreshesPresetsAndResumes_KeepingValidTaggedPresetOrReplacingScratchEdit()
    {
        var harness = new TestHarness(startTime: LocalTime(2026, 12, 15, 19, 0));
        using var app = harness.CreateApp();

        // Simulate user editing in WLED -> auto-pause
        harness.AdvanceBy(TimeSpan.FromSeconds(KitchenCabinetWled.ManualEditPollSeconds));
        harness.Wled.CurrentPresetId = -1;
        harness.AdvanceBy(TimeSpan.FromSeconds(KitchenCabinetWled.ManualEditPollSeconds));
        Assert.Equal("off", harness.GetEntityState(PlaylistEntityId));

        // User saves a brand-new Christmas preset in WLED and picks it (slot 12), then turns playlist back ON
        harness.Wled.AddPreset(12, "Christmas - Brand New Look");
        harness.Wled.CurrentPresetId = 12;
        var postsBeforeResume = harness.Wled.PostedPayloads.Count;

        harness.SetPlaylist("on", userId: HumanUserId);

        // Already on valid tagged preset 12 -> does NOT stomp immediately, keeps 12 and resumes 12m rotation
        Assert.Equal(postsBeforeResume, harness.Wled.PostedPayloads.Count);
        harness.AdvanceBy(TimeSpan.FromMinutes(KitchenCabinetWled.EffectCycleIntervalMinutes));
        Assert.Equal(postsBeforeResume + 1, harness.Wled.PostedPayloads.Count);

        // Now test resuming from an unsaved edit (ps = -1): must crossfade to a tagged preset immediately
        harness.SetPlaylist("off", userId: HumanUserId);
        harness.Wled.CurrentPresetId = -1;
        var postsBeforeScratchResume = harness.Wled.PostedPayloads.Count;

        harness.SetPlaylist("on", userId: HumanUserId);
        Assert.Equal(postsBeforeScratchResume + 1, harness.Wled.PostedPayloads.Count);
        Assert.Contains(harness.Wled.PostedPayloads[^1]["ps"]!.GetValue<int>(), new[] { 10, 11, 12 });
    }

    [Fact]
    public void NextPresetButton_CrossfadesToNextPreset_BothWhenPausedAndRotating()
    {
        var harness = new TestHarness(startTime: LocalTime(2026, 12, 15, 19, 0));
        using var app = harness.CreateApp();

        var firstId = harness.Wled.PostedPayloads[0]["ps"]!.GetValue<int>();

        // Pause playlist, then press Next Preset
        harness.SetPlaylist("off", userId: HumanUserId);
        harness.PressNextPreset();

        Assert.Equal(2, harness.Wled.PostedPayloads.Count);
        var secondId = harness.Wled.PostedPayloads[1]["ps"]!.GetValue<int>();
        Assert.NotEqual(firstId, secondId);
        Assert.Equal(KitchenCabinetWled.TransitionDuration, harness.Wled.PostedPayloads[1]["tt"]!.GetValue<int>());
        Assert.Equal("off", harness.GetEntityState(PlaylistEntityId));

        // Remains paused on next 12-minute mark
        harness.AdvanceBy(TimeSpan.FromMinutes(KitchenCabinetWled.EffectCycleIntervalMinutes));
        Assert.Equal(2, harness.Wled.PostedPayloads.Count);

        // Turn playlist ON and press Next Preset -> advances and continues rotating
        harness.SetPlaylist("on", userId: HumanUserId);
        var postsAfterResume = harness.Wled.PostedPayloads.Count;
        harness.PressNextPreset();
        Assert.Equal(postsAfterResume + 1, harness.Wled.PostedPayloads.Count);
        Assert.NotEqual(secondId, harness.Wled.PostedPayloads[^1]["ps"]!.GetValue<int>());

        harness.AdvanceBy(TimeSpan.FromMinutes(KitchenCabinetWled.EffectCycleIntervalMinutes));
        Assert.Equal(postsAfterResume + 2, harness.Wled.PostedPayloads.Count);
    }

    [Fact]
    public void NextSunset_ResetsPlaylistToOn_AfterManualHoldOrAutoPause()
    {
        // Start before sunset on 2026-12-15 (14:00 local is daylight in mid-latitudes)
        var harness = new TestHarness(startTime: LocalTime(2026, 12, 15, 14, 0), playlistState: "off");
        using var app = harness.CreateApp();

        Assert.Equal("off", harness.GetEntityState(PlaylistEntityId));

        // Advance through sunset into evening (19:00)
        harness.AdvanceTo(LocalTime(2026, 12, 15, 19, 0));

        Assert.Contains("turn_on", harness.PlaylistTurnOnCalls);
        Assert.Equal("on", harness.GetEntityState(PlaylistEntityId));
        Assert.Contains(harness.Wled.PostedPayloads, p => p["ps"] is not null);
    }

    [Fact]
    public void NextSunset_StartsEveningMode_WhenPlaylistTurnOnEchoIsDeferred()
    {
        // Mirror real Home Assistant behavior: input_boolean.turn_on does not synchronously update entity state
        var startTime = LocalTime(2026, 12, 15, 14, 0);
        var harness = new TestHarness(
            startTime: startTime,
            playlistState: "off",
            deferPlaylistServiceEcho: true);
        using var app = harness.CreateApp();

        Assert.Equal("off", harness.GetEntityState(PlaylistEntityId));

        // Advance to 1 second past exact sunset while HA has not yet echoed "on"
        var sunsetUtc = AstroInstants.LocalSunsets.GetNextUtcInstant(startTime.UtcDateTime)!.Value;
        harness.AdvanceTo(new DateTimeOffset(sunsetUtc, TimeSpan.Zero).AddSeconds(1));

        Assert.Equal(["turn_on"], harness.PlaylistTurnOnCalls);
        Assert.Equal("off", harness.GetEntityState(PlaylistEntityId));
        Assert.Contains(harness.Wled.PostedPayloads, p => p["on"]?.GetValue<bool>() == true && p["ps"] is not null);

        var postsBeforeEcho = harness.Wled.PostedPayloads.Count;

        // Delayed HA state_changed echo arrives -> ignored as own change (no duplicate preset apply)
        harness.SetPlaylist("on", userId: NetDaemonUserId);
        Assert.Equal(postsBeforeEcho, harness.Wled.PostedPayloads.Count);

        // Rotation continues normally on the next 12-minute cycle
        harness.AdvanceBy(TimeSpan.FromMinutes(KitchenCabinetWled.EffectCycleIntervalMinutes));
        Assert.Equal(postsBeforeEcho + 1, harness.Wled.PostedPayloads.Count);
    }

    [Fact]
    public void PresetSelectChanged_ByMatchingSelfIdentity_DoesNotAutoPause_WhileMismatchDoes()
    {
        var harness = new TestHarness(startTime: LocalTime(2026, 12, 15, 19, 0));
        using var app = harness.CreateApp();

        var initialPresetId = harness.Wled.PostedPayloads[0]["ps"]!.GetValue<int>();
        var otherName = initialPresetId == 10 ? "Christmas - Crimson Candle" : "Christmas - Vintage C9";

        // Past the local grace window, a change attributed to NetDaemon's own identity does NOT auto-pause
        harness.AdvanceBy(TimeSpan.FromSeconds(KitchenCabinetWled.OwnChangeGraceSeconds + 10));
        harness.SetPresetSelect(otherName, userId: NetDaemonUserId);
        Assert.Empty(harness.PlaylistTurnOffCalls);
        Assert.Equal("on", harness.GetEntityState(PlaylistEntityId));

        // Still rotates on the next cycle tick
        var countBeforeCycle = harness.Wled.PostedPayloads.Count;
        harness.AdvanceBy(TimeSpan.FromMinutes(KitchenCabinetWled.EffectCycleIntervalMinutes));
        Assert.Equal(countBeforeCycle + 1, harness.Wled.PostedPayloads.Count);

        // Past the grace window, a change attributed to another user auto-pauses
        harness.AdvanceBy(TimeSpan.FromSeconds(KitchenCabinetWled.OwnChangeGraceSeconds + 10));
        var currentPresetId = harness.Wled.PostedPayloads[^1]["ps"]!.GetValue<int>();
        var manualName = currentPresetId == 10 ? "Christmas - Crimson Candle" : "Christmas - Vintage C9";
        harness.SetPresetSelect(manualName, userId: HumanUserId);
        Assert.Equal(["turn_off"], harness.PlaylistTurnOffCalls);
        Assert.Equal("off", harness.GetEntityState(PlaylistEntityId));
    }

    [Fact]
    public void IdentityUnresolved_PreservesLocalGraceWindow_AndAutoPausesExternalChanges()
    {
        var harness = new TestHarness(
            startTime: LocalTime(2026, 12, 15, 19, 0),
            currentUserId: null);
        using var app = harness.CreateApp();

        var initialPresetId = harness.Wled.PostedPayloads[0]["ps"]!.GetValue<int>();
        var initialPresetName = harness.Wled.GetPresetName(initialPresetId)!;

        // Within local grace window, own echo with null context does NOT auto-pause even while identity is unresolved
        harness.AdvanceBy(TimeSpan.FromSeconds(2));
        harness.SetPresetSelect(initialPresetName, userId: null);
        Assert.Empty(harness.PlaylistTurnOffCalls);

        // Outside local grace window, a change to another preset auto-pauses when identity is unresolved
        harness.AdvanceBy(TimeSpan.FromSeconds(KitchenCabinetWled.OwnChangeGraceSeconds + 10));
        var otherName = initialPresetId == 10 ? "Christmas - Crimson Candle" : "Christmas - Vintage C9";
        harness.SetPresetSelect(otherName, userId: NetDaemonUserId);
        Assert.Equal(["turn_off"], harness.PlaylistTurnOffCalls);
        Assert.Equal("off", harness.GetEntityState(PlaylistEntityId));
    }

    [Fact]
    public void PlaylistChanged_BySelfIdentityOrEchoWindow_IsIgnored_WhileHumanToggleStopsRotation()
    {
        // Start with unresolved identity before sunset so sunset reset relies on local echo-window guard
        var harness = new TestHarness(
            startTime: LocalTime(2026, 12, 15, 14, 0),
            playlistState: "off",
            currentUserId: null,
            serviceCallEchoUserId: null);
        using var app = harness.CreateApp();

        // Sunset resets playlist to on (with null context echo) -> echo-window prevents duplicate resume and rotation runs
        harness.AdvanceTo(LocalTime(2026, 12, 15, 19, 0));
        Assert.Equal(["turn_on"], harness.PlaylistTurnOnCalls);
        Assert.Equal("on", harness.GetEntityState(PlaylistEntityId));
        var postsAtSunset = harness.Wled.PostedPayloads.Count;
        Assert.True(postsAtSunset >= 2);

        // Once identity resolves, a self-attributed playlist turn-off outside grace window is ignored (keeps rotating)
        harness.SetCurrentUserId(NetDaemonUserId);
        harness.AdvanceBy(TimeSpan.FromSeconds(KitchenCabinetWled.OwnChangeGraceSeconds + 10));
        harness.SetPlaylist("off", userId: NetDaemonUserId);
        harness.SetPlaylist("on", userId: NetDaemonUserId);
        Assert.Equal(postsAtSunset, harness.Wled.PostedPayloads.Count);

        // Next cycle tick still fires because self-attributed off did not stop evening timers
        harness.AdvanceBy(TimeSpan.FromMinutes(KitchenCabinetWled.EffectCycleIntervalMinutes));
        Assert.Equal(postsAtSunset + 1, harness.Wled.PostedPayloads.Count);

        // A human turning playlist off stops rotation
        harness.SetPlaylist("off", userId: HumanUserId);
        var postsBeforeHoldCycle = harness.Wled.PostedPayloads.Count;
        harness.AdvanceBy(TimeSpan.FromMinutes(KitchenCabinetWled.EffectCycleIntervalMinutes));
        Assert.Equal(postsBeforeHoldCycle, harness.Wled.PostedPayloads.Count);
    }

    [Fact]
    public void ResolveAppliedFingerprint_HandlesStalePostResponseAndOptionalBrightness()
    {
        var fallback = new KitchenCabinetWled.WledStateFingerprint(
            IsOn: true, PresetId: 18, Brightness: 255, EffectId: null, PaletteId: null, Speed: null, Intensity: null, PrimaryColor: null);

        // Stale POST response returning previous native preset (ps=17) while applying ps=18
        var nativeEntry = new KitchenCabinetWled.ActivePresetEntry("Christmas Scan Dual", DevicePresetId: 18, ExpectedBrightness: 255);
        var stalePreviousPreset = new KitchenCabinetWled.WledStateFingerprint(
            IsOn: true, PresetId: 17, Brightness: 255, EffectId: 80, PaletteId: 4, Speed: 40, Intensity: 120, PrimaryColor: [255, 196, 130]);

        var resolved = KitchenCabinetWled.ResolveAppliedFingerprint(nativeEntry, fallback, stalePreviousPreset);
        Assert.Equal(18, resolved.PresetId);
        Assert.Equal(255, resolved.Brightness);

        // Stale POST response from night mode (ps=-1, bri=38) while applying preset with saved bri=180
        var dimEntry = new KitchenCabinetWled.ActivePresetEntry("Evening - Dim", DevicePresetId: 5, ExpectedBrightness: 180);
        var dimFallback = fallback with { PresetId = 5, Brightness = 180 };
        var staleNightState = new KitchenCabinetWled.WledStateFingerprint(
            IsOn: true, PresetId: -1, Brightness: 38, EffectId: 0, PaletteId: 0, Speed: 128, Intensity: 128, PrimaryColor: [255, 196, 130]);

        var resolvedDim = KitchenCabinetWled.ResolveAppliedFingerprint(dimEntry, dimFallback, staleNightState);
        Assert.Equal(5, resolvedDim.PresetId);
        Assert.Equal(180, resolvedDim.Brightness);

        // Native preset without saved "bri" preserves current brightness from stale response
        var noBriEntry = new KitchenCabinetWled.ActivePresetEntry("Christmas - No Bri", DevicePresetId: 18, ExpectedBrightness: null);
        var staleBri200 = stalePreviousPreset with { Brightness = 200 };
        var resolvedNoBri = KitchenCabinetWled.ResolveAppliedFingerprint(noBriEntry, fallback, staleBri200);
        Assert.Equal(18, resolvedNoBri.PresetId);
        Assert.Equal(200, resolvedNoBri.Brightness);

        // Synchronous response matching target preset ID uses response directly
        var syncedResponse = stalePreviousPreset with { PresetId = 18, Brightness = 255 };
        var resolvedSynced = KitchenCabinetWled.ResolveAppliedFingerprint(nativeEntry, fallback, syncedResponse);
        Assert.Equal(syncedResponse, resolvedSynced);

        // Null response keeps fallback
        var resolvedNull = KitchenCabinetWled.ResolveAppliedFingerprint(nativeEntry, fallback, null);
        Assert.Equal(fallback, resolvedNull);
    }

    [Fact]
    public void Watchdog_DoesNotAutoPause_WhenNativePresetPostReturnsPreviousPresetId()
    {
        var harness = new TestHarness(startTime: LocalTime(2026, 12, 15, 19, 0));
        harness.Wled.DeferNativePresetApply = true;
        harness.Wled.CurrentPresetId = 17;
        using var app = harness.CreateApp();

        // First watchdog poll after startup native preset apply must NOT auto-pause
        harness.AdvanceBy(TimeSpan.FromSeconds(KitchenCabinetWled.ManualEditPollSeconds));
        Assert.Empty(harness.PlaylistTurnOffCalls);
        Assert.Equal("on", harness.GetEntityState(PlaylistEntityId));

        // 12-minute cycle transitions to another native preset while WLED returns previous ps in POST response
        var firstPresetId = harness.Wled.PostedPayloads[0]["ps"]!.GetValue<int>();
        harness.AdvanceBy(TimeSpan.FromMinutes(KitchenCabinetWled.EffectCycleIntervalMinutes));
        Assert.Equal(2, harness.Wled.PostedPayloads.Count);
        var secondPresetId = harness.Wled.PostedPayloads[1]["ps"]!.GetValue<int>();
        Assert.NotEqual(firstPresetId, secondPresetId);

        // 30 seconds later, watchdog polls GET /json/state (which now has secondPresetId) -> must NOT auto-pause
        harness.AdvanceBy(TimeSpan.FromSeconds(KitchenCabinetWled.ManualEditPollSeconds));
        Assert.Empty(harness.PlaylistTurnOffCalls);
        Assert.Equal("on", harness.GetEntityState(PlaylistEntityId));

        // Genuine manual change afterward STILL auto-pauses
        harness.Wled.CurrentPresetId = 99;
        harness.AdvanceBy(TimeSpan.FromSeconds(KitchenCabinetWled.ManualEditPollSeconds));
        Assert.Equal(["turn_off"], harness.PlaylistTurnOffCalls);
        Assert.Equal("off", harness.GetEntityState(PlaylistEntityId));
    }

    [Fact]
    public void Watchdog_DoesNotAutoPause_WhenDeferredNativePresetChangesBrightness()
    {
        var harness = new TestHarness(startTime: LocalTime(2026, 12, 15, 19, 0));
        harness.Wled.DeferNativePresetApply = true;
        // Start from Night Mode-like state (ps=-1, bri=38) and configure presets with distinct brightnesses
        harness.Wled.CurrentPresetId = -1;
        harness.Wled.Brightness = 38;
        harness.Wled.SetPresetBrightness(10, 180);
        harness.Wled.SetPresetBrightness(11, 255);
        using var app = harness.CreateApp();

        // Watchdog poll after startup transition (bri=38 -> preset's saved bri) must NOT auto-pause
        harness.AdvanceBy(TimeSpan.FromSeconds(KitchenCabinetWled.ManualEditPollSeconds));
        Assert.Empty(harness.PlaylistTurnOffCalls);
        Assert.Equal("on", harness.GetEntityState(PlaylistEntityId));

        // Cycle to the other preset with a different saved brightness (180 <-> 255)
        harness.AdvanceBy(TimeSpan.FromMinutes(KitchenCabinetWled.EffectCycleIntervalMinutes));
        harness.AdvanceBy(TimeSpan.FromSeconds(KitchenCabinetWled.ManualEditPollSeconds));
        Assert.Empty(harness.PlaylistTurnOffCalls);
        Assert.Equal("on", harness.GetEntityState(PlaylistEntityId));

        // Genuine manual brightness edit STILL auto-pauses
        harness.Wled.Brightness = 100;
        harness.AdvanceBy(TimeSpan.FromSeconds(KitchenCabinetWled.ManualEditPollSeconds));
        Assert.Equal(["turn_off"], harness.PlaylistTurnOffCalls);
        Assert.Equal("off", harness.GetEntityState(PlaylistEntityId));
    }

    private sealed class TestHarness
    {
        private readonly FakeHaContext _ha = new();
        private readonly HistoricalScheduler _scheduler = new();
        private readonly FakeHomeAssistantIdentity _identity;

        public FakeWledServer Wled { get; } = new();
        public List<string> PlaylistTurnOffCalls { get; } = [];
        public List<string> PlaylistTurnOnCalls { get; } = [];

        public TestHarness(
            DateTimeOffset? startTime = null,
            string nightModeState = "off",
            string playlistState = "on",
            string presetSelectState = "unknown",
            string? currentUserId = NetDaemonUserId,
            string? serviceCallEchoUserId = NetDaemonUserId,
            bool deferPlaylistServiceEcho = false)
        {
            _identity = new FakeHomeAssistantIdentity(currentUserId);
            Coordinates.Local = new Coordinates(41.8781, -87.6298, 180);
            _scheduler.AdvanceTo(startTime ?? LocalTime(2026, 12, 15, 19, 0));

            _ha.OnServiceCall = (domain, service, target, _) =>
            {
                var entityIds = target?.EntityIds ?? [];
                if (domain == "input_boolean" && entityIds.Contains(PlaylistEntityId))
                {
                    if (service == "turn_off")
                    {
                        PlaylistTurnOffCalls.Add(service);
                        if (!deferPlaylistServiceEcho)
                        {
                            _ha.SetState(PlaylistEntityId, "off", userId: serviceCallEchoUserId);
                        }
                    }
                    else if (service == "turn_on")
                    {
                        PlaylistTurnOnCalls.Add(service);
                        if (!deferPlaylistServiceEcho)
                        {
                            _ha.SetState(PlaylistEntityId, "on", userId: serviceCallEchoUserId);
                        }
                    }
                }
            };

            _ha.SetState(NightModeEntityId, nightModeState);
            _ha.SetState(PlaylistEntityId, playlistState);
            _ha.SetState(NextPresetEntityId, "2026-12-15T18:00:00+00:00");
            _ha.SetState(PresetSelectEntityId, presetSelectState);
        }

        public KitchenCabinetWled CreateApp()
        {
            var entities = new Entities(_ha);
            var nightMode = new NightMode(NullLogger<NightMode>.Instance, entities);
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Wled:KitchenCabinetsIp"] = "192.168.1.94"
                })
                .Build();

            return new KitchenCabinetWled(
                NullLogger<KitchenCabinetWled>.Instance,
                _scheduler,
                entities,
                nightMode,
                new FakeHttpClientFactory(Wled),
                config,
                new HolidayCalendar(),
                _identity);
        }

        public void SetCurrentUserId(string? userId) => _identity.CurrentUserId = userId;

        public void AdvanceBy(TimeSpan delta) => _scheduler.AdvanceBy(delta);

        public void AdvanceTo(DateTimeOffset time) => _scheduler.AdvanceTo(time);

        public string? GetEntityState(string entityId) => _ha.GetState(entityId)?.State;

        public void SetPlaylist(string state, string? userId = null) =>
            _ha.SetState(PlaylistEntityId, state, userId: userId);

        public void SetPresetSelect(string state, string? userId = null) =>
            _ha.SetState(PresetSelectEntityId, state, userId: userId);

        public void PressNextPreset() =>
            _ha.SetState(NextPresetEntityId, _scheduler.Now.ToString("O"), userId: HumanUserId);
    }

    private sealed class FakeHomeAssistantIdentity(string? currentUserId) : IHomeAssistantIdentity
    {
        public string? CurrentUserId { get; set; } = currentUserId;
        public string? CurrentUserName { get; set; } = "NetDaemon";

        public bool IsSelf(Context? context) => IsSelf(context?.UserId);

        public bool IsSelf(string? userId) =>
            !string.IsNullOrEmpty(CurrentUserId)
            && !string.IsNullOrEmpty(userId)
            && string.Equals(CurrentUserId, userId, StringComparison.Ordinal);
    }

    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class FakeWledServer : HttpMessageHandler
    {
        private readonly Dictionary<int, string> _presets = new()
        {
            [1] = "Evening - Warm Hearth",
            [2] = "Evening - Amber Candlelight",
            [10] = "Christmas - Vintage C9",
            [11] = "Christmas - Crimson Candle"
        };

        private readonly Dictionary<int, int?> _presetBrightness = new()
        {
            [1] = KitchenCabinetWled.FullBrightness,
            [2] = KitchenCabinetWled.FullBrightness,
            [10] = KitchenCabinetWled.FullBrightness,
            [11] = KitchenCabinetWled.FullBrightness
        };

        public List<JsonObject> PostedPayloads { get; } = [];
        public bool IsOn { get; set; } = true;
        public int CurrentPresetId { get; set; } = -1;
        public int Brightness { get; set; } = KitchenCabinetWled.FullBrightness;
        public bool SimulateNextGetError { get; set; }
        public bool DeferNativePresetApply { get; set; }

        public void AddPreset(int id, string name, int? brightness = KitchenCabinetWled.FullBrightness)
        {
            _presets[id] = name;
            _presetBrightness[id] = brightness;
        }

        public void SetPresetBrightness(int id, int? brightness) => _presetBrightness[id] = brightness;

        public string? GetPresetName(int id) => _presets.GetValueOrDefault(id);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "/";

            if (request.Method == HttpMethod.Get)
            {
                if (SimulateNextGetError)
                {
                    SimulateNextGetError = false;
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                }

                if (path == "/presets.json")
                {
                    return JsonResponse(BuildPresetsJson());
                }

                if (path == "/json/state")
                {
                    return JsonResponse(BuildStateJson());
                }
            }
            else if (request.Method == HttpMethod.Post && path == "/json/state")
            {
                var body = request.Content is null
                    ? "{}"
                    : await request.Content.ReadAsStringAsync(cancellationToken);
                var payload = JsonNode.Parse(body)!.AsObject();
                PostedPayloads.Add(payload);

                if (payload["on"] is JsonValue onVal && onVal.TryGetValue<bool>(out var on))
                {
                    IsOn = on;
                }

                if (payload["bri"] is JsonValue briVal && briVal.TryGetValue<int>(out var bri))
                {
                    Brightness = bri;
                }

                if (payload["ps"] is JsonValue psVal && psVal.TryGetValue<int>(out var ps))
                {
                    var responseBeforeDeferredApply = DeferNativePresetApply ? BuildStateJson() : null;
                    CurrentPresetId = ps;
                    if (_presetBrightness.TryGetValue(ps, out var presetBri))
                    {
                        if (presetBri is int briValue)
                        {
                            Brightness = briValue;
                        }
                    }
                    else
                    {
                        Brightness = KitchenCabinetWled.FullBrightness;
                    }

                    return JsonResponse(responseBeforeDeferredApply ?? BuildStateJson());
                }
                else if (payload["seg"] is not null)
                {
                    CurrentPresetId = -1;
                }

                return JsonResponse(BuildStateJson());
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private JsonObject BuildPresetsJson()
        {
            var obj = new JsonObject
            {
                ["0"] = new JsonObject()
            };

            foreach (var (id, name) in _presets.OrderBy(kvp => kvp.Key))
            {
                var presetNode = new JsonObject
                {
                    ["n"] = name,
                    ["on"] = true,
                    ["seg"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["id"] = 0,
                            ["fx"] = 80,
                            ["pal"] = 4,
                            ["sx"] = 40,
                            ["ix"] = 120
                        }
                    }
                };

                var bri = _presetBrightness.TryGetValue(id, out var configuredBri)
                    ? configuredBri
                    : KitchenCabinetWled.FullBrightness;
                if (bri is int briVal)
                {
                    presetNode["bri"] = briVal;
                }

                obj[id.ToString()] = presetNode;
            }

            return obj;
        }

        private JsonObject BuildStateJson() =>
            new()
            {
                ["on"] = IsOn,
                ["bri"] = Brightness,
                ["ps"] = CurrentPresetId,
                ["seg"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["id"] = 0,
                        ["fx"] = 80,
                        ["pal"] = 4,
                        ["sx"] = 40,
                        ["ix"] = 120,
                        ["col"] = new JsonArray
                        {
                            new JsonArray { 255, 196, 130 }
                        }
                    }
                }
            };

        private static HttpResponseMessage JsonResponse(JsonObject json) =>
            new(HttpStatusCode.OK)
            {
                Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json")
            };
    }

    private sealed class FakeHaContext : IHaContext
    {
        private readonly Dictionary<string, EntityState> _states = new();
        private readonly Subject<StateChange> _stateChanges = new();
        private readonly Subject<Event> _events = new();

        public Action<string, string, ServiceTarget?, object?>? OnServiceCall { get; set; }

        public IObservable<Event> Events => _events;

        public IObservable<StateChange> StateAllChanges() => _stateChanges;

        public EntityState? GetState(string entityId) => _states.GetValueOrDefault(entityId);

        public IReadOnlyList<Entity> GetAllEntities() =>
            _states.Keys.Select(id => new Entity(this, id)).ToList();

        public void CallService(string domain, string service, ServiceTarget? target = null, object? data = null) =>
            OnServiceCall?.Invoke(domain, service, target, data);

        public Task<JsonElement?> CallServiceWithResponseAsync(string domain, string service, ServiceTarget? target = null, object? data = null)
        {
            OnServiceCall?.Invoke(domain, service, target, data);
            return Task.FromResult<JsonElement?>(null);
        }

        public Area? GetAreaFromEntityId(string entityId) => null;

        public Entity Entity(string entityId) => new(this, entityId);

        public EntityRegistration? GetEntityRegistration(string entityId) => null;

        public void SendEvent(string eventType, object? data = null) { }

        public void SetState(string entityId, string state, object? attributes = null, string? userId = null)
        {
            var oldState = _states.GetValueOrDefault(entityId);
            JsonElement? attrElement = attributes is null
                ? null
                : JsonSerializer.SerializeToElement(attributes);

            var newState = new EntityState
            {
                EntityId = entityId,
                State = state,
                AttributesJson = attrElement,
                Context = userId is null ? null : new Context { UserId = userId }
            };

            _states[entityId] = newState;
            _stateChanges.OnNext(new StateChange(new Entity(this, entityId), oldState, newState));
        }
    }
}
