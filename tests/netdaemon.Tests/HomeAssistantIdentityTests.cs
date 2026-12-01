using System.Reactive.Subjects;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NetDaemon.Client;
using NetDaemon.Client.HomeAssistant.Model;
using NetDaemon.Client.Internal.HomeAssistant.Commands;
using NetDaemon.HassModel;

namespace netdaemon.Tests;

public class HomeAssistantIdentityTests
{
    [Fact]
    public void BeforeConnect_IdentityIsUnresolved_AndIsSelfReturnsFalse()
    {
        var runner = new FakeHomeAssistantRunner();
        using var identity = new HomeAssistantIdentity(runner, NullLogger<HomeAssistantIdentity>.Instance);

        Assert.Null(identity.CurrentUserId);
        Assert.Null(identity.CurrentUserName);
        Assert.False(identity.IsSelf((string?)null));
        Assert.False(identity.IsSelf(string.Empty));
        Assert.False(identity.IsSelf("user-1"));
        Assert.False(identity.IsSelf((Context?)null));
        Assert.False(identity.IsSelf(new Context { UserId = null }));
        Assert.False(identity.IsSelf(new Context { UserId = "user-1" }));
    }

    [Fact]
    public async Task OnConnect_QueriesAuthCurrentUser_AndMatchesSelfOrdinally()
    {
        var runner = new FakeHomeAssistantRunner();
        var logger = new RecordingLogger<HomeAssistantIdentity>();
        using var identity = new HomeAssistantIdentity(runner, logger);

        var connection = new FakeHomeAssistantConnection(
            new HomeAssistantIdentity.CurrentUserResponse
            {
                Id = "TokenUser-123",
                Name = "NetDaemon",
                IsAdmin = true,
                IsOwner = false
            });

        runner.Connect(connection);
        await identity.CurrentRefreshTask;

        Assert.Single(connection.SentCommands);
        var cmd = Assert.IsType<HomeAssistantIdentity.CurrentUserCommand>(connection.SentCommands[0]);
        Assert.Equal("auth/current_user", cmd.Type);

        Assert.Equal("TokenUser-123", identity.CurrentUserId);
        Assert.Equal("NetDaemon", identity.CurrentUserName);

        Assert.True(identity.IsSelf("TokenUser-123"));
        Assert.True(identity.IsSelf(new Context { UserId = "TokenUser-123" }));

        Assert.False(identity.IsSelf("tokenuser-123")); // Ordinal comparison
        Assert.False(identity.IsSelf("other-user"));
        Assert.False(identity.IsSelf((string?)null));
        Assert.False(identity.IsSelf(string.Empty));
        Assert.False(identity.IsSelf((Context?)null));
        Assert.False(identity.IsSelf(new Context { UserId = null }));
        Assert.False(identity.IsSelf(new Context { UserId = "other-user" }));

        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("TokenUser-123"));
    }

    [Fact]
    public async Task AlreadyConnectedRunner_ResolvesImmediatelyWithoutDuplicateQueryOnStartAsync()
    {
        var connection = new FakeHomeAssistantConnection(
            new HomeAssistantIdentity.CurrentUserResponse
            {
                Id = "already-connected-user",
                Name = "Supervisor"
            });
        var runner = new FakeHomeAssistantRunner { CurrentConnection = connection };

        using var identity = new HomeAssistantIdentity(runner, NullLogger<HomeAssistantIdentity>.Instance);
        await identity.CurrentRefreshTask;

        await identity.StartAsync(CancellationToken.None);
        await identity.CurrentRefreshTask;

        Assert.Single(connection.SentCommands);
        Assert.Equal("already-connected-user", identity.CurrentUserId);
        Assert.Equal("Supervisor", identity.CurrentUserName);
    }

    [Fact]
    public async Task Reconnect_RefreshesIdentityToNewUser()
    {
        var runner = new FakeHomeAssistantRunner();
        using var identity = new HomeAssistantIdentity(runner, NullLogger<HomeAssistantIdentity>.Instance);

        var conn1 = new FakeHomeAssistantConnection(
            new HomeAssistantIdentity.CurrentUserResponse { Id = "user-v1", Name = "Token V1" });
        runner.Connect(conn1);
        await identity.CurrentRefreshTask;

        Assert.Equal("user-v1", identity.CurrentUserId);
        Assert.True(identity.IsSelf("user-v1"));

        runner.Disconnect(DisconnectReason.Remote);

        var conn2 = new FakeHomeAssistantConnection(
            new HomeAssistantIdentity.CurrentUserResponse { Id = "user-v2", Name = "Token V2" });
        runner.Connect(conn2);
        await identity.CurrentRefreshTask;

        Assert.Equal("user-v2", identity.CurrentUserId);
        Assert.Equal("Token V2", identity.CurrentUserName);
        Assert.False(identity.IsSelf("user-v1"));
        Assert.True(identity.IsSelf("user-v2"));
    }

    [Fact]
    public async Task Reconnect_CancelsStaleLookup_AndIgnoresLateResponseFromOldConnection()
    {
        var runner = new FakeHomeAssistantRunner();
        using var identity = new HomeAssistantIdentity(runner, NullLogger<HomeAssistantIdentity>.Instance);

        var staleGate = new TaskCompletionSource<HomeAssistantIdentity.CurrentUserResponse?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken conn1Token = default;

        var conn1 = new FakeHomeAssistantConnection((cmd, ct) =>
        {
            conn1Token = ct;
            // Intentionally ignore ct to verify stale-generation guard even if transport doesn't throw on cancel
            return staleGate.Task;
        });

        runner.Connect(conn1);
        var refresh1 = identity.CurrentRefreshTask;

        var conn2 = new FakeHomeAssistantConnection(
            new HomeAssistantIdentity.CurrentUserResponse { Id = "fresh-user", Name = "Fresh" });
        runner.Connect(conn2);
        await identity.CurrentRefreshTask;

        Assert.True(conn1Token.IsCancellationRequested);
        Assert.Equal("fresh-user", identity.CurrentUserId);

        // Now complete the stale lookup from conn1
        staleGate.SetResult(new HomeAssistantIdentity.CurrentUserResponse { Id = "stale-user", Name = "Stale" });
        await refresh1;

        Assert.Equal("fresh-user", identity.CurrentUserId);
        Assert.Equal("Fresh", identity.CurrentUserName);
    }

    [Fact]
    public async Task Disconnect_CancelsPendingLookup_AndPreservesLastKnownIdentity()
    {
        var runner = new FakeHomeAssistantRunner();
        using var identity = new HomeAssistantIdentity(runner, NullLogger<HomeAssistantIdentity>.Instance);

        var conn1 = new FakeHomeAssistantConnection(
            new HomeAssistantIdentity.CurrentUserResponse { Id = "known-user", Name = "Known" });
        runner.Connect(conn1);
        await identity.CurrentRefreshTask;
        Assert.Equal("known-user", identity.CurrentUserId);

        CancellationToken conn2Token = default;
        var conn2 = new FakeHomeAssistantConnection(async (_, ct) =>
        {
            conn2Token = ct;
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return null;
        });

        runner.Connect(conn2);
        var pendingRefresh = identity.CurrentRefreshTask;

        runner.Disconnect(DisconnectReason.Remote);
        await pendingRefresh;

        Assert.True(conn2Token.IsCancellationRequested);
        Assert.Equal("known-user", identity.CurrentUserId);
    }

    [Fact]
    public async Task CommandException_LogsWarning_DoesNotThrow_AndPreservesExistingIdentity()
    {
        var runner = new FakeHomeAssistantRunner();
        var logger = new RecordingLogger<HomeAssistantIdentity>();
        using var identity = new HomeAssistantIdentity(runner, logger);

        var failingConn = new FakeHomeAssistantConnection((_, _) =>
            throw new InvalidOperationException("WebSocket closed"));

        runner.Connect(failingConn);
        await identity.CurrentRefreshTask;

        Assert.Null(identity.CurrentUserId);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Exception is InvalidOperationException);

        // Subsequent successful connection resolves identity
        var goodConn = new FakeHomeAssistantConnection(
            new HomeAssistantIdentity.CurrentUserResponse { Id = "recovered-user", Name = "Recovered" });
        runner.Connect(goodConn);
        await identity.CurrentRefreshTask;
        Assert.Equal("recovered-user", identity.CurrentUserId);

        // Another failure on reconnect preserves last known identity
        var failingReconnect = new FakeHomeAssistantConnection((_, _) =>
            throw new InvalidOperationException("Transient failure"));
        runner.Connect(failingReconnect);
        await identity.CurrentRefreshTask;
        Assert.Equal("recovered-user", identity.CurrentUserId);
    }

    [Fact]
    public async Task EmptyOrNullResponse_LogsWarning_AndDoesNotStoreEmptyId()
    {
        var runner = new FakeHomeAssistantRunner();
        var logger = new RecordingLogger<HomeAssistantIdentity>();
        using var identity = new HomeAssistantIdentity(runner, logger);

        runner.Connect(new FakeHomeAssistantConnection((HomeAssistantIdentity.CurrentUserResponse?)null));
        await identity.CurrentRefreshTask;
        Assert.Null(identity.CurrentUserId);

        runner.Connect(new FakeHomeAssistantConnection(new HomeAssistantIdentity.CurrentUserResponse { Id = "   ", Name = "Blank" }));
        await identity.CurrentRefreshTask;
        Assert.Null(identity.CurrentUserId);

        Assert.Equal(2, logger.Entries.Count(e => e.Level == LogLevel.Warning));
    }

    [Fact]
    public async Task CommandTimeout_CancelsAndLogsWarning()
    {
        var runner = new FakeHomeAssistantRunner();
        var logger = new RecordingLogger<HomeAssistantIdentity>();
        using var identity = new HomeAssistantIdentity(runner, logger, TimeSpan.FromMilliseconds(50));

        CancellationToken observedToken = default;
        var slowConn = new FakeHomeAssistantConnection(async (_, ct) =>
        {
            observedToken = ct;
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HomeAssistantIdentity.CurrentUserResponse { Id = "too-late" };
        });

        runner.Connect(slowConn);
        await identity.CurrentRefreshTask;

        Assert.True(observedToken.IsCancellationRequested);
        Assert.Null(identity.CurrentUserId);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Timed out"));
    }

    [Fact]
    public async Task StopAsync_CancelsPendingLookup_AndDoubleDisposeIsSafe()
    {
        var runner = new FakeHomeAssistantRunner();
        var identity = new HomeAssistantIdentity(runner, NullLogger<HomeAssistantIdentity>.Instance);

        CancellationToken observedToken = default;
        var slowConn = new FakeHomeAssistantConnection(async (_, ct) =>
        {
            observedToken = ct;
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return null;
        });

        runner.Connect(slowConn);
        var pendingRefresh = identity.CurrentRefreshTask;

        await identity.StopAsync(CancellationToken.None);
        await pendingRefresh;

        Assert.True(observedToken.IsCancellationRequested);

        identity.Dispose();
        identity.Dispose();
    }

    [Fact]
    public void CommandAndResponse_SerializeAndDeserializeExpectedHomeAssistantJson()
    {
        var cmdJson = JsonSerializer.Serialize(new HomeAssistantIdentity.CurrentUserCommand { Id = 42 });
        using (var doc = JsonDocument.Parse(cmdJson))
        {
            Assert.Equal("auth/current_user", doc.RootElement.GetProperty("type").GetString());
            Assert.Equal(42, doc.RootElement.GetProperty("id").GetInt32());
        }

        const string haPayload = """
            {
                "id": "abcdef0123456789",
                "name": "NetDaemon Add-on",
                "is_owner": false,
                "is_admin": true,
                "local_only": false,
                "system_generated": false
            }
            """;

        var response = JsonSerializer.Deserialize<HomeAssistantIdentity.CurrentUserResponse>(haPayload);
        Assert.NotNull(response);
        Assert.Equal("abcdef0123456789", response.Id);
        Assert.Equal("NetDaemon Add-on", response.Name);
        Assert.False(response.IsOwner);
        Assert.True(response.IsAdmin);
    }

    [Fact]
    public void DiRegistration_SharesSingleInstanceAcrossInterfaceConcreteAndHostedService()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IHomeAssistantRunner>(new FakeHomeAssistantRunner());
        services.AddSingleton<ILogger<HomeAssistantIdentity>>(NullLogger<HomeAssistantIdentity>.Instance);
        services
            .AddSingleton<HomeAssistantIdentity>()
            .AddSingleton<IHomeAssistantIdentity>(sp => sp.GetRequiredService<HomeAssistantIdentity>())
            .AddHostedService(sp => sp.GetRequiredService<HomeAssistantIdentity>());

        using var provider = services.BuildServiceProvider();
        var concrete = provider.GetRequiredService<HomeAssistantIdentity>();
        var iface = provider.GetRequiredService<IHomeAssistantIdentity>();
        var hosted = Assert.Single(provider.GetServices<IHostedService>());

        Assert.Same(concrete, iface);
        Assert.Same(concrete, hosted);
    }

    private sealed class FakeHomeAssistantRunner : IHomeAssistantRunner
    {
        private readonly Subject<IHomeAssistantConnection> _onConnect = new();
        private readonly Subject<DisconnectReason> _onDisconnect = new();

        public IObservable<IHomeAssistantConnection> OnConnect => _onConnect;
        public IObservable<DisconnectReason> OnDisconnect => _onDisconnect;
        public IHomeAssistantConnection? CurrentConnection { get; set; }

        public void Connect(IHomeAssistantConnection connection)
        {
            CurrentConnection = connection;
            _onConnect.OnNext(connection);
        }

        public void Disconnect(DisconnectReason reason)
        {
            CurrentConnection = null;
            _onDisconnect.OnNext(reason);
        }

        public Task RunAsync(string host, int port, bool ssl, string token, TimeSpan timeout, CancellationToken cancelToken) =>
            Task.CompletedTask;

        public Task RunAsync(string host, int port, bool ssl, string token, string websocketPath, TimeSpan timeout, CancellationToken cancelToken) =>
            Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            _onConnect.Dispose();
            _onDisconnect.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeHomeAssistantConnection : IHomeAssistantConnection
    {
        private readonly Func<CommandMessage, CancellationToken, Task<HomeAssistantIdentity.CurrentUserResponse?>> _handler;

        public List<CommandMessage> SentCommands { get; } = [];

        public FakeHomeAssistantConnection(HomeAssistantIdentity.CurrentUserResponse? response)
            : this((_, _) => Task.FromResult(response))
        {
        }

        public FakeHomeAssistantConnection(
            Func<CommandMessage, CancellationToken, Task<HomeAssistantIdentity.CurrentUserResponse?>> handler)
        {
            _handler = handler;
        }

        public async Task<TResult?> SendCommandAndReturnResponseAsync<T, TResult>(T command, CancellationToken cancelToken)
            where T : CommandMessage
        {
            SentCommands.Add(command);
            var result = await _handler(command, cancelToken).ConfigureAwait(false);
            return (TResult?)(object?)result;
        }

        public Task<IObservable<HassEvent>> SubscribeToHomeAssistantEventsAsync(string? eventType, CancellationToken cancelToken) =>
            throw new NotSupportedException();

        public Task SendCommandAsync<T>(T command, CancellationToken cancelToken) where T : CommandMessage =>
            throw new NotSupportedException();

        public Task<JsonElement?> SendCommandAndReturnResponseRawAsync<T>(T command, CancellationToken cancelToken) where T : CommandMessage =>
            throw new NotSupportedException();

        public Task<HassMessage?> SendCommandAndReturnHassMessageResponseAsync<T>(T command, CancellationToken cancelToken) where T : CommandMessage =>
            throw new NotSupportedException();

        public Task WaitForConnectionToCloseAsync(CancellationToken cancelToken) =>
            Task.CompletedTask;

        public Task<T?> GetApiCallAsync<T>(string apiPath, CancellationToken cancelToken) =>
            throw new NotSupportedException();

        public Task<T?> PostApiCallAsync<T>(string apiPath, CancellationToken cancelToken, object? data = null) =>
            throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public record LogEntry(LogLevel Level, string Message, Exception? Exception);

        public List<LogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
            {
                Entries.Add(new LogEntry(logLevel, formatter(state, exception), exception));
            }
        }
    }
}
