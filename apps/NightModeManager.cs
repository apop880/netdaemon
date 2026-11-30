using System.Reactive.Disposables;
using NetDaemon.Extensions.Scheduler;

namespace HomeAssistantApps;

/// <summary>
/// Manages automatic activation and fail-safe deactivation of <c>input_boolean.night_mode</c>.
/// </summary>
[NetDaemonApp]
public class NightModeManager : IDisposable
{
    private readonly ILogger<NightModeManager> _logger;
    private readonly Entities _entities;
    private readonly NightMode _nightMode;
    private readonly CompositeDisposable _subscriptions = new();

    public NightModeManager(
        ILogger<NightModeManager> logger,
        IScheduler scheduler,
        Entities entities,
        NightMode nightMode)
    {
        _logger = logger;
        _entities = entities;
        _nightMode = nightMode;

        _subscriptions.Add(scheduler.ScheduleCron($"0 {NightMode.ScheduledStartHour} * * *", OnScheduledStart));
        _subscriptions.Add(scheduler.ScheduleCron($"0 {NightMode.FailsafeEndHour} * * *", OnFailsafeEnd));

        _logger.LogInformation(
            "NightModeManager: Ready (nightMode={State}, scheduledStart={StartHour}:00, failsafeEnd={EndHour}:00)",
            _nightMode.IsActive ? "on" : "off",
            NightMode.ScheduledStartHour,
            NightMode.FailsafeEndHour);
    }

    private void OnScheduledStart()
    {
        if (_entities.InputBoolean.VacationMode.IsOn())
        {
            _logger.LogInformation(
                "NightModeManager: Skipping {Hour}:00 activation — vacation mode is on",
                NightMode.ScheduledStartHour);
            return;
        }

        _nightMode.TurnOn($"scheduled {NightMode.ScheduledStartHour}:00 start");
    }

    private void OnFailsafeEnd()
    {
        if (!_nightMode.IsActive)
        {
            return;
        }

        _nightMode.TurnOff($"{NightMode.FailsafeEndHour}:00 fail-safe");
    }

    public void Dispose()
    {
        _subscriptions.Dispose();
        GC.SuppressFinalize(this);
    }
}
