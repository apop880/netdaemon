using System.Reactive.Concurrency;
using System.Reactive.Subjects;
using System.Text.Json;
using HomeAssistantApps;
using HomeAssistantApps.modules;
using HomeAssistantGenerated;
using Microsoft.Extensions.Logging.Abstractions;
using NetDaemon.HassModel;
using NetDaemon.HassModel.Entities;
using Occurify.Astro;

namespace netdaemon.Tests;

public class ChristmasIndoorTests
{
    private const string TreeEntityId = "light.christmas_tree";
    private const string TopperEntityId = "switch.tree_topper";
    private const string PlaylistEntityId = "input_boolean.christmas_tree_playlist";
    private const string ModeEntityId = "select.twinkly_49bf39_mode";
    private const string OverCabinetEntityId = "light.over_cabinet_christmas_lights";
    private const string NetDaemonUserId = "netdaemon-resolved-user";
    private const string HumanUserId = "human-user-id";

    private static DateTimeOffset LocalTime(int year, int month, int day, int hour, int minute = 0)
    {
        var local = new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Local);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    [Fact]
    public void TurningTreeOnAndOff_WithEffectChanges_SyncsTopperAndKeepsPlaylistEnabled()
    {
        var harness = new TestHarness(
            treeState: "off",
            treeEffect: null,
            effectList: ["Sparkle", "CandyCane"],
            playlistState: "on");
        using var app = harness.CreateApp();

        // Turning tree on also populates Effect (null -> "Sparkle")
        harness.SetTree(state: "on", effect: "Sparkle", effectList: ["Sparkle", "CandyCane"], userId: HumanUserId);
        Assert.Equal(["turn_on"], harness.TopperCalls);
        Assert.Empty(harness.PlaylistTurnOffCalls);

        // Turning tree off clears Effect ("Sparkle" -> null)
        harness.SetTree(state: "off", effect: null, effectList: ["Sparkle", "CandyCane"], userId: HumanUserId);
        Assert.Equal(["turn_on", "turn_off"], harness.TopperCalls);
        Assert.Empty(harness.PlaylistTurnOffCalls);
    }

    [Fact]
    public void TreeUnavailable_DoesNotTurnOffTopperOrWipeEffects()
    {
        var harness = new TestHarness(
            treeState: "on",
            treeEffect: "Sparkle",
            effectList: ["Sparkle", "CandyCane"],
            playlistState: "on");
        using var app = harness.CreateApp();

        // Momentary Wi-Fi disconnect clears attributes
        harness.SetTree(state: "unavailable", effect: null, effectList: null, userId: null);
        Assert.Empty(harness.TopperCalls);
        Assert.Empty(harness.PlaylistTurnOffCalls);

        // Comes back on with same effect list -> topper turns on and rotation still works
        harness.SetTree(state: "on", effect: "Sparkle", effectList: ["Sparkle", "CandyCane"], userId: null);
        Assert.Equal(["turn_on"], harness.TopperCalls);

        harness.AdvanceBy(ChristmasIndoor.RotationInterval);
        Assert.Single(harness.TreeTurnOnEffects);
        Assert.Equal("CandyCane", harness.TreeTurnOnEffects[0]);
    }

    [Fact]
    public void Rotation_CyclesEvery10MinutesAndSkipsCurrentEffect()
    {
        var harness = new TestHarness(
            treeState: "on",
            treeEffect: "Sparkle",
            effectList: ["Sparkle", "CandyCane"],
            playlistState: "on");
        using var app = harness.CreateApp();

        // Does not fire immediately on startup
        Assert.Empty(harness.TreeTurnOnEffects);

        harness.AdvanceBy(TimeSpan.FromMinutes(9) + TimeSpan.FromSeconds(59));
        Assert.Empty(harness.TreeTurnOnEffects);

        // Fires at 10m and must not re-select "Sparkle"
        harness.AdvanceBy(TimeSpan.FromSeconds(1));
        Assert.Equal(["CandyCane"], harness.TreeTurnOnEffects);

        // Simulate HA applying the requested effect with NetDaemon's resolved user ID
        harness.SetTree(state: "on", effect: "CandyCane", effectList: ["Sparkle", "CandyCane"], userId: NetDaemonUserId);
        Assert.Empty(harness.PlaylistTurnOffCalls);

        // Next 10m rotates to "Sparkle"
        harness.AdvanceBy(ChristmasIndoor.RotationInterval);
        Assert.Equal(["CandyCane", "Sparkle"], harness.TreeTurnOnEffects);
    }

