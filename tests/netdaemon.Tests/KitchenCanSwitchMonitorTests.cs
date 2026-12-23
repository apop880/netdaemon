using System.Reactive.Concurrency;
using System.Reactive.Subjects;
using System.Text.Json;
using HomeAssistantApps;
using HomeAssistantGenerated;
using Microsoft.Extensions.Logging.Abstractions;
using NetDaemon.HassModel;
using NetDaemon.HassModel.Entities;

namespace netdaemon.Tests;

public class KitchenCanSwitchMonitorTests
{
    private const string RedLedEntityId = "light.kitchen_can_switch_red_led";
    private const string WhiteLedEntityId = "light.kitchen_can_switch_white_led";
    private const string Can1EntityId = "light.kitchen_can_1";
    private const string Can2EntityId = "light.kitchen_can_2";
    private const string Can3EntityId = "light.kitchen_can_3";

    [Fact]
    public void NormalOnOffChanges_DoNotNotify()
    {
        var harness = new TestHarness();
        using var app = harness.CreateApp();

        harness.SetState(RedLedEntityId, "on");
        harness.SetState(WhiteLedEntityId, "off");
        harness.SetState(Can1EntityId, "on");
        harness.SetState(Can2EntityId, "on");
        harness.SetState(Can3EntityId, "on");
        harness.SetState(Can1EntityId, "off");
        harness.AdvanceBy(TimeSpan.FromMinutes(1));

        Assert.Empty(harness.Notifications);
    }

    [Fact]
    public void SwitchLedsDropAndRecoverTogether_SendsOneDropAndOneRecoveryNotification()
    {
        var harness = new TestHarness();
        using var app = harness.CreateApp();

        // Both ESPHome LEDs go unavailable within milliseconds of each other
        harness.SetState(RedLedEntityId, "unavailable");
        harness.SetState(WhiteLedEntityId, "unavailable");

        // Not sent before batch window elapses
        harness.AdvanceBy(KitchenCanSwitchMonitor.BatchWindow - TimeSpan.FromSeconds(1));
        Assert.Empty(harness.Notifications);

        // Sent at batch window as a single notification with no replacement tag
        harness.AdvanceBy(TimeSpan.FromSeconds(1));
        var drop = Assert.Single(harness.Notifications);
        Assert.Equal(KitchenCanSwitchMonitor.NotificationTitle, drop.Title);
        Assert.Equal("Unavailable: Kitchen Can Switch", drop.Message);
        Assert.False(drop.HasTag);

        // 40 seconds later (45s total outage), both LEDs recover
        harness.AdvanceBy(TimeSpan.FromSeconds(40));
        harness.SetState(RedLedEntityId, "off");
        harness.SetState(WhiteLedEntityId, "on");

        harness.AdvanceBy(KitchenCanSwitchMonitor.BatchWindow);
        Assert.Equal(2, harness.Notifications.Count);
        Assert.Equal("Available again: Kitchen Can Switch (out 45s)", harness.Notifications[1].Message);
    }

    [Fact]
    public void AllThreeHueBulbsDropWithinBatchWindow_CoalescedIntoSingleNotification()
    {
        var harness = new TestHarness();
        using var app = harness.CreateApp();

        // Relay opens and Hue marks bulbs unavailable over 3 seconds (out of order)
        harness.SetState(Can3EntityId, "unavailable");
        harness.AdvanceBy(TimeSpan.FromSeconds(1));
        harness.SetState(Can1EntityId, "unavailable");
        harness.AdvanceBy(TimeSpan.FromSeconds(2));
        harness.SetState(Can2EntityId, "unavailable");

        // Remaining 2 seconds of the 5-second window
        harness.AdvanceBy(TimeSpan.FromSeconds(2));

        var notification = Assert.Single(harness.Notifications);
        Assert.Equal("Unavailable: Kitchen Can 1, Kitchen Can 2, Kitchen Can 3", notification.Message);
    }

