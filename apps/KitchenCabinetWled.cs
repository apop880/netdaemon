using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Reactive.Disposables;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NetDaemon.Extensions.Scheduler;
using Occurify;
using Occurify.Astro;
using Occurify.Extensions;
using Occurify.Reactive.Extensions;
using Occurify.TimeZones;

namespace HomeAssistantApps;

[NetDaemonApp]
public class KitchenCabinetWled : IDisposable
{
    public enum LightMode
    {
        Off,
        Evening,
        Night
    }

    internal const int FullBrightness = 255;
    internal const string DefaultEveningTag = "Evening";
    internal const int NightModeStartHour = 23;
    internal const int NightModeBrightness = 38;
    internal const int EffectCycleIntervalMinutes = 12;
    internal const int TransitionDuration = 25; // 2.5 seconds (WLED transition is in 100ms units)
    internal const int ManualEditPollSeconds = 30;
    internal const int OwnChangeGraceSeconds = 10;

    internal sealed record WledPreset(
        string Name,
        int EffectId,
        int PaletteId,
        int Speed,
        int Intensity,
        int Brightness = FullBrightness,
        int[][]? Colors = null,
        int? Custom1 = null,
        int? Custom2 = null,
        int? Custom3 = null,
        bool? Option1 = null);

    internal sealed record WledDevicePreset(int Id, string Name);

    internal sealed record ActivePresetEntry(
        string Name,
        int? DevicePresetId = null,
        WledPreset? FallbackPreset = null);

    internal sealed record WledStateFingerprint(
        bool IsOn,
        int PresetId,
        int Brightness,
        int? EffectId,
        int? PaletteId,
        int? Speed,
        int? Intensity,
        int[]? PrimaryColor);

    private readonly ILogger<KitchenCabinetWled> _logger;
    private readonly IScheduler _scheduler;
    private readonly InputBooleanEntity _nightMode;
    private readonly InputBooleanEntity _playlist;
    private readonly InputButtonEntity _nextPresetButton;
    private readonly SelectEntity _presetSelect;
    private readonly HolidayCalendar _holidays;
    private readonly IPeriodTimeline _daylightPeriod;
    private readonly IPeriodTimeline _eveningPeriod;
    private readonly string _wledIp;
    private readonly string? _tokenUserId;
    private readonly HttpClient _httpClient;
    private readonly CompositeDisposable _subscriptions = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _wledIoLock = new(1, 1);
    private readonly Lock _stateLock = new();

    private IDisposable? _effectCycleSubscription;
    private IDisposable? _watchdogSubscription;
    private int _currentEffectIndex = -1;
    private bool _initialized;
    private bool _isEveningRotating;
    private WledStateFingerprint? _lastFingerprint;
    private string? _lastAppliedPresetName;
    private DateTimeOffset? _lastAppliedAt;
    private string? _lastOwnPlaylistTargetState;
    private DateTimeOffset? _lastOwnPlaylistChangedAt;

    // Verified against live WLED 0.15.3 (250 RGB LEDs, 1D strip):
    // Effects: 102=Candle Multi, 67=Colorwaves, 107=Noise Pal, 80=Twinklefox,
    //          115=Blends, 110=Flow, 101=Pacifica
    // Palettes: 0=Default, 4=* Color Gradient, 13=Sunset, 21=Sunset 2, 47=Orangery, 51=Atlantica
    internal static readonly WledPreset[] EveningPresets =
    [
        // Warm amber & honey tea-light flicker — uses primary/secondary colors (col[0]/col[1]) with pal=0
        new("Amber Candlelight", EffectId: 102, PaletteId: 0, Speed: 75, Intensity: 175,
            Colors: [[255, 138, 28], [40, 12, 0]]),

        // Custom warm kitchen gradient: candlelight -> amber -> deep ember, gently drifting
        new("Warm Hearth Drift", EffectId: 67, PaletteId: 4, Speed: 32, Intensity: 110,
            Colors: [[255, 168, 76], [230, 82, 12], [110, 22, 4]]),

        // Slow organic Perlin-style waves in rich burnt orange / copper / warm gold
        new("Copper Ember", EffectId: 107, PaletteId: 47, Speed: 36, Intensity: 96),

        // Soft warm-white & golden fairy shimmer over a dim ember glow (o1=false keeps warm palette)
        new("Champagne Twinkle", EffectId: 80, PaletteId: 4, Speed: 38, Intensity: 140,
            Colors: [[255, 200, 125], [220, 115, 28], [36, 12, 2]], Option1: false),

        // Silky multi-zone warm sunset flow (amber, coral, muted plum) without harsh black dropouts
        new("Golden Hour Flow", EffectId: 110, PaletteId: 13, Speed: 28, Intensity: 80),

        // Ultra-slow velvety color morphs through warm bronze, amber, and terracotta
        new("Velvet Sunset", EffectId: 115, PaletteId: 21, Speed: 24, Intensity: 72),

        // Subtle warm-rose & candlelight glow for late-evening dining vibe
        new("Rosé Glow", EffectId: 67, PaletteId: 4, Speed: 26, Intensity: 95,
            Colors: [[255, 182, 120], [225, 72, 68], [96, 20, 48]]),

        // Calm, low-key oceanic shimmer (one cool-tone breather in the rotation)
        new("Moonlit Pacifica", EffectId: 101, PaletteId: 51, Speed: 42, Intensity: 120),
    ];