    [Fact]
    public void Rotation_DoesNothingWhenTreeOrPlaylistIsOff()
    {
        var harness = new TestHarness(
            treeState: "off",
            treeEffect: null,
            effectList: ["Sparkle", "CandyCane"],
            playlistState: "on");
        using var app = harness.CreateApp();

        harness.AdvanceBy(ChristmasIndoor.RotationInterval);
        Assert.Empty(harness.TreeTurnOnEffects);

        harness.SetTree(state: "on", effect: "Sparkle", effectList: ["Sparkle", "CandyCane"], userId: HumanUserId);
        harness.SetPlaylist("off");

        harness.AdvanceBy(ChristmasIndoor.RotationInterval);
        Assert.Empty(harness.TreeTurnOnEffects);
    }

    [Fact]
    public void ManualEffectChangeWhileOn_TurnsOffPlaylist()
    {
        var harness = new TestHarness(
            treeState: "on",
            treeEffect: "Sparkle",
            effectList: ["Sparkle", "CandyCane", "Snow"],
            playlistState: "on");
        using var app = harness.CreateApp();

        // User picks a different effect in HA UI
        harness.SetTree(state: "on", effect: "Snow", effectList: ["Sparkle", "CandyCane", "Snow"], userId: HumanUserId);
        Assert.Single(harness.PlaylistTurnOffCalls);
    }

    [Fact]
    public void PolledEchoOfOwnRotationWithNullUserId_DoesNotTurnOffPlaylist()
    {
        var harness = new TestHarness(
            treeState: "on",
            treeEffect: "Sparkle",
            effectList: ["Sparkle", "CandyCane", "Snow"],
            playlistState: "on");
        using var app = harness.CreateApp();

        harness.AdvanceBy(ChristmasIndoor.RotationInterval);
        var requested = Assert.Single(harness.TreeTurnOnEffects);
        var otherUnrequested = new[] { "CandyCane", "Snow" }.First(e => e != requested);

        // Coordinator poll updates effect 15s later with null UserId
        harness.AdvanceBy(TimeSpan.FromSeconds(15));
        harness.SetTree(state: "on", effect: requested, effectList: ["Sparkle", "CandyCane", "Snow"], userId: null);
        Assert.Empty(harness.PlaylistTurnOffCalls);

        // External change (e.g., Twinkly mobile app) to a different effect still turns off playlist
        harness.SetTree(state: "on", effect: otherUnrequested, effectList: ["Sparkle", "CandyCane", "Snow"], userId: null);
        Assert.Single(harness.PlaylistTurnOffCalls);
    }

    [Fact]
    public void OwnRotationEcho_WithMismatchedUserId_DoesNotTurnOffPlaylist()
    {
        var harness = new TestHarness(
            treeState: "on",
            treeEffect: "Sparkle",
            effectList: ["Sparkle", "CandyCane"],
            playlistState: "on");
        using var app = harness.CreateApp();

        harness.AdvanceBy(ChristmasIndoor.RotationInterval);
        Assert.Equal(["CandyCane"], harness.TreeTurnOnEffects);

        // State echo emits a non-null UserId different from resolved NetDaemon identity
        harness.AdvanceBy(TimeSpan.FromSeconds(1));
        harness.SetTree(state: "on", effect: "CandyCane", effectList: ["Sparkle", "CandyCane"], userId: "supervisor-addon-user");
        Assert.Empty(harness.PlaylistTurnOffCalls);

        // A human reverting back to the previous effect via HA UI still turns off playlist
        harness.SetTree(state: "on", effect: "Sparkle", effectList: ["Sparkle", "CandyCane"], userId: HumanUserId);
        Assert.Single(harness.PlaylistTurnOffCalls);
    }

