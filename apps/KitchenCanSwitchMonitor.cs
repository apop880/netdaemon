using System.Collections.Generic;
using System.Linq;
using System.Reactive.Disposables;

namespace HomeAssistantApps;

[NetDaemonApp]
public sealed class KitchenCanSwitchMonitor : IDisposable
{
    internal const string NotificationTitle = "Kitchen Can Switch";
    internal static readonly TimeSpan BatchWindow = TimeSpan.FromSeconds(5);

    private readonly ILogger<KitchenCanSwitchMonitor> _logger;
    private readonly IScheduler _scheduler;
    private readonly Notify _notify;
    private readonly object _gate = new();
    private readonly CompositeDisposable _subscriptions = new();
    private readonly List<MonitoredDevice> _devices;
    private readonly Dictionary<string, PendingDeviceChange> _pendingChanges = new();

    private IDisposable? _batchTimer;
    private bool _disposed;

    public KitchenCanSwitchMonitor(
        ILogger<KitchenCanSwitchMonitor> logger,
        IScheduler scheduler,
        Entities entities,
        Notify notify)
    {
        _logger = logger;
        _scheduler = scheduler;
        _notify = notify;

        _devices =
        [
            new MonitoredDevice(
                "Kitchen Can Switch",
                [entities.Light.KitchenCanSwitchRedLed, entities.Light.KitchenCanSwitchWhiteLed]),
            new MonitoredDevice("Kitchen Can 1", [entities.Light.KitchenCan1]),
            new MonitoredDevice("Kitchen Can 2", [entities.Light.KitchenCan2]),
            new MonitoredDevice("Kitchen Can 3", [entities.Light.KitchenCan3])
        ];

        foreach (var device in _devices)
        {
            device.InitializeFromCurrentState();

            if (device.IsAvailable == false)
            {
                _logger.LogWarning(
                    "KitchenCanSwitchMonitor: {Device} is already unavailable at startup ({States})",
                    device.Name,
                    device.FormatEntityStates());
            }

            foreach (var entity in device.Entities)
            {
                var trackedDevice = device;
                var trackedEntity = entity;
                _subscriptions.Add(
                    trackedEntity
                        .StateChanges()
                        .Subscribe(change => OnEntityStateChanged(trackedDevice, trackedEntity.EntityId, change.Old?.State, change.New?.State)));
            }
        }

        _logger.LogInformation(
            "KitchenCanSwitchMonitor: Monitoring {Count} targets ({Targets})",
            _devices.Count,
            string.Join(", ", _devices.Select(d => d.Name)));
    }

    internal static bool IsUnavailableState(string? state) =>
        string.IsNullOrWhiteSpace(state)
        || state.Equals("unavailable", StringComparison.OrdinalIgnoreCase)
        || state.Equals("unknown", StringComparison.OrdinalIgnoreCase);

