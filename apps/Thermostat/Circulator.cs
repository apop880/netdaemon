using System.Linq;
using System.Reactive.Disposables;

namespace HomeAssistantApps;

public enum CirculatorMode
{
    Off,
    Recirculate,
    Fireplace
}

[NetDaemonApp]
public class Circulator : IDisposable
{
    internal static readonly TimeSpan RecirculateOnDuration = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan RecirculateOffDuration = TimeSpan.FromMinutes(45);
    internal static readonly TimeSpan PostCoolingCooldown = TimeSpan.FromMinutes(60);
    internal static readonly TimeSpan FireplaceTimeout = TimeSpan.FromHours(4);
    internal static readonly TimeSpan MinFanOffDuration = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan UnavailableRetryDelay = TimeSpan.FromMinutes(1);

    private const string DefaultOffOption = "Off";

    private readonly ILogger<Circulator> _logger;
    private readonly IScheduler _scheduler;
    private readonly HomeMode _homeMode;
    private readonly Notify _notify;
    private readonly InputSelectEntity _circulator;
    private readonly ClimateEntity _thermostat;
    private readonly CompositeDisposable _subscriptions = new();

    private IDisposable? _cycleTimer;
    private IDisposable? _fanAutoRetryTimer;
    private IDisposable? _fireplaceTimeoutTimer;
    private DateTimeOffset? _lastCoolingEndedAt;
    private DateTimeOffset? _lastFireplaceEndedAt;
    private DateTimeOffset? _lastFanStoppedAt;
    private string? _lastCommandedFanMode;
    private string? _lastKnownHvacAction;
    private bool _wasThermostatUnavailable;
    private bool _wasPausedByHomeMode;
    private bool _fireplaceFanActivated;
    private CirculatorMode _currentMode;

    public Circulator(
        ILogger<Circulator> logger,
        IScheduler scheduler,
        Entities entities,
        HomeMode homeMode,
        Notify notify)
    {
        _logger = logger;
        _scheduler = scheduler;
        _homeMode = homeMode;
        _notify = notify;
        _circulator = entities.InputSelect.Circulator;
        _thermostat = entities.Climate.Thermostat73Ca44;
        _currentMode = ParseMode(_circulator.State) ?? CirculatorMode.Off;
        _wasThermostatUnavailable = IsThermostatUnavailable();
        _lastKnownHvacAction = _wasThermostatUnavailable ? null : _thermostat.Attributes?.HvacAction;
        _wasPausedByHomeMode = IsPausedByHomeMode;

        _subscriptions.Add(
            _circulator
                .StateChanges()
                .Subscribe(s => OnCirculatorModeChanged(s.New?.State)));

        _subscriptions.Add(
            _thermostat
                .StateAllChanges()
                .Subscribe(s => OnThermostatChanged(
                    s.New?.State,
                    s.New?.Attributes?.FanMode,
                    s.Old?.Attributes?.FanMode,
                    s.New?.Attributes?.HvacAction,
                    s.Old?.Attributes?.HvacAction)));

        _subscriptions.Add(
            _homeMode.Current
                .Subscribe(OnHomeModeChanged));

        _logger.LogInformation(
            "Circulator: Service is ready (mode={Mode}, homeMode={HomeMode})",
            _currentMode, _homeMode.CurrentValue);

        ApplyCurrentMode(isStartup: true);
    }

