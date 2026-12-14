using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MobileLauncher.Bootstrap.Platform;
using MobileLauncher.Patches.Performance;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.UI;

namespace MobileLauncher.Patches.Ui;

/// <summary>
/// Streams tModLoader's UILoadMods progress (stage, mod id/name/version, index/total, sub-progress)
/// to the Android launcher/game orbit loading UI via the existing SetStartupStatus bridge channel,
/// wires AndroidLauncherAction.Cancel back into UILoadMods._cts, and suppresses drawing the legacy
/// blue UIProgressBar while Android renders the synced UI.
/// </summary>
internal static class ModLoadUiSyncPatch
{
    internal const string ModLoadStatusTitle = "__modload__";
    private const int ErrorMessageMenuMode = 10005;
    private const long SubProgressThrottleMs = 80;

    private const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    private const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    private delegate void VoidSelfOrig(object self);
    private delegate void VoidSelfHook(VoidSelfOrig orig, object self);
    private delegate void SetLoadStageOrig(object self, string stageText, int modCount);
    private delegate void SetLoadStageHook(SetLoadStageOrig orig, object self, string stageText, int modCount);
    private delegate void SetCurrentModOrig(object self, int i, string modName, string displayName, Version version);
    private delegate void SetCurrentModHook(SetCurrentModOrig orig, object self, int i, string modName, string displayName, Version version);
    private delegate void SetSubProgressOrig(object self, string value);
    private delegate void SetSubProgressHook(SetSubProgressOrig orig, object self, string value);
    private delegate void UpdateOrig(object self, GameTime gameTime);
    private delegate void UpdateHook(UpdateOrig orig, object self, GameTime gameTime);
    private delegate void UserInterfaceDrawOrig(UserInterface self, SpriteBatch spriteBatch, GameTime time);
    private delegate void UserInterfaceDrawHook(UserInterfaceDrawOrig orig, UserInterface self, SpriteBatch spriteBatch, GameTime time);
    private delegate void UpdateAudioOrig(Main self);
    private delegate void UpdateAudioHook(UpdateAudioOrig orig, Main self);

    private static readonly object StateLock = new();
    private static IAndroidBridge? _bridge;
    private static FieldInfo? _ctsField;
    private static MethodInfo? _setLoadStageMethod;
    private static bool _muteMusicDuringLoad = true;
    private static bool _musicPausedByLoader;

    private static volatile object? _activeLoadMods;
    private static volatile bool _syncActive;
    private static volatile bool _firstBootCompleted;
    private static volatile bool _cancelRequested;
    private static int _cancelTriggered;

    private static bool _isReload;
    private static int _stageIndex;
    private static float _stageFill;
    private static string _stageLabel = "Finding Mods";
    private static string _modId = string.Empty;
    private static string _modDisplayName = string.Empty;
    private static string _modVersion = string.Empty;
    private static int _modIndex;
    private static int _modTotal;
    private static string _subProgress = string.Empty;
    private static bool _cancelling;
    private static bool _checkedShaderStage;
    private static bool _expectShaderStage;
    private static int _highestPercent;
    private static long _lastSubEmitTicks;
    private static string _lastPayload = string.Empty;
    private static int _lastEmittedPercent = -1;
    private static CancellationTokenSource? _cancelListenerCts;

    internal static bool IsSyncActive => _syncActive;

    internal static string CleanDisplayText(string? raw) => CleanText(raw);