    [Fact]
    public void SwitchAndBulbsDropTogether_CoalescedIntoSingleNotificationInStableOrder()
    {
        var harness = new TestHarness();
        using var app = harness.CreateApp();

        harness.SetState(Can2EntityId, "unavailable");
        harness.SetState(RedLedEntityId, "unavailable");
        harness.SetState(WhiteLedEntityId, "unavailable");
        harness.SetState(Can1EntityId, "unavailable");
        harness.SetState(Can3EntityId, "unavailable");

        harness.AdvanceBy(KitchenCanSwitchMonitor.BatchWindow);

        var notification = Assert.Single(harness.Notifications);
        Assert.Equal(
            "Unavailable: Kitchen Can Switch, Kitchen Can 1, Kitchen Can 2, Kitchen Can 3",
            notification.Message);
    }

    [Fact]
    public void SingleHueBulbUnavailable_NotifiesOnlyThatBulb()
    {
        var harness = new TestHarness();
        using var app = harness.CreateApp();

        harness.SetState(Can2EntityId, "unavailable");
        harness.AdvanceBy(KitchenCanSwitchMonitor.BatchWindow);

        var notification = Assert.Single(harness.Notifications);
        Assert.Equal("Unavailable: Kitchen Can 2", notification.Message);
    }

    [Fact]
    public void BriefFlickerWithinBatchWindow_StillNotifiesInsteadOfSwallowingBlip()
    {
        var harness = new TestHarness();
        using var app = harness.CreateApp();

        harness.SetState(RedLedEntityId, "unavailable");
        harness.SetState(WhiteLedEntityId, "unavailable");
        harness.AdvanceBy(TimeSpan.FromSeconds(2));
        harness.SetState(RedLedEntityId, "off");
        harness.SetState(WhiteLedEntityId, "on");

        harness.AdvanceBy(KitchenCanSwitchMonitor.BatchWindow - TimeSpan.FromSeconds(2));

        var notification = Assert.Single(harness.Notifications);
        Assert.Equal("Briefly unavailable: Kitchen Can Switch (2s)", notification.Message);
    }

    [Fact]
    public void RapidMultipleFlapsWithinBatchWindow_ReportsFlapCount()
    {
        var harness = new TestHarness();
        using var app = harness.CreateApp();

        // Flap 1
        harness.SetState(Can1EntityId, "unavailable");
        harness.AdvanceBy(TimeSpan.FromSeconds(1));
        harness.SetState(Can1EntityId, "on");

        // Flap 2
        harness.AdvanceBy(TimeSpan.FromSeconds(1));
        harness.SetState(Can1EntityId, "unavailable");
        harness.AdvanceBy(TimeSpan.FromSeconds(1));
        harness.SetState(Can1EntityId, "on");

        harness.AdvanceBy(KitchenCanSwitchMonitor.BatchWindow - TimeSpan.FromSeconds(3));

        var notification = Assert.Single(harness.Notifications);
        Assert.Equal("Briefly unavailable: Kitchen Can 1 (flapped 2x)", notification.Message);
    }

    [Fact]
    public void UnavailableToUnknownTransition_DoesNotTriggerSpuriousRecovery()
    {
        var harness = new TestHarness();
        using var app = harness.CreateApp();

        harness.SetState(Can1EntityId, "unavailable");
        harness.AdvanceBy(KitchenCanSwitchMonitor.BatchWindow);
        Assert.Single(harness.Notifications);

        harness.SetState(Can1EntityId, "unknown");
        harness.AdvanceBy(TimeSpan.FromMinutes(1));
        Assert.Single(harness.Notifications);
    }

    [Fact]
    public void AlreadyUnavailableAtStartup_DoesNotNotifyAtStartup_NotifiesWithoutDurationOnRecovery()
    {
        var harness = new TestHarness(redLed: "unavailable", whiteLed: "unavailable");
        using var app = harness.CreateApp();

        harness.AdvanceBy(TimeSpan.FromMinutes(5));
        Assert.Empty(harness.Notifications);

        harness.SetState(RedLedEntityId, "off");
        harness.SetState(WhiteLedEntityId, "on");
        harness.AdvanceBy(KitchenCanSwitchMonitor.BatchWindow);

        var notification = Assert.Single(harness.Notifications);
        Assert.Equal("Available again: Kitchen Can Switch", notification.Message);
    }

