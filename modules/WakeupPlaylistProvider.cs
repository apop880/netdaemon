using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace HomeAssistantApps.modules;

public class WakeupPlaylistProvider
{
    private const string DefaultCacheFileName = "kidswakeup.audio.cache.json";
    private const double DefaultTimeoutSeconds = 2;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly ILogger<WakeupPlaylistProvider> _logger;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;
    private readonly string _contentRootPath;

    public WakeupPlaylistProvider(
        ILogger<WakeupPlaylistProvider> logger,
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        _logger = logger;
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _contentRootPath = environment.ContentRootPath;
    }

    public async Task<KidsWakeupAudioConfig> GetAudioConfigAsync(string key, CancellationToken cancellationToken = default)
    {
        var configByKey = await GetAllAsync(cancellationToken).ConfigureAwait(false);
        if (configByKey.TryGetValue(key, out var audioConfig))
        {
            return audioConfig;
        }

        _logger.LogWarning("KidsWakeup audio config is missing key {Key}", key);
        return new KidsWakeupAudioConfig
        {
            FirstAudioFile = string.Empty,
            AdditionalAudioFiles = []
        };
    }

    public async Task<Dictionary<string, KidsWakeupAudioConfig>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        var cachePath = ResolvePath(_configuration.GetValue("KidsWakeup:AudioCachePath", DefaultCacheFileName));
        var playlistUrl = _configuration.GetValue<string>("KidsWakeup:PlaylistConfigUrl");
        if (string.IsNullOrWhiteSpace(playlistUrl))
        {
            _logger.LogWarning("KidsWakeup playlist config URL is missing; using cache at {Path}", cachePath);
            return LoadCache(cachePath);
        }

        var configuredTimeout = _configuration.GetValue("KidsWakeup:PlaylistFetchTimeoutSeconds", DefaultTimeoutSeconds);
        var timeoutSeconds = configuredTimeout > 0 ? configuredTimeout : DefaultTimeoutSeconds;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

            var client = _httpClientFactory.CreateClient();
            using var response = await client
                .GetAsync(playlistUrl, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            var parsed = Parse(json);
            TrySaveCache(cachePath, parsed);
            return parsed;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Timed out fetching KidsWakeup playlist config from {Url}; using cache at {Path}",
                playlistUrl,
                cachePath);
            return LoadCache(cachePath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to fetch KidsWakeup playlist config from {Url}; using cache at {Path}",
                playlistUrl,
                cachePath);
            return LoadCache(cachePath);
        }
    }

    private Dictionary<string, KidsWakeupAudioConfig> LoadCache(string cachePath)
    {
        if (!File.Exists(cachePath))
        {
            _logger.LogWarning("KidsWakeup playlist cache not found at {Path}", cachePath);
            return [];
        }

        try
        {
            var json = File.ReadAllText(cachePath);
            var parsed = Parse(json);
            _logger.LogInformation("Loaded KidsWakeup playlist config from cache {Path}", cachePath);
            return parsed;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load KidsWakeup playlist cache from {Path}", cachePath);
            return [];
        }
    }

    private void TrySaveCache(string cachePath, Dictionary<string, KidsWakeupAudioConfig> configByKey)
    {
        string? tempPath = null;
        try
        {
            var directory = Path.GetDirectoryName(cachePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(configByKey, new JsonSerializerOptions
            {
                WriteIndented = true
            });
            tempPath = $"{cachePath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, cachePath, overwrite: true);
        }
        catch (Exception ex)
        {
            if (tempPath is not null)
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // Best-effort cleanup; the cache write error is already logged.
                }
            }

            _logger.LogWarning(ex, "Failed to save KidsWakeup playlist cache to {Path}", cachePath);
        }
    }

    private string ResolvePath(string? configuredPath)
    {
        var path = string.IsNullOrWhiteSpace(configuredPath) ? DefaultCacheFileName : configuredPath;
        return Path.IsPathRooted(path)
            ? path
            : Path.Combine(_contentRootPath, path);
    }

    private static Dictionary<string, KidsWakeupAudioConfig> Parse(string json)
    {
        var configByKey = JsonSerializer.Deserialize<Dictionary<string, KidsWakeupAudioConfig>>(json, JsonOptions);
        if (configByKey is null)
        {
            throw new JsonException("KidsWakeup playlist config is null.");
        }

        foreach (var (key, audioConfig) in configByKey)
        {
            if (audioConfig is null
                || audioConfig.FirstAudioFile is null
                || audioConfig.AdditionalAudioFiles is null)
            {
                throw new JsonException($"KidsWakeup playlist config is invalid for key '{key}'.");
            }
        }

        return configByKey;
    }
}