    [Fact]
    public void StaleCoordinatorPollBounceBack_RightAfterRotation_DoesNotTurnOffPlaylist()
    {
        var harness = new TestHarness(
            treeState: "on",
            treeEffect: "Sparkle",
            effectList: ["Sparkle", "CandyCane"],
            playlistState: "on");
        using var app = harness.CreateApp();

        harness.AdvanceBy(ChristmasIndoor.RotationInterval);
        Assert.Equal(["CandyCane"], harness.TreeTurnOnEffects);

        // Optimistic HA state update applies CandyCane
        harness.SetTree(state: "on", effect: "CandyCane", effectList: ["Sparkle", "CandyCane"], userId: NetDaemonUserId);

        // In-flight Twinkly poll finishes 2s later with stale previous effect ("Sparkle") and null UserId
        harness.AdvanceBy(TimeSpan.FromSeconds(2));
        harness.SetTree(state: "on", effect: "Sparkle", effectList: ["Sparkle", "CandyCane"], userId: null);

        // Next poll settles on CandyCane
        harness.AdvanceBy(TimeSpan.FromSeconds(30));
        harness.SetTree(state: "on", effect: "CandyCane", effectList: ["Sparkle", "CandyCane"], userId: null);

        Assert.Empty(harness.PlaylistTurnOffCalls);
    }

    [Fact]
    public void ManualModeChangeFromMovieToColorOrPlaylist_TurnsOffPlaylist()
    {
        var harness = new TestHarness(
            treeState: "on",
            treeEffect: "Sparkle",
            effectList: ["Sparkle", "CandyCane"],
            playlistState: "on",
            modeState: "movie");
        using var app = harness.CreateApp();

        // Switching to "off" or "unavailable" does NOT disable playlist
        harness.SetMode("off", userId: HumanUserId);
        Assert.Empty(harness.PlaylistTurnOffCalls);

        harness.SetMode("movie", userId: HumanUserId);
        harness.SetMode("unavailable", userId: null);
        Assert.Empty(harness.PlaylistTurnOffCalls);

        // Switching from "movie" to "color" while on disables playlist
        harness.SetMode("movie", userId: null);
        harness.SetMode("color", userId: HumanUserId);
        Assert.Single(harness.PlaylistTurnOffCalls);
    }

    [Fact]
    public void OwnModeChange_MatchingHomeAssistantIdentity_DoesNotTurnOffPlaylist()
    {
        var harness = new TestHarness(
            treeState: "on",
            treeEffect: "Sparkle",
            effectList: ["Sparkle", "CandyCane"],
            playlistState: "on",
            modeState: "movie");
        using var app = harness.CreateApp();

        harness.SetMode("color", userId: NetDaemonUserId);
        Assert.Empty(harness.PlaylistTurnOffCalls);
    }

    [Fact]
    public void UnresolvedIdentity_SkipsModeOverride_StillProtectsRecentRotationAndCatchesManualEffect()
    {
        var harness = new TestHarness(
            treeState: "on",
            treeEffect: "Sparkle",
            effectList: ["Sparkle", "CandyCane", "Snow"],
            playlistState: "on",
            modeState: "movie",
            currentUserId: null);
        using var app = harness.CreateApp();

        // Mode change is ignored while NetDaemon identity is unresolved
        harness.SetMode("color", userId: HumanUserId);
        Assert.Empty(harness.PlaylistTurnOffCalls);

        // Recent rotation echo still protected even before identity resolves
        harness.AdvanceBy(ChristmasIndoor.RotationInterval);
        var requested = Assert.Single(harness.TreeTurnOnEffects);
        var otherUnrequested = new[] { "CandyCane", "Snow" }.First(e => e != requested);

        harness.SetTree(state: "on", effect: requested, effectList: ["Sparkle", "CandyCane", "Snow"], userId: NetDaemonUserId);
        Assert.Empty(harness.PlaylistTurnOffCalls);

        // Unrequested manual effect change still turns off playlist
        harness.SetTree(state: "on", effect: otherUnrequested, effectList: ["Sparkle", "CandyCane", "Snow"], userId: HumanUserId);
        Assert.Single(harness.PlaylistTurnOffCalls);
    }

