using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace HomeAssistantApps;

[NetDaemonApp]
public class KidsWakeup
{

    public KidsWakeup(ILogger<KidsWakeup> logger, IHaContext ha, Entities entities, Notify notify, IConfiguration configuration, IHostEnvironment environment, WakeupPlaylistProvider playlistProvider)
    {
        var playbackStatePath = ResolvePath(configuration.GetValue("KidsWakeup:PlaybackStatePath", "kidswakeup.state.json"), environment.ContentRootPath);
        var secondaryTrackState = LoadPlaybackState(logger, playbackStatePath);
        object stateLock = new();

        var config = new List<KidsWakeupConfig>
        {
            new() {
                ConfigKey = "MorganWakeup",
                Entity = entities.InputBoolean.MorganWakeup,
                LinkedBedtime = entities.InputBoolean.MorganBed,
                LinkedMediaPlayer = entities.MediaPlayer.MorgansRoomSpeaker
            },
            new() {
                ConfigKey = "MarcyWakeup",
                Entity = entities.InputBoolean.MarcyWakeup,
                LinkedBedtime = entities.InputBoolean.MarcyBed,
                LinkedMediaPlayer = entities.MediaPlayer.MarcysRoomSpeaker
            }
        };

        foreach (var cfg in config)
        {
            if (cfg.Entity is null || cfg.LinkedBedtime is null || cfg.LinkedMediaPlayer is null)
            {
                logger.LogWarning("Wakeup group is not configured properly.");
                continue;
            }

            // Listen for media player state changes to play next file
            IDisposable? mediaPlayerSubscription = null;

            cfg.Entity
                .StateChanges()    
                .SubscribeAsync(async e =>
                {
                    if (e.New?.State != "on")
                    {
                        cfg.LinkedMediaPlayer.MediaStop();
                        mediaPlayerSubscription?.Dispose();
                        cfg.LinkedMediaPlayer.VolumeSet(0.2);
                        notify.Clear(cfg.Entity.EntityId);
                        return;
                    }
                    var actionId = $"TURN_OFF_{cfg.Entity.EntityId}";
                    notify.All(
                        $"{e.Entity.Attributes?.FriendlyName} is on",
                        tag: cfg.Entity.EntityId,
                        actions: [new NotifyAction(actionId, "Turn Off")]
                    );

                    cfg.LinkedBedtime.TurnOff();
                    cfg.LinkedMediaPlayer.VolumeSet(0.5);

                    var audioConfigTask = playlistProvider.GetAudioConfigAsync(cfg.ConfigKey);
                    await Task.Delay(3000);
                    var audioConfig = await audioConfigTask;

                    var selectedAudioFiles = new List<string>();
                    if (!string.IsNullOrWhiteSpace(audioConfig.FirstAudioFile))
                    {
                        selectedAudioFiles.Add(audioConfig.FirstAudioFile);
                    }

                    var secondaryAudioFiles = audioConfig.AdditionalAudioFiles
                        .Where(file => !string.Equals(file, audioConfig.FirstAudioFile, StringComparison.OrdinalIgnoreCase))
                        .Where(file => !string.IsNullOrWhiteSpace(file))
                        .ToList();

                    var secondTrack = GetNextSecondaryTrack(cfg.ConfigKey, secondaryAudioFiles, secondaryTrackState, stateLock, playbackStatePath, logger);
                    if (!string.IsNullOrWhiteSpace(secondTrack))
                    {
                        selectedAudioFiles.Add(secondTrack);
                    }

                    if (selectedAudioFiles.Count == 0)
                    {
                        logger.LogWarning("No audio files configured for {Entity}", cfg.Entity.EntityId);
                        cfg.Entity.TurnOff();
                        return;
                    }

                    // Start with first file
                    int currentFileIndex = 0;
                    cfg.LinkedMediaPlayer.PlayMedia(new {
                        media_content_type = "music",
                        media_content_id = selectedAudioFiles[currentFileIndex]
                    });

                    mediaPlayerSubscription = cfg.LinkedMediaPlayer.StateChanges()
                        // Only advance when playback actually went to "idle" (end of track)
                        .Where(state => state.Old?.State == "playing" && state.New?.State == "idle")
                        .Subscribe(_ =>
                        {
                            currentFileIndex++;
                            
                            if (currentFileIndex < selectedAudioFiles.Count)
                            {
                                cfg.LinkedMediaPlayer.PlayMedia(new {
                                    media_content_type = "music",
                                    media_content_id = selectedAudioFiles[currentFileIndex]
                                });
                            }
                            else
                            {
                                cfg.LinkedMediaPlayer.VolumeSet(0.2);
                                mediaPlayerSubscription?.Dispose();
                                cfg.Entity.TurnOff();
                            }
                        });
                });

            // Listen for "Turn Off" action from the notification
            var turnOffActionId = $"TURN_OFF_{cfg.Entity.EntityId}";
            Notify.OnAction(ha, turnOffActionId, () =>
            {
                logger.LogInformation("Turning off {Entity} via notification action", cfg.Entity.EntityId);
                cfg.Entity!.TurnOff();
            });
        }
    }

