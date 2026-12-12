using System.Reactive.Disposables;

namespace HomeAssistantApps;

[NetDaemonApp]
public class NightThermostat : IDisposable
{
    private const int FallbackRecoveryHour = 8;
    private const double LeadTimeBaseMinutes = 15;
    private const double LeadTimePerDegree = 1.5;
    private const double LeadTimeMinMinutes = 15;
    private const double LeadTimeMaxMinutes = 90;

    private readonly ILogger<NightThermostat> _logger;
    private readonly IScheduler _scheduler;
    private readonly Entities _entities;
    private readonly NightMode _nightMode;
    private readonly ClimateEntity _thermostat;
    private readonly SensorEntity _julieAlarm;
    private readonly SensorEntity _alexAlarm;
    private readonly CompositeDisposable _subscriptions = new();

    private IDisposable? _recoveryTimer;

    public NightThermostat(
        ILogger<NightThermostat> logger,
        IScheduler scheduler,
        Entities entities,
        NightMode nightMode)
    {
        _logger = logger;
        _scheduler = scheduler;
        _entities = entities;
        _nightMode = nightMode;
        _thermostat = entities.Climate.Thermostat73Ca44;
        _julieAlarm = entities.Sensor.JulieSPixel11ProNextAlarm;
        _alexAlarm = entities.Sensor.Cph2655NextAlarm;

        // React to centralized NightMode state transitions
        _subscriptions.Add(_nightMode.Changes.Subscribe(isNightModeOn =>
        {
            if (isNightModeOn)
            {
                if (_entities.InputBoolean.VacationMode.IsOn())
                {
                    _logger.LogInformation("NightThermostat: Skipping setback — vacation mode is on");
                    return;
                }

                ApplyNightSetback();
            }
            else
            {
                _logger.LogInformation("NightThermostat: Night mode turned off — cancelling recovery timer");
                _recoveryTimer?.Dispose();
                _recoveryTimer = null;
            }
        }));

        // Re-evaluate recovery when either alarm changes
        _subscriptions.Add(_julieAlarm.StateChanges()
            .Merge(_alexAlarm.StateChanges())
            .Subscribe(_ =>
            {
                if (!_nightMode.IsActive || _entities.InputBoolean.VacationMode.IsOn())
                    return;

                _logger.LogInformation("NightThermostat: Alarm time changed — rescheduling recovery");
                ScheduleRecovery();
            }));

        if (_nightMode.IsActive && _entities.InputBoolean.VacationMode.IsOff())
        {
            _logger.LogInformation("NightThermostat: Night mode already on at startup — scheduling recovery");
            ScheduleRecovery();
        }

        _logger.LogInformation("NightThermostat: Service is ready");
    }

    public void Dispose()
    {
        _recoveryTimer?.Dispose();
        _recoveryTimer = null;
        _subscriptions.Dispose();
        GC.SuppressFinalize(this);
    }

    private void ApplyNightSetback()
    {
        var hvacMode = _thermostat.State;

        if (hvacMode == "heat")
        {
            _logger.LogInformation("NightThermostat: Heating mode — setting temperature to {Temp}°F", ThermostatConstants.MinHeatTemp);
            _thermostat.SetTemperature(temperature: ThermostatConstants.MinHeatTemp);
        }
        else if (hvacMode == "cool")
        {
            _logger.LogInformation("NightThermostat: Cooling mode — setting temperature to {Temp}°F", ThermostatConstants.MaxCoolTemp);
            _thermostat.SetTemperature(temperature: ThermostatConstants.MaxCoolTemp);
        }
        else
        {
            _logger.LogInformation("NightThermostat: Thermostat is in '{Mode}' mode — skipping setback", hvacMode);
            return;
        }

        ScheduleRecovery();
    }