    [Fact]
    public void IdentityUpdatedAfterReconnect_UsesLatestResolvedUserId()
    {
        const string initialUserId = "initial-netdaemon-user";
        const string reconnectedUserId = "reconnected-netdaemon-user";

        var harness = new TestHarness(
            treeState: "on",
            treeEffect: "Sparkle",
            effectList: ["Sparkle", "CandyCane", "Snow"],
            playlistState: "on",
            modeState: "movie",
            currentUserId: initialUserId);
        using var app = harness.CreateApp();

        // Simulate HomeAssistantIdentity refreshing on HA reconnect
        harness.SetCurrentUserId(reconnectedUserId);

        // Effect and mode changes from the new NetDaemon user ID are recognized as self
        harness.SetTree(state: "on", effect: "CandyCane", effectList: ["Sparkle", "CandyCane", "Snow"], userId: reconnectedUserId);
        harness.SetMode("color", userId: reconnectedUserId);
        Assert.Empty(harness.PlaylistTurnOffCalls);

        // Mode change from the stale old user ID is no longer treated as self
        harness.SetMode("movie", userId: reconnectedUserId);
        harness.SetMode("playlist", userId: initialUserId);
        Assert.Single(harness.PlaylistTurnOffCalls);
    }

    [Fact]
    public void EffectListUpdatedDynamically_PopulatesAndRotatesNewEffects()
    {
        var harness = new TestHarness(
            treeState: "on",
            treeEffect: null,
            effectList: null,
            playlistState: "on");
        using var app = harness.CreateApp();

        harness.SetTree(state: "on", effect: "Aurora", effectList: ["off", "Aurora", "Twinkle"], userId: null);
        harness.AdvanceBy(ChristmasIndoor.RotationInterval);

        Assert.Equal(["Twinkle"], harness.TreeTurnOnEffects);
    }

    [Fact]
    public void Rotation_ExcludesOffEffectFromInitialAndUpdatedLists()
    {
        var harness = new TestHarness(
            treeState: "on",
            treeEffect: "Sparkle",
            effectList: ["off", "Off", "Sparkle", "CandyCane"],
            playlistState: "on");
        using var app = harness.CreateApp();

        // Cycle several times; "off" / "Off" must never be selected
        for (var i = 0; i < 6; i++)
        {
            harness.AdvanceBy(ChristmasIndoor.RotationInterval);
            var selected = harness.TreeTurnOnEffects[^1];
            Assert.False(string.Equals(selected, "off", StringComparison.OrdinalIgnoreCase));
            harness.SetTree(state: "on", effect: selected, effectList: ["off", "Off", "Sparkle", "CandyCane"], userId: NetDaemonUserId);
        }

        Assert.Equal(["CandyCane", "Sparkle", "CandyCane", "Sparkle", "CandyCane", "Sparkle"], harness.TreeTurnOnEffects);
        Assert.Empty(harness.PlaylistTurnOffCalls);
    }

    [Fact]
    public void Rotation_DoesNothingWhenEffectListOnlyContainsOff()
    {
        var harness = new TestHarness(
            treeState: "on",
            treeEffect: "off",
            effectList: ["off"],
            playlistState: "on");
        using var app = harness.CreateApp();

        harness.AdvanceBy(ChristmasIndoor.RotationInterval);
        Assert.Empty(harness.TreeTurnOnEffects);
    }