    // Verified against live WLED 0.15.3 (250 RGB LEDs, 1D strip):
    // Effects: 80=Twinklefox, 67=Colorwaves, 102=Candle Multi, 107=Noise Pal,
    //          110=Flow, 115=Blends, 103=Solid Glitter, 74=Colortwinkles
    // Palettes: 0=Default, 4=* Color Gradient, 5=* Colors Only, 10=Forest, 48=C9, 52=C9 2
    internal static readonly WledPreset[] ChristmasPresets =
    [
        // Classic vintage C9 bulb twinkle (red, gold, green, blue) over a warm dim base
        new("Vintage C9 Twinkle", EffectId: 80, PaletteId: 48, Speed: 42, Intensity: 150,
            Option1: false),

        // Soft red, evergreen & warm gold drifting waves
        new("Holly & Gold Drift", EffectId: 67, PaletteId: 4, Speed: 30, Intensity: 105,
            Colors: [[220, 18, 18], [16, 130, 32], [255, 190, 75]]),

        // Warm crimson hearth candlelight flicker
        new("Fireside Crimson Candle", EffectId: 102, PaletteId: 0, Speed: 70, Intensity: 175,
            Colors: [[235, 36, 16], [52, 8, 2]]),

        // Deep evergreen base with delicate warm-white fairy-light sparkle
        new("Evergreen Fairy Lights", EffectId: 103, PaletteId: 0, Speed: 48, Intensity: 90,
            Colors: [[12, 92, 26], [0, 0, 0], [255, 224, 155]]),

        // Classic candy-cane peppermint stripes gently flowing
        new("Peppermint Flow", EffectId: 110, PaletteId: 4, Speed: 28, Intensity: 85,
            Colors: [[235, 16, 20], [255, 232, 210], [180, 12, 18]]),

        // Gentle multi-color C9 holiday shimmer with warm amber accents
        new("C9 Holiday Shimmer", EffectId: 74, PaletteId: 52, Speed: 48, Intensity: 135),

        // Slow organic Perlin waves across deep pine and emerald forest tones
        new("Winter Pine Glow", EffectId: 107, PaletteId: 10, Speed: 32, Intensity: 96),

        // Ultra-slow velvety blend through cranberry red, warm champagne gold, and pine green
        new("Velvet Noel", EffectId: 115, PaletteId: 5, Speed: 24, Intensity: 78,
            Colors: [[210, 18, 28], [255, 198, 95], [14, 118, 34]]),
    ];

    public KitchenCabinetWled(
        ILogger<KitchenCabinetWled> logger,
        IScheduler scheduler,
        Entities entities,
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        HolidayCalendar holidays)
    {
        _logger = logger;
        _scheduler = scheduler;
        _nightMode = entities.InputBoolean.NightMode;
        _playlist = entities.InputBoolean.KitchenCabinetsPlaylist;
        _nextPresetButton = entities.InputButton.KitchenCabinetsNextPreset;
        _presetSelect = entities.Select.KitchenCabinetsPreset;
        _holidays = holidays;
        _daylightPeriod = AstroPeriods.LocalDaytimes;
        _eveningPeriod = AstroInstants.LocalSunsets.To(TimeZoneInstants.DailyAt(hour: NightModeStartHour));
        _wledIp = configuration.GetValue<string>("Wled:KitchenCabinetsIp") ?? "192.168.1.94";
        _tokenUserId = configuration.GetValue<string>("HomeAssistant:TokenUserId");
        _httpClient = httpClientFactory.CreateClient();
        _logger.LogInformation("KitchenCabinetWled: Initializing with WLED IP {Ip}", _wledIp);

        SubscribeToDaylightChanges();
        ScheduleNightModeStart();
        SubscribeToNightModeChanges();
        SubscribeToHolidayChanges();
        SubscribeToPlaylistControls();
        SubscribeToPresetSelectChanges();

        var initialMode = DetermineStartupMode(
            isDaylight: IsCurrentlyDaylight(),
            isEvening: IsCurrentlyEvening(),
            isNightModeOn: _nightMode.IsOn(),
            localHour: _scheduler.Now.LocalDateTime.Hour);

        _logger.LogInformation("KitchenCabinetWled: Startup mode resolved to {Mode}", initialMode);
        ApplyMode(initialMode, isSunsetTransition: false);
        _initialized = true;
    }

    public void Dispose()
    {
        StopEveningTimers();
        _cts.Cancel();
        _subscriptions.Dispose();
        _cts.Dispose();
        _wledIoLock.Dispose();
        GC.SuppressFinalize(this);
    }

    private bool IsCurrentlyDaylight() =>
        _daylightPeriod.ContainsInstant(_scheduler.Now.UtcDateTime);

    private bool IsCurrentlyEvening() =>
        !IsCurrentlyDaylight() && _eveningPeriod.ContainsInstant(_scheduler.Now.UtcDateTime);