    internal static CirculatorMode? ParseMode(string? state)
    {
        if (string.IsNullOrWhiteSpace(state)
            || state.Equals("unavailable", StringComparison.OrdinalIgnoreCase)
            || state.Equals("unknown", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return state.Trim().ToLowerInvariant() switch
        {
            "off" => CirculatorMode.Off,
            "recirculate" => CirculatorMode.Recirculate,
            "fireplace" => CirculatorMode.Fireplace,
            _ => null
        };
    }

    internal static bool IsActiveHvac(string? hvacAction) =>
        hvacAction is not null
        && (hvacAction.Equals("heating", StringComparison.OrdinalIgnoreCase)
            || hvacAction.Equals("cooling", StringComparison.OrdinalIgnoreCase)
            || hvacAction.Equals("preheating", StringComparison.OrdinalIgnoreCase)
            || hvacAction.Equals("drying", StringComparison.OrdinalIgnoreCase)
            || hvacAction.Equals("defrosting", StringComparison.OrdinalIgnoreCase));

    internal static bool IsCooling(string? hvacAction) =>
        hvacAction is not null && hvacAction.Equals("cooling", StringComparison.OrdinalIgnoreCase);

    internal static bool IsFanRunningHvacAction(string? hvacAction) =>
        IsActiveHvac(hvacAction)
        || (hvacAction is not null && hvacAction.Equals("fan", StringComparison.OrdinalIgnoreCase));

    internal static bool IsPausedHomeMode(HomeModeState mode) =>
        mode is HomeModeState.Away or HomeModeState.Vacation;

    private bool IsPausedByHomeMode => IsPausedHomeMode(_homeMode.CurrentValue);

    private static bool IsUnavailableState(string? state) =>
        string.IsNullOrWhiteSpace(state)
        || state.Equals("unavailable", StringComparison.OrdinalIgnoreCase)
        || state.Equals("unknown", StringComparison.OrdinalIgnoreCase);

    private bool IsThermostatUnavailable() => IsUnavailableState(_thermostat.State);

    private bool IsFanCurrentlyOn()
    {
        if (string.Equals(_lastCommandedFanMode, "auto", StringComparison.OrdinalIgnoreCase))
            return false;

        if (string.Equals(_lastCommandedFanMode, "on", StringComparison.OrdinalIgnoreCase))
            return true;

        return string.Equals(_thermostat.Attributes?.FanMode, "on", StringComparison.OrdinalIgnoreCase);
    }

    private TimeSpan GetRemainingCooldown(DateTimeOffset? endedAt, TimeSpan duration)
    {
        if (endedAt is null)
            return TimeSpan.Zero;

        var elapsed = _scheduler.Now - endedAt.Value;
        var remaining = duration - elapsed;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    private TimeSpan GetRemainingPostCoolingCooldown() =>
        GetRemainingCooldown(_lastCoolingEndedAt, PostCoolingCooldown);

    private TimeSpan GetRemainingPostFireplaceCooldown() =>
        GetRemainingCooldown(_lastFireplaceEndedAt, RecirculateOffDuration);

    private TimeSpan GetRemainingFanOffGuard() =>
        GetRemainingCooldown(_lastFanStoppedAt, MinFanOffDuration);

    private (TimeSpan Delay, string Reason) GetRecirculateFanOnDelay()
    {
        var delay = TimeSpan.Zero;
        var reason = string.Empty;

        var postCool = GetRemainingPostCoolingCooldown();
        if (postCool > delay)
        {
            delay = postCool;
            reason = "post-cooling cooldown";
        }

        var postFireplace = GetRemainingPostFireplaceCooldown();
        if (postFireplace > delay)
        {
            delay = postFireplace;
            reason = "post-fireplace rest";
        }

        if (!IsFanCurrentlyOn())
        {
            var fanOffGuard = GetRemainingFanOffGuard();
            if (fanOffGuard > delay)
            {
                delay = fanOffGuard;
                reason = "fan short-cycle guard";
            }
        }

        return (delay, reason);
    }

    private void RecordFanStopped(string reason)
    {
        _lastFanStoppedAt = _scheduler.Now;
        _logger.LogDebug("Circulator: Recorded fan stop at {Time} ({Reason})", _lastFanStoppedAt, reason);
    }

    private void RecordFireplaceEnded()
    {
        if (!_fireplaceFanActivated)
            return;

        _fireplaceFanActivated = false;
        _lastFireplaceEndedAt = _scheduler.Now;
        _logger.LogDebug("Circulator: Recorded Fireplace end at {Time}", _lastFireplaceEndedAt);
    }

    private string ResolveOffOption() =>
        _circulator.Attributes?.Options?
            .FirstOrDefault(o => o.Equals(DefaultOffOption, StringComparison.OrdinalIgnoreCase))
        ?? DefaultOffOption;

    private void OnCirculatorModeChanged(string? newState)
    {
        var parsedMode = ParseMode(newState);
        if (parsedMode is null)
        {
            _logger.LogWarning("Circulator: Ignoring unrecognized or transient circulator state '{State}'", newState);
            return;
        }

        if (parsedMode.Value == _currentMode)
            return;

        var previousMode = _currentMode;
        _currentMode = parsedMode.Value;
        _logger.LogInformation("Circulator: Mode changed from {PreviousMode} to {NewMode}", previousMode, _currentMode);

        if (previousMode == CirculatorMode.Fireplace)
            RecordFireplaceEnded();

        ApplyCurrentMode(isStartup: false);
    }

    private void ApplyCurrentMode(bool isStartup)
    {
        CancelCycleTimer();
        CancelFanAutoRetryTimer();
        CancelFireplaceTimeout();

        switch (_currentMode)
        {
            case CirculatorMode.Off:
                if (!isStartup)
                    EnsureFanAuto();
                break;

            case CirculatorMode.Recirculate:
                StartRecirculate();
                break;

            case CirculatorMode.Fireplace:
                StartFireplace();
                break;
        }
    }

    private void StartRecirculate()
    {
        if (IsPausedByHomeMode)
        {
            _logger.LogInformation("Circulator: Recirculate paused because Home Mode is {HomeMode}", _homeMode.CurrentValue);
            EnsureFanAuto();
            return;
        }

        var hvacAction = _thermostat.Attributes?.HvacAction;
        if (!IsThermostatUnavailable() && IsActiveHvac(hvacAction))
        {
            _logger.LogInformation("Circulator: Deferring Recirculate until HVAC '{Action}' completes", hvacAction);
            if (IsCooling(hvacAction))
                EnsureFanAuto();
            return;
        }

        var (cooldown, reason) = GetRecirculateFanOnDelay();
        if (cooldown > TimeSpan.Zero)
        {
            _logger.LogInformation(
                "Circulator: Waiting {Minutes:F1} min ({Reason}) before starting Recirculate",
                cooldown.TotalMinutes, reason);
            EnsureFanAuto();
            ScheduleRecirculatePhase(turnFanOn: true, cooldown);
            return;
        }

        RunRecirculatePhase(turnFanOn: true);
    }

    private void StartFireplace()
    {
        if (IsPausedByHomeMode)
        {
            TurnOffFireplace($"Home Mode is {_homeMode.CurrentValue}");
            return;
        }

        _logger.LogInformation(
            "Circulator: Starting Fireplace mode (continuous fan, {Hours:0}h auto-off timeout)",
            FireplaceTimeout.TotalHours);

        EnsureFanOnForFireplace();

        _fireplaceTimeoutTimer = _scheduler.Schedule(FireplaceTimeout, () =>
        {
            if (_currentMode != CirculatorMode.Fireplace)
                return;

            TurnOffFireplace($"{FireplaceTimeout.TotalHours:0}-hour timeout reached");
        });
    }

    private void EnsureFanOnForFireplace()
    {
        CancelCycleTimer();

        if (_currentMode != CirculatorMode.Fireplace || IsPausedByHomeMode)
            return;

        if (IsThermostatUnavailable())
        {
            _logger.LogWarning(
                "Circulator: Thermostat is '{State}'; retrying Fireplace fan 'on' in {Delay} min",
                _thermostat.State, UnavailableRetryDelay.TotalMinutes);
            _cycleTimer = _scheduler.Schedule(UnavailableRetryDelay, EnsureFanOnForFireplace);
            return;
        }

        if (!IsFanCurrentlyOn())
        {
            var remainingGuard = GetRemainingFanOffGuard();
            if (remainingGuard > TimeSpan.Zero)
            {
                _logger.LogInformation(
                    "Circulator: Deferring Fireplace fan ON for {Minutes:F1} min (fan short-cycle guard)",
                    remainingGuard.TotalMinutes);
                _cycleTimer = _scheduler.Schedule(remainingGuard, EnsureFanOnForFireplace);
                return;
            }
        }

        CancelFanAutoRetryTimer();
        SetFanModeIfNeeded("on");
        _fireplaceFanActivated = true;
        _lastFireplaceEndedAt = null;
    }

    private void TurnOffFireplace(string reason)
    {
        CancelCycleTimer();
        CancelFanAutoRetryTimer();
        CancelFireplaceTimeout();
        RecordFireplaceEnded();
        _currentMode = CirculatorMode.Off;

        _logger.LogInformation("Circulator: Turning off Fireplace mode ({Reason})", reason);
        EnsureFanAuto();
        _circulator.SelectOption(ResolveOffOption());
        _notify.All($"Fireplace circulator mode turned off ({reason}).", title: "Circulator");
    }

    private void OnThermostatChanged(
        string? newState,
        string? newFanMode,
        string? oldFanMode,
        string? newHvacAction,
        string? oldHvacAction)
    {
        if (IsUnavailableState(newState))
        {
            if (!_wasThermostatUnavailable)
            {
                _logger.LogDebug(
                    "Circulator: Thermostat became '{State}' (last known HVAC action: '{Action}')",
                    newState, _lastKnownHvacAction);
                _wasThermostatUnavailable = true;
                _lastCommandedFanMode = null;
            }
            return;
        }

        var wasUnavailable = _wasThermostatUnavailable;
        var effectiveOldHvacAction = wasUnavailable
            ? _lastKnownHvacAction
            : oldHvacAction ?? _lastKnownHvacAction;

        _wasThermostatUnavailable = false;
        _lastKnownHvacAction = newHvacAction;

        if (_lastCommandedFanMode is not null
            && string.Equals(newFanMode, _lastCommandedFanMode, StringComparison.OrdinalIgnoreCase))
        {
            _lastCommandedFanMode = null;
        }

        if (!wasUnavailable
            && string.Equals(oldFanMode, "on", StringComparison.OrdinalIgnoreCase)
            && string.Equals(newFanMode, "auto", StringComparison.OrdinalIgnoreCase))
        {
            RecordFanStopped("thermostat fan mode changed to auto");
        }

        var hvacActionChanged = !string.Equals(newHvacAction, effectiveOldHvacAction, StringComparison.OrdinalIgnoreCase);
        if (hvacActionChanged)
        {
            if (IsFanRunningHvacAction(effectiveOldHvacAction) && !IsFanRunningHvacAction(newHvacAction))
            {
                RecordFanStopped($"HVAC action changed from '{effectiveOldHvacAction}' to '{newHvacAction}'");
            }

            OnHvacActionChanged(newHvacAction, effectiveOldHvacAction);
        }
        else if (wasUnavailable
            && _currentMode == CirculatorMode.Recirculate
            && !IsPausedByHomeMode
            && !IsActiveHvac(newHvacAction)
            && _cycleTimer is null)
        {
            _logger.LogInformation("Circulator: Thermostat recovered while Recirculate had no active timer — restarting cycle");
            StartRecirculate();
        }
    }

    private void OnHvacActionChanged(string? newHvacAction, string? oldHvacAction)
    {
        if (IsCooling(oldHvacAction) && !IsCooling(newHvacAction))
        {
            _lastCoolingEndedAt = _scheduler.Now;
            _logger.LogDebug("Circulator: Recorded cooling end at {Time}", _lastCoolingEndedAt);
        }

        if (_currentMode != CirculatorMode.Recirculate || IsPausedByHomeMode)
            return;

        if (IsActiveHvac(newHvacAction))
        {
            CancelCycleTimer();
            if (IsCooling(newHvacAction))
            {
                _logger.LogInformation("Circulator: HVAC cooling started — pausing Recirculate and setting fan to auto");
                EnsureFanAuto();
            }
            else
            {
                _logger.LogInformation("Circulator: HVAC '{Action}' started — pausing Recirculate cycle", newHvacAction);
            }
        }
        else if (IsActiveHvac(oldHvacAction))
        {
            CancelCycleTimer();
            EnsureFanAuto();

            var baseCooldown = IsCooling(oldHvacAction) ? PostCoolingCooldown : RecirculateOffDuration;
            var remainingPostCool = GetRemainingPostCoolingCooldown();
            var cooldown = remainingPostCool > baseCooldown ? remainingPostCool : baseCooldown;

            _logger.LogInformation(
                "Circulator: HVAC '{OldAction}' ended — waiting {Minutes:F0} min before next Recirculate cycle",
                oldHvacAction, cooldown.TotalMinutes);
            ScheduleRecirculatePhase(turnFanOn: true, cooldown);
        }
    }

    private void OnHomeModeChanged(HomeModeState mode)
    {
        var isPaused = IsPausedHomeMode(mode);
        var wasPaused = _wasPausedByHomeMode;
        _wasPausedByHomeMode = isPaused;

        if (isPaused)
        {
            if (_currentMode == CirculatorMode.Recirculate && !wasPaused)
            {
                _logger.LogInformation("Circulator: Pausing Recirculate (Home Mode changed to {Mode})", mode);
                CancelCycleTimer();
                EnsureFanAuto();
            }
            else if (_currentMode == CirculatorMode.Fireplace)
            {
                TurnOffFireplace($"Home Mode changed to {mode}");
            }
        }
        else if (wasPaused && _currentMode == CirculatorMode.Recirculate)
        {
            _logger.LogInformation("Circulator: Resuming Recirculate (Home Mode changed to {Mode})", mode);
            CancelFanAutoRetryTimer();
            StartRecirculate();
        }
    }

    private void ScheduleRecirculatePhase(bool turnFanOn, TimeSpan delay)
    {
        CancelCycleTimer();
        _cycleTimer = _scheduler.Schedule(delay, () => RunRecirculatePhase(turnFanOn));
    }

    private void RunRecirculatePhase(bool turnFanOn)
    {
        CancelCycleTimer();

        if (_currentMode != CirculatorMode.Recirculate || IsPausedByHomeMode)
            return;

        if (IsThermostatUnavailable())
        {
            _logger.LogWarning(
                "Circulator: Thermostat is '{State}'; retrying Recirculate fan '{Target}' in {Delay} min",
                _thermostat.State, turnFanOn ? "on" : "auto", UnavailableRetryDelay.TotalMinutes);
            ScheduleRecirculatePhase(turnFanOn, UnavailableRetryDelay);
            return;
        }

        var hvacAction = _thermostat.Attributes?.HvacAction;
        if (IsActiveHvac(hvacAction))
        {
            _logger.LogDebug("Circulator: Skipping Recirculate phase while HVAC is '{Action}'", hvacAction);
            return;
        }

        if (turnFanOn)
        {
            var (cooldown, reason) = GetRecirculateFanOnDelay();
            if (cooldown > TimeSpan.Zero)
            {
                _logger.LogInformation(
                    "Circulator: Deferring Recirculate fan ON for {Minutes:F1} min ({Reason})",
                    cooldown.TotalMinutes, reason);
                EnsureFanAuto();
                ScheduleRecirculatePhase(turnFanOn: true, cooldown);
                return;
            }

            CancelFanAutoRetryTimer();
            SetFanModeIfNeeded("on");
            _logger.LogInformation("Circulator: Recirculate fan ON for {Minutes} min", RecirculateOnDuration.TotalMinutes);
            ScheduleRecirculatePhase(turnFanOn: false, RecirculateOnDuration);
        }
        else
        {
            SetFanModeIfNeeded("auto");
            _logger.LogInformation("Circulator: Recirculate fan AUTO for {Minutes} min", RecirculateOffDuration.TotalMinutes);
            ScheduleRecirculatePhase(turnFanOn: true, RecirculateOffDuration);
        }
    }

    private void EnsureFanAuto()
    {
        CancelFanAutoRetryTimer();

        if (IsThermostatUnavailable())
        {
            _logger.LogWarning(
                "Circulator: Thermostat is '{State}'; retrying fan 'auto' in {Delay} min",
                _thermostat.State, UnavailableRetryDelay.TotalMinutes);
            _fanAutoRetryTimer = _scheduler.Schedule(UnavailableRetryDelay, () =>
            {
                _fanAutoRetryTimer = null;
                if (_currentMode == CirculatorMode.Fireplace)
                    return;
                EnsureFanAuto();
            });
            return;
        }

        SetFanModeIfNeeded("auto");
    }

    private void SetFanModeIfNeeded(string desiredFanMode)
    {
        var currentFanMode = _thermostat.Attributes?.FanMode;
        var isAlreadyAtDesired =
            string.Equals(currentFanMode, desiredFanMode, StringComparison.OrdinalIgnoreCase)
            && (_lastCommandedFanMode is null
                || string.Equals(_lastCommandedFanMode, desiredFanMode, StringComparison.OrdinalIgnoreCase));

        if (isAlreadyAtDesired)
        {
            _logger.LogDebug("Circulator: Thermostat fan mode is already '{FanMode}'", desiredFanMode);
            return;
        }

        var wasCommandedAuto = string.Equals(_lastCommandedFanMode, "auto", StringComparison.OrdinalIgnoreCase);
        var wasOn = string.Equals(currentFanMode, "on", StringComparison.OrdinalIgnoreCase)
            || string.Equals(_lastCommandedFanMode, "on", StringComparison.OrdinalIgnoreCase)
            || IsFanRunningHvacAction(_thermostat.Attributes?.HvacAction);

        _logger.LogInformation("Circulator: Setting thermostat fan mode from '{Current}' to '{Desired}'", currentFanMode, desiredFanMode);
        _lastCommandedFanMode = desiredFanMode;
        _thermostat.SetFanMode(desiredFanMode);

        if (string.Equals(desiredFanMode, "auto", StringComparison.OrdinalIgnoreCase) && wasOn && !wasCommandedAuto)
        {
            RecordFanStopped("fan mode set to auto");
        }
    }

    private void CancelCycleTimer()
    {
        _cycleTimer?.Dispose();
        _cycleTimer = null;
    }

    private void CancelFanAutoRetryTimer()
    {
        _fanAutoRetryTimer?.Dispose();
        _fanAutoRetryTimer = null;
    }

    private void CancelFireplaceTimeout()
    {
        _fireplaceTimeoutTimer?.Dispose();
        _fireplaceTimeoutTimer = null;
    }

    public void Dispose()
    {
        CancelCycleTimer();
        CancelFanAutoRetryTimer();
        CancelFireplaceTimeout();
        _subscriptions.Dispose();
        GC.SuppressFinalize(this);
    }
}
