using System.Net;
using System.Reactive.Concurrency;
using System.Reactive.Subjects;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomeAssistantApps;
using HomeAssistantApps.modules;
using HomeAssistantGenerated;
using Microsoft.Extensions.Logging.Abstractions;
using NetDaemon.HassModel;
using NetDaemon.HassModel.Entities;
using Occurify;
using Occurify.Extensions;

namespace netdaemon.Tests;

public class NightModeTests
{
    private const string NightModeEntityId = "input_boolean.night_mode";
    private const string VacationModeEntityId = "input_boolean.vacation_mode";
    private const string ThermostatEntityId = "climate.thermostat_73_ca_44";
    private const string WeatherEntityId = "weather.pirateweather";
    private const string JulieAlarmEntityId = "sensor.julie_s_pixel_11_pro_next_alarm";
    private const string AlexAlarmEntityId = "sensor.cph2655_next_alarm";
    private const string JulieBedEntityId = "input_boolean.julie_bed";
    private const string AlexBedEntityId = "input_boolean.alex_bed";
    private const string AlexBasementEntityId = "input_boolean.alex_basement";
    private const string JulieLampEntityId = "light.julie_lamp";
    private const string AlexLampEntityId = "light.alex_lamp";
    private const string GuestBedroomLightsEntityId = "light.guest_bedroom_lights";

    private static DateTimeOffset LocalTime(int year, int month, int day, int hour, int minute = 0, int second = 0)
    {
        var local = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Local);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    [Fact]
    public void NightMode_TracksStateChanges_IgnoresUnavailable_AndIsIdempotent()
    {
        var ha = new FakeHaContext();
        ha.SetState(NightModeEntityId, "off");

        var turnOnCalls = 0;
        var turnOffCalls = 0;
        ha.OnServiceCall = (domain, service, target, _) =>
        {
            if (domain == "input_boolean" && target?.EntityIds?.Contains(NightModeEntityId) == true)
            {
                if (service == "turn_on") turnOnCalls++;
                if (service == "turn_off") turnOffCalls++;
            }
        };

        using var nightMode = new NightMode(NullLogger<NightMode>.Instance, new Entities(ha));
        var observed = new List<bool>();
        using var sub = nightMode.Changes.Subscribe(observed.Add);

        Assert.False(nightMode.IsActive);

        // TurnOff when already off is a no-op
        nightMode.TurnOff("test");
        Assert.Equal(0, turnOffCalls);

        // TurnOn when off calls HA
        nightMode.TurnOn("test");
        Assert.Equal(1, turnOnCalls);

        // HA confirms on -> emits true
        ha.SetState(NightModeEntityId, "on");
        Assert.True(nightMode.IsActive);
        Assert.Equal([true], observed);

        // TurnOn when already on is a no-op
        nightMode.TurnOn("test");
        Assert.Equal(1, turnOnCalls);

        // Transient unavailable/unknown does not emit false or flicker
        ha.SetState(NightModeEntityId, "unavailable");
        ha.SetState(NightModeEntityId, "unknown");
        ha.SetState(NightModeEntityId, "on");
        Assert.True(nightMode.IsActive);
        Assert.Equal([true], observed);

        // TurnOff when on calls HA and emits false upon state update
        nightMode.TurnOff("wakeup");
        Assert.Equal(1, turnOffCalls);
        ha.SetState(NightModeEntityId, "off");
        Assert.False(nightMode.IsActive);
        Assert.Equal([true, false], observed);
    }