    [Fact]
    public void OverCabinetLights_TurnsOnAtSunsetAndOffAt11Pm_WhenPlugAndTwinklyAvailable()
    {
        var startTime = LocalTime(2026, 12, 5, 14, 0);
        var harness = new TestHarness(
            startTime: startTime,
            treeState: "off",
            overCabinetState: "off");
        using var app = harness.CreateApp();

        Assert.Empty(harness.OverCabinetCalls);

        var sunsetUtc = AstroInstants.LocalSunsets.GetNextUtcInstant(startTime.UtcDateTime)!.Value;
        var sunset = new DateTimeOffset(sunsetUtc, TimeSpan.Zero);

        // 1 second before sunset -> still off
        harness.AdvanceTo(sunset.AddSeconds(-1));
        Assert.Empty(harness.OverCabinetCalls);

        // Sunset -> turns on
        harness.AdvanceTo(sunset);
        Assert.Equal(["turn_on"], harness.OverCabinetCalls);

        // 10:59 PM -> still on
        harness.AdvanceTo(LocalTime(2026, 12, 5, 22, 59));
        Assert.Equal(["turn_on"], harness.OverCabinetCalls);

        // 11:00 PM -> turns off
        harness.AdvanceTo(LocalTime(2026, 12, 5, 23, 0));
        Assert.Equal(["turn_on", "turn_off"], harness.OverCabinetCalls);
    }

    [Fact]
    public void OverCabinetLights_SkipsEveningSchedule_WhenTwinklyDeactivated()
    {
        var startTime = LocalTime(2026, 7, 10, 16, 30);
        var harness = new TestHarness(
            startTime: startTime,
            treeState: null, // Twinkly integration disabled in HA
            overCabinetState: "off");
        using var app = harness.CreateApp();

        var sunsetUtc = AstroInstants.LocalSunsets.GetNextUtcInstant(startTime.UtcDateTime)!.Value;
        harness.AdvanceTo(new DateTimeOffset(sunsetUtc, TimeSpan.Zero));
        Assert.Empty(harness.OverCabinetCalls);

        // Even if the smart plug is repurposed and manually turned on off-season, 11 PM leaves it alone
        harness.SetOverCabinet("on");
        harness.AdvanceTo(LocalTime(2026, 7, 10, 23, 0));
        Assert.Empty(harness.OverCabinetCalls);
    }

    [Fact]
    public void OverCabinetLights_SkipsEveningSchedule_WhenPlugIsUnavailable()
    {
        var startTime = LocalTime(2026, 12, 5, 14, 0);
        var harness = new TestHarness(
            startTime: startTime,
            treeState: "off",
            overCabinetState: "unavailable");
        using var app = harness.CreateApp();

        var sunsetUtc = AstroInstants.LocalSunsets.GetNextUtcInstant(startTime.UtcDateTime)!.Value;
        harness.AdvanceTo(new DateTimeOffset(sunsetUtc, TimeSpan.Zero));
        harness.AdvanceTo(LocalTime(2026, 12, 5, 23, 0));
        Assert.Empty(harness.OverCabinetCalls);
    }

    [Fact]
    public void OverCabinetLights_StillTurnsOffAt11Pm_IfTwinklyBrieflyUnavailable()
    {
        var startTime = LocalTime(2026, 12, 5, 14, 0);
        var harness = new TestHarness(
            startTime: startTime,
            treeState: "off",
            overCabinetState: "off");
        using var app = harness.CreateApp();

        var sunsetUtc = AstroInstants.LocalSunsets.GetNextUtcInstant(startTime.UtcDateTime)!.Value;
        harness.AdvanceTo(new DateTimeOffset(sunsetUtc, TimeSpan.Zero));
        Assert.Equal(["turn_on"], harness.OverCabinetCalls);

        // Twinkly drops Wi-Fi before 11 PM
        harness.SetTree(state: "unavailable", effect: null, effectList: null, userId: null);

        // 11 PM still turns off the lights that this automation turned on
        harness.AdvanceTo(LocalTime(2026, 12, 5, 23, 0));
        Assert.Equal(["turn_on", "turn_off"], harness.OverCabinetCalls);
    }

    [Fact]
    public void OverCabinetLights_TurnsOnAtStartupOrWhenPluggedInMidEvening()
    {
        // Starting inside sunset-11 PM window with season active turns on immediately
        var startupHarness = new TestHarness(
            startTime: LocalTime(2026, 12, 5, 18, 30),
            treeState: "off",
            overCabinetState: "off");
        using (var app = startupHarness.CreateApp())
        {
            Assert.Equal(["turn_on"], startupHarness.OverCabinetCalls);
        }

        // Plugging in mid-evening (unavailable -> off) while Twinkly is active turns on immediately
        var plugInHarness = new TestHarness(
            startTime: LocalTime(2026, 12, 5, 19, 0),
            treeState: "on",
            overCabinetState: "unavailable");
        using (var app = plugInHarness.CreateApp())
        {
            Assert.Empty(plugInHarness.OverCabinetCalls);
            plugInHarness.SetOverCabinet("off");
            Assert.Equal(["turn_on"], plugInHarness.OverCabinetCalls);
        }
    }

