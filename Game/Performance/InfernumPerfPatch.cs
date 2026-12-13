using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.Graphics.Effects;
using Terraria.ModLoader;
using EmitOpCodes = System.Reflection.Emit.OpCodes;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Zero-visual-loss runtime optimization module for <c>InfernumMode</c> (v2.0.x+).
/// Automatically activates whenever <c>InfernumMode</c> is loaded and cleans up on <see cref="ModLoader.Unload"/>.
/// <list type="bullet">
/// <item><c>FilterCaptureDetourManager.EndCaptureManager</c>: skips the two unconditional full-screen
/// RT blits (<c>screenTarget1 &lt;-&gt; ScreenTarget</c>), pulse-ring list allocation, and blur/movie-bar
/// pass whenever no Infernum pulse-ring projectile, blur, flash, or movie-bar effect is active, and
/// exposes <see cref="HasActiveEndCaptureEffects"/> to <see cref="GpuBandwidthFastPathPatch"/> and
/// <see cref="DecoupledWorldScalePatch"/>.</item>
/// <item><c>PrimitiveBatchingSystem.DrawBatches</c> (instance <c>On_Main.DrawProjectiles</c> hook):
/// skips <c>SpriteBatch.Begin(Immediate)</c> + 1000-projectile scan + <c>SpriteBatch.End()</c> every
/// frame when <c>Batches.Count == 0</c>.</item>
/// </list>
/// </summary>
internal static class InfernumPerfPatch
{
    internal const string FilterCaptureEndCaptureSource =
        "InfernumMode:InfernumMode.Common.Graphics.ScreenEffects.FilterCaptureDetourManager.EndCaptureManager";

    internal const string NoScreenShaderCanCaptureSource =
        "InfernumMode:InfernumMode.Core.ILEditingStuff.DeleteStupidScreenShadersHook.NoScreenShader";

    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private delegate void InstanceDrawProjectilesOrig(object self, On_Main.orig_DrawProjectiles innerOrig, Main main);
    private delegate void InstanceDrawProjectilesHook(
        InstanceDrawProjectilesOrig orig, object self, On_Main.orig_DrawProjectiles innerOrig, Main main);

    private delegate void InstanceEndCaptureOrig(
        object self,
        On_FilterManager.orig_EndCapture innerOrig,
        FilterManager fm,
        RenderTarget2D finalTexture,
        RenderTarget2D screenTarget1,
        RenderTarget2D screenTarget2,
        Color clearColor);

