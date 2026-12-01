using System.Reactive.Disposables;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using NetDaemon.Client;
using NetDaemon.Client.HomeAssistant.Model;

namespace HomeAssistantApps.modules;

public interface IHomeAssistantIdentity
{
    string? CurrentUserId { get; }
    string? CurrentUserName { get; }
    bool IsSelf(Context? context);
    bool IsSelf(string? userId);
}

public sealed class HomeAssistantIdentity : IHomeAssistantIdentity, IHostedService, IDisposable
{
    internal static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(15);

    private sealed record IdentitySnapshot(string UserId, string? UserName);

    private readonly IHomeAssistantRunner _runner;
    private readonly ILogger<HomeAssistantIdentity> _logger;
    private readonly TimeSpan _requestTimeout;
    private readonly CompositeDisposable _subscriptions = new();
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _shutdownCts = new();

    private volatile IdentitySnapshot? _snapshot;
    private IHomeAssistantConnection? _lastConnection;
    private CancellationTokenSource? _refreshCts;
    private Task _currentRefreshTask = Task.CompletedTask;
    private long _refreshGeneration;
    private bool _stopped;
    private bool _disposed;

    public HomeAssistantIdentity(
        IHomeAssistantRunner runner,
        ILogger<HomeAssistantIdentity> logger)
        : this(runner, logger, DefaultRequestTimeout)
    {
    }

    internal HomeAssistantIdentity(
        IHomeAssistantRunner runner,
        ILogger<HomeAssistantIdentity> logger,
        TimeSpan requestTimeout)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(requestTimeout, TimeSpan.Zero);

        _runner = runner;
        _logger = logger;
        _requestTimeout = requestTimeout;

        _subscriptions.Add(_runner.OnConnect.Subscribe(connection =>
        {
            if (connection is not null)
            {
                _ = TriggerRefresh(connection, deduplicateConnection: true);
            }
        }));

        _subscriptions.Add(_runner.OnDisconnect.Subscribe(OnDisconnected));

