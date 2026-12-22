using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.Enums;
using Terraria.Graphics.Light;
using Terraria.ModLoader;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;

namespace MobileLauncher.Patches.Performance.PerfFixes;

/// <summary>
/// Ported frame/tick pacing and vanilla star-fix patches from PerformanceFixes:
/// <list type="bullet">
/// <item><c>StarRespawnOnce</c>: ensures <see cref="Star.dayCheck"/> is latched after daytime rollover.</item>
/// <item><c>TickSpread</c>: spreads singleplayer <see cref="WorldGen.UpdateWorld"/> halfway between ticks when rendering &gt;60 FPS (adapted for TML-Pocket's FrameRate.Patcher).</item>
/// <item><c>BlurAhead</c>: offloads <see cref="LightMap.Blur"/> to a background task using a zero-kernel-handle <see cref="ManualResetEventSlim"/> and safe <c>Present</c> latch.</item>
/// <item><c>TickSplit</c>: splits singleplayer <c>Main.DoUpdateInWorld</c> into 4 quarter-tick stages when <c>HighFPSSupport</c> motion interpolation is active.</item>
/// </list>
/// </summary>
internal static class HighFpsFramePatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const double HalfTick = 1.0 / 120.0;
    private const double FullTick = 1.0 / 60.0;

    // ---- Delegates ----
    private delegate void UpdateStarsOrig();
    private delegate void UpdateStarsHook(UpdateStarsOrig orig);
    private delegate void MainUpdateOrig(Main self, GameTime gameTime);
    private delegate void MainUpdateHook(MainUpdateOrig orig, Main self, GameTime gameTime);
    private delegate void EngineOrig(LightingEngine self);
    private delegate void EngineHook(EngineOrig orig, LightingEngine self);
    private delegate void AreaOrig(LightingEngine self, Rectangle area);
    private delegate void AreaHook(AreaOrig orig, LightingEngine self, Rectangle area);

    // ---- TickSpread state ----
    private static bool _spreadEnabled;
    private static bool _spreadPending;
    private static bool _spreadFailureReported;
    private static bool _highFpsCapActive;

    // ---- BlurAhead state ----
    internal const string NoxusIgnorePointLightsSource =
        "NoxusBoss:NoxusBoss.Core.World.TileDisabling.TileDisablingSystem.IgnorePointLights";

    private const int ScanState = 2;
    private static Func<LightingEngine, int>? _blurGetState;
    private static Action<LightingEngine>? _blurDecay;
    private static Action<LightingEngine>? _blurPerFrameLights;
    private static Func<bool>? _blurBypassCheck;
    private static volatile bool _blurInFlight;
    private static readonly ManualResetEventSlim BlurDone = new(initialState: true);
    private static Exception? _blurFault;
    private static LightingEngine? _blurOwner;
    private static volatile bool _blurActive;

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Present")]
    private static extern void PresentSettledBlur(LightingEngine engine);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_workingLightMap")]
    private static extern ref LightMap? BlurWorkingLightMapRef(LightingEngine engine);

    // ---- TickSplit state ----
    private static Action<Main, Stopwatch>? _tsInWorld;
    private static Func<Main, Stopwatch>? _tsWorldClock;
    private static Func<object, IList>? _tsInterpolatorList;
    private static Func<float>? _tsGetPartialTick;
    private static Action<float>? _tsSetPartialTick;
    private static Func<bool>? _tsGetTicking;
    private static Func<bool>? _tsMotionInterpolation;
    private static Action<bool>? _tsSetTicking;
    private static Action<object>? _tsBegin;
    private static Action<object>? _tsEnd;
    private static Action<object>? _tsInterpolate;
    private static readonly Dictionary<object, (object[] Items, int[] Stages)> TsSorted = new();
    private static object? _tsUpdateEverything;
    private static Type? _tsKeyframeInterpolator;
    private static readonly Dictionary<Type, int> TsStageOfType = new();
    private static bool _tsActive;
    private static bool _tsSplitting;
    private static int _tsDoneStage = 3;
    private static int _tsNext;

    public static bool TickSplitResuming;
    public static bool TickSplitPending;
    public static int TickSplitResumeAt;
    public static uint TickSplitCompleted;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var created = new List<IDisposable>();

        string? capEnv = Environment.GetEnvironmentVariable("TML_GAME_FRAME_RATE_CAP");
        _highFpsCapActive = capEnv is "0" or "120" || ModLoader.HasMod("HighFPSSupport");

        if (config.ModPackFixes)
        {
            InstallStarRespawnOnce(created);
        }

        if (!Main.dedServ)
        {
            if (config.SpreadWorldUpdate && _highFpsCapActive)
            {
                InstallTickSpread(created);
            }

            if (config.BlurLightInBackground)
            {
                InstallBlurAhead(created);
            }

            if (config.SplitTicks)
            {
                InstallTickSplit(created);
            }
        }

        if (created.Count > 0)
        {
            created.Insert(0, new AssetMemoryPatch.CallbackDisposable(ResetAll));
        }

        return created;
    }

    internal static void OnWorldUnload()
    {
        _spreadPending = false;
        TickSplitPending = false;
        _tsSplitting = false;
        _tsDoneStage = 3;
        WaitBlurDone();
    }

    // =========================================================================
    // 1. StarRespawnOnce
    // =========================================================================

    private static void InstallStarRespawnOnce(List<IDisposable> created)
    {
        MethodInfo? updateStars = typeof(Star).GetMethod(nameof(Star.UpdateStars), BindingFlags.Static | BindingFlags.Public);
        if (updateStars is null)
        {
            return;
        }

        created.Add(new Hook(
            updateStars,
            (UpdateStarsHook)(orig =>
            {
                bool shouldCheck = Main.dayTime && !Star.dayCheck && Main.time >= 27000.0;
                orig();
                if (shouldCheck)
                {
                    Star.dayCheck = true;
                }
            }),
            new DetourConfig("app.com.tmlpocket.perf.starrespawn", priority: 880)));
    }

    // =========================================================================
    // 2. TickSpread
    // =========================================================================

    private static void InstallTickSpread(List<IDisposable> created)
    {
        MethodInfo? inWorld = typeof(Main).GetMethod("DoUpdateInWorld", BindingFlags.Instance | BindingFlags.NonPublic);
        MethodInfo? updateWorld = typeof(WorldGen).GetMethod(nameof(WorldGen.UpdateWorld), BindingFlags.Static | BindingFlags.Public, Type.EmptyTypes);
        MethodInfo? mainUpdate = typeof(Main).GetMethod("Update", AnyFlags, null, new[] { typeof(GameTime) }, null);
        MethodInfo? replacement = typeof(HighFpsFramePatch).GetMethod(nameof(SpreadUpdateWorld), AnyFlags);
        if (inWorld is null || updateWorld is null || mainUpdate is null || replacement is null)
        {
            return;
        }

        GuardedHookResult res = IlConflictGuard.TryInstallILHook(
            "PerfFixes.TickSpread",
            inWorld,
            il =>
            {
                var c = new ILCursor(il);
                int count = 0;
                while (c.TryGotoNext(i => i.MatchCall(updateWorld)))
                {
                    c.Next!.Operand = il.Import(replacement);
                    count++;
                }
                return count > 0;
            },
            config: new DetourConfig("app.com.tmlpocket.perf.tickspread", priority: 860));

        if (res.Hook is null)
        {
            return;
        }

        created.Add(res.Hook);
        created.Add(new Hook(mainUpdate, (MainUpdateHook)OnTickSpreadMainUpdate, new DetourConfig("app.com.tmlpocket.perf.tickspread.update", priority: 860)));
        _spreadEnabled = true;
        Console.WriteLine("[MobilePerfTickSpread] Active (high-FPS singleplayer world update spreading).");
    }

    private static bool IsSpreadActive =>
        _spreadEnabled && Main.netMode == 0 && !Main.gameMenu && Program.IsMainThread;

    private static void SpreadUpdateWorld()
    {
        if (_spreadPending)
        {
            _spreadPending = false;
            WorldGen.UpdateWorld();
        }

        if (!IsSpreadActive)
        {
            WorldGen.UpdateWorld();
        }
        else
        {
            _spreadPending = true;
        }
    }

    private static bool IsHalfway(GameTime gameTime)
    {
        if (Main.superFast)
        {
            return true;
        }

        // FrameRate.Patcher runs effective FrameSkipMode.Off even if Main.FrameSkipMode == On,
        // so trust _highFpsCapActive in addition to Main.FrameSkipMode.
        if (!_highFpsCapActive && Main.FrameSkipMode is not (FrameSkipMode.Off or FrameSkipMode.Subtle))
        {
            return true;
        }

        return Main.UpdateTimeAccumulator + gameTime.ElapsedGameTime.TotalSeconds >= HalfTick;
    }

    private static void OnTickSpreadMainUpdate(MainUpdateOrig orig, Main self, GameTime gameTime)
    {
        if (_spreadPending && IsHalfway(gameTime))
        {
            _spreadPending = false;
            if (!Main.gameMenu)
            {
                try
                {
                    WorldGen.UpdateWorld();
                }
                catch (Exception ex) when (Main.ignoreErrors)
                {
                    if (!_spreadFailureReported)
                    {
                        _spreadFailureReported = true;
                        Console.WriteLine($"[MobilePerfTickSpread] WorldGen.UpdateWorld error ignored: {ex.Message}");
                    }
                }
            }
        }

        orig(self, gameTime);
    }

    // =========================================================================
    // 3. BlurAhead (background LightMap.Blur with safe sync & zero handle alloc)
    // =========================================================================

    private static Func<LightingEngine, int>? EmitInt32EnumFieldGetter(FieldInfo field)
    {
        Type fieldType = field.FieldType;
        if (fieldType != typeof(int) &&
            (!fieldType.IsEnum || Enum.GetUnderlyingType(fieldType) != typeof(int)))
        {
            return null;
        }

        try
        {
            var dm = new DynamicMethod(
                "HighFps_GetBlurState",
                typeof(int),
                new[] { typeof(LightingEngine) },
                typeof(LightingEngine),
                skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
            il.Emit(System.Reflection.Emit.OpCodes.Ldfld, field);
            il.Emit(System.Reflection.Emit.OpCodes.Ret);
            return (Func<LightingEngine, int>)dm.CreateDelegate(typeof(Func<LightingEngine, int>));
        }
        catch
        {
            return null;
        }
    }

    internal static Func<bool>? TryBindNoxusTilesDisabled(Assembly? noxusAsm)
    {
        if (noxusAsm is null)
        {
            return null;
        }

        try
        {
            Type? systemType = noxusAsm.GetType("NoxusBoss.Core.World.TileDisabling.TileDisablingSystem", throwOnError: false);
            MethodInfo? getter = systemType?.GetProperty("TilesAreUninteractable", AnyFlags)?.GetGetMethod(nonPublic: true);
            if (getter is null || !getter.IsStatic || getter.ReturnType != typeof(bool))
            {
                return null;
            }

            return (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), getter);
        }
        catch
        {
            return null;
        }
    }

    private static Func<bool>? TryBindNoxusTilesDisabled()
    {
        if (!ModLoader.TryGetMod("NoxusBoss", out Mod? noxusMod) || noxusMod?.Code is null)
        {
            return null;
        }

        return TryBindNoxusTilesDisabled(noxusMod.Code);
    }

    internal static bool HasExternalLightingHooks(out string? conflictDetail)
    {
        return HasExternalLightingHooks(out conflictDetail, out _, TryBindNoxusTilesDisabled);
    }

    internal static bool HasExternalLightingHooks(
        out string? conflictDetail,
        out Func<bool>? blurBypassCheck,
        Func<Func<bool>?>? resolveNoxusTilesDisabled = null)
    {
        Type engine = typeof(LightingEngine);
        return HasExternalLightingHooks(
            out conflictDetail,
            out blurBypassCheck,
            resolveNoxusTilesDisabled,
            engine.GetMethod("ProcessBlur", AnyFlags, null, Type.EmptyTypes, null),
            typeof(LightMap).GetMethod("Blur", AnyFlags, null, Type.EmptyTypes, null),
            engine.GetMethod("ProcessArea", AnyFlags, null, new[] { typeof(Rectangle) }, null),
            engine.GetMethod("Present", AnyFlags, null, Type.EmptyTypes, null));
    }

    private static bool HasExternalLightingHooks(
        out string? conflictDetail,
        out Func<bool>? blurBypassCheck,
        Func<Func<bool>?>? resolveNoxusTilesDisabled,
        MethodInfo? processBlurMethod,
        params MethodInfo?[] otherMethods)
    {
        blurBypassCheck = null;
        Func<bool>? noxusGetter = null;
        bool noxusGetterResolved = false;
        bool needsNoxusBypass = false;

        // Only NoxusBoss.TileDisablingSystem.IgnorePointLights on ProcessBlur (detour-only)
        // is safe to coexist with BlurAhead, and only when TilesAreUninteractable is inspectable
        // so OnStartBlur can run orig(ProcessBlur) synchronously while tiles are disabled.
        if (processBlurMethod is not null)
        {
            IlInspectionResult blurInfo = IlConflictGuard.Inspect(processBlurMethod);
            if (blurInfo.HasExternalILHooks || blurInfo.HasExternalDetours)
            {
                var unhandled = new List<string>(blurInfo.ExternalILHookSources.Count + blurInfo.ExternalDetourSources.Count);
                unhandled.AddRange(blurInfo.ExternalILHookSources);
                foreach (string src in blurInfo.ExternalDetourSources)
                {
                    if (src == NoxusIgnorePointLightsSource)
                    {
                        if (!noxusGetterResolved)
                        {
                            noxusGetter = resolveNoxusTilesDisabled?.Invoke();
                            noxusGetterResolved = true;
                        }

                        if (noxusGetter is not null)
                        {
                            needsNoxusBypass = true;
                            continue;
                        }
                    }

                    unhandled.Add(src);
                }

                if (unhandled.Count > 0)
                {
                    conflictDetail = $"{processBlurMethod.DeclaringType?.Name}.{processBlurMethod.Name} [{string.Join(", ", unhandled)}]";
                    return true;
                }
            }
        }

        foreach (MethodInfo? method in otherMethods)
        {
            if (method is null)
            {
                continue;
            }

            IlInspectionResult info = IlConflictGuard.Inspect(method);
            if (info.HasExternalILHooks || info.HasExternalDetours)
            {
                var sources = new List<string>(info.ExternalILHookSources.Count + info.ExternalDetourSources.Count);
                sources.AddRange(info.ExternalILHookSources);
                sources.AddRange(info.ExternalDetourSources);
                conflictDetail = $"{method.DeclaringType?.Name}.{method.Name} [{string.Join(", ", sources)}]";
                return true;
            }
        }

        conflictDetail = null;
        blurBypassCheck = needsNoxusBypass ? noxusGetter : null;
        return false;
    }

    private static void InstallBlurAhead(List<IDisposable> created)
    {
        Type engine = typeof(LightingEngine);
        FieldInfo? blurWorkingField = engine.GetField("_workingLightMap", AnyFlags);
        FieldInfo? blurStateField = engine.GetField("_state", AnyFlags);
        MethodInfo? blurStep = engine.GetMethod("ProcessBlur", AnyFlags);
        MethodInfo? presentStep = engine.GetMethod("Present", AnyFlags);
        MethodInfo? decayStep = engine.GetMethod("UpdateLightDecay", AnyFlags);
        MethodInfo? lightsStep = engine.GetMethod("ApplyPerFrameLights", AnyFlags);
        MethodInfo? area = engine.GetMethod("ProcessArea", AnyFlags);
        MethodInfo? rebuild = engine.GetMethod("Rebuild", AnyFlags);
        MethodInfo? clear = engine.GetMethod("Clear", AnyFlags);
        MethodInfo? mapBlur = typeof(LightMap).GetMethod("Blur", AnyFlags, null, Type.EmptyTypes, null);

        if (blurWorkingField?.FieldType != typeof(LightMap) || blurStateField is null ||
            blurStep is null || presentStep is null || decayStep is null || lightsStep is null ||
            area is null || rebuild is null || clear is null)
        {
            return;
        }

        // Skip when a lighting mod hooks the blur/present pipeline (e.g. FancyLighting):
        // OnStartBlur bypasses orig(ProcessBlur) and runs LightMap.Blur off-thread.
        if (HasExternalLightingHooks(out string? conflictDetail, out Func<bool>? bypassCheck, TryBindNoxusTilesDisabled, blurStep, mapBlur, area, presentStep))
        {
            Console.WriteLine($"[MobilePerfBlurAhead] Skipped due to external lighting hook(s) on {conflictDetail}.");
            return;
        }

        _blurBypassCheck = bypassCheck;
        _blurGetState = EmitInt32EnumFieldGetter(blurStateField)
            ?? (self => Convert.ToInt32(blurStateField.GetValue(self)));
        _blurDecay = decayStep.CreateDelegate<Action<LightingEngine>>();
        _blurPerFrameLights = lightsStep.CreateDelegate<Action<LightingEngine>>();
        var order = new DetourConfig("app.com.tmlpocket.perf.blurahead", priority: 860);

        created.Add(new Hook(blurStep, (EngineHook)OnStartBlur, order));
        created.Add(new Hook(presentStep, (EngineHook)OnHoldPresent, order));
        created.Add(new Hook(area, (AreaHook)OnBlurProcessArea, order));
        created.Add(new Hook(rebuild, (EngineHook)OnDropBlur, order));
        created.Add(new Hook(clear, (EngineHook)OnDropBlur, order));
        _blurActive = true;
        Console.WriteLine(_blurBypassCheck is not null
            ? "[MobilePerfBlurAhead] Background light-map blur active (NoxusBoss tile-disable bypass)."
            : "[MobilePerfBlurAhead] Background light-map blur active.");
    }

    private static void OnStartBlur(EngineOrig orig, LightingEngine self)
    {
        if (!_blurActive || _blurDecay is null || _blurPerFrameLights is null)
        {
            orig(self);
            return;
        }

        if (_blurBypassCheck is not null && _blurBypassCheck())
        {
            if (_blurInFlight)
            {
                SettleBlur(self, mustFinish: true);
            }

            orig(self);
            return;
        }

        if (_blurInFlight)
        {
            SettleBlur(self, mustFinish: true);
        }

        _blurDecay(self);
        _blurPerFrameLights(self);
        LightMap? map = BlurWorkingLightMapRef(self);
        if (map is null)
        {
            return;
        }

        _blurOwner = self;
        _blurFault = null;
        BlurDone.Reset();
        _blurInFlight = true;

        ThreadPool.UnsafeQueueUserWorkItem(static state =>
        {
            try
            {
                ((LightMap)state!).Blur();
            }
            catch (Exception ex)
            {
                _blurFault = ex;
            }
            finally
            {
                BlurDone.Set();
            }
        }, map);
    }

    private static void OnHoldPresent(EngineOrig orig, LightingEngine self)
    {
        if (!_blurInFlight || !ReferenceEquals(_blurOwner, self))
        {
            orig(self);
        }
    }

    private static void OnBlurProcessArea(AreaOrig orig, LightingEngine self, Rectangle area)
    {
        if (_blurInFlight && ReferenceEquals(_blurOwner, self) && _blurGetState is not null)
        {
            bool mustFinish = _blurGetState(self) == ScanState;
            SettleBlur(self, mustFinish);
        }

        orig(self, area);
    }

    private static void SettleBlur(LightingEngine self, bool mustFinish)
    {
        if (!BlurDone.IsSet)
        {
            if (!mustFinish)
            {
                return;
            }
            BlurDone.Wait();
        }

        LightingEngine owner = _blurOwner ?? self;
        _blurInFlight = false;
        _blurOwner = null;
        if (_blurFault is not null)
        {
            _blurActive = false;
            _blurFault = null;
        }

        // A second ProcessBlur can settle the first before OnHoldPresent has
        // ever run. The latch is now open, so call the engine directly.
        PresentSettledBlur(owner);
    }

    private static void OnDropBlur(EngineOrig orig, LightingEngine self)
    {
        WaitBlurDone();
        orig(self);
    }

    private static void WaitBlurDone()
    {
        if (_blurInFlight)
        {
            BlurDone.Wait();
            _blurInFlight = false;
            _blurOwner = null;
            _blurFault = null;
        }
    }

    // =========================================================================
    // 4. TickSplit (requires HighFPSSupport with motion interpolation)
    // =========================================================================

    private static void InstallTickSplit(List<IDisposable> created)
    {
        if (!ModLoader.TryGetMod("HighFPSSupport", out Mod highFps) || highFps.Code is null)
        {
            return;
        }

        try
        {
            Assembly code = highFps.Code;
            Type? hooks = code.GetType("HighFPSSupport.Interpolation.InterpolationHooks");
            Type? hookBase = code.GetType("HighFPSSupport.Interpolation.InterpolationHooks+HookBase");
            Type? drawHook = code.GetType("HighFPSSupport.Interpolation.InterpolationHooks+DrawHook");
            Type? face = code.GetType("HighFPSSupport.Interpolation.IEntityInterpolator");
            _tsKeyframeInterpolator = code.GetType("HighFPSSupport.Interpolation.KeyframeInterpolatorDynamic`2");
            FieldInfo? interpolators = hookBase?.GetField("interpolators", AnyFlags);
            MethodInfo? pre = hookBase?.GetMethod("PreEvent", AnyFlags);
            MethodInfo? post = hookBase?.GetMethod("PostEvent", AnyFlags);
            MethodInfo? drawPre = drawHook?.GetMethod("ExecutePreAction", BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.NonPublic);
            FieldInfo? partialTick = code.GetType("HighFPSSupport.Timekeeper")?.GetField("<PartialTick>k__BackingField", AnyFlags);
            FieldInfo? ticking = code.GetType("HighFPSSupport.TickRateModifier")?.GetField("<CurrentlyTicking>k__BackingField", AnyFlags);
            PropertyInfo? motion = code.GetType("HighFPSSupport.Config")?.GetProperty("MotionInterpolation", AnyFlags);
            _tsUpdateEverything = hooks?.GetProperty("UpdateEverything", AnyFlags)?.GetValue(null);
            MethodInfo? doInWorld = typeof(Main).GetMethod("DoUpdateInWorld", AnyFlags, null, new[] { typeof(Stopwatch) }, null);
            FieldInfo? clock = typeof(Main).GetField("_worldUpdateTimeTester", AnyFlags);
            MethodInfo? mainUpdate = typeof(Main).GetMethod("Update", AnyFlags, null, new[] { typeof(GameTime) }, null);

            if (face is null || _tsKeyframeInterpolator is null || interpolators is null ||
                !typeof(IList).IsAssignableFrom(interpolators.FieldType) || pre is null || post is null ||
                drawPre is null || partialTick?.FieldType != typeof(float) || ticking?.FieldType != typeof(bool) ||
                motion?.PropertyType != typeof(bool) || motion.GetMethod?.IsStatic != true ||
                _tsUpdateEverything is null || doInWorld is null || clock?.FieldType != typeof(Stopwatch) ||
                mainUpdate is null)
            {
                return;
            }

            ParameterExpression hookParam = Expression.Parameter(typeof(object));
            ParameterExpression mainParam = Expression.Parameter(typeof(Main));
            ParameterExpression floatParam = Expression.Parameter(typeof(float));
            ParameterExpression boolParam = Expression.Parameter(typeof(bool));

            _tsInterpolatorList = Expression.Lambda<Func<object, IList>>(
                Expression.Convert(Expression.Field(Expression.Convert(hookParam, hookBase!), interpolators), typeof(IList)),
                hookParam).Compile();
            _tsWorldClock = Expression.Lambda<Func<Main, Stopwatch>>(Expression.Field(mainParam, clock), mainParam).Compile();
            _tsGetPartialTick = Expression.Lambda<Func<float>>(Expression.Field(null, partialTick)).Compile();
            _tsSetPartialTick = Expression.Lambda<Action<float>>(Expression.Assign(Expression.Field(null, partialTick), floatParam), floatParam).Compile();
            _tsGetTicking = Expression.Lambda<Func<bool>>(Expression.Field(null, ticking)).Compile();
            _tsSetTicking = Expression.Lambda<Action<bool>>(Expression.Assign(Expression.Field(null, ticking), boolParam), boolParam).Compile();
            _tsMotionInterpolation = Expression.Lambda<Func<bool>>(Expression.Property(null, motion)).Compile();
            _tsBegin = CompileInterfaceCall(face, "BeginKeyframe");
            _tsEnd = CompileInterfaceCall(face, "EndKeyframe");
            _tsInterpolate = CompileInterfaceCall(face, "InterpolateEntities");
            if (_tsBegin is null || _tsEnd is null || _tsInterpolate is null)
            {
                return;
            }

            _tsInWorld = doInWorld.CreateDelegate<Action<Main, Stopwatch>>();
            var localHooks = new List<IDisposable>();
            var order = new DetourConfig("app.com.tmlpocket.perf.ticksplit", priority: 855);

            GuardedHookResult worldRes = IlConflictGuard.TryInstallILHook(
                "PerfFixes.TickSplit.DoUpdateInWorld",
                doInWorld,
                il =>
                {
                    var c = new ILCursor(il);
                    var labels = new ILLabel[4];
                    if (!c.TryGotoNext(MoveType.After, i => i.MatchCall(typeof(SystemLoader), nameof(SystemLoader.PostUpdatePlayers))) ||
                        !c.TryGotoNext(MoveType.After, i => i.MatchStsfld(typeof(Main), "_gameUpdateCount")))
                    {
                        return false;
                    }

                    labels[1] = EmitStageCut(c, il, 1);
                    if (!c.TryGotoNext(MoveType.After, i => i.MatchCall(typeof(SystemLoader), nameof(SystemLoader.PostUpdateNPCs))))
                    {
                        return false;
                    }

                    labels[2] = EmitStageCut(c, il, 2);
                    if (!c.TryGotoNext(MoveType.After, i => i.MatchCall(typeof(SystemLoader), nameof(SystemLoader.PostUpdateProjectiles))))
                    {
                        return false;
                    }

                    labels[3] = EmitStageCut(c, il, 3);
                    c.Index = 0;
                    FieldInfo resumeField = typeof(HighFpsFramePatch).GetField(nameof(TickSplitResumeAt), BindingFlags.Static | BindingFlags.Public)!;
                    for (int stage = 1; stage < 4; stage++)
                    {
                        c.Emit(CecilOpCodes.Ldsfld, il.Import(resumeField));
                        c.Emit(CecilOpCodes.Ldc_I4, stage);
                        c.Emit(CecilOpCodes.Beq, labels[stage]);
                    }
                    return true;
                },
                skipIfExternalILHook: false,
                config: order);

            if (worldRes.Hook is null)
            {
                return;
            }
            localHooks.Add(worldRes.Hook);

            localHooks.Add(new ILHook(pre, il => EmitGuard(il, nameof(TickSplitBeforeUpdate)), order));
            localHooks.Add(new ILHook(post, il => EmitGuard(il, nameof(TickSplitAfterUpdate)), order));
            localHooks.Add(new ILHook(drawPre, il => EmitGuard(il, nameof(TickSplitBeforeDraw)), order));
            localHooks.Add(new Hook(mainUpdate, (MainUpdateHook)OnTickSplitMainUpdate, order));

            created.AddRange(localHooks);
            _tsActive = true;
            Console.WriteLine("[MobilePerfTickSplit] 4-stage tick splitting active with HighFPSSupport.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfTickSplit] Skipped: {ex.Message}");
        }
    }

    private static ILLabel EmitStageCut(ILCursor c, ILContext il, int stage)
    {
        ILLabel resume = c.DefineLabel();
        c.Emit(CecilOpCodes.Ldc_I4, stage);
        c.Emit(CecilOpCodes.Call, il.Import(typeof(HighFpsFramePatch).GetMethod(nameof(TickSplitYield), AnyFlags)!));
        c.Emit(CecilOpCodes.Brfalse, resume);
        c.Emit(CecilOpCodes.Ret);
        c.MarkLabel(resume);
        return resume;
    }

    private static void EmitGuard(ILContext il, string handlerName)
    {
        var c = new ILCursor(il);
        ILLabel go = c.DefineLabel();
        c.Emit(CecilOpCodes.Ldarg_0);
        c.Emit(CecilOpCodes.Call, il.Import(typeof(HighFpsFramePatch).GetMethod(handlerName, AnyFlags)!));
        c.Emit(CecilOpCodes.Brfalse, go);
        c.Emit(CecilOpCodes.Ret);
        c.MarkLabel(go);
    }

    private static Action<object>? CompileInterfaceCall(Type face, string name)
    {
        MethodInfo? method = face.GetMethod(name, Type.EmptyTypes);
        if (method is null)
        {
            return null;
        }
        ParameterExpression p = Expression.Parameter(typeof(object));
        return Expression.Lambda<Action<object>>(Expression.Call(Expression.Convert(p, face), method), p).Compile();
    }

    private static int StageOf(object interpolator)
    {
        Type type = interpolator.GetType();
        if (!TsStageOfType.TryGetValue(type, out int stage))
        {
            Type? entity = null;
            for (Type? t = type; t is not null; t = t.BaseType)
            {
                if (t.IsGenericType && t.GetGenericTypeDefinition() == _tsKeyframeInterpolator)
                {
                    entity = t.GetGenericArguments()[0];
                    break;
                }
            }

            stage = entity == typeof(Player) ? 0
                : entity == typeof(NPC) ? 1
                : (entity == typeof(Projectile) || entity == typeof(Gore)) ? 2
                : 3;
            TsStageOfType[type] = stage;
        }
        return stage;
    }

    private static (object[] Items, int[] Stages) GetSortedInterpolators(object hook)
    {
        IList list = _tsInterpolatorList!(hook);
        if (!TsSorted.TryGetValue(hook, out var known) || known.Items.Length != list.Count)
        {
            known = (new object[list.Count], new int[list.Count]);
            for (int i = 0; i < known.Items.Length; i++)
            {
                known.Items[i] = list[i]!;
                known.Stages[i] = StageOf(list[i]!);
            }
            TsSorted[hook] = known;
        }
        return known;
    }

    private static void ForEachInterpolator(object hook, int from, int to, Action<object> action)
    {
        (object[] items, int[] stages) = GetSortedInterpolators(hook);
        for (int i = 0; i < items.Length; i++)
        {
            if (stages[i] >= from && stages[i] <= to)
            {
                action(items[i]);
            }
        }
    }

    private static bool ShouldSplitTick() =>
        _tsActive && Main.netMode == 0 && !Main.gameMenu && !Main.gamePaused && Program.IsMainThread &&
        _tsMotionInterpolation is not null && _tsMotionInterpolation();

    private static bool TickSplitBeforeUpdate(object hook)
    {
        if (!ReferenceEquals(hook, _tsUpdateEverything) || TickSplitResuming)
        {
            return false;
        }

        while (TickSplitPending)
        {
            RunSplitStage(Main.instance);
        }

        _tsSplitting = ShouldSplitTick();
        if (!_tsSplitting)
        {
            return false;
        }

        _tsDoneStage = -1;
        ForEachInterpolator(hook, 0, 0, _tsBegin!);
        return true;
    }

    private static bool TickSplitAfterUpdate(object hook)
    {
        if (!ReferenceEquals(hook, _tsUpdateEverything) || TickSplitResuming || !_tsSplitting)
        {
            return false;
        }

        _tsSplitting = false;
        if (!TickSplitPending)
        {
            _tsDoneStage = 3;
            ForEachInterpolator(hook, 1, 3, _tsBegin!);
            return false;
        }

        ForEachInterpolator(hook, 0, _tsDoneStage, _tsEnd!);
        return true;
    }

    private static bool TickSplitBeforeDraw(object hook)
    {
        if (!TickSplitPending || _tsGetPartialTick is null || _tsSetPartialTick is null || _tsInterpolate is null)
        {
            return false;
        }

        float fraction = _tsGetPartialTick();
        (object[] items, int[] stages) = GetSortedInterpolators(hook);
        for (int i = 0; i < items.Length; i++)
        {
            if (stages[i] <= _tsDoneStage)
            {
                _tsInterpolate(items[i]);
                continue;
            }

            _tsSetPartialTick(1f + fraction);
            try
            {
                _tsInterpolate(items[i]);
            }
            finally
            {
                _tsSetPartialTick(fraction);
            }
        }

        return true;
    }

    private static bool TickSplitYield(int stage)
    {
        if (!_tsSplitting && !TickSplitResuming)
        {
            return false;
        }

        _tsDoneStage = stage - 1;
        _tsNext = stage;
        TickSplitPending = true;
        TickSplitCompleted++;
        return true;
    }

    private static bool IsStageDue(int stage, GameTime gameTime)
    {
        if (Main.gameMenu || Main.gamePaused || Main.superFast)
        {
            return true;
        }

        if (!_highFpsCapActive && Main.FrameSkipMode is not (FrameSkipMode.Off or FrameSkipMode.Subtle))
        {
            return true;
        }

        return Main.UpdateTimeAccumulator + gameTime.ElapsedGameTime.TotalSeconds >= FullTick * stage / 4.0;
    }

    private static void OnTickSplitMainUpdate(MainUpdateOrig orig, Main self, GameTime gameTime)
    {
        while (TickSplitPending && IsStageDue(_tsNext, gameTime))
        {
            RunSplitStage(self);
        }

        orig(self, gameTime);
    }

    internal static void CloseBegunInterpolators(object[] items, int[] stages, int stage, int begun, Action<object> end)
    {
        Exception? firstError = null;
        for (int i = 0; i < begun; i++)
        {
            if (stages[i] != stage) continue;
            try { end(items[i]); }
            catch (Exception ex) { firstError ??= ex; }
        }
        if (firstError is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstError).Throw();
    }

    private static void RunSplitStage(Main self)
    {
        int stage = _tsNext;
        bool wasTicking = _tsGetTicking!();
        TickSplitResuming = true;
        TickSplitResumeAt = stage;
        try
        {
            _tsSetTicking!(true);
            (object[] items, int[] stages) = GetSortedInterpolators(_tsUpdateEverything!);
            int begun = 0;
            try
            {
                for (; begun < items.Length; begun++)
                    if (stages[begun] == stage) _tsBegin!(items[begun]);
                TickSplitPending = false;
                if (!Main.gameMenu)
                    _tsInWorld!(self, _tsWorldClock!(self));
                if (!TickSplitPending)
                {
                    _tsDoneStage = 3;
                    TickSplitCompleted++;
                }
            }
            finally
            {
                // Previous stages have already closed their own keyframes.
                CloseBegunInterpolators(items, stages, stage, begun, _tsEnd!);
            }
        }
        catch (Exception) when (Main.ignoreErrors)
        {
            _tsActive = false;
            TickSplitPending = false;
            _tsDoneStage = 3;
        }
        finally
        {
            _tsSetTicking!(wasTicking);
            TickSplitResuming = false;
            TickSplitResumeAt = 0;
        }
    }

    private static void ResetAll()
    {
        _spreadEnabled = false;
        _spreadPending = false;
        _spreadFailureReported = false;

        WaitBlurDone();
        _blurActive = false;
        _blurDecay = null;
        _blurPerFrameLights = null;
        _blurGetState = null;
        _blurBypassCheck = null;

        _tsActive = false;
        _tsSplitting = false;
        TickSplitResuming = false;
        TickSplitPending = false;
        TickSplitResumeAt = 0;
        _tsNext = 0;
        _tsDoneStage = 3;
        TickSplitCompleted = 0u;
        _tsInWorld = null;
        _tsWorldClock = null;
        _tsInterpolatorList = null;
        _tsGetPartialTick = null;
        _tsSetPartialTick = null;
        _tsGetTicking = null;
        _tsSetTicking = null;
        _tsMotionInterpolation = null;
        _tsBegin = null;
        _tsEnd = null;
        _tsInterpolate = null;
        _tsUpdateEverything = null;
        _tsKeyframeInterpolator = null;
        TsSorted.Clear();
        TsStageOfType.Clear();
    }
}
