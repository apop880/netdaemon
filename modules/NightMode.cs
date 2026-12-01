using System.Reactive.Subjects;

namespace HomeAssistantApps.modules;

/// <summary>
/// Centralized facade over <c>input_boolean.night_mode</c> shared across automations.
/// </summary>
public class NightMode : IDisposable
{
    public const int ScheduledStartHour = 23;
    public const int WakeupCutoffHour = 9;
    public const int FailsafeEndHour = 10;

    private readonly ILogger<NightMode> _logger;
    private readonly InputBooleanEntity _entity;
    private readonly BehaviorSubject<bool> _subject;
    private readonly IDisposable _subscription;

    public IObservable<bool> Changes { get; }

    public bool IsActive => _subject.Value;

    public NightMode(ILogger<NightMode> logger, Entities entities)
    {
        _logger = logger;
        _entity = entities.InputBoolean.NightMode;
        _subject = new BehaviorSubject<bool>(_entity.IsOn());

        _subscription = _entity
            .StateChanges()
            .Where(s => s.New?.State is "on" or "off")
            .Select(s => s.New!.State == "on")
            .DistinctUntilChanged()
            .Subscribe(_subject);

        Changes = _subject.DistinctUntilChanged().Skip(1);
    }

    public void TurnOn(string? reason = null)
    {
        if (_entity.IsOn())
        {
            _logger.LogDebug("NightMode: Already on — skipping TurnOn ({Reason})", reason ?? "unspecified");
            return;
        }

        _logger.LogInformation("NightMode: Turning on ({Reason})", reason ?? "unspecified");
        _entity.TurnOn();
    }

    public void TurnOff(string? reason = null)
    {
        if (_entity.IsOff())
        {
            _logger.LogDebug("NightMode: Already off — skipping TurnOff ({Reason})", reason ?? "unspecified");
            return;
        }

        _logger.LogInformation("NightMode: Turning off ({Reason})", reason ?? "unspecified");
        _entity.TurnOff();
    }

    public void Dispose()
    {
        _subscription.Dispose();
        _subject.Dispose();
        GC.SuppressFinalize(this);
    }
}
