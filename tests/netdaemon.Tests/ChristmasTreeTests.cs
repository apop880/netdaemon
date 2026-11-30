using System.Reactive.Concurrency;
using System.Reactive.Subjects;
using System.Text.Json;
using HomeAssistantApps;
using HomeAssistantGenerated;
using Microsoft.Extensions.Logging.Abstractions;
using NetDaemon.HassModel;
using NetDaemon.HassModel.Entities;

namespace netdaemon.Tests;

public class ChristmasTreeTests
{
    private const string TreeEntityId = "light.christmas_tree";
    private const string TopperEntityId = "switch.tree_topper";
    private const string PlaylistEntityId = "input_boolean.christmas_tree_playlist";
    private const string ModeEntityId = "select.twinkly_49bf39_mode";
    private const string TokenUserId = "netdaemon-token-user";
    private const string HumanUserId = "human-user-id";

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

        harness.AdvanceBy(ChristmasTree.RotationInterval);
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

        // Simulate HA applying the requested effect with NetDaemon's token user ID
        harness.SetTree(state: "on", effect: "CandyCane", effectList: ["Sparkle", "CandyCane"], userId: TokenUserId);
        Assert.Empty(harness.PlaylistTurnOffCalls);

        // Next 10m rotates to "Sparkle"
        harness.AdvanceBy(ChristmasTree.RotationInterval);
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

        harness.AdvanceBy(ChristmasTree.RotationInterval);
        Assert.Empty(harness.TreeTurnOnEffects);

        harness.SetTree(state: "on", effect: "Sparkle", effectList: ["Sparkle", "CandyCane"], userId: HumanUserId);
        harness.SetPlaylist("off");

        harness.AdvanceBy(ChristmasTree.RotationInterval);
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
            effectList: ["Sparkle", "CandyCane"],
            playlistState: "on");
        using var app = harness.CreateApp();

        harness.AdvanceBy(ChristmasTree.RotationInterval);
        Assert.Equal(["CandyCane"], harness.TreeTurnOnEffects);

        // Coordinator poll updates effect 15s later with null UserId
        harness.AdvanceBy(TimeSpan.FromSeconds(15));
        harness.SetTree(state: "on", effect: "CandyCane", effectList: ["Sparkle", "CandyCane"], userId: null);
        Assert.Empty(harness.PlaylistTurnOffCalls);

        // External change (e.g., Twinkly mobile app) to a different effect still turns off playlist
        harness.SetTree(state: "on", effect: "Sparkle", effectList: ["Sparkle", "CandyCane"], userId: null);
        Assert.Single(harness.PlaylistTurnOffCalls);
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
    public void EffectListUpdatedDynamically_PopulatesAndRotatesNewEffects()
    {
        var harness = new TestHarness(
            treeState: "on",
            treeEffect: null,
            effectList: null,
            playlistState: "on");
        using var app = harness.CreateApp();

        harness.SetTree(state: "on", effect: "Aurora", effectList: ["Aurora", "Twinkle"], userId: null);
        harness.AdvanceBy(ChristmasTree.RotationInterval);

        Assert.Equal(["Twinkle"], harness.TreeTurnOnEffects);
    }

    private sealed class TestHarness
    {
        private readonly FakeHaContext _ha = new();
        private readonly HistoricalScheduler _scheduler = new();

        public List<string> TopperCalls { get; } = [];
        public List<string> PlaylistTurnOffCalls { get; } = [];
        public List<string> TreeTurnOnEffects { get; } = [];

        public TestHarness(
            string treeState = "off",
            string? treeEffect = null,
            string[]? effectList = null,
            string playlistState = "on",
            string modeState = "movie")
        {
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
            };

            _ha.SetState(TopperEntityId, treeState == "on" ? "on" : "off");
            _ha.SetState(PlaylistEntityId, playlistState);
            _ha.SetState(ModeEntityId, modeState);
            _ha.SetState(TreeEntityId, treeState, BuildTreeAttributes(treeEffect, effectList));
        }

        public ChristmasTree CreateApp()
        {
            var entities = new Entities(_ha);
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["HomeAssistant:TokenUserId"] = TokenUserId
                })
                .Build();

            return new ChristmasTree(NullLogger<ChristmasTree>.Instance, entities, _scheduler, config);
        }

        public void AdvanceBy(TimeSpan delta) => _scheduler.AdvanceBy(delta);

        public void SetTree(string state, string? effect, string[]? effectList, string? userId) =>
            _ha.SetState(TreeEntityId, state, BuildTreeAttributes(effect, effectList), userId);

        public void SetPlaylist(string state) =>
            _ha.SetState(PlaylistEntityId, state);

        public void SetMode(string state, string? userId) =>
            _ha.SetState(ModeEntityId, state, null, userId);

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