    [Fact]
    public void NightModeManager_TurnsOnAt2300_AndTurnsOffAt1000Failsafe()
    {
        var ha = new FakeHaContext();
        ha.SetState(NightModeEntityId, "off");
        ha.SetState(VacationModeEntityId, "off");

        var scheduler = new HistoricalScheduler(LocalTime(2026, 11, 30, 22, 55));
        var turnOnCalls = 0;
        var turnOffCalls = 0;
        ha.OnServiceCall = (domain, service, target, _) =>
        {
            if (domain == "input_boolean" && target?.EntityIds?.Contains(NightModeEntityId) == true)
            {
                if (service == "turn_on")
                {
                    turnOnCalls++;
                    ha.SetState(NightModeEntityId, "on");
                }
                else if (service == "turn_off")
                {
                    turnOffCalls++;
                    ha.SetState(NightModeEntityId, "off");
                }
            }
        };

        var entities = new Entities(ha);
        using var nightMode = new NightMode(NullLogger<NightMode>.Instance, entities);
        using var manager = new NightModeManager(NullLogger<NightModeManager>.Instance, scheduler, entities, nightMode);

        // 22:59 -> still off
        scheduler.AdvanceTo(LocalTime(2026, 11, 30, 22, 59));
        Assert.Equal(0, turnOnCalls);
        Assert.False(nightMode.IsActive);

        // 23:00 -> turns on
        scheduler.AdvanceTo(LocalTime(2026, 11, 30, 23, 0));
        Assert.Equal(1, turnOnCalls);
        Assert.True(nightMode.IsActive);

        // 09:59 next morning -> still on
        scheduler.AdvanceTo(LocalTime(2026, 12, 1, 9, 59));
        Assert.Equal(0, turnOffCalls);
        Assert.True(nightMode.IsActive);

        // 10:00 fail-safe -> turns off
        scheduler.AdvanceTo(LocalTime(2026, 12, 1, 10, 0));
        Assert.Equal(1, turnOffCalls);
        Assert.False(nightMode.IsActive);
    }

    [Fact]
    public void NightModeManager_Skips2300Activation_WhenVacationModeIsOn()
    {
        var ha = new FakeHaContext();
        ha.SetState(NightModeEntityId, "off");
        ha.SetState(VacationModeEntityId, "on");

        var scheduler = new HistoricalScheduler(LocalTime(2026, 11, 30, 22, 55));
        var turnOnCalls = 0;
        ha.OnServiceCall = (domain, service, target, _) =>
        {
            if (domain == "input_boolean" && service == "turn_on" && target?.EntityIds?.Contains(NightModeEntityId) == true)
            {
                turnOnCalls++;
            }
        };

        var entities = new Entities(ha);
        using var nightMode = new NightMode(NullLogger<NightMode>.Instance, entities);
        using var manager = new NightModeManager(NullLogger<NightModeManager>.Instance, scheduler, entities, nightMode);

        scheduler.AdvanceTo(LocalTime(2026, 11, 30, 23, 5));
        Assert.Equal(0, turnOnCalls);
        Assert.False(nightMode.IsActive);
    }

    [Fact]
    public void NightThermostat_ResolveEarliestAlarmTime_HandlesPreMidnightAndPostMidnight()
    {
        // At 23:00 on Nov 30, target tomorrow morning (Dec 1)
        var at2300 = new DateTime(2026, 11, 30, 23, 0, 0, DateTimeKind.Local);
        var dec1At0630 = new DateTime(2026, 12, 1, 6, 30, 0, DateTimeKind.Local);
        var dec1At0715 = new DateTime(2026, 12, 1, 7, 15, 0, DateTimeKind.Local);

        var (earliest, _) = NightThermostat.ResolveEarliestAlarmTime(
            at2300,
            dec1At0715.ToString("O"),
            dec1At0630.ToString("O"));
        Assert.Equal(dec1At0630, earliest);

        // At 23:00 with no alarms -> falls back to tomorrow at 08:00 (not today at 08:00!)
        var (fallbackTomorrow, _) = NightThermostat.ResolveEarliestAlarmTime(at2300, "unavailable", "unavailable");
        Assert.Equal(new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Local), fallbackTomorrow);

