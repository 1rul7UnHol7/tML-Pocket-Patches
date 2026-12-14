using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using MobileLauncher.Bootstrap.Platform;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Per-feature configuration persisted at <c>userdata/PerfConfig.json</c>.
/// Individual features default to safe-off when <see cref="CreateDefault"/> is used;
/// enabling the <c>mobile-perf</c> launcher patch activates <see cref="CreateRecommendedPreset"/>
/// on first run without overwriting any user-edited <c>PerfConfig.json</c>.
/// </summary>
public sealed class PerfConfig
{
    public const string FileName = "PerfConfig.json";
    public const int MinDustBudget = 100;
    public const int MaxDustBudget = 6000;
    public const int MinLightingCadence = 1;
    public const int MaxLightingCadence = 4;
    public const int MinRenderTargetCadence = 1;
    public const int MaxRenderTargetCadence = 4;
    public const int LowDustBudget = 600;
    public const int RecommendedDustBudget = 2000;
    public const int HighDustBudget = 3500;
    public const int FlagshipDustBudget = 6000;
    public const int RecommendedLightingCadence = 1;
    public const string RecommendedPresetName = "recommended";
    public const string ThermalModeOff = "off";
    public const string ThermalModeLight = "light";
    public const string ThermalModeOn = "on";

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
    };

    public bool GcSustainedLowLatency { get; init; }

    public bool OffscreenDustCulling { get; init; }

    public bool OffscreenGoreCulling { get; init; }

    public int MaxActiveDustBudget { get; init; }

    public int LightingUpdateBudget { get; init; }

    public int RenderTargetCadence { get; init; }

    public bool TileBatching { get; init; }

    public bool SpriteBatchFastPath { get; init; }

    public bool HotLoopPooling { get; init; }

    public bool SimdLightBlur { get; init; }

    public bool BigLittleParallelTuning { get; init; }

    public bool AssetLookupCache { get; init; }

    public bool OffscreenVisualDrawCulling { get; init; }

    public bool LowEndCullMargins { get; init; }

    public bool ThermalAutoStepDown { get; init; }

    public string ThermalStepDownMode { get; init; } = ThermalModeOff;

    // ---- Integrated PerformanceFixes features ----
    public bool CompactMemory { get; init; }

    public bool PoolAssetBuffers { get; init; }

    public bool LazyMusic { get; init; }

    public bool TrimHookMemory { get; init; }

    public bool LazyTextures { get; init; }

    public bool BackgroundXnbPreload { get; init; }

    public bool InterfaceListPerTick { get; init; }

    public bool PreframeSections { get; init; }

    public bool ModPackFixes { get; init; }

    public bool SpreadWorldUpdate { get; init; }

    public bool BlurLightInBackground { get; init; }

    public bool ReplayEntityDraws { get; init; }

    public bool SplitTicks { get; init; }

    public bool BlockClientTileSpawns { get; init; }

    public bool TileStreaming { get; init; }

    public bool SmoothOtherPlayers { get; init; }

    public bool WeakPcMode { get; init; }

    public bool HideOtherPlayersAttacks { get; init; }

    /// <summary>
    /// Opt-in smart dynamic world resolution scaling (100% -> 92% -> 85% -> 78%) with
    /// FidelityFX-style CAS sharpening and native-resolution UI/HUD (off by default).
    /// </summary>
    public bool DynamicResolutionScale { get; init; }

    public string EffectiveThermalStepDownMode =>
        NormalizeThermalMode(ThermalStepDownMode, ThermalAutoStepDown ? ThermalModeOn : ThermalModeOff);

    public static PerfConfig CreatePresetForRecommendedTier()
    {
        string? tier = Environment.GetEnvironmentVariable("TML_PERF_RECOMMENDED_TIER");
        if (string.Equals(tier, "low", StringComparison.OrdinalIgnoreCase))
        {
            return CreateLowPreset();
        }
        if (string.Equals(tier, "high", StringComparison.OrdinalIgnoreCase))
        {
            return CreateHighPreset();
        }
        if (string.Equals(tier, "flagship", StringComparison.OrdinalIgnoreCase))
        {
            return CreateFlagshipPreset();
        }
        return CreateRecommendedPreset();
    }

    public static PerfConfig CreateDefault() => new();

    public static PerfConfig CreateLowPreset() => new()
    {
        GcSustainedLowLatency = true,
        OffscreenDustCulling = true,
        OffscreenGoreCulling = true,
        MaxActiveDustBudget = LowDustBudget,
        LightingUpdateBudget = 2,
        RenderTargetCadence = 3,
        TileBatching = true,
        SpriteBatchFastPath = false,
        HotLoopPooling = true,
        SimdLightBlur = true,
        BigLittleParallelTuning = true,
        AssetLookupCache = true,
        OffscreenVisualDrawCulling = true,
        LowEndCullMargins = true,
        ThermalAutoStepDown = true,
        ThermalStepDownMode = ThermalModeOn,
        CompactMemory = true,
        PoolAssetBuffers = true,
        LazyMusic = true,
        TrimHookMemory = true,
        LazyTextures = true,
        BackgroundXnbPreload = true,
        InterfaceListPerTick = true,
        PreframeSections = true,
        ModPackFixes = true,
        SpreadWorldUpdate = true,
        BlurLightInBackground = true,
        ReplayEntityDraws = true,
        SplitTicks = true,
        BlockClientTileSpawns = true,
        TileStreaming = true,
        SmoothOtherPlayers = true,
        WeakPcMode = false,
        HideOtherPlayersAttacks = false,
    };

    /// <summary>
    /// Returns the verified daily-driver optimization preset activated when <c>mobile-perf</c>
    /// is enabled without an existing <c>userdata/PerfConfig.json</c>. Every toggle remains
    /// individually editable in <c>PerfConfig.json</c>.
    /// </summary>
    public static PerfConfig CreateRecommendedPreset() => new()
    {
        GcSustainedLowLatency = true,
        OffscreenDustCulling = true,
        OffscreenGoreCulling = true,
        MaxActiveDustBudget = RecommendedDustBudget,
        LightingUpdateBudget = RecommendedLightingCadence,
        RenderTargetCadence = 3,
        TileBatching = true,
        SpriteBatchFastPath = false,
        HotLoopPooling = true,
        SimdLightBlur = true,
        BigLittleParallelTuning = true,
        AssetLookupCache = true,
        OffscreenVisualDrawCulling = true,
        LowEndCullMargins = false,
        ThermalAutoStepDown = true,
        ThermalStepDownMode = ThermalModeOn,
        CompactMemory = true,
        PoolAssetBuffers = true,
        LazyMusic = true,
        TrimHookMemory = true,
        LazyTextures = true,
        BackgroundXnbPreload = true,
        InterfaceListPerTick = true,
        PreframeSections = true,
        ModPackFixes = true,
        SpreadWorldUpdate = true,
        BlurLightInBackground = true,
        ReplayEntityDraws = true,
        SplitTicks = true,
        BlockClientTileSpawns = true,
        TileStreaming = true,
        SmoothOtherPlayers = true,
        WeakPcMode = false,
        HideOtherPlayersAttacks = false,
    };

    public static PerfConfig CreateHighPreset() => new()
    {
        GcSustainedLowLatency = true,
        OffscreenDustCulling = true,
        OffscreenGoreCulling = true,
        MaxActiveDustBudget = HighDustBudget,
        LightingUpdateBudget = RecommendedLightingCadence,
        RenderTargetCadence = 2,
        TileBatching = true,
        SpriteBatchFastPath = false,
        HotLoopPooling = true,
        SimdLightBlur = true,
        BigLittleParallelTuning = true,
        AssetLookupCache = true,
        OffscreenVisualDrawCulling = true,
        LowEndCullMargins = false,
        ThermalAutoStepDown = true,
        ThermalStepDownMode = ThermalModeLight,
        CompactMemory = true,
        PoolAssetBuffers = true,
        LazyMusic = true,
        TrimHookMemory = true,
        LazyTextures = true,
        BackgroundXnbPreload = true,
        InterfaceListPerTick = true,
        PreframeSections = true,
        ModPackFixes = true,
        SpreadWorldUpdate = true,
        BlurLightInBackground = true,
        ReplayEntityDraws = true,
        SplitTicks = true,
        BlockClientTileSpawns = true,
        TileStreaming = true,
        SmoothOtherPlayers = true,
        WeakPcMode = false,
        HideOtherPlayersAttacks = false,
    };

    public static PerfConfig CreateFlagshipPreset() => new()
    {
        GcSustainedLowLatency = true,
        OffscreenDustCulling = false,
        OffscreenGoreCulling = false,
        MaxActiveDustBudget = FlagshipDustBudget,
        LightingUpdateBudget = RecommendedLightingCadence,
        RenderTargetCadence = 2,
        TileBatching = true,
        SpriteBatchFastPath = false,
        HotLoopPooling = true,
        SimdLightBlur = true,
        BigLittleParallelTuning = false,
        AssetLookupCache = true,
        OffscreenVisualDrawCulling = true,
        LowEndCullMargins = false,
        ThermalAutoStepDown = false,
        ThermalStepDownMode = ThermalModeOff,
        CompactMemory = true,
        PoolAssetBuffers = true,
        LazyMusic = true,
        TrimHookMemory = true,
        LazyTextures = true,
        BackgroundXnbPreload = true,
        InterfaceListPerTick = true,
        PreframeSections = true,
        ModPackFixes = true,
        SpreadWorldUpdate = true,
        BlurLightInBackground = true,
        ReplayEntityDraws = true,
        SplitTicks = true,
        BlockClientTileSpawns = true,
        TileStreaming = true,
        SmoothOtherPlayers = true,
        WeakPcMode = false,
        HideOtherPlayersAttacks = false,
    };

    public static string ResolveUserDataDirectory(IAndroidBridge? bridge, string? savePathOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(savePathOverride))
        {
            return savePathOverride;
        }

        if (OperatingSystem.IsAndroid() ||
            string.Equals(Environment.GetEnvironmentVariable("TML_ANDROID"), "1", StringComparison.Ordinal))
        {
            string? xdgConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (!string.IsNullOrWhiteSpace(xdgConfig))
            {
                return xdgConfig;
            }

            string? home = Environment.GetEnvironmentVariable("HOME");
            if (!string.IsNullOrWhiteSpace(home))
            {
                return home;
            }
        }

        if (bridge is not null && !string.IsNullOrWhiteSpace(bridge.FilesDirectory))
        {
            return Path.Combine(bridge.FilesDirectory, "userdata");
        }

        return Path.Combine(AppContext.BaseDirectory, "userdata");
    }

    public static string ResolveConfigPath(IAndroidBridge? bridge, string? savePathOverride = null) =>
        Path.Combine(ResolveUserDataDirectory(bridge, savePathOverride), FileName);

    public static PerfConfig LoadOrCreate(string configPath) =>
        LoadOrCreate(configPath, useRecommendedPreset: false);

    public static PerfConfig LoadOrCreate(string configPath, bool useRecommendedPreset)
    {
        if (string.IsNullOrWhiteSpace(configPath))
        {
            Console.WriteLine(useRecommendedPreset
                ? "[MobilePerfConfig] Empty config path; using recommended preset."
                : "[MobilePerfConfig] Empty config path; using safe defaults.");
            return useRecommendedPreset ? CreateRecommendedPreset() : CreateDefault();
        }

        try
        {
            if (!File.Exists(configPath))
            {
                PerfConfig initial = useRecommendedPreset ? CreatePresetForRecommendedTier() : CreateDefault();
                TryWriteDefaultFile(configPath, initial, useRecommendedPreset);
                return initial;
            }

            string rawJson = File.ReadAllText(configPath);
            if (string.IsNullOrWhiteSpace(rawJson))
            {
                Console.WriteLine($"[MobilePerfConfig] '{configPath}' is empty; falling back to safe defaults.");
                return CreateDefault();
            }

            using JsonDocument document = JsonDocument.Parse(
                rawJson,
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip,
                });

            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                Console.WriteLine($"[MobilePerfConfig] '{configPath}' root must be a JSON object; using safe defaults.");
                return CreateDefault();
            }

            var fields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                fields[property.Name] = property.Value;
            }

            PerfConfig baseline = ResolvePresetBaseline(fields, out bool explicitOffPreset);
            PerfConfig extendedBaseline = useRecommendedPreset && !explicitOffPreset && !fields.ContainsKey("Preset")
                ? CreateRecommendedPreset()
                : baseline;
            string thermalMode = ReadThermalStepDownMode(fields, baseline.EffectiveThermalStepDownMode);
            bool tileBatching = ReadBool(fields, nameof(TileBatching), baseline.TileBatching);
            int defaultRtCadence = baseline.RenderTargetCadence > 0
                ? baseline.RenderTargetCadence
                : (tileBatching ? 2 : 0);

            return new PerfConfig
            {
                GcSustainedLowLatency = ReadBool(fields, nameof(GcSustainedLowLatency), baseline.GcSustainedLowLatency),
                OffscreenDustCulling = ReadBool(fields, nameof(OffscreenDustCulling), baseline.OffscreenDustCulling),
                OffscreenGoreCulling = ReadBool(fields, nameof(OffscreenGoreCulling), baseline.OffscreenGoreCulling),
                MaxActiveDustBudget = ReadBudgetInt(fields, nameof(MaxActiveDustBudget), baseline.MaxActiveDustBudget, MinDustBudget, MaxDustBudget),
                LightingUpdateBudget = ReadBudgetInt(fields, nameof(LightingUpdateBudget), baseline.LightingUpdateBudget, MinLightingCadence, MaxLightingCadence),
                RenderTargetCadence = ReadBudgetInt(fields, nameof(RenderTargetCadence), defaultRtCadence, MinRenderTargetCadence, MaxRenderTargetCadence),
                TileBatching = tileBatching,
                SpriteBatchFastPath = ReadBool(fields, nameof(SpriteBatchFastPath), baseline.SpriteBatchFastPath),
                HotLoopPooling = ReadBool(fields, nameof(HotLoopPooling), baseline.HotLoopPooling),
                SimdLightBlur = ReadBool(fields, nameof(SimdLightBlur), baseline.SimdLightBlur),
                BigLittleParallelTuning = ReadBool(fields, nameof(BigLittleParallelTuning), baseline.BigLittleParallelTuning),
                AssetLookupCache = ReadBool(fields, nameof(AssetLookupCache), baseline.AssetLookupCache),
                OffscreenVisualDrawCulling = ReadBool(fields, nameof(OffscreenVisualDrawCulling), baseline.OffscreenVisualDrawCulling),
                LowEndCullMargins = ReadBool(fields, nameof(LowEndCullMargins), baseline.LowEndCullMargins),
                ThermalAutoStepDown = !string.Equals(thermalMode, ThermalModeOff, StringComparison.Ordinal),
                ThermalStepDownMode = thermalMode,
                CompactMemory = ReadBool(fields, nameof(CompactMemory), extendedBaseline.CompactMemory),
                PoolAssetBuffers = ReadBool(fields, nameof(PoolAssetBuffers), extendedBaseline.PoolAssetBuffers),
                LazyMusic = ReadBool(fields, nameof(LazyMusic), extendedBaseline.LazyMusic),
                TrimHookMemory = ReadBool(fields, nameof(TrimHookMemory), extendedBaseline.TrimHookMemory),
                LazyTextures = ReadBool(fields, nameof(LazyTextures), extendedBaseline.LazyTextures),
                BackgroundXnbPreload = ReadBool(fields, nameof(BackgroundXnbPreload), extendedBaseline.BackgroundXnbPreload),
                InterfaceListPerTick = ReadBool(fields, nameof(InterfaceListPerTick), extendedBaseline.InterfaceListPerTick),
                PreframeSections = ReadBool(fields, nameof(PreframeSections), extendedBaseline.PreframeSections),
                ModPackFixes = ReadBool(fields, nameof(ModPackFixes), extendedBaseline.ModPackFixes),
                SpreadWorldUpdate = ReadBool(fields, nameof(SpreadWorldUpdate), extendedBaseline.SpreadWorldUpdate),
                BlurLightInBackground = ReadBool(fields, nameof(BlurLightInBackground), extendedBaseline.BlurLightInBackground),
                ReplayEntityDraws = ReadBool(fields, nameof(ReplayEntityDraws), extendedBaseline.ReplayEntityDraws),
                SplitTicks = ReadBool(fields, nameof(SplitTicks), extendedBaseline.SplitTicks),
                BlockClientTileSpawns = ReadBool(fields, nameof(BlockClientTileSpawns), extendedBaseline.BlockClientTileSpawns),
                TileStreaming = ReadBool(fields, nameof(TileStreaming), extendedBaseline.TileStreaming),
                SmoothOtherPlayers = ReadBool(fields, nameof(SmoothOtherPlayers), extendedBaseline.SmoothOtherPlayers),
                WeakPcMode = ReadBool(fields, nameof(WeakPcMode), extendedBaseline.WeakPcMode),
                HideOtherPlayersAttacks = ReadBool(fields, nameof(HideOtherPlayersAttacks), extendedBaseline.HideOtherPlayersAttacks),
                DynamicResolutionScale = ReadBool(fields, nameof(DynamicResolutionScale), false),
            };
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Console.WriteLine($"[MobilePerfConfig] Failed to load '{configPath}'; using safe defaults: {ex.Message}");
            return CreateDefault();
        }
    }

    public string ToSummary() =>
        $"gcLowLatency={OnOff(GcSustainedLowLatency)}, " +
        $"dustCull={OnOff(OffscreenDustCulling)}, " +
        $"goreCull={OnOff(OffscreenGoreCulling)}, " +
        $"dustBudget={MaxActiveDustBudget}, " +
        $"lightingBudget={LightingUpdateBudget}, " +
        $"rtCadence={RenderTargetCadence}, " +
        $"tileBatch={OnOff(TileBatching)}, " +
        $"spriteBatchFast={OnOff(SpriteBatchFastPath)}, " +
        $"hotLoopPool={OnOff(HotLoopPooling)}, " +
        $"simdLight={OnOff(SimdLightBlur)}, " +
        $"parallelTune={OnOff(BigLittleParallelTuning)}, " +
        $"assetCache={OnOff(AssetLookupCache)}, " +
        $"visualDrawCull={OnOff(OffscreenVisualDrawCulling)}, " +
        $"lowEndMargins={OnOff(LowEndCullMargins)}, " +
        $"drs={OnOff(DynamicResolutionScale)}, " +
        $"thermalStep={EffectiveThermalStepDownMode}, " +
        $"compactMem={OnOff(CompactMemory)}, " +
        $"assetBuf={OnOff(PoolAssetBuffers)}, " +
        $"lazyMusic={OnOff(LazyMusic)}, " +
        $"hookMem={OnOff(TrimHookMemory)}, " +
        $"lazyTex={OnOff(LazyTextures)}, " +
        $"xnbPreload={OnOff(BackgroundXnbPreload)}, " +
        $"uiListTick={OnOff(InterfaceListPerTick)}, " +
        $"preframeSec={OnOff(PreframeSections)}, " +
        $"packFixes={OnOff(ModPackFixes)}, " +
        $"spreadWorld={OnOff(SpreadWorldUpdate)}, " +
        $"blurAhead={OnOff(BlurLightInBackground)}, " +
        $"entityReplay={OnOff(ReplayEntityDraws)}, " +
        $"splitTicks={OnOff(SplitTicks)}, " +
        $"mpSpawnGuard={OnOff(BlockClientTileSpawns)}, " +
        $"mpTileStream={OnOff(TileStreaming)}, " +
        $"mpSmooth={OnOff(SmoothOtherPlayers)}, " +
        $"mpWeakPc={OnOff(WeakPcMode)}, " +
        $"mpHideAtk={OnOff(HideOtherPlayersAttacks)}";

    public static string NormalizeThermalMode(string? raw, string fallback = ThermalModeOff)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        string trimmed = raw.Trim();
        if (string.Equals(trimmed, ThermalModeOn, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase))
        {
            return ThermalModeOn;
        }

        if (string.Equals(trimmed, ThermalModeLight, StringComparison.OrdinalIgnoreCase))
        {
            return ThermalModeLight;
        }

        if (string.Equals(trimmed, ThermalModeOff, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase))
        {
            return ThermalModeOff;
        }

        return fallback;
    }

    private static string ReadThermalStepDownMode(Dictionary<string, JsonElement> fields, string defaultMode)
    {
        if (fields.TryGetValue(nameof(ThermalStepDownMode), out JsonElement modeElement))
        {
            if (modeElement.ValueKind == JsonValueKind.String)
            {
                string parsed = NormalizeThermalMode(modeElement.GetString(), string.Empty);
                if (parsed.Length > 0)
                {
                    return parsed;
                }
            }
            else if (modeElement.ValueKind == JsonValueKind.True)
            {
                return ThermalModeOn;
            }
            else if (modeElement.ValueKind == JsonValueKind.False)
            {
                return ThermalModeOff;
            }

            Console.WriteLine($"[MobilePerfConfig] Invalid thermal mode for '{nameof(ThermalStepDownMode)}'; using {defaultMode}.");
            return defaultMode;
        }

        if (fields.TryGetValue(nameof(ThermalAutoStepDown), out JsonElement legacyElement))
        {
            if (legacyElement.ValueKind == JsonValueKind.True)
            {
                return ThermalModeOn;
            }

            if (legacyElement.ValueKind == JsonValueKind.False)
            {
                return ThermalModeOff;
            }

            if (legacyElement.ValueKind == JsonValueKind.String)
            {
                string parsed = NormalizeThermalMode(legacyElement.GetString(), string.Empty);
                if (parsed.Length > 0)
                {
                    return parsed;
                }
            }

            Console.WriteLine($"[MobilePerfConfig] Invalid value for '{nameof(ThermalAutoStepDown)}'; using {defaultMode}.");
            return defaultMode;
        }

        return defaultMode;
    }

    private static string OnOff(bool value) => value ? "on" : "off";

    private static bool ReadBool(Dictionary<string, JsonElement> fields, string name, bool defaultValue)
    {
        if (!fields.TryGetValue(name, out JsonElement element))
        {
            return defaultValue;
        }

        if (element.ValueKind == JsonValueKind.True)
        {
            return true;
        }

        if (element.ValueKind == JsonValueKind.False)
        {
            return false;
        }

        Console.WriteLine($"[MobilePerfConfig] Invalid boolean for '{name}' ({element.ValueKind}); using {defaultValue}.");
        return defaultValue;
    }

    private static int ReadBudgetInt(
        Dictionary<string, JsonElement> fields,
        string name,
        int defaultValue,
        int minPositive,
        int maxPositive)
    {
        if (!fields.TryGetValue(name, out JsonElement element))
        {
            return defaultValue;
        }

        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out int parsed))
        {
            Console.WriteLine($"[MobilePerfConfig] Invalid integer for '{name}' ({element.ValueKind}); using {defaultValue}.");
            return defaultValue;
        }

        if (parsed == 0)
        {
            return 0;
        }

        if (parsed < 0)
        {
            Console.WriteLine($"[MobilePerfConfig] Negative value {parsed} for '{name}'; disabling (0).");
            return 0;
        }

        int clamped = Math.Clamp(parsed, minPositive, maxPositive);
        if (clamped != parsed)
        {
            Console.WriteLine($"[MobilePerfConfig] Clamped '{name}' from {parsed} to {clamped}.");
        }

        return clamped;
    }

    private static PerfConfig ResolvePresetBaseline(Dictionary<string, JsonElement> fields, out bool explicitOffPreset)
    {
        explicitOffPreset = false;
        if (!fields.TryGetValue("Preset", out JsonElement presetElement))
        {
            return CreateDefault();
        }

        if (presetElement.ValueKind != JsonValueKind.String)
        {
            Console.WriteLine($"[MobilePerfConfig] Invalid Preset ({presetElement.ValueKind}); using safe-off baseline for omitted fields.");
            return CreateDefault();
        }

        string preset = (presetElement.GetString() ?? string.Empty).Trim();
        if (string.Equals(preset, "low", StringComparison.OrdinalIgnoreCase))
        {
            return CreateLowPreset();
        }

        if (string.Equals(preset, RecommendedPresetName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(preset, "mid", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(preset, "mobile-perf", StringComparison.OrdinalIgnoreCase))
        {
            return CreateRecommendedPreset();
        }

        if (string.Equals(preset, "high", StringComparison.OrdinalIgnoreCase))
        {
            return CreateHighPreset();
        }

        if (string.Equals(preset, "flagship", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(preset, "max", StringComparison.OrdinalIgnoreCase))
        {
            return CreateFlagshipPreset();
        }

        if (preset.Length == 0 ||
            string.Equals(preset, "off", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(preset, "default", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(preset, "custom", StringComparison.OrdinalIgnoreCase))
        {
            explicitOffPreset = string.Equals(preset, "off", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(preset, "default", StringComparison.OrdinalIgnoreCase);
            return CreateDefault();
        }

        Console.WriteLine($"[MobilePerfConfig] Unknown preset '{preset}'; using safe-off baseline for omitted fields.");
        return CreateDefault();
    }

    private static void TryWriteDefaultFile(string configPath, PerfConfig initial, bool isRecommendedPreset)
    {
        try
        {
            string? directory = Path.GetDirectoryName(configPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string json = JsonSerializer.Serialize(initial, WriteOptions) + "\n";
            string tempPath = configPath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, configPath, overwrite: true);
            Console.WriteLine(isRecommendedPreset
                ? $"[MobilePerfConfig] Created recommended preset config at '{configPath}'."
                : $"[MobilePerfConfig] Created default config at '{configPath}'.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Console.WriteLine($"[MobilePerfConfig] Could not write default config '{configPath}': {ex.Message}");
        }
    }
}
