using System.Collections.Generic;
using System.Linq;
using System.Reactive.Disposables;
using System.Threading;
using NetDaemon.Extensions.Scheduler;
using Occurify;
using Occurify.Astro;
using Occurify.Extensions;
using Occurify.Reactive.Extensions;
using Occurify.TimeZones;

namespace HomeAssistantApps;

[NetDaemonApp]
public class ChristmasIndoor : IDisposable
{
    internal static readonly TimeSpan RotationInterval = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan OwnEffectEchoWindow = TimeSpan.FromSeconds(60);
    internal const int OverCabinetEndHour = NightMode.ScheduledStartHour;

    private readonly ILogger<ChristmasIndoor> _logger;
    private readonly IScheduler _scheduler;
    private readonly LightEntity _tree;
    private readonly SwitchEntity _topper;
    private readonly InputBooleanEntity _playlist;
    private readonly SelectEntity _mode;
    private readonly LightEntity _overCabinetLights;
    private readonly IHomeAssistantIdentity _identity;
    private readonly IPeriodTimeline _daylightPeriod;
    private readonly IPeriodTimeline _overCabinetEveningPeriod;
    private readonly CompositeDisposable _subscriptions = new();
    private readonly Lock _lock = new();

    private List<string> _effects = [];
    private int _effectIdx = -1;
    private string? _previousEffect;
    private string? _lastRequestedEffect;
    private DateTimeOffset? _lastRequestedAt;
    private bool _turnedOnOverCabinet;

    public ChristmasIndoor(
        ILogger<ChristmasIndoor> logger,
        Entities entities,
        IScheduler scheduler,
        IHomeAssistantIdentity identity)
        : this(
            logger,
            entities,
            scheduler,
            identity,
            AstroPeriods.LocalDaytimes,
            AstroInstants.LocalSunsets.To(TimeZoneInstants.DailyAt(hour: OverCabinetEndHour)))
    {
    }

    internal ChristmasIndoor(
        ILogger<ChristmasIndoor> logger,
        Entities entities,
        IScheduler scheduler,
        IHomeAssistantIdentity identity,
        IPeriodTimeline daylightPeriod,
        IPeriodTimeline overCabinetEveningPeriod)
    {
        _logger = logger;
        _scheduler = scheduler;
        _tree = entities.Light.ChristmasTree;
        _topper = entities.Switch.TreeTopper;
        _playlist = entities.InputBoolean.ChristmasTreePlaylist;
        _mode = entities.Select.Twinkly49bf39Mode;
        _overCabinetLights = entities.Light.OverCabinetChristmasLights;
        _identity = identity;
        _daylightPeriod = daylightPeriod;
        _overCabinetEveningPeriod = overCabinetEveningPeriod;

        if (_tree.Attributes?.EffectList is { Count: > 0 } initialEffects)
        {
            _effects = ShuffleEffects(initialEffects);
        }

        _subscriptions.Add(_scheduler.ScheduleCron("0 0 * * *", ReshuffleEffects));

        _subscriptions.Add(_scheduler.RunEvery(
            RotationInterval,
            _scheduler.Now + RotationInterval,
            RotateEffect));

        // Sync topper switch with tree power state independently of effect attribute changes
        _subscriptions.Add(_tree
            .StateChanges()
            .Subscribe(OnTreePowerStateChanged));

        // Track effect list updates and detect manual effect changes while the tree stays on
        _subscriptions.Add(_tree
            .StateAllChanges()
            .Subscribe(OnTreeStateAllChanged));

        // Pause NetDaemon playlist if user switches Twinkly out of movie mode (e.g., to solid color or native playlist)
        _subscriptions.Add(_mode
            .StateChanges()
            .Subscribe(OnTwinklyModeChanged));

        // Sunset-11 PM schedule for over-cabinet Christmas lights (active only when plug & Twinkly are available)
        _subscriptions.Add(_overCabinetEveningPeriod.SubscribeStartEnd(
            OnOverCabinetEveningStart,
            OnOverCabinetEveningEnd,
            _scheduler,
            includeCurrentSample: false));

        _subscriptions.Add(_overCabinetLights
            .StateChanges()
            .Subscribe(OnOverCabinetStateChanged));

        if (IsInOverCabinetEveningWindow() && IsOverCabinetSeasonActive() && _overCabinetLights.IsOff())
        {
            _logger.LogInformation("ChristmasIndoor: Starting within evening window; turning on over-cabinet Christmas lights");
            TurnOnOverCabinetLights();
        }

        _logger.LogInformation(
            "ChristmasIndoor: Ready (tree={TreeState}, playlist={Playlist}, mode={Mode}, effects={EffectCount}, overCabinet={OverCabinetState})",
            _tree.State, _playlist.State, _mode.State, _effects.Count, _overCabinetLights.State);
    }

    public void Dispose()
    {
        _subscriptions.Dispose();
        GC.SuppressFinalize(this);
    }