    public static void Install(List<IDisposable> hooks, IAndroidBridge bridge)
    {
        if (bridge is NullAndroidBridge)
            return;

        bool uiSyncEnabled = string.Equals(Environment.GetEnvironmentVariable("TML_MODLOAD_UI_SYNC"), "1", StringComparison.Ordinal);
        bool muteMusicEnabled = string.Equals(Environment.GetEnvironmentVariable("TML_MUTE_LOADING_MUSIC"), "1", StringComparison.Ordinal);
        if (!uiSyncEnabled && !muteMusicEnabled)
            return;

        try
        {
            _bridge = bridge;
            _muteMusicDuringLoad = muteMusicEnabled;
            _musicPausedByLoader = false;

            var created = new List<IDisposable>(8);

            if (uiSyncEnabled)
            {
                var tmlAssembly = typeof(Mod).Assembly;
                var loadModsType = tmlAssembly.GetType("Terraria.ModLoader.UI.UILoadMods", throwOnError: false);
                var progressType = tmlAssembly.GetType("Terraria.ModLoader.UI.UIProgress", throwOnError: false);
                if (loadModsType is not null && progressType is not null)
                {
                    var onActivate = loadModsType.GetMethod("OnActivate", AnyInstance, null, Type.EmptyTypes, null);
                    var onDeactivate = loadModsType.GetMethod("OnDeactivate", AnyInstance, null, Type.EmptyTypes, null);
                    var setLoadStage = loadModsType.GetMethod("SetLoadStage", AnyInstance, null, new[] { typeof(string), typeof(int) }, null);
                    var setCurrentMod = loadModsType.GetMethod("SetCurrentMod", AnyInstance, null,
                        new[] { typeof(int), typeof(string), typeof(string), typeof(Version) }, null);
                    var setSubProgress = progressType.GetProperty("SubProgressText", AnyInstance)?.GetSetMethod(true);
                    var update = progressType.GetMethod("Update", AnyInstance, null, new[] { typeof(GameTime) }, null);
                    var uiDraw = typeof(UserInterface).GetMethod("Draw", AnyInstance, null, new[] { typeof(SpriteBatch), typeof(GameTime) }, null);

                    if (onActivate is not null && onDeactivate is not null && setLoadStage is not null && setCurrentMod is not null && uiDraw is not null)
                    {
                        _ctsField = loadModsType.GetField("_cts", AnyInstance);
                        _setLoadStageMethod = setLoadStage;
                        created.Add(new Hook(onActivate, (VoidSelfHook)OnActivateHook));
                        created.Add(new Hook(onDeactivate, (VoidSelfHook)OnDeactivateHook));
                        created.Add(new Hook(setLoadStage, (SetLoadStageHook)OnSetLoadStageHook));
                        created.Add(new Hook(setCurrentMod, (SetCurrentModHook)OnSetCurrentModHook));
                        created.Add(new Hook(uiDraw, (UserInterfaceDrawHook)OnUserInterfaceDrawHook));
                        if (setSubProgress is not null)
                            created.Add(new Hook(setSubProgress, (SetSubProgressHook)OnSetSubProgressHook));
                        if (update is not null)
                            created.Add(new Hook(update, (UpdateHook)OnUpdateHook));
                    }
                }
            }

            if (muteMusicEnabled)
            {
                var updateAudio = typeof(Main).GetMethod("UpdateAudio", AnyInstance, null, Type.EmptyTypes, null);
                if (updateAudio is not null)
                    created.Add(new Hook(updateAudio, (UpdateAudioHook)OnUpdateAudioHook));
            }

            hooks.AddRange(created);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ModLoadUiSync] Hook install skipped: {ex.Message}");
        }
    }

    public static void Reset()
    {
        StopCancelListener();
        ShaderWarmupPatch.CancelOrbitStage();
        _syncActive = false;
        _activeLoadMods = null;
        _checkedShaderStage = false;
        _expectShaderStage = false;
        _cancelRequested = false;
        Interlocked.Exchange(ref _cancelTriggered, 0);
        _bridge = null;
    }

    private static void OnActivateHook(VoidSelfOrig orig, object self)
    {
        lock (StateLock)
        {
            _activeLoadMods = self;
            _isReload = _firstBootCompleted;
            _stageIndex = 0;
            _stageFill = 0f;
            _stageLabel = "Finding Mods";
            _modId = string.Empty;
            _modDisplayName = string.Empty;
            _modVersion = string.Empty;
            _modIndex = 0;
            _modTotal = 0;
            _subProgress = string.Empty;
            _cancelling = false;
            _checkedShaderStage = false;
            _expectShaderStage = false;
            _cancelRequested = false;
            Interlocked.Exchange(ref _cancelTriggered, 0);
            _highestPercent = _isReload ? 0 : 45;
            _lastSubEmitTicks = 0;
            _lastPayload = string.Empty;
            _lastEmittedPercent = -1;
            _syncActive = true;
        }

        // Drop any stale Cancel events queued during a prior load before starting this session.
        _bridge?.DrainLauncherActions();
        EmitState(force: true);
        orig(self);
        if (_syncActive && ReferenceEquals(_activeLoadMods, self))
        {
            _bridge?.DrainLauncherActions();
            StartCancelListener();
        }
    }

    private static void OnDeactivateHook(VoidSelfOrig orig, object self)
    {
        try
        {
            orig(self);
        }
        finally
        {
            if (ReferenceEquals(_activeLoadMods, self))
            {
                FinishSession(isError: Main.menuMode == ErrorMessageMenuMode);
            }
        }
    }

    private static void OnSetLoadStageHook(SetLoadStageOrig orig, object self, string stageText, int modCount)
    {
        orig(self, stageText, modCount);
        if (!ReferenceEquals(self, _activeLoadMods) || !_syncActive)
            return;

        bool changed = false;
        bool shouldCheckShaderStage = false;
        lock (StateLock)
        {
            var mapped = MapStage(stageText, _stageIndex);
            if (mapped.IsCancel)
            {
                _cancelling = true;
                _stageLabel = CleanLocalized(stageText, "Cancelling...");
                _subProgress = "Returning to Mods menu...";
                changed = true;
            }
            else if (_cancelling)
            {
                // During post-cancel vanilla cleanup tML still emits Adding Recipes / Resizing stages;
                // keep the header clearly indicating cancellation instead of looking stuck loading.
                string step = CleanStageHeader(stageText, mapped.FallbackLabel);
                _stageLabel = "Cancelling...";
                _subProgress = string.IsNullOrEmpty(step) ? "Cleaning up..." : $"Cleaning up · {step}";
                _modId = string.Empty;
                _modDisplayName = string.Empty;
                _modVersion = string.Empty;
                _modIndex = 0;
                _modTotal = 0;
                changed = true;
            }
            else
            {
                if (mapped.Bucket >= _stageIndex)
                {
                    if (mapped.Bucket > _stageIndex)
                        _stageFill = 0f;
                    _stageIndex = mapped.Bucket;
                }
                if (_stageIndex >= 2 && !_checkedShaderStage)
                {
                    _checkedShaderStage = true;
                    shouldCheckShaderStage = true;
                }
                _stageLabel = CleanStageHeader(stageText, mapped.FallbackLabel);
                _modTotal = modCount > 0 ? modCount : 0;
                _modIndex = 0;
                _subProgress = string.Empty;
                if (modCount <= 0)
                {
                    _modId = string.Empty;
                    _modDisplayName = string.Empty;
                    _modVersion = string.Empty;
                }
                changed = true;
            }
        }

        if (shouldCheckShaderStage)
        {
            bool willRunShaders = ShaderWarmupPatch.PredictColdWarmupPending();
            lock (StateLock)
            {
                _expectShaderStage = willRunShaders;
            }
        }

        if (changed)
            EmitState(force: false);
    }

    private static void OnSetCurrentModHook(SetCurrentModOrig orig, object self, int i, string modName, string displayName, Version version)
    {
        orig(self, i, modName, displayName, version);
        if (!ReferenceEquals(self, _activeLoadMods) || !_syncActive)
            return;

        lock (StateLock)
        {
            string cleaned = CleanText(string.IsNullOrWhiteSpace(displayName) ? (modName ?? string.Empty) : displayName);
            if (_cancelling)
            {
                _subProgress = string.IsNullOrEmpty(cleaned) ? "Finishing cleanup..." : $"Finishing {cleaned}...";
            }
            else
            {
                _modId = modName ?? string.Empty;
                _modDisplayName = cleaned;
                _modVersion = version?.ToString() ?? string.Empty;
                _modIndex = Math.Max(1, i + 1);
                if (_modTotal > 0)
                {
                    if (_modIndex > _modTotal) _modTotal = _modIndex;
                    _stageFill = Math.Clamp((float)_modIndex / _modTotal, 0f, 1f);
                }
                else
                {
                    _stageFill = 0.5f;
                }
                _subProgress = string.Empty;
            }
        }

        EmitState(force: false);
    }

    private static void OnSetSubProgressHook(SetSubProgressOrig orig, object self, string value)
    {
        orig(self, value);
        if (!ReferenceEquals(self, _activeLoadMods) || !_syncActive)
            return;

        string cleaned = CleanText(value);
        long now = Stopwatch.GetTimestamp();
        bool shouldEmit = false;
        lock (StateLock)
        {
            if (cleaned == _subProgress)
                return;
            _subProgress = cleaned;
            long elapsedMs = _lastSubEmitTicks == 0 ? SubProgressThrottleMs : (now - _lastSubEmitTicks) * 1000L / Stopwatch.Frequency;
            if (elapsedMs >= SubProgressThrottleMs || string.IsNullOrEmpty(cleaned))
            {
                _lastSubEmitTicks = now;
                shouldEmit = true;
            }
        }

        if (shouldEmit)
            EmitState(force: false);
    }

    private static void OnUpdateHook(UpdateOrig orig, object self, GameTime gameTime)
    {
        if (ReferenceEquals(self, _activeLoadMods) && _syncActive)
        {
            if (_cancelRequested)
            {
                _cancelRequested = false;
                ApplyCancelOnGameThread(self);
            }

            if (Main.menuMode == ErrorMessageMenuMode || !ReferenceEquals(Main.MenuUI?.CurrentState, self))
            {
                FinishSession(isError: Main.menuMode == ErrorMessageMenuMode);
            }
        }

        orig(self, gameTime);
    }

    private static void OnUserInterfaceDrawHook(UserInterfaceDrawOrig orig, UserInterface self, SpriteBatch spriteBatch, GameTime time)
    {
        if (_syncActive && ReferenceEquals(self.CurrentState, _activeLoadMods))
            return;

        orig(self, spriteBatch, time);
    }

    private static void OnUpdateAudioHook(UpdateAudioOrig orig, Main self)
    {
        if (_muteMusicDuringLoad && (Main.showSplash || _syncActive || Main.menuMode == 10002 || ShaderWarmupPatch.IsOrbitStageActive))
        {
            try
            {
                Main.audioSystem?.PauseAll();
                Main.curMusic = 0;
                Main.newMusic = 0;
                _musicPausedByLoader = true;
            }
            catch
            {
                // Best-effort mute during splash/mod loading.
            }
            return;
        }

        if (_musicPausedByLoader)
        {
            _musicPausedByLoader = false;
            try { Main.audioSystem?.ResumeAll(); } catch { }
        }

        orig(self);
    }

    private static void StartCancelListener()
    {
        StopCancelListener();
        var bridge = _bridge;
        if (bridge is null)
            return;

        var cts = new CancellationTokenSource();
        _cancelListenerCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var action = await bridge.WaitForLauncherActionAsync(token).ConfigureAwait(false);
                    if (action == AndroidLauncherAction.Cancel)
                    {
                        // Keep draining duplicate Cancel presses for the rest of this load so
                        // none remain buffered to auto-cancel the next reload.
                        bridge.DrainLauncherActions();
                        if (Interlocked.Exchange(ref _cancelTriggered, 1) == 0)
                        {
                            _cancelRequested = true;
                            TriggerImmediateCancel();
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Expected when UILoadMods deactivates normally.
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ModLoadUiSync] Cancel listener stopped: {ex.Message}");
            }
        }, CancellationToken.None);
    }

    private static void StopCancelListener()
    {
        var existing = Interlocked.Exchange(ref _cancelListenerCts, null);
        if (existing is null)
            return;
        try { existing.Cancel(); } catch { }
        try { existing.Dispose(); } catch { }
    }

    private static void TriggerImmediateCancel()
    {
        var loadMods = _activeLoadMods;
        if (loadMods is null)
            return;

        lock (StateLock)
        {
            _cancelling = true;
            _stageLabel = "Cancelling...";
        }
        EmitState(force: true);

        try
        {
            if (_ctsField?.GetValue(loadMods) is CancellationTokenSource cts && !cts.IsCancellationRequested)
                cts.Cancel();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ModLoadUiSync] Immediate cancel failed: {ex.Message}");
        }
    }

    private static void ApplyCancelOnGameThread(object loadMods)
    {
        try
        {
            _setLoadStageMethod?.Invoke(loadMods, new object[] { "tModLoader.LoadingCancelled", -1 });
            if (_ctsField?.GetValue(loadMods) is CancellationTokenSource cts && !cts.IsCancellationRequested)
                cts.Cancel();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ModLoadUiSync] Game-thread cancel failed: {ex.Message}");
        }
    }

    private static void FinishSession(bool isError)
    {
        StopCancelListener();
        _bridge?.DrainLauncherActions();
        bool wasReload;
        bool wasCancelling;
        lock (StateLock)
        {
            if (!_syncActive)
                return;
            _syncActive = false;
            _activeLoadMods = null;
            _cancelRequested = false;
            Interlocked.Exchange(ref _cancelTriggered, 0);
            _firstBootCompleted = true;
            wasReload = _isReload;
            wasCancelling = _cancelling;
        }

        var bridge = _bridge;
        if (isError || wasCancelling)
        {
            ShaderWarmupPatch.CancelOrbitStage();
        }
        else if (bridge is not null && ShaderWarmupPatch.TryBeginOrbitStage(bridge, wasReload))
        {
            return;
        }

        if (bridge is null)
            return;

        try
        {
            string payload = JsonSerializer.Serialize(new
            {
                active = false,
                reload = wasReload,
                error = isError
            });
            bridge.SetStartupStatus(ModLoadStatusTitle, payload, isError ? -1 : 100);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ModLoadUiSync] Finish notification failed: {ex.Message}");
        }
    }

    private static void EmitState(bool force)
    {
        var bridge = _bridge;
        if (bridge is null)
            return;

        string payload;
        int percent;
        lock (StateLock)
        {
            if (!_syncActive)
                return;

            int rawPercent = ComputeWeightedPercent(_stageIndex, _stageFill, _isReload);
            _highestPercent = Math.Max(_highestPercent, rawPercent);
            percent = Math.Clamp(_highestPercent, 0, 99);

            payload = JsonSerializer.Serialize(new
            {
                active = true,
                reload = _isReload,
                stage = _stageIndex,
                stageCount = _expectShaderStage ? 6 : 5,
                stageFill = MathF.Round(Math.Clamp(_stageFill, 0f, 1f), 3),
                stageLabel = _stageLabel,
                modId = _modId,
                modName = _modDisplayName,
                modVersion = _modVersion,
                index = _modIndex,
                total = _modTotal,
                sub = _subProgress,
                cancelling = _cancelling
            });

            if (!force && payload == _lastPayload && percent == _lastEmittedPercent)
                return;
            _lastPayload = payload;
            _lastEmittedPercent = percent;
        }

        try
        {
            bridge.SetStartupStatus(ModLoadStatusTitle, payload, percent);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ModLoadUiSync] Status push failed: {ex.Message}");
        }
    }

    internal static int ComputeWeightedPercent(int stageBucket, float stageFill, bool isReload)
    {
        float f = Math.Clamp(stageFill, 0f, 1f);
        (int start, int end) = isReload
            ? stageBucket switch
            {
                0 => (0, 16),
                1 => (16, 50),
                2 => (50, 68),
                3 => (68, 82),
                4 => (82, 90),
                _ => (90, 99),
            }
            : stageBucket switch
            {
                0 => (45, 54),
                1 => (54, 72),
                2 => (72, 81),
                3 => (81, 88),
                4 => (88, 93),
                _ => (93, 99),
            };
        return start + (int)MathF.Round((end - start) * f);
    }

    internal readonly record struct StageMapping(int Bucket, string FallbackLabel, bool IsCancel);

    internal static StageMapping MapStage(string? stageKey, int currentBucket)
    {
        if (string.IsNullOrEmpty(stageKey))
            return new StageMapping(currentBucket, "Loading Mods", false);

        if (stageKey.Contains("Cancel", StringComparison.OrdinalIgnoreCase))
            return new StageMapping(currentBucket, "Cancelling...", true);

        if (stageKey.Contains("MSUnloading", StringComparison.OrdinalIgnoreCase))
            return new StageMapping(0, "Unloading Mods", false);
        if (stageKey.Contains("MSFinding", StringComparison.OrdinalIgnoreCase))
            return new StageMapping(0, "Finding Mods", false);
        if (stageKey.Contains("MSSandboxing", StringComparison.OrdinalIgnoreCase))
            return new StageMapping(0, "Sandboxing Mods", false);
        if (stageKey.Contains("MSInstantiating", StringComparison.OrdinalIgnoreCase))
            return new StageMapping(0, "Instantiating Mods", false);
        if (stageKey.Contains("MSLoading", StringComparison.OrdinalIgnoreCase))
            return new StageMapping(1, "Loading Mods", false);
        if (stageKey.Contains("MSResizing", StringComparison.OrdinalIgnoreCase))
            return new StageMapping(2, "Resizing Arrays", false);
        if (stageKey.Contains("MSSetupContent", StringComparison.OrdinalIgnoreCase))
            return new StageMapping(2, "Setting up Content", false);
        if (stageKey.Contains("MSPostSetupContent", StringComparison.OrdinalIgnoreCase))
            return new StageMapping(3, "Finalizing Content", false);
        if (stageKey.Contains("MSAddingRecipes", StringComparison.OrdinalIgnoreCase))
            return new StageMapping(4, "Adding Recipes", false);

        return new StageMapping(currentBucket, "Loading Mods", false);
    }

    private static string CleanStageHeader(string stageKey, string fallback)
    {
        try
        {
            string localized = Language.GetTextValue(stageKey, string.Empty);
            if (string.IsNullOrWhiteSpace(localized) || localized == stageKey)
                return fallback;
            string cleaned = CleanText(localized).Trim().TrimEnd(':', '：', '-', '·').Trim();
            return string.IsNullOrEmpty(cleaned) ? fallback : cleaned;
        }
        catch
        {
            return fallback;
        }
    }

    private static string CleanLocalized(string key, string fallback)
    {
        try
        {
            string localized = Language.GetTextValue(key);
            if (string.IsNullOrWhiteSpace(localized) || localized == key)
                return fallback;
            return CleanText(localized).Trim();
        }
        catch
        {
            return fallback;
        }
    }

    private static readonly System.Text.RegularExpressions.Regex ChatTagRegex =
        new(@"\[[a-zA-Z]+(?:/[^:\]]*)?:([^\]]*)\]", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static string CleanText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;
        string stripped = raw.IndexOf('[') >= 0 ? ChatTagRegex.Replace(raw, "$1") : raw;
        return stripped.Replace('\r', ' ').Replace('\n', ' ').Trim();
    }
}