    [Fact]
    public void NullInitialStateFollowedByNormalState_DoesNotSendFalseRecoveryNotification()
    {
        var harness = new TestHarness(populateInitialStates: false);
        using var app = harness.CreateApp();

        harness.SetState(RedLedEntityId, "off");
        harness.SetState(WhiteLedEntityId, "on");
        harness.SetState(Can1EntityId, "off");
        harness.SetState(Can2EntityId, "off");
        harness.SetState(Can3EntityId, "off");
        harness.AdvanceBy(TimeSpan.FromMinutes(1));

        Assert.Empty(harness.Notifications);

        // Subsequent real outage is still caught
        harness.SetState(Can1EntityId, "unavailable");
        harness.AdvanceBy(KitchenCanSwitchMonitor.BatchWindow);
        var notification = Assert.Single(harness.Notifications);
        Assert.Equal("Unavailable: Kitchen Can 1", notification.Message);
    }

    [Fact]
    public void Dispose_CancelsPendingBatchTimer()
    {
        var harness = new TestHarness();
        var app = harness.CreateApp();

        harness.SetState(Can1EntityId, "unavailable");
        app.Dispose();

        harness.AdvanceBy(TimeSpan.FromMinutes(1));
        Assert.Empty(harness.Notifications);
    }

    [Theory]
    [InlineData(0.2, "<1s")]
    [InlineData(1.0, "1s")]
    [InlineData(45.0, "45s")]
    [InlineData(59.6, "1m")]
    [InlineData(75.0, "1m 15s")]
    [InlineData(3600.0, "1h")]
    [InlineData(3900.0, "1h 5m")]
    public void FormatDuration_FormatsReadableIntervals(double seconds, string expected)
    {
        Assert.Equal(expected, KitchenCanSwitchMonitor.FormatDuration(TimeSpan.FromSeconds(seconds)));
    }

    private sealed record CapturedNotification(string Message, string? Title, bool HasTag);

    private sealed class TestHarness
    {
        private readonly FakeHaContext _ha = new();
        private readonly HistoricalScheduler _scheduler = new();

        public List<CapturedNotification> Notifications { get; } = [];

        public TestHarness(
            string redLed = "off",
            string whiteLed = "on",
            string can1 = "off",
            string can2 = "off",
            string can3 = "off",
            bool populateInitialStates = true)
        {
            _ha.OnServiceCall = (domain, service, _, data) =>
            {
                if (domain == "notify" && service == "mobile_app_cph2655" && data is NotifyMobileAppCph2655Parameters p)
                {
                    var hasTag = p.Data is Dictionary<string, object> dict && dict.ContainsKey("tag");
                    Notifications.Add(new CapturedNotification(p.Message ?? string.Empty, p.Title, hasTag));
                }
            };

            if (populateInitialStates)
            {
                _ha.SetState(RedLedEntityId, redLed);
                _ha.SetState(WhiteLedEntityId, whiteLed);
                _ha.SetState(Can1EntityId, can1);
                _ha.SetState(Can2EntityId, can2);
                _ha.SetState(Can3EntityId, can3);
            }
        }

        public KitchenCanSwitchMonitor CreateApp()
        {
            var entities = new Entities(_ha);
            var services = new Services(_ha);
            var notify = new Notify(NullLogger<Notify>.Instance, services);
            return new KitchenCanSwitchMonitor(NullLogger<KitchenCanSwitchMonitor>.Instance, _scheduler, entities, notify);
        }

        public void AdvanceBy(TimeSpan delta) => _scheduler.AdvanceBy(delta);

        public void SetState(string entityId, string state) => _ha.SetState(entityId, state);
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

        public void SetState(string entityId, string state, object? attributes = null)
        {
            var oldState = _states.GetValueOrDefault(entityId);
            JsonElement? attrElement = attributes is null
                ? null
                : JsonSerializer.SerializeToElement(attributes);

            var newState = new EntityState
            {
                EntityId = entityId,
                State = state,
                AttributesJson = attrElement
            };

            _states[entityId] = newState;
            _stateChanges.OnNext(new StateChange(new Entity(this, entityId), oldState, newState));
        }
    }
}