    internal static bool IsEntityAvailable(string? state) =>
        state is not null
        && (state.Equals("on", StringComparison.OrdinalIgnoreCase)
            || state.Equals("off", StringComparison.OrdinalIgnoreCase));

    private bool IsOverCabinetSeasonActive() =>
        IsEntityAvailable(_overCabinetLights.State) && IsEntityAvailable(_tree.State);

    private bool IsInOverCabinetEveningWindow() =>
        !_daylightPeriod.ContainsInstant(_scheduler.Now.UtcDateTime)
        && _overCabinetEveningPeriod.ContainsInstant(_scheduler.Now.UtcDateTime);

    private void OnOverCabinetEveningStart()
    {
        if (_scheduler.Now.LocalDateTime.Hour >= OverCabinetEndHour)
        {
            _logger.LogDebug(
                "ChristmasIndoor: Sunset occurred at or after {EndHour}:00; keeping over-cabinet Christmas lights off",
                OverCabinetEndHour);
            return;
        }

        if (!IsOverCabinetSeasonActive())
        {
            _logger.LogDebug(
                "ChristmasIndoor: Skipping sunset over-cabinet lights start (overCabinet={OverCabinetState}, tree={TreeState})",
                _overCabinetLights.State, _tree.State);
            return;
        }

        _logger.LogInformation("ChristmasIndoor: Evening schedule started; turning on over-cabinet Christmas lights");
        TurnOnOverCabinetLights();
    }

    private void OnOverCabinetEveningEnd()
    {
        if (!IsEntityAvailable(_overCabinetLights.State))
        {
            _turnedOnOverCabinet = false;
            return;
        }

        var shouldTurnOff = _overCabinetLights.IsOn()
            && (IsEntityAvailable(_tree.State) || _turnedOnOverCabinet);

        _turnedOnOverCabinet = false;

        if (!shouldTurnOff)
            return;

        _logger.LogInformation("ChristmasIndoor: Evening schedule ended; turning off over-cabinet Christmas lights");
        _overCabinetLights.TurnOff();
    }

    private void OnOverCabinetStateChanged(StateChange<LightEntity, EntityState<LightAttributes>> change)
    {
        if (string.Equals(change.New?.State, "off", StringComparison.OrdinalIgnoreCase))
        {
            var cameOnline = !IsEntityAvailable(change.Old?.State);
            if (cameOnline && IsInOverCabinetEveningWindow() && IsEntityAvailable(_tree.State))
            {
                _logger.LogInformation("ChristmasIndoor: Over-cabinet Christmas lights came online during evening window; turning on");
                TurnOnOverCabinetLights();
                return;
            }

            _turnedOnOverCabinet = false;
        }
    }

    private void TurnOnOverCabinetLights()
    {
        _turnedOnOverCabinet = true;
        _overCabinetLights.TurnOn();
    }

    private void ReshuffleEffects()
    {
        lock (_lock)
        {
            if (_effects.Count == 0)
                return;

            _effects = ShuffleEffects(_effects);
            _effectIdx = -1;
        }

        _logger.LogDebug("ChristmasIndoor: Reshuffled {EffectCount} effects at midnight", _effects.Count);
    }

    private void RotateEffect()
    {
        if (_tree.State != "on" || _playlist.State != "on")
            return;

        string? previousEffect;
        string nextEffect;
        lock (_lock)
        {
            if (_effects.Count == 0 && _tree.Attributes?.EffectList is { Count: > 0 } availableEffects)
            {
                _effects = ShuffleEffects(availableEffects);
                _effectIdx = -1;
            }

            if (_effects.Count == 0)
                return;

            previousEffect = _tree.Attributes?.Effect;
            _effectIdx = (_effectIdx + 1) % _effects.Count;

            if (_effects.Count > 1 && string.Equals(_effects[_effectIdx], previousEffect, StringComparison.Ordinal))
            {
                _effectIdx = (_effectIdx + 1) % _effects.Count;
            }

            nextEffect = _effects[_effectIdx];
            _previousEffect = previousEffect;
            _lastRequestedEffect = nextEffect;
            _lastRequestedAt = _scheduler.Now;
        }

        _logger.LogInformation("ChristmasIndoor: Rotating effect from {PreviousEffect} to {NextEffect}", previousEffect, nextEffect);
        _tree.TurnOn(effect: nextEffect);
    }

    private void OnTreePowerStateChanged(StateChange<LightEntity, EntityState<LightAttributes>> change)
    {
        if (change.New?.State == "on")
        {
            _logger.LogInformation("ChristmasIndoor: Tree turned on; turning on topper");
            _topper.TurnOn();
        }
        else if (change.New?.State == "off")
        {
            _logger.LogInformation("ChristmasIndoor: Tree turned off; turning off topper");
            _topper.TurnOff();
        }
    }