    private void ScheduleRecovery()
    {
        _recoveryTimer?.Dispose();
        _recoveryTimer = null;

        var hvacMode = _thermostat.State;
        double targetTemp;

        if (hvacMode == "heat")
            targetTemp = ThermostatConstants.DefaultHeatTemp;
        else if (hvacMode == "cool")
            targetTemp = ThermostatConstants.DefaultCoolTemp;
        else
        {
            _logger.LogInformation("NightThermostat: Thermostat is in '{Mode}' mode — skipping recovery scheduling", hvacMode);
            return;
        }

        var alarmTime = GetEarliestAlarmTime();
        var leadTimeMinutes = CalculateLeadTimeMinutes(targetTemp);
        var recoveryTime = alarmTime.AddMinutes(-leadTimeMinutes);
        var now = _scheduler.Now.LocalDateTime;

        _logger.LogInformation(
            "NightThermostat: Target alarm time is {Alarm:yyyy-MM-dd HH:mm}, lead time is {Lead:F0} min, recovery at {Recovery:yyyy-MM-dd HH:mm}",
            alarmTime, leadTimeMinutes, recoveryTime);

        if (recoveryTime <= now)
        {
            _logger.LogInformation("NightThermostat: Recovery time is in the past — recovering immediately");
            RecoverTemperature(hvacMode, targetTemp);
            return;
        }

        var delay = recoveryTime - now;
        _recoveryTimer = _scheduler.Schedule(TimeSpan.FromMinutes(delay.TotalMinutes), () =>
        {
            if (!_nightMode.IsActive)
            {
                _logger.LogInformation("NightThermostat: Night mode already off at recovery time — skipping");
                return;
            }

            RecoverTemperature(hvacMode, targetTemp);
        });
    }

    private void RecoverTemperature(string? hvacMode, double targetTemp)
    {
        _logger.LogInformation("NightThermostat: Recovering temperature to {Temp}°F (mode: {Mode})", targetTemp, hvacMode);
        _thermostat.SetTemperature(temperature: targetTemp);
    }

    private DateTime GetEarliestAlarmTime()
    {
        var now = _scheduler.Now.LocalDateTime;
        var (alarmTime, source) = ResolveEarliestAlarmTime(now, _julieAlarm.State, _alexAlarm.State);

        _logger.LogInformation(
            "NightThermostat: Using {Source} at {Time:yyyy-MM-dd HH:mm}",
            source, alarmTime);
        return alarmTime;
    }

    internal static (DateTime AlarmTime, string Source) ResolveEarliestAlarmTime(
        DateTime now,
        string? julieAlarmState,
        string? alexAlarmState)
    {
        // When invoked before midnight (e.g. scheduled 23:00 start or early bedtime),
        // target tomorrow morning's wakeup window; after midnight, target today's morning.
        var morningDate = now.Hour >= NightMode.WakeupCutoffHour
            ? now.Date.AddDays(1)
            : now.Date;
        var morningCutoff = morningDate.AddHours(NightMode.WakeupCutoffHour);

        DateTime? julieAlarm = null;
        DateTime? alexAlarm = null;

        if (DateTime.TryParse(julieAlarmState, out var jTime) && jTime > now && jTime <= morningCutoff)
            julieAlarm = jTime;

        if (DateTime.TryParse(alexAlarmState, out var aTime) && aTime > now && aTime <= morningCutoff)
            alexAlarm = aTime;

        if (julieAlarm.HasValue && alexAlarm.HasValue)
        {
            var earliest = julieAlarm.Value < alexAlarm.Value ? julieAlarm.Value : alexAlarm.Value;
            return (earliest, "earliest alarm");
        }

        if (julieAlarm.HasValue)
        {
            return (julieAlarm.Value, "Julie's alarm");
        }

        if (alexAlarm.HasValue)
        {
            return (alexAlarm.Value, "Alex's alarm");
        }

        var fallback = morningDate.AddHours(FallbackRecoveryHour);
        if (fallback <= now)
            fallback = now;

        return (fallback, "fallback recovery");
    }

    private double CalculateLeadTimeMinutes(double targetTemp)
    {
        var outsideTemp = _entities.Weather.Pirateweather.Attributes?.Temperature;

        if (outsideTemp is null)
        {
            _logger.LogWarning("NightThermostat: Outside temperature unavailable — using base lead time of {Time} min", LeadTimeBaseMinutes);
            return LeadTimeBaseMinutes;
        }

        var delta = Math.Abs(outsideTemp.Value - targetTemp);
        var leadTime = LeadTimeBaseMinutes + (LeadTimePerDegree * delta);
        leadTime = Math.Clamp(leadTime, LeadTimeMinMinutes, LeadTimeMaxMinutes);

        _logger.LogInformation(
            "NightThermostat: Outside temp is {Outside}°F, target is {Target}°F, delta is {Delta:F1}°, lead time is {Lead:F0} min",
            outsideTemp.Value, targetTemp, delta, leadTime);

        return leadTime;
    }
}