    private sealed class TestHarness
    {
        private readonly FakeHaContext _ha = new();
        private readonly HistoricalScheduler _scheduler = new();
        private readonly FakeHomeAssistantIdentity _identity;

        public List<string> TopperCalls { get; } = [];
        public List<string> PlaylistTurnOffCalls { get; } = [];
        public List<string> TreeTurnOnEffects { get; } = [];
        public List<string> OverCabinetCalls { get; } = [];

        public TestHarness(
            DateTimeOffset? startTime = null,
            string? treeState = "off",
            string? treeEffect = null,
            string[]? effectList = null,
            string playlistState = "on",
            string modeState = "movie",
            string overCabinetState = "unavailable",
            string? currentUserId = NetDaemonUserId)
        {
            _identity = new FakeHomeAssistantIdentity(currentUserId);
            _scheduler.AdvanceTo(startTime ?? LocalTime(2026, 12, 1, 14, 0));

            _ha.OnServiceCall = (domain, service, target, data) =>
            {
                var entityIds = target?.EntityIds ?? [];

                if (domain == "switch" && entityIds.Contains(TopperEntityId))
                {
                    TopperCalls.Add(service);
                }
                else if (domain == "input_boolean" && service == "turn_off" && entityIds.Contains(PlaylistEntityId))
                {
                    PlaylistTurnOffCalls.Add(service);
                    _ha.SetState(PlaylistEntityId, "off");
                }
                else if (domain == "light" && service == "turn_on" && entityIds.Contains(TreeEntityId) && data is LightTurnOnParameters lightParams)
                {
                    if (lightParams.Effect is string effect)
                    {
                        TreeTurnOnEffects.Add(effect);
                    }
                }
                else if (domain == "light" && entityIds.Contains(OverCabinetEntityId))
                {
                    OverCabinetCalls.Add(service);
                    if (service == "turn_on")
                        _ha.SetState(OverCabinetEntityId, "on");
                    else if (service == "turn_off")
                        _ha.SetState(OverCabinetEntityId, "off");
                }
            };

            _ha.SetState(TopperEntityId, treeState == "on" ? "on" : "off");
            _ha.SetState(PlaylistEntityId, playlistState);
            _ha.SetState(ModeEntityId, modeState);
            _ha.SetState(OverCabinetEntityId, overCabinetState);

            if (treeState is not null)
            {
                _ha.SetState(TreeEntityId, treeState, BuildTreeAttributes(treeEffect, effectList));
            }
        }

        public ChristmasIndoor CreateApp()
        {
            var entities = new Entities(_ha);
            return new ChristmasIndoor(NullLogger<ChristmasIndoor>.Instance, entities, _scheduler, _identity);
        }

        public void SetCurrentUserId(string? userId) => _identity.CurrentUserId = userId;

        public void AdvanceBy(TimeSpan delta) => _scheduler.AdvanceBy(delta);

        public void AdvanceTo(DateTimeOffset time) => _scheduler.AdvanceTo(time);

        public void SetTree(string state, string? effect, string[]? effectList, string? userId) =>
            _ha.SetState(TreeEntityId, state, BuildTreeAttributes(effect, effectList), userId);

        public void SetPlaylist(string state) =>
            _ha.SetState(PlaylistEntityId, state);

        public void SetMode(string state, string? userId) =>
            _ha.SetState(ModeEntityId, state, null, userId);

        public void SetOverCabinet(string state) =>
            _ha.SetState(OverCabinetEntityId, state);

        private static object? BuildTreeAttributes(string? effect, string[]? effectList)
        {
            if (effect is null && effectList is null)
                return null;

            return new
            {
                effect,
                effect_list = effectList
            };
        }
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
