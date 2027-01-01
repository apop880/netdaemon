using System.Net;
using System.Text;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace netdaemon.Tests;

public class WakeupPlaylistProviderTests : IDisposable
{
    private const string PlaylistUrl = "https://wakeup.apop.tech/api/wakeup/playlists";
    private readonly string _contentRoot = Path.Combine(Path.GetTempPath(), $"wakeup-playlist-tests-{Guid.NewGuid():N}");

    public WakeupPlaylistProviderTests()
    {
        Directory.CreateDirectory(_contentRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_contentRoot))
        {
            Directory.Delete(_contentRoot, recursive: true);
        }
    }

    [Fact]
    public async Task GetAllAsync_FetchesPlaylistAndWritesCache()
    {
        var handler = new FakeHandler(_ =>
        {
            var json = """
            {
              "MorganWakeup": {
                "FirstAudioFile": "https://wakeup.apop.tech/media/tracks/lion.mp3",
                "AdditionalAudioFiles": ["https://wakeup.apop.tech/media/tracks/figment.mp3"]
              }
            }
            """;
            return JsonResponse(json);
        });
        var provider = CreateProvider(handler);

        var result = await provider.GetAllAsync();

        var morgan = Assert.Single(result);
        Assert.Equal("MorganWakeup", morgan.Key);
        Assert.Equal("https://wakeup.apop.tech/media/tracks/lion.mp3", morgan.Value.FirstAudioFile);
        Assert.Equal(["https://wakeup.apop.tech/media/tracks/figment.mp3"], morgan.Value.AdditionalAudioFiles);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(PlaylistUrl, request.RequestUri!.ToString());

        var cachePath = Path.Combine(_contentRoot, "kidswakeup.audio.cache.json");
        Assert.True(File.Exists(cachePath));
        Assert.Contains("MorganWakeup", await File.ReadAllTextAsync(cachePath));
        Assert.Empty(Directory.GetFiles(_contentRoot, "*.tmp"));
    }

    [Fact]
    public async Task GetAudioConfigAsync_ReturnsRequestedKey()
    {
        var handler = new FakeHandler(_ => JsonResponse("""
        {
          "MorganWakeup": {
            "FirstAudioFile": "https://wakeup.apop.tech/media/tracks/lion.mp3",
            "AdditionalAudioFiles": []
          },
          "MarcyWakeup": {
            "FirstAudioFile": "https://wakeup.apop.tech/media/tracks/small-world.mp3",
            "AdditionalAudioFiles": []
          }
        }
        """));
        var provider = CreateProvider(handler);

        var config = await provider.GetAudioConfigAsync("MarcyWakeup");

        Assert.Equal("https://wakeup.apop.tech/media/tracks/small-world.mp3", config.FirstAudioFile);
        Assert.Empty(config.AdditionalAudioFiles);
    }

    [Fact]
    public async Task GetAudioConfigAsync_MissingKeyReturnsEmptyConfig()
    {
        var handler = new FakeHandler(_ => JsonResponse("""
        {
          "MorganWakeup": {
            "FirstAudioFile": "https://wakeup.apop.tech/media/tracks/lion.mp3",
            "AdditionalAudioFiles": []
          }
        }
        """));
        var provider = CreateProvider(handler);

        var config = await provider.GetAudioConfigAsync("MarcyWakeup");

        Assert.Equal(string.Empty, config.FirstAudioFile);
        Assert.Empty(config.AdditionalAudioFiles);
    }

    [Fact]
    public async Task GetAllAsync_UsesCacheWhenRequestFails()
    {
        var handler = new FakeHandler(_ => throw new HttpRequestException("offline"));
        var provider = CreateProvider(handler);
        var cachePath = Path.Combine(_contentRoot, "kidswakeup.audio.cache.json");
        await File.WriteAllTextAsync(cachePath, """
        {
          "MorganWakeup": {
            "FirstAudioFile": "https://wakeup.apop.tech/media/tracks/cached.mp3",
            "AdditionalAudioFiles": []
          }
        }
        """);

        var result = await provider.GetAllAsync();

        Assert.Equal("https://wakeup.apop.tech/media/tracks/cached.mp3", result["MorganWakeup"].FirstAudioFile);
    }

    [Fact]
    public async Task GetAllAsync_UsesCacheWhenResponseIsHttpError()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var provider = CreateProvider(handler);
        var cachePath = Path.Combine(_contentRoot, "kidswakeup.audio.cache.json");
        await File.WriteAllTextAsync(cachePath, """
        {
          "MarcyWakeup": {
            "FirstAudioFile": "https://wakeup.apop.tech/media/tracks/cached.mp3",
            "AdditionalAudioFiles": []
          }
        }
        """);

        var result = await provider.GetAllAsync();

        Assert.Equal("https://wakeup.apop.tech/media/tracks/cached.mp3", result["MarcyWakeup"].FirstAudioFile);
    }

    [Fact]
    public async Task GetAllAsync_UsesCacheWhenRequestTimesOut()
    {
        var handler = new FakeHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var provider = CreateProvider(handler, timeoutSeconds: 0.05);
        var cachePath = Path.Combine(_contentRoot, "kidswakeup.audio.cache.json");
        await File.WriteAllTextAsync(cachePath, """
        {
          "MorganWakeup": {
            "FirstAudioFile": "https://wakeup.apop.tech/media/tracks/cached.mp3",
            "AdditionalAudioFiles": []
          }
        }
        """);

        var result = await provider.GetAllAsync();

        Assert.Equal("https://wakeup.apop.tech/media/tracks/cached.mp3", result["MorganWakeup"].FirstAudioFile);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task GetAllAsync_InvalidRemotePayloadDoesNotOverwriteCache()
    {
        var handler = new FakeHandler(_ => JsonResponse("""
        {
          "MorganWakeup": {
            "FirstAudioFile": null,
            "AdditionalAudioFiles": []
          }
        }
        """));
        var provider = CreateProvider(handler);
        var cachePath = Path.Combine(_contentRoot, "kidswakeup.audio.cache.json");
        const string cachedJson = """
        {
          "MorganWakeup": {
            "FirstAudioFile": "https://wakeup.apop.tech/media/tracks/cached.mp3",
            "AdditionalAudioFiles": []
          }
        }
        """;
        await File.WriteAllTextAsync(cachePath, cachedJson);

        var result = await provider.GetAllAsync();

        Assert.Equal("https://wakeup.apop.tech/media/tracks/cached.mp3", result["MorganWakeup"].FirstAudioFile);
        Assert.Equal(cachedJson, await File.ReadAllTextAsync(cachePath));
    }

    [Fact]
    public async Task GetAllAsync_MissingUrlUsesCacheWithoutHttpCall()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var provider = CreateProvider(handler, playlistUrl: null);
        var cachePath = Path.Combine(_contentRoot, "kidswakeup.audio.cache.json");
        await File.WriteAllTextAsync(cachePath, """
        {
          "MorganWakeup": {
            "FirstAudioFile": "https://wakeup.apop.tech/media/tracks/cached.mp3",
            "AdditionalAudioFiles": []
          }
        }
        """);

        var result = await provider.GetAllAsync();

        Assert.Equal("https://wakeup.apop.tech/media/tracks/cached.mp3", result["MorganWakeup"].FirstAudioFile);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task GetAllAsync_MissingUrlAndCacheReturnsEmpty()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var provider = CreateProvider(handler, playlistUrl: null);

        var result = await provider.GetAllAsync();

        Assert.Empty(result);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task GetAllAsync_UsesConfiguredAbsoluteCachePath()
    {
        var handler = new FakeHandler(_ => JsonResponse("""
        {
          "MorganWakeup": {
            "FirstAudioFile": "https://wakeup.apop.tech/media/tracks/lion.mp3",
            "AdditionalAudioFiles": []
          }
        }
        """));
        var absoluteCachePath = Path.Combine(_contentRoot, "nested", "cache.json");
        var provider = CreateProvider(handler, cachePath: absoluteCachePath);

        await provider.GetAllAsync();

        Assert.True(File.Exists(absoluteCachePath));
    }

    private WakeupPlaylistProvider CreateProvider(
        HttpMessageHandler handler,
        string? playlistUrl = PlaylistUrl,
        double timeoutSeconds = 2,
        string? cachePath = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["KidsWakeup:PlaylistFetchTimeoutSeconds"] = timeoutSeconds.ToString()
        };
        if (playlistUrl is not null)
        {
            values["KidsWakeup:PlaylistConfigUrl"] = playlistUrl;
        }
        if (cachePath is not null)
        {
            values["KidsWakeup:AudioCachePath"] = cachePath;
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();

        return new WakeupPlaylistProvider(
            NullLogger<WakeupPlaylistProvider>.Instance,
            new FakeHttpClientFactory(handler),
            configuration,
            new FakeHostEnvironment { ContentRootPath = _contentRoot });
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response)
        : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> response)
            : this((request, _) => Task.FromResult(response(request)))
        {
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return response(request, cancellationToken);
        }
    }

    private sealed class FakeHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "netdaemon.Tests";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