    internal static string FormatDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.FromSeconds(1))
        {
            return "<1s";
        }

        var totalSeconds = (long)Math.Round(duration.TotalSeconds, MidpointRounding.AwayFromZero);
        var hours = totalSeconds / 3600;
        var minutes = (totalSeconds % 3600) / 60;
        var seconds = totalSeconds % 60;

        if (hours > 0)
        {
            return minutes > 0 ? $"{hours}h {minutes}m" : $"{hours}h";
        }

        if (minutes > 0)
        {
            return seconds > 0 ? $"{minutes}m {seconds}s" : $"{minutes}m";
        }

        return $"{seconds}s";
    }

    private void OnEntityStateChanged(MonitoredDevice device, string entityId, string? oldState, string? newState)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var previousAvailable = device.IsAvailable;
            var currentAvailable = device.UpdateEntityState(entityId, newState);

            if (currentAvailable is null)
            {
                return;
            }

            if (previousAvailable is null)
            {
                if (!currentAvailable.Value)
                {
                    _logger.LogWarning(
                        "KitchenCanSwitchMonitor: {Device} initialized as unavailable ({EntityId}: {OldState} -> {NewState})",
                        device.Name,
                        entityId,
                        oldState ?? "null",
                        newState ?? "null");
                }

                return;
            }

            if (previousAvailable.Value == currentAvailable.Value)
            {
                return;
            }

            var now = _scheduler.Now;
            TimeSpan? outageDuration = null;

            if (!currentAvailable.Value)
            {
                device.UnavailableSince = now;
                _logger.LogWarning(
                    "KitchenCanSwitchMonitor: {Device} became unavailable ({EntityId}: {OldState} -> {NewState})",
                    device.Name,
                    entityId,
                    oldState ?? "null",
                    newState ?? "null");
            }
            else
            {
                if (device.UnavailableSince.HasValue)
                {
                    outageDuration = now - device.UnavailableSince.Value;
                    device.UnavailableSince = null;
                }

                _logger.LogInformation(
                    "KitchenCanSwitchMonitor: {Device} became available again ({EntityId}: {OldState} -> {NewState}, outage: {Outage})",
                    device.Name,
                    entityId,
                    oldState ?? "null",
                    newState ?? "null",
                    outageDuration.HasValue ? FormatDuration(outageDuration.Value) : "unknown");
            }

            if (!_pendingChanges.TryGetValue(device.Name, out var pending))
            {
                pending = new PendingDeviceChange
                {
                    Name = device.Name,
                    StartedAvailable = previousAvailable.Value,
                    CurrentAvailable = currentAvailable.Value
                };
                _pendingChanges[device.Name] = pending;
            }

            pending.CurrentAvailable = currentAvailable.Value;
            if (!currentAvailable.Value)
            {
                pending.UnavailableCount++;
            }
            else
            {
                pending.AvailableCount++;
                pending.LastOutageDuration = outageDuration;
            }

            _batchTimer ??= _scheduler.Schedule(BatchWindow, FlushPendingNotifications);
        }
    }

    private void FlushPendingNotifications()
    {
        string? message;
        lock (_gate)
        {
            _batchTimer = null;

            if (_disposed || _pendingChanges.Count == 0)
            {
                return;
            }

            message = BuildNotificationMessage();
            _pendingChanges.Clear();
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        _logger.LogInformation("KitchenCanSwitchMonitor: Sending notification: {Message}", message.Replace('\n', ' '));
        _notify.Alex(message, title: NotificationTitle, tag: string.Empty);
    }

    private string BuildNotificationMessage()
    {
        List<string> unavailable = [];
        List<string> flickered = [];
        List<string> recovered = [];

        foreach (var device in _devices)
        {
            if (!_pendingChanges.TryGetValue(device.Name, out var entry))
            {
                continue;
            }

            if (!entry.CurrentAvailable)
            {
                if (!entry.StartedAvailable)
                {
                    unavailable.Add($"{entry.Name} (briefly recovered, now unavailable)");
                }
                else if (entry.UnavailableCount > 1)
                {
                    unavailable.Add($"{entry.Name} (flapped {entry.UnavailableCount}x, now unavailable)");
                }
                else
                {
                    unavailable.Add(entry.Name);
                }
            }
            else if (entry.StartedAvailable)
            {
                if (entry.UnavailableCount > 1)
                {
                    flickered.Add($"{entry.Name} (flapped {entry.UnavailableCount}x)");
                }
                else if (entry.LastOutageDuration.HasValue)
                {
                    flickered.Add($"{entry.Name} ({FormatDuration(entry.LastOutageDuration.Value)})");
                }
                else
                {
                    flickered.Add(entry.Name);
                }
            }
            else
            {
                if (entry.UnavailableCount > 0)
                {
                    recovered.Add($"{entry.Name} (flapped, now available)");
                }
                else if (entry.LastOutageDuration.HasValue)
                {
                    recovered.Add($"{entry.Name} (out {FormatDuration(entry.LastOutageDuration.Value)})");
                }
                else
                {
                    recovered.Add(entry.Name);
                }
            }
        }

        List<string> lines = [];
        if (unavailable.Count > 0)
        {
            lines.Add($"Unavailable: {string.Join(", ", unavailable)}");
        }

        if (flickered.Count > 0)
        {
            lines.Add($"Briefly unavailable: {string.Join(", ", flickered)}");
        }

        if (recovered.Count > 0)
        {
            lines.Add($"Available again: {string.Join(", ", recovered)}");
        }

        return string.Join("\n", lines);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _batchTimer?.Dispose();
            _batchTimer = null;
            _pendingChanges.Clear();
        }

        _subscriptions.Dispose();
    }

    private sealed class MonitoredDevice(string name, IReadOnlyList<Entity> entities)
    {
        private readonly Dictionary<string, string?> _entityStates = new(StringComparer.OrdinalIgnoreCase);

        public string Name { get; } = name;
        public IReadOnlyList<Entity> Entities { get; } = entities;
        public bool? IsAvailable { get; private set; }
        public DateTimeOffset? UnavailableSince { get; set; }

        public void InitializeFromCurrentState()
        {
            foreach (var entity in Entities)
            {
                _entityStates[entity.EntityId] = entity.State;
            }

            IsAvailable = ComputeAvailability();
        }

        public bool? UpdateEntityState(string entityId, string? newState)
        {
            _entityStates[entityId] = newState;
            IsAvailable = ComputeAvailability();
            return IsAvailable;
        }

        public string FormatEntityStates() =>
            string.Join(", ", Entities.Select(e => $"{e.EntityId}={_entityStates.GetValueOrDefault(e.EntityId) ?? "null"}"));

        private bool? ComputeAvailability()
        {
            var hasNull = false;

            foreach (var entity in Entities)
            {
                var state = _entityStates.GetValueOrDefault(entity.EntityId);
                if (state is null)
                {
                    hasNull = true;
                    continue;
                }

                if (IsUnavailableState(state))
                {
                    return false;
                }
            }

            return hasNull ? null : true;
        }
    }

    private sealed class PendingDeviceChange
    {
        public required string Name { get; init; }
        public required bool StartedAvailable { get; init; }
        public bool CurrentAvailable { get; set; }
        public int UnavailableCount { get; set; }
        public int AvailableCount { get; set; }
        public TimeSpan? LastOutageDuration { get; set; }
    }
}