    internal static LightMode DetermineStartupMode(
        bool isDaylight,
        bool isEvening,
        bool isNightModeOn,
        int localHour)
    {
        if (isDaylight)
        {
            return LightMode.Off;
        }

        if (isNightModeOn)
        {
            return LightMode.Night;
        }

        if (isEvening)
        {
            return LightMode.Evening;
        }

        // Between NightModeStartHour (23:00) and midnight, night mode is active even before
        // NightThermostat turns InputBoolean.NightMode on at 00:00.
        return localHour >= NightModeStartHour ? LightMode.Night : LightMode.Off;
    }

    internal static LightMode DetermineModeForNightModeChange(
        bool isDaylight,
        bool isEvening,
        bool isNightModeOn)
    {
        if (isDaylight)
        {
            return LightMode.Off;
        }

        if (isNightModeOn)
        {
            return LightMode.Night;
        }

        return isEvening ? LightMode.Evening : LightMode.Off;
    }

    internal WledPreset[] GetActiveEveningPresets() =>
        SelectEveningPresets(_holidays, _scheduler.Now.UtcDateTime);

    internal static WledPreset[] SelectEveningPresets(HolidayCalendar holidays, DateTime utcInstant) =>
        holidays.IsActive(Holiday.Christmas, utcInstant)
            ? ChristmasPresets
            : EveningPresets;

