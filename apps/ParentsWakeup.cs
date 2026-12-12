using System.Collections.Generic;
using System.Linq;
using System.Reactive.Disposables;
using NetDaemon.Extensions.Scheduler;

namespace HomeAssistantApps;

[NetDaemonApp]
public class ParentsWakeup : IDisposable
{
    private readonly CompositeDisposable _subscriptions = new();
    private readonly List<ParentsWakeupConfig> _config;

    public ParentsWakeup(
        ILogger<ParentsWakeup> logger,
        IScheduler scheduler,
        Entities entities,
        NightMode nightMode)
    {
        _config =
        [
            new()
            {
                AlarmSensor = entities.Sensor.JulieSPixel11ProNextAlarm,
                BooleanLightPairs = [(entities.InputBoolean.JulieBed, entities.Light.JulieLamp)]
            },
            new()
            {
                AlarmSensor = entities.Sensor.Cph2655NextAlarm,
                BooleanLightPairs =
                [
                    (entities.InputBoolean.AlexBed, entities.Light.AlexLamp),
                    (entities.InputBoolean.AlexBasement, entities.Light.GuestBedroomLights)
                ]
            }
        ];

        foreach (var cfg in _config)
        {
            _subscriptions.Add(cfg.AlarmSensor.StateChangesWithCurrent()
                .Where(s => !string.IsNullOrWhiteSpace(s.New?.State) && s.New.State != "unavailable" && s.New.State != "unknown")
                .Subscribe(s =>
                {
                    if (DateTime.TryParse(s.New?.State, out var alarmTime))
                    {
                        cfg.Timer?.Dispose();

                        cfg.Timer = scheduler.Schedule(alarmTime, () =>
                        {
                            logger.LogInformation("Executing {Name}'s wakeup routine", cfg.AlarmSensor.EntityId);

                            // Condition: Before 9:00 AM
                            if (scheduler.Now.LocalDateTime.Hour >= NightMode.WakeupCutoffHour)
                            {
                                logger.LogInformation(
                                    "Skipping {Name}'s wakeup: It is past {Hour}:00 AM",
                                    cfg.AlarmSensor.EntityId,
                                    NightMode.WakeupCutoffHour);
                                return;
                            }

                            logger.LogInformation("Turning on {Name}'s lamp and turning off bedtime mode", cfg.AlarmSensor.EntityId);
                            foreach (var (bed, light) in cfg.BooleanLightPairs.Where(pair => pair.Item1.State == "on"))
                            {
                                light?.TurnOn();
                                bed.TurnOff();
                            }

                            nightMode.TurnOff($"{cfg.AlarmSensor.EntityId} wakeup alarm");
                        });
                    }
                }));
        }

        // Fail-safe: clear any lingering parent bed booleans at 10:00 AM
        // (NightModeManager handles the 10:00 AM fail-safe for InputBoolean.NightMode itself)
        _subscriptions.Add(scheduler.ScheduleCron($"0 {NightMode.FailsafeEndHour} * * *", () =>
        {
            foreach (var (bed, _) in _config.SelectMany(cfg => cfg.BooleanLightPairs).Where(pair => pair.Item1.State == "on"))
            {
                logger.LogInformation(
                    "Fail-safe: Turning off {Bed} at {Hour}:00 AM",
                    bed.EntityId,
                    NightMode.FailsafeEndHour);
                bed.TurnOff();
            }
        }));
    }

    public void Dispose()
    {
        foreach (var cfg in _config)
        {
            cfg.Timer?.Dispose();
            cfg.Timer = null;
        }

        _subscriptions.Dispose();
        GC.SuppressFinalize(this);
    }
}

public class ParentsWakeupConfig
{
    public required SensorEntity AlarmSensor { get; set; }
    public required List<(InputBooleanEntity, LightEntity?)> BooleanLightPairs { get; set; }
    public IDisposable? Timer { get; set; }
}