        // At 00:30 on Dec 1 -> targets today (Dec 1)
        var at0030 = new DateTime(2026, 12, 1, 0, 30, 0, DateTimeKind.Local);
        var (postMidnightAlarm, _) = NightThermostat.ResolveEarliestAlarmTime(at0030, dec1At0715.ToString("O"), "unavailable");
        Assert.Equal(dec1At0715, postMidnightAlarm);

        // At 08:15 on Dec 1 with no alarms -> fallback 08:00 already passed, clamps to now
        var at0815 = new DateTime(2026, 12, 1, 8, 15, 0, DateTimeKind.Local);
        var (clamped, _) = NightThermostat.ResolveEarliestAlarmTime(at0815, "unavailable", "unavailable");
        Assert.Equal(at0815, clamped);
    }

    [Fact]
    public void NightThermostat_At2300Activation_AppliesSetbackAndRecoversBeforeTomorrowAlarm()
    {
        var ha = new FakeHaContext();
        var start = LocalTime(2026, 11, 30, 22, 55);
        var tomorrowAlarm = LocalTime(2026, 12, 1, 6, 30);

        ha.SetState(NightModeEntityId, "off");
        ha.SetState(VacationModeEntityId, "off");
        ha.SetState(ThermostatEntityId, "heat", new { temperature = ThermostatConstants.DefaultHeatTemp });
        ha.SetState(WeatherEntityId, "clear-night", new { temperature = 28.0 }); // delta = 40 -> lead = 15 + 60 = 75 min
        ha.SetState(JulieAlarmEntityId, "unavailable");
        ha.SetState(AlexAlarmEntityId, tomorrowAlarm.ToString("O"));

        var setTemps = new List<double>();
        ha.OnServiceCall = (domain, service, target, data) =>
        {
            if (domain == "input_boolean" && service == "turn_on" && target?.EntityIds?.Contains(NightModeEntityId) == true)
            {
                ha.SetState(NightModeEntityId, "on");
            }
            else if (domain == "climate" && service == "set_temperature" && data is ClimateSetTemperatureParameters p && p.Temperature.HasValue)
            {
                setTemps.Add(p.Temperature.Value);
            }
        };

        var scheduler = new HistoricalScheduler(start);
        var entities = new Entities(ha);
        using var nightMode = new NightMode(NullLogger<NightMode>.Instance, entities);
        using var manager = new NightModeManager(NullLogger<NightModeManager>.Instance, scheduler, entities, nightMode);
        using var thermostat = new NightThermostat(NullLogger<NightThermostat>.Instance, scheduler, entities, nightMode);

        // At 23:00, NightModeManager turns NightMode on -> NightThermostat applies setback (NOT immediate recovery!)
        scheduler.AdvanceTo(LocalTime(2026, 11, 30, 23, 0));
        Assert.Equal([ThermostatConstants.MinHeatTemp], setTemps);

        // Lead time is 75 min before 06:30 => recovery at 05:15
        scheduler.AdvanceTo(LocalTime(2026, 12, 1, 5, 14));
        Assert.Equal([ThermostatConstants.MinHeatTemp], setTemps);

        scheduler.AdvanceTo(LocalTime(2026, 12, 1, 5, 15));
        Assert.Equal([ThermostatConstants.MinHeatTemp, ThermostatConstants.DefaultHeatTemp], setTemps);
    }

    [Fact]
    public void ParentsWakeup_AlarmBefore9amTurnsOffNightMode_And10amFailsafeOnlyClearsBedBooleans()
    {
        var ha = new FakeHaContext();
        var start = LocalTime(2026, 12, 1, 6, 0);
        var julieAlarm = LocalTime(2026, 12, 1, 6, 30);

        ha.SetState(NightModeEntityId, "on");
        ha.SetState(JulieBedEntityId, "on");
        ha.SetState(AlexBedEntityId, "on");
        ha.SetState(AlexBasementEntityId, "off");
        ha.SetState(JulieAlarmEntityId, julieAlarm.ToString("O"));
        ha.SetState(AlexAlarmEntityId, "unavailable");

        var nightModeTurnOffCalls = 0;
        var julieBedTurnOffCalls = 0;
        var alexBedTurnOffCalls = 0;
        var julieLampTurnOnCalls = 0;

        ha.OnServiceCall = (domain, service, target, _) =>
        {
            var id = target?.EntityIds?.FirstOrDefault();
            if (domain == "input_boolean" && service == "turn_off")
            {
                if (id == NightModeEntityId) { nightModeTurnOffCalls++; ha.SetState(NightModeEntityId, "off"); }
                if (id == JulieBedEntityId) { julieBedTurnOffCalls++; ha.SetState(JulieBedEntityId, "off"); }
                if (id == AlexBedEntityId) { alexBedTurnOffCalls++; ha.SetState(AlexBedEntityId, "off"); }
            }
            else if (domain == "light" && service == "turn_on" && id == JulieLampEntityId)
            {
                julieLampTurnOnCalls++;
            }
        };

        var scheduler = new HistoricalScheduler(start);
        var entities = new Entities(ha);
        using var nightMode = new NightMode(NullLogger<NightMode>.Instance, entities);
        using var wakeup = new ParentsWakeup(NullLogger<ParentsWakeup>.Instance, scheduler, entities, nightMode);

        // At 06:30, Julie's alarm fires -> Julie's lamp turns on, JulieBed turns off, NightMode turns off
        scheduler.AdvanceTo(julieAlarm);
        Assert.Equal(1, julieLampTurnOnCalls);
        Assert.Equal(1, julieBedTurnOffCalls);
        Assert.Equal(1, nightModeTurnOffCalls);
        Assert.Equal(0, alexBedTurnOffCalls);

        // Simulate NightMode manually turned back on before 10:00 AM to verify ParentsWakeup doesn't touch NightMode at 10 AM
        ha.SetState(NightModeEntityId, "on");
        scheduler.AdvanceTo(LocalTime(2026, 12, 1, 10, 0));
        Assert.Equal(1, alexBedTurnOffCalls);
        Assert.Equal(1, nightModeTurnOffCalls); // Still 1 — 10:00 AM NightMode fail-safe belongs to NightModeManager
    }

    [Fact]
    public void KitchenCabinetWled_SunsetCallbackFiring1MsEarly_StartsEveningNotNightMode()
    {
        var ha = new FakeHaContext();
        ha.SetState(NightModeEntityId, "off");
        ha.SetState(VacationModeEntityId, "off");

        var sunrise = LocalTime(2026, 11, 29, 7, 5, 1).UtcDateTime;
        var sunset = LocalTime(2026, 11, 29, 16, 23, 18).UtcDateTime.AddTicks(4266166);
        var eveningEnd = LocalTime(2026, 11, 29, 23, 0, 0).UtcDateTime;

        var daylight = sunrise.To(sunset).AsPeriodTimeline();
        var evening = sunset.To(eveningEnd).AsPeriodTimeline();

        // Scheduler that reports Now 1ms BEFORE the exact sunset instant when sunset's callback runs,
        // reproducing the real System.Threading.Timer early-fire race that triggered night mode at 16:23:18.
        var earlyClockScheduler = new EarlyBoundaryScheduler(
            LocalTime(2026, 11, 29, 12, 0, 0),
            earlyBias: TimeSpan.FromMilliseconds(1));

        var wledHandler = new RecordingHttpHandler();
        var entities = new Entities(ha);
        using var nightMode = new NightMode(NullLogger<NightMode>.Instance, entities);
        using var app = new KitchenCabinetWled(
            NullLogger<KitchenCabinetWled>.Instance,
            earlyClockScheduler,
            nightMode,
            new StubHttpClientFactory(wledHandler),
            new ConfigurationBuilder().Build(),
            new HolidayCalendar(),
            new StubHomeAssistantIdentity(),
            daylight,
            evening);

        // Startup at noon (daylight) -> off
        Assert.Single(wledHandler.Payloads);
        Assert.False(wledHandler.Payloads[0]["on"]!.GetValue<bool>());

        // Advance to sunset (callback runs while scheduler.Now is 1ms before sunset!)
        earlyClockScheduler.AdvanceTo(new DateTimeOffset(sunset, TimeSpan.Zero));

        Assert.Equal(2, wledHandler.Payloads.Count);
        var sunsetPayload = wledHandler.Payloads[1];
        Assert.True(sunsetPayload["on"]!.GetValue<bool>());
        Assert.Equal(KitchenCabinetWled.FullBrightness, sunsetPayload["bri"]!.GetValue<int>());
        Assert.NotEqual(0, sunsetPayload["seg"]![0]!["fx"]!.GetValue<int>()); // Evening effect, NOT solid warm-white night mode
    }

    [Fact]
    public void KitchenCabinetWled_At2300_TransitionsSmoothlyToNightMode_WithoutOffFlicker()
    {
        var ha = new FakeHaContext();
        ha.SetState(NightModeEntityId, "off");
        ha.SetState(VacationModeEntityId, "off");

        var sunrise = LocalTime(2026, 11, 29, 7, 5, 0).UtcDateTime;
        var sunset = LocalTime(2026, 11, 29, 16, 23, 0).UtcDateTime;
        var eveningEnd = LocalTime(2026, 11, 29, 23, 0, 0).UtcDateTime;

        var daylight = sunrise.To(sunset).AsPeriodTimeline();
        var evening = sunset.To(eveningEnd).AsPeriodTimeline();
        var scheduler = new HistoricalScheduler(LocalTime(2026, 11, 29, 20, 0, 0));

        // Simulate realistic 100ms HA round-trip delay when NightModeManager turns on NightMode
        ha.OnServiceCall = (domain, service, target, _) =>
        {
            if (domain == "input_boolean" && service == "turn_on" && target?.EntityIds?.Contains(NightModeEntityId) == true)
            {
                scheduler.Schedule(TimeSpan.FromMilliseconds(100), () => ha.SetState(NightModeEntityId, "on"));
            }
        };

        var wledHandler = new RecordingHttpHandler();
        var entities = new Entities(ha);
        using var nightMode = new NightMode(NullLogger<NightMode>.Instance, entities);
        using var manager = new NightModeManager(NullLogger<NightModeManager>.Instance, scheduler, entities, nightMode);
        using var app = new KitchenCabinetWled(
            NullLogger<KitchenCabinetWled>.Instance,
            scheduler,
            nightMode,
            new StubHttpClientFactory(wledHandler),
            new ConfigurationBuilder().Build(),
            new HolidayCalendar(),
            new StubHomeAssistantIdentity(),
            daylight,
            evening);

        // Clear initial evening startup + effect-cycle payloads before 22:59
        scheduler.AdvanceTo(LocalTime(2026, 11, 29, 22, 59, 0));
        wledHandler.Payloads.Clear();

        // Advance past 23:00 + grace delay
        scheduler.AdvanceTo(LocalTime(2026, 11, 29, 23, 0, 10));

        // Should have sent ONLY the single NightMode payload (no off flicker!)
        Assert.Single(wledHandler.Payloads);
        Assert.True(wledHandler.Payloads[0]["on"]!.GetValue<bool>());
        Assert.Equal(38, wledHandler.Payloads[0]["bri"]!.GetValue<int>());
        Assert.Equal(0, wledHandler.Payloads[0]["seg"]![0]!["fx"]!.GetValue<int>());
    }

    [Fact]
    public void KitchenCabinetWled_At2300OnVacation_TurnsOffAfterGraceWindow()
    {
        var ha = new FakeHaContext();
        ha.SetState(NightModeEntityId, "off");
        ha.SetState(VacationModeEntityId, "on");

        var sunrise = LocalTime(2026, 11, 29, 7, 5, 0).UtcDateTime;
        var sunset = LocalTime(2026, 11, 29, 16, 23, 0).UtcDateTime;
        var eveningEnd = LocalTime(2026, 11, 29, 23, 0, 0).UtcDateTime;

        var daylight = sunrise.To(sunset).AsPeriodTimeline();
        var evening = sunset.To(eveningEnd).AsPeriodTimeline();
        var scheduler = new HistoricalScheduler(LocalTime(2026, 11, 29, 20, 0, 0));

        var wledHandler = new RecordingHttpHandler();
        var entities = new Entities(ha);
        using var nightMode = new NightMode(NullLogger<NightMode>.Instance, entities);
        using var manager = new NightModeManager(NullLogger<NightModeManager>.Instance, scheduler, entities, nightMode);
        using var app = new KitchenCabinetWled(
            NullLogger<KitchenCabinetWled>.Instance,
            scheduler,
            nightMode,
            new StubHttpClientFactory(wledHandler),
            new ConfigurationBuilder().Build(),
            new HolidayCalendar(),
            new StubHomeAssistantIdentity(),
            daylight,
            evening);

        scheduler.AdvanceTo(LocalTime(2026, 11, 29, 22, 59, 0));
        wledHandler.Payloads.Clear();

        // At 23:00:00, NightModeManager skips activation due to vacation mode; grace timer hasn't fired yet
        scheduler.AdvanceTo(LocalTime(2026, 11, 29, 23, 0, 0));
        Assert.Empty(wledHandler.Payloads);

        // After 5s grace window, evening lights turn off instead of staying at 100% brightness all night
        scheduler.AdvanceBy(KitchenCabinetWled.EveningEndGraceDelay);
        Assert.Single(wledHandler.Payloads);
        Assert.False(wledHandler.Payloads[0]["on"]!.GetValue<bool>());
    }

    /// <summary>
    /// Wraps HistoricalScheduler and subtracts a tiny bias from Now during due-time callbacks
    /// to simulate OS timer jitter firing slightly ahead of exact Occurify period boundaries.
    /// </summary>
    private sealed class EarlyBoundaryScheduler(DateTimeOffset initialClock, TimeSpan earlyBias) : IScheduler
    {
        private readonly HistoricalScheduler _inner = new(initialClock);
        private bool _inCallback;

        public DateTimeOffset Now => _inCallback ? _inner.Now - earlyBias : _inner.Now;

        public void AdvanceTo(DateTimeOffset time) => _inner.AdvanceTo(time);

        public IDisposable Schedule<TState>(TState state, Func<IScheduler, TState, IDisposable> action) =>
            _inner.Schedule(state, (_, s) => RunWithBias(() => action(this, s)));

        public IDisposable Schedule<TState>(TState state, TimeSpan dueTime, Func<IScheduler, TState, IDisposable> action) =>
            _inner.Schedule(state, dueTime, (_, s) => RunWithBias(() => action(this, s)));

        public IDisposable Schedule<TState>(TState state, DateTimeOffset dueTime, Func<IScheduler, TState, IDisposable> action) =>
            _inner.Schedule(state, dueTime, (_, s) => RunWithBias(() => action(this, s)));

        private IDisposable RunWithBias(Func<IDisposable> invoke)
        {
            _inCallback = true;
            try
            {
                return invoke();
            }
            finally
            {
                _inCallback = false;
            }
        }
    }

    private sealed class RecordingHttpHandler : HttpMessageHandler
    {
        public List<JsonObject> Payloads { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Payloads.Add(JsonNode.Parse(body)!.AsObject());
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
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

    private sealed class StubHomeAssistantIdentity : IHomeAssistantIdentity
    {
        public string? CurrentUserId => null;
        public string? CurrentUserName => null;
        public bool IsSelf(Context? context) => false;
        public bool IsSelf(string? userId) => false;
    }
}