    private delegate void InstanceEndCaptureHook(
        InstanceEndCaptureOrig orig,
        object self,
        On_FilterManager.orig_EndCapture innerOrig,
        FilterManager fm,
        RenderTarget2D finalTexture,
        RenderTarget2D screenTarget1,
        RenderTarget2D screenTarget2,
        Color clearColor);

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }

    // ---- EndCaptureManager inspection state ----
    private static bool _canInspectEndCapture;
    private static Func<bool>? _getBlurActive;
    private static Func<bool>? _getFlashActive;
    private static Func<bool>? _getScreenBarActive;
    private static Type? _pulseRingBaseType;
    private static bool[] _pulseRingProjMask = Array.Empty<bool>();

    // ---- PrimitiveBatchingSystem state ----
    private static Func<int>? _getPrimitiveBatchCount;

    internal static bool CanInspectEndCapture => _canInspectEndCapture;

    internal static bool HasActiveEndCaptureEffects()
    {
        if (!_canInspectEndCapture)
        {
            return true;
        }

        if ((_getBlurActive is not null && _getBlurActive()) ||
            (_getFlashActive is not null && _getFlashActive()) ||
            (_getScreenBarActive is not null && _getScreenBarActive()))
        {
            return true;
        }

        return HasActivePulseRingProjectile();
    }

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        ResetState();

        var created = new List<IDisposable>();
        if (!config.HotLoopPooling)
        {
            return created;
        }

        if (!ModLoader.TryGetMod("InfernumMode", out Mod? infernumMod) || infernumMod?.Code is null)
        {
            return created;
        }

        return InstallForAssembly(infernumMod.Code, infernumMod.Version.ToString());
    }

    internal static IReadOnlyList<IDisposable> InstallForAssembly(Assembly infernumAsm, string versionLabel)
    {
        ArgumentNullException.ThrowIfNull(infernumAsm);
        ResetState();

        var created = new List<IDisposable>();
        var order = new DetourConfig("app.com.tmlpocket.perf.infernum", priority: 908);

        bool endCaptureOk = TryInstallFilterCaptureSkip(infernumAsm, created, order);
        bool primSkipOk = TryInstallPrimitiveBatchSkip(infernumAsm, created, order);

        if (created.Count > 0 || _canInspectEndCapture)
        {
            created.Insert(0, new StateResetDisposable());
            Console.WriteLine(
                $"[MobilePerfInfernum] Active (InfernumMode v{versionLabel}): " +
                $"endCaptureIdleSkip={(endCaptureOk ? "on" : "off")}, " +
                $"primitiveEmptySkip={(primSkipOk ? "on" : "off")}, " +
                $"pulseRingTypes={CountTrue(_pulseRingProjMask)}.");
        }

        return created;
    }

    // =========================================================================
    // 1. FilterCaptureDetourManager.EndCaptureManager: skip 2 idle fullscreen RT blits
    // =========================================================================

    private static bool TryInstallFilterCaptureSkip(Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type? filterMgrType = asm.GetType("InfernumMode.Common.Graphics.ScreenEffects.FilterCaptureDetourManager");
            Type? screenEffType = asm.GetType("InfernumMode.Common.Graphics.ScreenEffects.ScreenEffectSystem");
            Type? pulseRingType = asm.GetType("InfernumMode.Common.BaseEntities.BasePulseRingProjectile");
            if (filterMgrType is null || screenEffType is null || pulseRingType is null)
            {
                return false;
            }

            FieldInfo? blurF = screenEffType.GetField("BlurActive", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            FieldInfo? flashF = screenEffType.GetField("FlashActive", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            FieldInfo? barF = screenEffType.GetField("ScreenBarActive", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (blurF?.FieldType != typeof(bool) || flashF?.FieldType != typeof(bool) || barF?.FieldType != typeof(bool))
            {
                return false;
            }

            MethodInfo? endCaptureMgr = filterMgrType.GetMethod(
                "EndCaptureManager",
                AnyFlags,
                null,
                new[]
                {
                    typeof(On_FilterManager.orig_EndCapture),
                    typeof(FilterManager),
                    typeof(RenderTarget2D),
                    typeof(RenderTarget2D),
                    typeof(RenderTarget2D),
                    typeof(Color),
                },
                null);
            if (endCaptureMgr is null || endCaptureMgr.IsStatic)
            {
                return false;
            }

            _getBlurActive = CompileStaticBoolFieldGetter(blurF);
            _getFlashActive = CompileStaticBoolFieldGetter(flashF);
            _getScreenBarActive = CompileStaticBoolFieldGetter(barF);
            _pulseRingBaseType = pulseRingType;
            _pulseRingProjMask = BuildPulseRingMask(pulseRingType);
            _canInspectEndCapture = true;

            created.Add(new Hook(endCaptureMgr, (InstanceEndCaptureHook)OnFilterCaptureEndCapture, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfInfernum] endCaptureIdleSkip skipped: {ex.Message}");
            _canInspectEndCapture = false;
            return false;
        }
    }

    private static void OnFilterCaptureEndCapture(
        InstanceEndCaptureOrig orig,
        object self,
        On_FilterManager.orig_EndCapture innerOrig,
        FilterManager fm,
        RenderTarget2D finalTexture,
        RenderTarget2D screenTarget1,
        RenderTarget2D screenTarget2,
        Color clearColor)
    {
        if (!HasActiveEndCaptureEffects())
        {
            innerOrig(fm, finalTexture, screenTarget1, screenTarget2, clearColor);
            return;
        }

        orig(self, innerOrig, fm, finalTexture, screenTarget1, screenTarget2, clearColor);
    }

    private static bool HasActivePulseRingProjectile()
    {
        Projectile[]? projs = Main.projectile;
        if (projs is null)
        {
            return false;
        }

        int max = Math.Min(Main.maxProjectiles, projs.Length);
        bool[] mask = _pulseRingProjMask;
        if (mask.Length > 0)
        {
            for (int i = 0; i < max; i++)
            {
                Projectile p = projs[i];
                if (p is not null && p.active && (uint)p.type < (uint)mask.Length && mask[p.type])
                {
                    return true;
                }
            }

            return false;
        }

        Type? baseType = _pulseRingBaseType;
        if (baseType is null)
        {
            return false;
        }

        for (int i = 0; i < max; i++)
        {
            Projectile p = projs[i];
            if (p is not null && p.active && p.ModProjectile is not null && baseType.IsInstanceOfType(p.ModProjectile))
            {
                return true;
            }
        }

        return false;
    }

    private static bool[] BuildPulseRingMask(Type pulseRingBaseType)
    {
        try
        {
            int count = ProjectileLoader.ProjectileCount;
            if (count <= 0)
            {
                return Array.Empty<bool>();
            }

            var mask = new bool[count];
            for (int t = Terraria.ID.ProjectileID.Count; t < count; t++)
            {
                ModProjectile? mp = ProjectileLoader.GetProjectile(t);
                if (mp is not null && pulseRingBaseType.IsInstanceOfType(mp))
                {
                    mask[t] = true;
                }
            }

            return mask;
        }
        catch
        {
            return Array.Empty<bool>();
        }
    }

    // =========================================================================
    // 2. PrimitiveBatchingSystem.DrawBatches (instance hook): skip when Batches empty
    // =========================================================================

    private static bool TryInstallPrimitiveBatchSkip(Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type? sysType = asm.GetType("InfernumMode.Common.Graphics.Primitives.PrimitiveBatchingSystem");
            if (sysType is null)
            {
                return false;
            }

            FieldInfo? batchesF = sysType.GetField("Batches", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (batchesF is null)
            {
                return false;
            }

            Func<int>? countGetter = CompileStaticCollectionCountGetter(batchesF);
            if (countGetter is null)
            {
                return false;
            }

            MethodInfo? drawBatches = sysType.GetMethod(
                "DrawBatches",
                AnyFlags,
                null,
                new[] { typeof(On_Main.orig_DrawProjectiles), typeof(Main) },
                null);
            if (drawBatches is null || drawBatches.IsStatic)
            {
                return false;
            }

            _getPrimitiveBatchCount = countGetter;
            created.Add(new Hook(drawBatches, (InstanceDrawProjectilesHook)OnPrimitiveDrawBatches, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfInfernum] primitiveEmptySkip skipped: {ex.Message}");
            _getPrimitiveBatchCount = null;
            return false;
        }
    }

    private static void OnPrimitiveDrawBatches(
        InstanceDrawProjectilesOrig orig,
        object self,
        On_Main.orig_DrawProjectiles innerOrig,
        Main main)
    {
        Func<int>? getCount = _getPrimitiveBatchCount;
        if (getCount is not null && getCount() == 0)
        {
            innerOrig(main);
            return;
        }

        orig(self, innerOrig, main);
    }

    // ---- Zero-alloc IL helpers ----

    private static Func<bool> CompileStaticBoolFieldGetter(FieldInfo field)
    {
        var dm = new DynamicMethod(
            "Infernum_Bool_" + field.Name,
            typeof(bool),
            Type.EmptyTypes,
            typeof(InfernumPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldsfld, field);
        il.Emit(EmitOpCodes.Ret);
        return (Func<bool>)dm.CreateDelegate(typeof(Func<bool>));
    }

    private static Func<int>? CompileStaticCollectionCountGetter(FieldInfo field)
    {
        MethodInfo? getCount = field.FieldType.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public)?.GetGetMethod();
        if (getCount is null || getCount.ReturnType != typeof(int))
        {
            return null;
        }

        var dm = new DynamicMethod(
            "Infernum_Count_" + field.Name,
            typeof(int),
            Type.EmptyTypes,
            typeof(InfernumPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        Label retZero = il.DefineLabel();
        LocalBuilder colLoc = il.DeclareLocal(field.FieldType);

        il.Emit(EmitOpCodes.Ldsfld, field);
        il.Emit(EmitOpCodes.Stloc, colLoc);
        il.Emit(EmitOpCodes.Ldloc, colLoc);
        il.Emit(EmitOpCodes.Brfalse_S, retZero);

        il.Emit(EmitOpCodes.Ldloc, colLoc);
        il.Emit(EmitOpCodes.Callvirt, getCount);
        il.Emit(EmitOpCodes.Ret);

        il.MarkLabel(retZero);
        il.Emit(EmitOpCodes.Ldc_I4_0);
        il.Emit(EmitOpCodes.Ret);
        return (Func<int>)dm.CreateDelegate(typeof(Func<int>));
    }

    private static int CountTrue(bool[] arr)
    {
        int n = 0;
        for (int i = 0; i < arr.Length; i++)
        {
            if (arr[i]) n++;
        }

        return n;
    }

    private static void ResetState()
    {
        _canInspectEndCapture = false;
        _getBlurActive = null;
        _getFlashActive = null;
        _getScreenBarActive = null;
        _pulseRingBaseType = null;
        _pulseRingProjMask = Array.Empty<bool>();
        _getPrimitiveBatchCount = null;
    }
}