        if (_runner.CurrentConnection is { } currentConnection)
        {
            _ = TriggerRefresh(currentConnection, deduplicateConnection: true);
        }
    }

    public string? CurrentUserId => _snapshot?.UserId;

    public string? CurrentUserName => _snapshot?.UserName;

    internal Task CurrentRefreshTask
    {
        get
        {
            lock (_lock)
            {
                return _currentRefreshTask;
            }
        }
    }

    public bool IsSelf(Context? context) => IsSelf(context?.UserId);

    public bool IsSelf(string? userId)
    {
        var currentUserId = _snapshot?.UserId;
        return !string.IsNullOrEmpty(currentUserId)
            && !string.IsNullOrEmpty(userId)
            && string.Equals(currentUserId, userId, StringComparison.Ordinal);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_runner.CurrentConnection is { } currentConnection)
        {
            _ = TriggerRefresh(currentConnection, deduplicateConnection: true);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        CancellationTokenSource? previousCts;
        CancellationTokenSource? shutdownCts;

        lock (_lock)
        {
            if (_disposed)
                return Task.CompletedTask;

            _stopped = true;
            _refreshGeneration++;
            previousCts = _refreshCts;
            _refreshCts = null;
            shutdownCts = _shutdownCts;
        }

        CancelAndDispose(previousCts);

        try
        {
            shutdownCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed
        }

        return Task.CompletedTask;
    }

    internal Task RefreshAsync(IHomeAssistantConnection connection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return TriggerRefresh(connection, deduplicateConnection: false, cancellationToken);
    }

    public void Dispose()
    {
        CancellationTokenSource? previousCts;

        lock (_lock)
        {
            if (_disposed)
                return;

            _disposed = true;
            _stopped = true;
            _refreshGeneration++;
            previousCts = _refreshCts;
            _refreshCts = null;
        }

        _subscriptions.Dispose();
        CancelAndDispose(previousCts);
        CancelAndDispose(_shutdownCts);
        GC.SuppressFinalize(this);
    }

    private Task TriggerRefresh(
        IHomeAssistantConnection connection,
        bool deduplicateConnection,
        CancellationToken extraToken = default)
    {
        long generation;
        CancellationToken token;
        CancellationTokenSource? previousCts;
        TaskCompletionSource completionTcs;

        lock (_lock)
        {
            if (_disposed || _stopped)
                return Task.CompletedTask;

            if (deduplicateConnection && ReferenceEquals(connection, _lastConnection))
                return _currentRefreshTask;

            _lastConnection = connection;
            generation = ++_refreshGeneration;

            previousCts = _refreshCts;
            _refreshCts = extraToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token, extraToken)
                : CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            _refreshCts.CancelAfter(_requestTimeout);
            token = _refreshCts.Token;

            completionTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _currentRefreshTask = completionTcs.Task;
        }

        CancelAndDispose(previousCts);

        _ = ExecuteRefreshAsync(connection, generation, token, extraToken, completionTcs);
        return completionTcs.Task;
    }

    private void OnDisconnected(DisconnectReason reason)
    {
        CancellationTokenSource? previousCts;

        lock (_lock)
        {
            if (_disposed)
                return;

            _lastConnection = null;
            _refreshGeneration++;
            previousCts = _refreshCts;
            _refreshCts = null;
        }

        CancelAndDispose(previousCts);
        _logger.LogDebug(
            "HomeAssistantIdentity: Disconnected ({Reason}); cancelled any pending auth/current_user lookup",
            reason);
    }

    private async Task ExecuteRefreshAsync(
        IHomeAssistantConnection connection,
        long generation,
        CancellationToken cancellationToken,
        CancellationToken extraToken,
        TaskCompletionSource completionTcs)
    {
        try
        {
            var user = await connection
                .SendCommandAndReturnResponseAsync<CurrentUserCommand, CurrentUserResponse>(
                    new CurrentUserCommand(),
                    cancellationToken)
                .ConfigureAwait(false);

            if (IsStaleOrStopped(generation))
            {
                _logger.LogDebug("HomeAssistantIdentity: Ignoring stale auth/current_user response");
                return;
            }

            if (string.IsNullOrWhiteSpace(user?.Id))
            {
                _logger.LogWarning("HomeAssistantIdentity: auth/current_user returned an empty user ID");
                return;
            }

            var updated = new IdentitySnapshot(user.Id, user.Name);
            IdentitySnapshot? previous;

            lock (_lock)
            {
                if (_disposed || _stopped || generation != _refreshGeneration)
                    return;

                previous = _snapshot;
                _snapshot = updated;
            }

            if (!string.Equals(previous?.UserId, updated.UserId, StringComparison.Ordinal))
            {
                _logger.LogInformation(
                    "HomeAssistantIdentity: Resolved Home Assistant user {UserName} ({UserId})",
                    updated.UserName ?? "(unnamed)",
                    updated.UserId);
            }
            else
            {
                _logger.LogDebug(
                    "HomeAssistantIdentity: Confirmed Home Assistant user {UserName} ({UserId}) after reconnect",
                    updated.UserName ?? "(unnamed)",
                    updated.UserId);
            }
        }
        catch (OperationCanceledException ex)
        {
            if (IsStaleOrStopped(generation) || extraToken.IsCancellationRequested)
            {
                _logger.LogDebug("HomeAssistantIdentity: Cancelled auth/current_user lookup");
            }
            else
            {
                _logger.LogWarning(
                    ex,
                    "HomeAssistantIdentity: Timed out after {TimeoutSeconds}s waiting for auth/current_user response",
                    _requestTimeout.TotalSeconds);
            }
        }
        catch (Exception ex)
        {
            if (IsStaleOrStopped(generation))
            {
                _logger.LogDebug(ex, "HomeAssistantIdentity: Ignoring error from superseded auth/current_user lookup");
            }
            else
            {
                _logger.LogWarning(ex, "HomeAssistantIdentity: Failed to query Home Assistant auth/current_user");
            }
        }
        finally
        {
            completionTcs.TrySetResult();
        }
    }

    private bool IsStaleOrStopped(long generation)
    {
        lock (_lock)
        {
            return _disposed || _stopped || generation != _refreshGeneration;
        }
    }

    private static void CancelAndDispose(CancellationTokenSource? cts)
    {
        if (cts is null)
            return;

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed
        }
        finally
        {
            cts.Dispose();
        }
    }

    internal sealed record CurrentUserCommand : CommandMessage
    {
        public CurrentUserCommand()
        {
            Type = "auth/current_user";
        }
    }

    internal sealed record CurrentUserResponse
    {
        [JsonPropertyName("id")]
        public string? Id { get; init; }

        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("is_owner")]
        public bool IsOwner { get; init; }

        [JsonPropertyName("is_admin")]
        public bool IsAdmin { get; init; }
    }
}