    private static string ResolvePath(string? configuredPath, string contentRootPath)
    {
        var path = string.IsNullOrWhiteSpace(configuredPath) ? "kidswakeup.state.json" : configuredPath;
        return Path.IsPathRooted(path)
            ? path
            : Path.Combine(contentRootPath, path);
    }

    private static Dictionary<string, string> LoadPlaybackState(ILogger<KidsWakeup> logger, string playbackStatePath)
    {
        if (!File.Exists(playbackStatePath))
        {
            return [];
        }

        try
        {
            var json = File.ReadAllText(playbackStatePath);
            var playbackState = JsonSerializer.Deserialize<Dictionary<string, string>>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            return playbackState ?? [];
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load KidsWakeup playback state from {Path}", playbackStatePath);
            return [];
        }
    }

    private static string? GetNextSecondaryTrack(
        string configKey,
        List<string> secondaryAudioFiles,
        Dictionary<string, string> secondaryTrackState,
        object stateLock,
        string playbackStatePath,
        ILogger<KidsWakeup> logger)
    {
        if (secondaryAudioFiles.Count == 0)
        {
            return null;
        }

        lock (stateLock)
        {
            secondaryTrackState.TryGetValue(configKey, out var lastPlayedTrack);

            var lastPlayedIndex = string.IsNullOrWhiteSpace(lastPlayedTrack)
                ? -1
                : secondaryAudioFiles.FindIndex(file => string.Equals(file, lastPlayedTrack, StringComparison.OrdinalIgnoreCase));

            var nextIndex = lastPlayedIndex < 0
                ? 0
                : (lastPlayedIndex + 1) % secondaryAudioFiles.Count;

            var nextTrack = secondaryAudioFiles[nextIndex];
            secondaryTrackState[configKey] = nextTrack;

            SavePlaybackState(secondaryTrackState, playbackStatePath, logger);

            return nextTrack;
        }
    }

    private static void SavePlaybackState(Dictionary<string, string> secondaryTrackState, string playbackStatePath, ILogger<KidsWakeup> logger)
    {
        try
        {
            var json = JsonSerializer.Serialize(secondaryTrackState, new JsonSerializerOptions
            {
                WriteIndented = true
            });

            File.WriteAllText(playbackStatePath, json);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to save KidsWakeup playback state to {Path}", playbackStatePath);
        }
    }
}

public class KidsWakeupConfig
{
    public required string ConfigKey { get; set; }
    public InputBooleanEntity? Entity { get; set; }
    public MediaPlayerEntity? LinkedMediaPlayer { get; set; }
    public InputBooleanEntity? LinkedBedtime { get; set; }
}

public class KidsWakeupAudioConfig
{
    public required string FirstAudioFile { get; set; }
    public required List<string> AdditionalAudioFiles { get; set; }
}