    internal static IReadOnlyList<WledDevicePreset> ParseTaggedPresets(JsonNode? presetsJson, string keyword)
    {
        if (presetsJson is not JsonObject obj || string.IsNullOrWhiteSpace(keyword))
        {
            return [];
        }

        var results = new List<WledDevicePreset>();
        foreach (var (key, value) in obj)
        {
            if (!int.TryParse(key, out var id) || id <= 0)
            {
                continue;
            }

            if (value is not JsonObject presetObj || presetObj.ContainsKey("playlist"))
            {
                continue;
            }

            string? name = null;
            if (presetObj["n"] is JsonValue nameValue && nameValue.TryGetValue<string>(out var rawName))
            {
                name = rawName;
            }

            if (string.IsNullOrWhiteSpace(name) || !name.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            results.Add(new WledDevicePreset(id, name));
        }

        results.Sort((a, b) => a.Id.CompareTo(b.Id));
        return results;
    }

    internal static IReadOnlyList<ActivePresetEntry> ResolveActivePresets(
        HolidayCalendar holidays,
        DateTime utcInstant,
        JsonNode? presetsJson)
    {
        var holiday = holidays.GetActiveHoliday(utcInstant);
        if (holiday?.WledPresetKeyword is { Length: > 0 } keyword)
        {
            var taggedHolidayPresets = ParseTaggedPresets(presetsJson, keyword);
            if (taggedHolidayPresets.Count > 0)
            {
                return [.. taggedHolidayPresets.Select(p => new ActivePresetEntry(p.Name, DevicePresetId: p.Id))];
            }

            if (holiday.Holiday == Holiday.Christmas)
            {
                return [.. ChristmasPresets.Select(p => new ActivePresetEntry(p.Name, FallbackPreset: p))];
            }
        }

        var taggedEveningPresets = ParseTaggedPresets(presetsJson, DefaultEveningTag);
        if (taggedEveningPresets.Count > 0)
        {
            return [.. taggedEveningPresets.Select(p => new ActivePresetEntry(p.Name, DevicePresetId: p.Id))];
        }

        return [.. EveningPresets.Select(p => new ActivePresetEntry(p.Name, FallbackPreset: p))];
    }

    internal static JsonObject BuildNativePresetState(int presetId, int transitionDeciseconds = TransitionDuration) =>
        new()
        {
            ["on"] = true,
            ["ps"] = presetId,
            ["tt"] = transitionDeciseconds,
            ["v"] = true
        };

    internal static JsonObject BuildFallbackRequestState(WledPreset preset, int transitionDeciseconds = TransitionDuration)
    {
        var state = BuildPresetState(preset);
        state["tt"] = transitionDeciseconds;
        state["v"] = true;
        return state;
    }

    internal static JsonObject BuildPresetState(WledPreset preset)
    {
        var seg = new JsonObject
        {
            ["id"] = 0,
            ["fx"] = preset.EffectId,
            ["pal"] = preset.PaletteId,
            ["sx"] = preset.Speed,
            ["ix"] = preset.Intensity,
            ["c1"] = preset.Custom1 ?? 128,
            ["c2"] = preset.Custom2 ?? 128,
            ["c3"] = preset.Custom3 ?? 16,
            ["o1"] = preset.Option1 ?? false,
            ["o2"] = false,
            ["o3"] = false
        };

        if (preset.Colors is { Length: > 0 })
        {
            var col = new JsonArray();
            foreach (var rgb in preset.Colors)
            {
                col.Add(new JsonArray { rgb[0], rgb[1], rgb[2] });
            }
            seg["col"] = col;
        }

        return new JsonObject
        {
            ["on"] = true,
            ["bri"] = preset.Brightness,
            ["transition"] = TransitionDuration,
            ["seg"] = new JsonArray { seg }
        };
    }

    internal static WledStateFingerprint? ParseStateFingerprint(JsonNode? stateJson)
    {
        if (stateJson is not JsonObject root)
        {
            return null;
        }

        var obj = root["state"] as JsonObject ?? root;
        if (!TryGetBool(obj["on"], out var isOn))
        {
            return null;
        }

        var ps = TryGetInt(obj["ps"], out var parsedPs) ? parsedPs : -1;
        var bri = TryGetInt(obj["bri"], out var parsedBri) ? parsedBri : 0;

        int? fx = null;
        int? pal = null;
        int? sx = null;
        int? ix = null;
        int[]? primaryColor = null;

        if (obj["seg"] is JsonArray { Count: > 0 } segArray && segArray[0] is JsonObject seg0)
        {
            if (TryGetInt(seg0["fx"], out var fxVal)) fx = fxVal;
            if (TryGetInt(seg0["pal"], out var palVal)) pal = palVal;
            if (TryGetInt(seg0["sx"], out var sxVal)) sx = sxVal;
            if (TryGetInt(seg0["ix"], out var ixVal)) ix = ixVal;

            if (seg0["col"] is JsonArray { Count: > 0 } colArray
                && colArray[0] is JsonArray { Count: >= 3 } rgb
                && TryGetInt(rgb[0], out var r)
                && TryGetInt(rgb[1], out var g)
                && TryGetInt(rgb[2], out var b))
            {
                primaryColor = [r, g, b];
            }
        }

        return new WledStateFingerprint(isOn, ps, bri, fx, pal, sx, ix, primaryColor);
    }

    internal static bool HasManualDivergence(WledStateFingerprint expected, WledStateFingerprint actual)
    {
        if (!actual.IsOn)
        {
            return true;
        }

        if (expected.PresetId > 0)
        {
            return actual.PresetId != expected.PresetId || actual.Brightness != expected.Brightness;
        }

        if (actual.Brightness != expected.Brightness
            || actual.EffectId != expected.EffectId
            || actual.PaletteId != expected.PaletteId
            || actual.Speed != expected.Speed
            || actual.Intensity != expected.Intensity)
        {
            return true;
        }

        if (expected.PrimaryColor is not null && actual.PrimaryColor is not null)
        {
            return !expected.PrimaryColor.SequenceEqual(actual.PrimaryColor);
        }

        return false;
    }

    private void ApplyMode(LightMode mode, bool isSunsetTransition)
    {
        switch (mode)
        {
            case LightMode.Evening:
                if (isSunsetTransition && _playlist.IsOff())
                {
                    _logger.LogInformation("KitchenCabinetWled: Sunset — resetting playlist to on");
                    RecordOwnPlaylistChange("on");
                    _playlist.TurnOn();
                }

                if (_playlist.IsOff())
                {
                    _logger.LogInformation("KitchenCabinetWled: Evening mode active with playlist off — staying paused");
                    StopEveningTimers();
                    return;
                }

                RunGuardedAsync(() => StartEveningModeAsync(_cts.Token), "starting evening mode");
                break;

            case LightMode.Night:
                StartNightMode();
                break;

            case LightMode.Off:
                TurnOffLight();
                break;
        }
    }

    private void SubscribeToDaylightChanges()
    {
        _subscriptions.Add(_daylightPeriod.SubscribeStartEnd(
            () =>
            {
                _logger.LogInformation("KitchenCabinetWled: Sunrise — turning off light for daylight hours");
                TurnOffLight();
            },
            () =>
            {
                if (_nightMode.IsOn())
                {
                    _logger.LogInformation("KitchenCabinetWled: Sunset while night mode is on — starting night mode");
                    StartNightMode();
                }
                else if (IsCurrentlyEvening())
                {
                    _logger.LogInformation("KitchenCabinetWled: Sunset — starting evening mode");
                    ApplyMode(LightMode.Evening, isSunsetTransition: true);
                }
                else
                {
                    _logger.LogInformation("KitchenCabinetWled: Sunset past evening window — starting night mode");
                    StartNightMode();
                }
            },
            _scheduler,
            includeCurrentSample: false));
    }

    private void ScheduleNightModeStart()
    {
        _subscriptions.Add(_scheduler.ScheduleCron($"0 {NightModeStartHour} * * *", () =>
        {
            if (IsCurrentlyDaylight())
            {
                _logger.LogInformation("KitchenCabinetWled: Skipping scheduled night mode at {Hour}:00 during daylight", NightModeStartHour);
                return;
            }

            _logger.LogInformation("KitchenCabinetWled: Night mode scheduled start at {Hour}:00", NightModeStartHour);
            StartNightMode();
        }));
    }

    private void SubscribeToNightModeChanges()
    {
        _subscriptions.Add(_nightMode
            .StateChanges()
            .Subscribe(s =>
            {
                if (s.New?.State is not ("on" or "off"))
                {
                    return;
                }

                var isNightModeOn = s.New.State == "on";
                var nextMode = DetermineModeForNightModeChange(
                    isDaylight: IsCurrentlyDaylight(),
                    isEvening: IsCurrentlyEvening(),
                    isNightModeOn: isNightModeOn);

                _logger.LogInformation("KitchenCabinetWled: Night mode turned {State} — switching to {Mode}", s.New.State, nextMode);
                ApplyMode(nextMode, isSunsetTransition: false);
            }));
    }

    private void SubscribeToHolidayChanges()
    {
        foreach (var holiday in _holidays.Holidays)
        {
            if (string.IsNullOrWhiteSpace(holiday.WledPresetKeyword))
            {
                continue;
            }

            var holidayName = holiday.Name;
            _subscriptions.Add(_holidays.Subscribe(
                holiday.Holiday,
                onStart: () =>
                {
                    if (!_initialized) return;
                    _logger.LogInformation("KitchenCabinetWled: {Holiday} season started", holidayName);
                    if (IsCurrentlyEvening() && _nightMode.IsOff() && !_playlist.IsOff())
                    {
                        RunGuardedAsync(() => StartEveningModeAsync(_cts.Token), $"starting {holidayName} evening mode");
                    }
                },
                onEnd: () =>
                {
                    if (!_initialized) return;
                    _logger.LogInformation("KitchenCabinetWled: {Holiday} season ended", holidayName);
                    if (IsCurrentlyEvening() && _nightMode.IsOff() && !_playlist.IsOff())
                    {
                        RunGuardedAsync(() => StartEveningModeAsync(_cts.Token), $"ending {holidayName} evening mode");
                    }
                },
                _scheduler));
        }
    }

    private void SubscribeToPlaylistControls()
    {
        _subscriptions.Add(_playlist
            .StateChanges()
            .Subscribe(s =>
            {
                if (s.New?.State is not ("on" or "off") || s.Old is null || s.Old.State == s.New.State)
                {
                    return;
                }

                if (s.New.State == "off")
                {
                    if (IsRecentOwnPlaylistChange("off", s.New.Context?.UserId))
                    {
                        return;
                    }

                    _logger.LogInformation("KitchenCabinetWled: Playlist turned off manually — holding current look");
                    StopEveningTimers();
                    return;
                }

                if (IsRecentOwnPlaylistChange("on", s.New.Context?.UserId))
                {
                    return;
                }

                if (!IsCurrentlyEvening() || _nightMode.IsOn())
                {
                    _logger.LogInformation("KitchenCabinetWled: Playlist enabled outside active evening window; will rotate at next evening");
                    return;
                }

                _logger.LogInformation("KitchenCabinetWled: Playlist enabled — refreshing presets and resuming rotation");
                RunGuardedAsync(() => ResumeEveningModeAsync(_cts.Token), "resuming evening rotation");
            }));

        _subscriptions.Add(_nextPresetButton
            .StateChanges()
            .Subscribe(s =>
            {
                if (s.Old is null
                    || s.New?.State is not { Length: > 0 } newState
                    || string.Equals(newState, s.Old.State, StringComparison.Ordinal)
                    || newState.Equals("unavailable", StringComparison.OrdinalIgnoreCase)
                    || newState.Equals("unknown", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                if (IsCurrentlyDaylight() || _nightMode.IsOn() || !IsCurrentlyEvening())
                {
                    _logger.LogInformation("KitchenCabinetWled: Ignoring Next Preset outside evening window");
                    return;
                }

                _logger.LogInformation("KitchenCabinetWled: Next Preset requested");
                RunGuardedAsync(() => AdvanceToNextPresetAsync(_cts.Token), "advancing to next preset");
            }));
    }

    private void SubscribeToPresetSelectChanges()
    {
        _subscriptions.Add(_presetSelect
            .StateChanges()
            .Subscribe(s =>
            {
                if (s.Old is null || s.New?.State is not { Length: > 0 } newState)
                {
                    return;
                }

                if (newState.Equals("unavailable", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                lock (_stateLock)
                {
                    if (!_isEveningRotating)
                    {
                        return;
                    }
                }

                if (!IsCurrentlyEvening() || _nightMode.IsOn() || _playlist.IsOff())
                {
                    return;
                }

                if (!string.IsNullOrEmpty(_tokenUserId)
                    && string.Equals(s.New.Context?.UserId, _tokenUserId, StringComparison.Ordinal))
                {
                    return;
                }

                if (IsWithinOwnApplyGrace(newState))
                {
                    return;
                }

                string? lastName;
                lock (_stateLock)
                {
                    lastName = _lastAppliedPresetName;
                }

                if (string.Equals(newState, lastName, StringComparison.Ordinal))
                {
                    return;
                }

                if (newState.Equals("unknown", StringComparison.OrdinalIgnoreCase))
                {
                    RunGuardedAsync(() => VerifyManualChangeAsync(_cts.Token), "verifying external WLED state change");
                    return;
                }

                AutoPauseForManualChange($"preset changed externally to '{newState}'");
            }));
    }

    private async Task StartEveningModeAsync(CancellationToken ct)
    {
        await _wledIoLock.WaitAsync(ct);
        try
        {
            if (_nightMode.IsOn() || !IsCurrentlyEvening() || _playlist.IsOff())
            {
                return;
            }

            var presetsJson = await GetWledJsonAsync("/presets.json", ct);
            var presets = ResolveActivePresets(_holidays, _scheduler.Now.UtcDateTime, presetsJson);
            if (presets.Count == 0)
            {
                return;
            }

            var initialIndex = Random.Shared.Next(presets.Count);
            await ApplyEveningPresetInternalAsync(presets, initialIndex, ct);
            ScheduleEveningTimers();

            var label = _holidays.GetActiveHoliday(_scheduler.Now.UtcDateTime)?.Name ?? "Standard";
            _logger.LogInformation(
                "KitchenCabinetWled: Evening mode ({Mode}) started with {Count} presets cycling every {Min} minutes",
                label, presets.Count, EffectCycleIntervalMinutes);
        }
        finally
        {
            _wledIoLock.Release();
        }
    }

    private async Task ResumeEveningModeAsync(CancellationToken ct)
    {
        await _wledIoLock.WaitAsync(ct);
        try
        {
            if (_nightMode.IsOn() || !IsCurrentlyEvening() || _playlist.IsOff())
            {
                return;
            }

            var presetsJson = await GetWledJsonAsync("/presets.json", ct);
            var presets = ResolveActivePresets(_holidays, _scheduler.Now.UtcDateTime, presetsJson);
            if (presets.Count == 0)
            {
                return;
            }

            var liveState = ParseStateFingerprint(await GetWledJsonAsync("/json/state", ct));
            if (liveState is { IsOn: true, PresetId: > 0 })
            {
                for (var i = 0; i < presets.Count; i++)
                {
                    if (presets[i].DevicePresetId == liveState.PresetId)
                    {
                        lock (_stateLock)
                        {
                            _currentEffectIndex = i;
                            _lastFingerprint = liveState;
                            _lastAppliedPresetName = presets[i].Name;
                            _lastAppliedAt = _scheduler.Now;
                        }

                        ScheduleEveningTimers();
                        _logger.LogInformation(
                            "KitchenCabinetWled: Resumed rotation keeping active preset '{Name}' (ps={Id})",
                            presets[i].Name, liveState.PresetId);
                        return;
                    }
                }
            }

            var nextIndex = PickNextIndex(presets, _currentEffectIndex, liveState?.PresetId);
            await ApplyEveningPresetInternalAsync(presets, nextIndex, ct);
            ScheduleEveningTimers();
        }
        finally
        {
            _wledIoLock.Release();
        }
    }

    private async Task AdvanceToNextPresetAsync(CancellationToken ct)
    {
        await _wledIoLock.WaitAsync(ct);
        try
        {
            if (_nightMode.IsOn() || IsCurrentlyDaylight() || !IsCurrentlyEvening())
            {
                return;
            }

            var presetsJson = await GetWledJsonAsync("/presets.json", ct);
            var presets = ResolveActivePresets(_holidays, _scheduler.Now.UtcDateTime, presetsJson);
            if (presets.Count == 0)
            {
                return;
            }

            int? currentPresetId;
            int currentIndex;
            lock (_stateLock)
            {
                currentPresetId = _lastFingerprint?.PresetId;
                currentIndex = _currentEffectIndex;
            }

            var nextIndex = PickNextIndex(presets, currentIndex, currentPresetId);
            await ApplyEveningPresetInternalAsync(presets, nextIndex, ct);

            if (!_playlist.IsOff())
            {
                ScheduleEveningTimers();
            }
        }
        finally
        {
            _wledIoLock.Release();
        }
    }

    private async Task CycleTickAsync(CancellationToken ct)
    {
        await _wledIoLock.WaitAsync(ct);
        try
        {
            if (_nightMode.IsOn() || !IsCurrentlyEvening() || _playlist.IsOff())
            {
                StopEveningTimers();
                return;
            }

            if (await CheckForManualDivergenceInternalAsync(ct))
            {
                return;
            }

            var presetsJson = await GetWledJsonAsync("/presets.json", ct);
            var presets = ResolveActivePresets(_holidays, _scheduler.Now.UtcDateTime, presetsJson);
            if (presets.Count == 0)
            {
                return;
            }

            int? currentPresetId;
            int currentIndex;
            lock (_stateLock)
            {
                currentPresetId = _lastFingerprint?.PresetId;
                currentIndex = _currentEffectIndex;
            }

            var nextIndex = PickNextIndex(presets, currentIndex, currentPresetId);
            await ApplyEveningPresetInternalAsync(presets, nextIndex, ct);
        }
        finally
        {
            _wledIoLock.Release();
        }
    }

    private async Task VerifyManualChangeAsync(CancellationToken ct)
    {
        await _wledIoLock.WaitAsync(ct);
        try
        {
            await CheckForManualDivergenceInternalAsync(ct);
        }
        finally
        {
            _wledIoLock.Release();
        }
    }

    private async Task<bool> CheckForManualDivergenceInternalAsync(CancellationToken ct)
    {
        WledStateFingerprint? expected;
        lock (_stateLock)
        {
            if (!_isEveningRotating || _lastFingerprint is null)
            {
                return false;
            }

            if (_lastAppliedAt is not null
                && (_scheduler.Now - _lastAppliedAt.Value) < TimeSpan.FromSeconds(OwnChangeGraceSeconds))
            {
                return false;
            }

            expected = _lastFingerprint;
        }

        if (_nightMode.IsOn() || !IsCurrentlyEvening() || _playlist.IsOff())
        {
            return false;
        }

        var actual = ParseStateFingerprint(await GetWledJsonAsync("/json/state", ct));
        if (actual is null)
        {
            return false;
        }

        if (!HasManualDivergence(expected, actual))
        {
            return false;
        }

        AutoPauseForManualChange(
            $"WLED state changed manually (on={actual.IsOn}, ps={expected.PresetId}->{actual.PresetId}, bri={expected.Brightness}->{actual.Brightness})");
        return true;
    }

    private async Task ApplyEveningPresetInternalAsync(
        IReadOnlyList<ActivePresetEntry> presets,
        int index,
        CancellationToken ct)
    {
        var entry = presets[index % presets.Count];
        JsonObject payload;
        WledStateFingerprint fallbackFingerprint;

        if (entry.DevicePresetId is int presetId)
        {
            _logger.LogInformation("KitchenCabinetWled: Applying native preset '{Name}' (ps={Id})", entry.Name, presetId);
            payload = BuildNativePresetState(presetId, TransitionDuration);
            fallbackFingerprint = new WledStateFingerprint(true, presetId, FullBrightness, null, null, null, null, null);
        }
        else if (entry.FallbackPreset is not null)
        {
            _logger.LogInformation(
                "KitchenCabinetWled: Applying fallback preset '{Name}' (fx={Fx}, pal={Pal})",
                entry.Name, entry.FallbackPreset.EffectId, entry.FallbackPreset.PaletteId);
            payload = BuildFallbackRequestState(entry.FallbackPreset, TransitionDuration);
            fallbackFingerprint = new WledStateFingerprint(
                IsOn: true,
                PresetId: -1,
                Brightness: entry.FallbackPreset.Brightness,
                EffectId: entry.FallbackPreset.EffectId,
                PaletteId: entry.FallbackPreset.PaletteId,
                Speed: entry.FallbackPreset.Speed,
                Intensity: entry.FallbackPreset.Intensity,
                PrimaryColor: entry.FallbackPreset.Colors is { Length: > 0 } c ? c[0] : null);
        }
        else
        {
            return;
        }

        lock (_stateLock)
        {
            _currentEffectIndex = index % presets.Count;
            _lastAppliedPresetName = entry.Name;
            _lastAppliedAt = _scheduler.Now;
            _lastFingerprint = fallbackFingerprint;
        }

        var responseJson = await PostWledStateAsync(payload, ct);
        var responseFingerprint = ParseStateFingerprint(responseJson);
        if (responseFingerprint is not null)
        {
            var resolvedFingerprint = entry.DevicePresetId is int expectedId && responseFingerprint.PresetId <= 0
                ? responseFingerprint with { PresetId = expectedId }
                : responseFingerprint;

            lock (_stateLock)
            {
                _lastFingerprint = resolvedFingerprint;
            }
        }
    }

    private int PickNextIndex(IReadOnlyList<ActivePresetEntry> presets, int currentIndex, int? currentPresetId)
    {
        if (presets.Count <= 1)
        {
            return 0;
        }

        var nextIndex = currentIndex < 0
            ? Random.Shared.Next(presets.Count)
            : (currentIndex + 1) % presets.Count;

        if (currentPresetId is > 0 && presets[nextIndex].DevicePresetId == currentPresetId)
        {
            nextIndex = (nextIndex + 1) % presets.Count;
        }

        return nextIndex;
    }

    private void ScheduleEveningTimers()
    {
        StopEveningTimers();

        lock (_stateLock)
        {
            _isEveningRotating = true;
        }

        _effectCycleSubscription = _scheduler.Schedule(
            TimeSpan.FromMinutes(EffectCycleIntervalMinutes),
            repeat =>
            {
                if (_nightMode.IsOn() || !IsCurrentlyEvening() || _playlist.IsOff())
                {
                    _logger.LogDebug("KitchenCabinetWled: Stopping effect cycle — night mode on, playlist off, or outside evening hours");
                    StopEveningTimers();
                    return;
                }

                RunGuardedAsync(() => CycleTickAsync(_cts.Token), "cycling evening preset");
                repeat(TimeSpan.FromMinutes(EffectCycleIntervalMinutes));
            });

        _watchdogSubscription = _scheduler.Schedule(
            TimeSpan.FromSeconds(ManualEditPollSeconds),
            repeat =>
            {
                if (_nightMode.IsOn() || !IsCurrentlyEvening() || _playlist.IsOff())
                {
                    StopEveningTimers();
                    return;
                }

                RunGuardedAsync(() => VerifyManualChangeAsync(_cts.Token), "polling WLED for manual edits");
                repeat(TimeSpan.FromSeconds(ManualEditPollSeconds));
            });
    }

    private void StopEveningTimers()
    {
        lock (_stateLock)
        {
            _isEveningRotating = false;
        }

        _effectCycleSubscription?.Dispose();
        _effectCycleSubscription = null;
        _watchdogSubscription?.Dispose();
        _watchdogSubscription = null;
    }

    private void AutoPauseForManualChange(string reason)
    {
        lock (_stateLock)
        {
            if (!_isEveningRotating)
            {
                return;
            }
        }

        _logger.LogInformation("KitchenCabinetWled: Auto-pausing rotation ({Reason})", reason);
        StopEveningTimers();

        if (!_playlist.IsOff())
        {
            RecordOwnPlaylistChange("off");
            _playlist.TurnOff();
        }
    }

    private void RecordOwnPlaylistChange(string targetState)
    {
        lock (_stateLock)
        {
            _lastOwnPlaylistTargetState = targetState;
            _lastOwnPlaylistChangedAt = _scheduler.Now;
        }
    }

    private bool IsRecentOwnPlaylistChange(string state, string? userId)
    {
        if (!string.IsNullOrEmpty(_tokenUserId)
            && string.Equals(userId, _tokenUserId, StringComparison.Ordinal))
        {
            return true;
        }

        lock (_stateLock)
        {
            return string.Equals(_lastOwnPlaylistTargetState, state, StringComparison.Ordinal)
                && _lastOwnPlaylistChangedAt is not null
                && (_scheduler.Now - _lastOwnPlaylistChangedAt.Value) <= TimeSpan.FromSeconds(OwnChangeGraceSeconds);
        }
    }

    private bool IsWithinOwnApplyGrace(string newState)
    {
        lock (_stateLock)
        {
            if (_lastAppliedAt is null
                || (_scheduler.Now - _lastAppliedAt.Value) > TimeSpan.FromSeconds(OwnChangeGraceSeconds))
            {
                return false;
            }

            return string.Equals(newState, _lastAppliedPresetName, StringComparison.Ordinal)
                || newState.Equals("unknown", StringComparison.OrdinalIgnoreCase);
        }
    }

    private void StartNightMode()
    {
        StopEveningTimers();
        lock (_stateLock)
        {
            _lastFingerprint = null;
            _lastAppliedPresetName = null;
        }

        _logger.LogInformation("KitchenCabinetWled: Starting night mode - 15% brightness, warm white");

        var state = new JsonObject
        {
            ["on"] = true,
            ["bri"] = NightModeBrightness,
            ["transition"] = TransitionDuration,
            ["seg"] = new JsonArray
            {
                new JsonObject
                {
                    ["id"] = 0,
                    ["fx"] = 0,
                    ["pal"] = 0,
                    ["col"] = new JsonArray
                    {
                        new JsonArray { 255, 196, 130 } // Soothing ~2700K warm white on RGB strip
                    }
                }
            }
        };

        RunGuardedAsync(() => SendSerializedStateAsync(state, _cts.Token), "starting night mode");
    }

    private void TurnOffLight()
    {
        StopEveningTimers();
        lock (_stateLock)
        {
            _lastFingerprint = null;
            _lastAppliedPresetName = null;
        }

        _logger.LogInformation("KitchenCabinetWled: Turning off light");

        var state = new JsonObject
        {
            ["on"] = false,
            ["transition"] = TransitionDuration
        };

        RunGuardedAsync(() => SendSerializedStateAsync(state, _cts.Token), "turning off light");
    }

    private async Task SendSerializedStateAsync(JsonNode state, CancellationToken ct)
    {
        await _wledIoLock.WaitAsync(ct);
        try
        {
            await PostWledStateAsync(state, ct);
        }
        finally
        {
            _wledIoLock.Release();
        }
    }

    private async Task<JsonNode?> PostWledStateAsync(JsonNode state, CancellationToken ct)
    {
        try
        {
            var json = state.ToJsonString();
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await _httpClient.PostAsync($"http://{_wledIp}/json/state", content, ct);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("KitchenCabinetWled: WLED POST /json/state returned {Status}", response.StatusCode);
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(ct);
            return string.IsNullOrWhiteSpace(body) ? null : JsonNode.Parse(body);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "KitchenCabinetWled: Failed to send WLED state");
            return null;
        }
    }

    private async Task<JsonNode?> GetWledJsonAsync(string path, CancellationToken ct)
    {
        try
        {
            using var response = await _httpClient.GetAsync($"http://{_wledIp}{path}", ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("KitchenCabinetWled: WLED GET {Path} returned {Status}", path, response.StatusCode);
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(ct);
            return string.IsNullOrWhiteSpace(body) ? null : JsonNode.Parse(body);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "KitchenCabinetWled: Failed to fetch {Path} from WLED", path);
            return null;
        }
    }

    private async void RunGuardedAsync(Func<Task> action, string operation)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            // App shutting down
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "KitchenCabinetWled: Unexpected error while {Operation}", operation);
        }
    }

    private static bool TryGetInt(JsonNode? node, out int value)
    {
        if (node is JsonValue jv && jv.TryGetValue<int>(out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static bool TryGetBool(JsonNode? node, out bool value)
    {
        if (node is JsonValue jv && jv.TryGetValue<bool>(out value))
        {
            return true;
        }

        value = false;
        return false;
    }
}