    private void OnTreeStateAllChanged(StateChange<LightEntity, EntityState<LightAttributes>> change)
    {
        if (change.New?.Attributes?.EffectList is { Count: > 0 } newEffectList)
        {
            var newSet = new HashSet<string>(newEffectList.Where(IsRotatableEffect), StringComparer.Ordinal);
            var listUpdated = false;
            var wasEmpty = false;

            lock (_lock)
            {
                wasEmpty = _effects.Count == 0;
                if (_effects.Count != newSet.Count || !newSet.SetEquals(_effects))
                {
                    _effects = ShuffleEffects(newSet);
                    _effectIdx = -1;
                    listUpdated = true;
                }
            }

            if (listUpdated)
            {
                _logger.LogInformation("ChristmasIndoor: Effect list updated ({EffectCount} effects); reshuffled", newSet.Count);
                if (wasEmpty)
                    return;
            }
        }

        // Only treat effect changes as manual overrides when the tree remained on
        if (change.Old?.State != "on" || change.New?.State != "on")
            return;

        if (_playlist.State != "on")
            return;

        var oldEffect = change.Old?.Attributes?.Effect;
        var newEffect = change.New?.Attributes?.Effect;
        if (string.Equals(newEffect, oldEffect, StringComparison.Ordinal))
            return;

        var context = change.New?.Context;
        var userId = context?.UserId;
        if (_identity.IsSelf(context))
            return;

        if (IsRecentOwnEffectTransition(oldEffect, newEffect, userId))
        {
            if (!string.IsNullOrEmpty(userId))
            {
                var currentUserId = _identity.CurrentUserId;
                if (string.IsNullOrEmpty(currentUserId))
                {
                    _logger.LogDebug(
                        "ChristmasIndoor: Effect change to {Effect} matched recent rotation while NetDaemon identity is unresolved (Context.UserId={UserId})",
                        newEffect, userId);
                }
                else if (!string.Equals(userId, currentUserId, StringComparison.Ordinal))
                {
                    _logger.LogWarning(
                        "ChristmasIndoor: Effect change to {Effect} matched recent rotation, but Context.UserId ({UserId}) does not match resolved NetDaemon user ID ({CurrentUserId})",
                        newEffect, userId, currentUserId);
                }
            }

            return;
        }

        string? lastRequestedEffect;
        lock (_lock)
        {
            lastRequestedEffect = _lastRequestedEffect;
        }

        _logger.LogInformation(
            "ChristmasIndoor: Effect changed manually from {OldEffect} to {NewEffect} (userId={UserId}, parentId={ParentId}, lastRequested={LastRequestedEffect}); turning off playlist",
            oldEffect, newEffect, userId, context?.ParentId, lastRequestedEffect);
        _playlist.TurnOff();
    }

    private void OnTwinklyModeChanged(StateChange<SelectEntity, EntityState<SelectAttributes>> change)
    {
        if (_tree.State != "on" || _playlist.State != "on" || string.IsNullOrEmpty(_identity.CurrentUserId))
            return;

        if (!string.Equals(change.Old?.State, "movie", StringComparison.OrdinalIgnoreCase))
            return;

        var newMode = change.New?.State;
        if (string.IsNullOrWhiteSpace(newMode)
            || newMode.Equals("movie", StringComparison.OrdinalIgnoreCase)
            || newMode.Equals("off", StringComparison.OrdinalIgnoreCase)
            || newMode.Equals("unavailable", StringComparison.OrdinalIgnoreCase)
            || newMode.Equals("unknown", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var context = change.New?.Context;
        if (_identity.IsSelf(context))
            return;

        _logger.LogInformation(
            "ChristmasIndoor: Twinkly mode changed manually from {OldMode} to {NewMode} (userId={UserId}, parentId={ParentId}); turning off playlist",
            change.Old?.State, newMode, context?.UserId, context?.ParentId);
        _playlist.TurnOff();
    }

    private bool IsRecentOwnEffectTransition(string? oldEffect, string? newEffect, string? userId)
    {
        lock (_lock)
        {
            if (_lastRequestedEffect is null
                || _lastRequestedAt is null
                || (_scheduler.Now - _lastRequestedAt.Value) > OwnEffectEchoWindow)
            {
                return false;
            }

            // Direct echo of our own TurnOn(effect: _lastRequestedEffect), regardless of user ID mismatch or null poll context
            if (string.Equals(newEffect, _lastRequestedEffect, StringComparison.Ordinal))
                return true;

            // Transient revert from an in-flight Twinkly coordinator poll completing right after TurnOn
            if (userId is null
                && _previousEffect is not null
                && string.Equals(oldEffect, _lastRequestedEffect, StringComparison.Ordinal)
                && string.Equals(newEffect, _previousEffect, StringComparison.Ordinal))
            {
                return true;
            }

            return false;
        }
    }

    internal static bool IsRotatableEffect(string? effect) =>
        !string.IsNullOrWhiteSpace(effect)
        && !effect.Equals("off", StringComparison.OrdinalIgnoreCase);

    private static List<string> ShuffleEffects(IEnumerable<string> effects)
    {
        var list = effects
            .Where(IsRotatableEffect)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        Random.Shared.Shuffle(list);
        return [.. list];
    }
}
