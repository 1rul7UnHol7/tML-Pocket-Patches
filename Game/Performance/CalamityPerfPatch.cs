using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;
using EmitOpCodes = System.Reflection.Emit.OpCodes;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Runtime bugfix and zero-visual-loss optimization module for <c>CalamityMod</c> (v2.2.x+).
/// Automatically activates whenever <c>CalamityMod</c> is loaded and cleans up on <see cref="ModLoader.Unload"/>.
/// <list type="bullet">
/// <item><c>PrimitivePixelationSystem</c>: eliminates 9x per-frame list allocations, 9x <c>Enum.HasFlag</c>
/// boxing per entity, 9x empty half-screen RT clears/restores, and 9x empty full-screen composite quads.</item>
/// <item><c>GeneralParticleHandler</c>: fixes the <c>DrawParticlesWithShaders</c> early-<c>return</c> VFX bug
/// (silently dropping subsequent custom-shader particles), stops mutating FNA's global <see cref="RasterizerState"/>
/// singletons, skips empty per-layer <see cref="SpriteBatch"/> &amp; <c>PixelationManager.AddPixelatedDrawer</c>
/// passes, and replaces O(N^2) <c>Update</c> compaction with O(N) compaction.</item>
/// <item><c>MetaballManager</c>: skips empty per-layer <c>DrawMetaballs</c> <see cref="SpriteBatch.Begin(SpriteSortMode, BlendState)"/>
/// passes (9x/frame) and eliminates per-frame LINQ allocations in <c>PostUpdateEverything</c> and
/// <c>PrepareMetaballTargets</c>.</item>
/// <item><c>PrimitiveRenderer</c>: isolates <see cref="RasterizerState"/> scissor state in <c>PrivateRender</c>
/// and upgrades VBO/IBO uploads from per-draw <see cref="SetDataOptions.Discard"/> to a
/// <see cref="SetDataOptions.NoOverwrite"/> ring buffer.</item>
/// </list>
/// </summary>
internal static class CalamityPerfPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const int PixelLayerCount = 9;

    private static readonly RasterizerState IsolatedCullClockwiseScreen = new()
    {
        CullMode = CullMode.CullClockwiseFace,
        ScissorTestEnable = true
    };

    private static readonly RasterizerState IsolatedCullCounterClockwiseScreen = new()
    {
        CullMode = CullMode.CullCounterClockwiseFace,
        ScissorTestEnable = true
    };

    private static readonly RasterizerState IsolatedCullNoneScreen = new()
    {
        CullMode = CullMode.None,
        ScissorTestEnable = true
    };

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "renderTargetCount")]
    private static extern ref int DeviceRenderTargetCountRef(GraphicsDevice device);

    private delegate void VoidInstanceHook(Action<object> orig, object self);
    private delegate void VoidStaticHook(Action orig);
    private delegate void SetDynamicVbDataDelegate(
        DynamicVertexBuffer vb,
        int offsetInBytes,
        Array data,
        int startIndex,
        int elementCount,
        int vertexStride,
        SetDataOptions options);

    // ---- PrimitivePixelationSystem state ----
    private static readonly List<object>[] PixelLayerLists = CreateLayerLists();
    private static readonly bool[] PixelLayerHasContent = new bool[PixelLayerCount];
    private static readonly Func<RenderTarget2D?>?[] PixelTargetGetters = new Func<RenderTarget2D?>?[PixelLayerCount];
    private static Type? _pixelRendererInterface;
    private static Func<object, int>? _getPixelLayerMask;
    private static Action<object, SpriteBatch, int>? _renderPixelatedPrimitives;
    private static Action<bool>? _setPixelCurrentlyRendering;
    private static bool _pixelationHookActive;

    internal static bool IsPixelationHookActive => _pixelationHookActive;

    // ---- GeneralParticleHandler state ----
    private static readonly object ParticleSyncLock = new();
    private static Func<IList?>? _getActiveParticles;
    private static Func<IList?>? _getParticlesToKill;
    private static Func<IDictionary?>? _getSpawnNextFrame;
    private static Func<IDictionary?>? _getSpawnNextFramePixelated;
    private static Func<IDictionary?>? _getParticlesToDraw;
    private static Func<IDictionary?>? _getParticlesToDrawPixelated;
    private static Func<IDictionary?>? _getParticlesToDrawCustomShader;
    private static Action<object, bool, int>? _spawnParticle;
    private static Action<object>? _drawParticleInstance;
    private static Action<object, Effect>? _prepareCustomShader;
    private static Func<object, int>? _getParticleDrawLayer;
    private static Func<object, bool>? _stepAndCheckParticleDead;
    private static Type? _cachedQueueClearType;
    private static Action<object>? _cachedQueueClear;
    private static readonly Dictionary<Type, Action<object>?> QueueClearCache = new();
    private static Action<Action<Matrix>, int, BlendState?>? _addPixelatedDrawer;
    private static readonly HashSet<object> DeadParticlesSet = new(ReferenceEqualityComparer.Instance);
    private static readonly HashSet<object> KillParticlesSet = new(ReferenceEqualityComparer.Instance);
    private static readonly List<object> DeadCollectionCleanupScratch = new(16);
    private static readonly List<(BlendState Blend, IList List)> DrawBlendScratch = new(4);
    private static bool _drawBlendScratchInUse;
    private static readonly List<(Effect Effect, BlendState Blend, IList List)> DrawShaderScratch = new(8);
    private static bool _drawShaderScratchInUse;

    // ---- MetaballManager state ----
    private static IList? _metaballsList;
    private static Func<object, bool>? _getMetaballAnythingToDraw;
    private static Func<object, int>? _getMetaballDrawLayer;
    private static Func<object, bool>? _getMetaballIgnoreFps;
    private static Action<object>? _metaballUpdate;

    // ---- PrimitiveRenderer ring-buffer state ----
    private static Func<DynamicVertexBuffer?>? _getPrimVb;
    private static Func<DynamicIndexBuffer?>? _getPrimIb;
    private static Func<Array?>? _getPrimMainVerts;
    private static Func<short[]?>? _getPrimMainIndices;
    private static Func<int>? _getPrimVertIdx;
    private static Func<int>? _getPrimIdxIdx;
    private static Func<int>? _getPrimActiveTopology;
    private static int _triangleStripTopologyValue = 1;
    private static SetDynamicVbDataDelegate? _setDynamicVbData;
    private static DynamicVertexBuffer? _lastPrimVb;
    private static DynamicIndexBuffer? _lastPrimIb;
    private static int _primVertCursor;
    private static int _primIdxCursor;

    private static List<object>[] CreateLayerLists()
    {
        var lists = new List<object>[PixelLayerCount];
        for (int i = 0; i < PixelLayerCount; i++)
        {
            lists[i] = new List<object>(16);
        }

        return lists;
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

        if (!ModLoader.TryGetMod("CalamityMod", out Mod? calamityMod) || calamityMod?.Code is null)
        {
            return created;
        }

        return InstallForAssembly(calamityMod.Code, calamityMod.Version.ToString());
    }

    internal static IReadOnlyList<IDisposable> InstallForAssembly(Assembly calamityAsm, string versionLabel)
    {
        ArgumentNullException.ThrowIfNull(calamityAsm);
        ResetState();

        var created = new List<IDisposable>();
        var order = new DetourConfig("app.com.tmlpocket.perf.calamity", priority: 906);

        RestoreVanillaRasterizerSingletons();

        bool pixelOk = TryInstallPrimitivePixelation(calamityAsm, created, order);
        _pixelationHookActive = pixelOk;
        int particleHooks = InstallGeneralParticleHandler(calamityAsm, created, order);
        int metaballHooks = InstallMetaballManager(calamityAsm, created, order);
        bool primRingOk = TryInstallPrimitiveRendererRing(calamityAsm, created, order);

        if (created.Count > 0)
        {
            created.Insert(0, new StateResetDisposable());
            Console.WriteLine(
                $"[MobilePerfCalamity] Active (CalamityMod v{versionLabel}): " +
                $"pixelSkip={(pixelOk ? "on" : "off")}, particles={particleHooks}/3, " +
                $"metaballs={metaballHooks}/3, primRing={(primRingOk ? "on" : "off")}.");
        }

        return created;
    }

    private static void RestoreVanillaRasterizerSingletons()
    {
        try
        {
            RasterizerState.CullCounterClockwise.ScissorTestEnable = false;
            RasterizerState.CullClockwise.ScissorTestEnable = false;
            RasterizerState.CullNone.ScissorTestEnable = false;
        }
        catch
        {
            // Ignore in headless/non-GPU test contexts.
        }
    }

    // =========================================================================
    // 1. PrimitivePixelationSystem: zero-alloc lists + skip empty RTs/quads
    // =========================================================================

    private static bool TryInstallPrimitivePixelation(
        Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type? sysType = asm.GetType("CalamityMod.Graphics.Primitives.PrimitivePixelationSystem");
            Type? ifaceType = asm.GetType("CalamityMod.Graphics.Primitives.IPixelatedPrimitiveRenderer");
            Type? drawLayerType = asm.GetType("CalamityMod.Enums.GeneralDrawLayer");
            Type? leaseType = asm.GetType("CalamityMod.Utilities.Daybreak.Buffers.RenderTargetLease");
            if (sysType is null || ifaceType is null || drawLayerType is null || leaseType is null)
            {
                return false;
            }

            MethodInfo? drawToTargets = sysType.GetMethod("DrawToTargets", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? drawTargetScaled = sysType.GetMethod("DrawTargetScaled", AnyFlags, null, new[] { drawLayerType }, null);
            PropertyInfo? layerProp = ifaceType.GetProperty("LayerToRenderTo", AnyFlags);
            MethodInfo? renderMethod = ifaceType.GetMethod("RenderPixelatedPrimitives", AnyFlags, null, new[] { typeof(SpriteBatch), drawLayerType }, null);
            PropertyInfo? currRenderingProp = sysType.GetProperty("CurrentlyRendering", AnyFlags);
            MethodInfo? leaseTargetGetter = leaseType.GetProperty("Target", AnyFlags)?.GetGetMethod(true);
            if (drawToTargets is null || drawTargetScaled is null ||
                layerProp?.GetGetMethod(true) is null || renderMethod is null ||
                currRenderingProp?.GetSetMethod(true) is null || leaseTargetGetter is null)
            {
                return false;
            }

            string[] fieldNames =
            {
                "PixelationTarget_BeforeAllTiles",
                "PixelationTarget_BeforeSolidTiles",
                "PixelationTarget_BeforeNPCs",
                "PixelationTarget_AfterNPCs",
                "PixelationTarget_BeforeProjectiles",
                "PixelationTarget_AfterProjectiles",
                "PixelationTarget_AfterPlayers",
                "PixelationTarget_AfterDusts",
                "PixelationTarget_AfterEverything"
            };

            for (int i = 0; i < PixelLayerCount; i++)
            {
                FieldInfo? f = sysType.GetField(fieldNames[i], AnyFlags);
                if (f is null)
                {
                    return false;
                }

                PixelTargetGetters[i] = CompileStaticLeaseTargetGetter(f, leaseTargetGetter);
            }

            _pixelRendererInterface = ifaceType;
            _getPixelLayerMask = CompileInstanceIntGetter(ifaceType, layerProp.GetGetMethod(true)!);
            _renderPixelatedPrimitives = CompileRenderPixelatedPrimitives(ifaceType, renderMethod, drawLayerType);
            _setPixelCurrentlyRendering = (Action<bool>)Delegate.CreateDelegate(
                typeof(Action<bool>), currRenderingProp.GetSetMethod(true)!);

            // Hook DrawTargetScaled via ILHook so GeneralDrawLayer enum arg maps cleanly as int32.
            MethodInfo shouldDraw = typeof(CalamityPerfPatch).GetMethod(
                nameof(ShouldDrawPixelLayer), BindingFlags.Static | BindingFlags.NonPublic)!;
            GuardedHookResult scaledRes = IlConflictGuard.TryInstallILHook(
                "Calamity.PrimitivePixelationSystem.DrawTargetScaledSkip",
                drawTargetScaled,
                il =>
                {
                    if (il.Instrs.Count == 0)
                    {
                        return false;
                    }

                    Mono.Cecil.Cil.Instruction originalFirst = il.Instrs[0];
                    var c = new ILCursor(il);
                    c.Emit(CecilOpCodes.Ldarg_0);
                    c.Emit(CecilOpCodes.Call, il.Import(shouldDraw));
                    c.Emit(CecilOpCodes.Brtrue, originalFirst);
                    c.Emit(CecilOpCodes.Ret);
                    return true;
                },
                config: order);

            if (scaledRes.Hook is null)
            {
                return false;
            }

            created.Add(scaledRes.Hook);
            created.Add(new Hook(drawToTargets, (VoidInstanceHook)OnDrawPixelTargets, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfCalamity] pixelSkip skipped: {ex.Message}");
            return false;
        }
    }

    private static bool ShouldDrawPixelLayer(int layerMask)
    {
        if (layerMask <= 0)
        {
            return false;
        }

        // Single-bit fast path (BeforeAllTiles = 1 .. AfterEverything = 0x100).
        if ((layerMask & (layerMask - 1)) == 0)
        {
            int bit = TrailingZeroBit(layerMask);
            if ((uint)bit < PixelLayerCount)
            {
                return PixelLayerHasContent[bit];
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int TrailingZeroBit(int value)
    {
        int bit = 0;
        uint u = (uint)value;
        while ((u & 1u) == 0u)
        {
            u >>= 1;
            bit++;
        }

        return bit;
    }

    private static void OnDrawPixelTargets(Action<object> orig, object self)
    {
        if (Main.gameMenu)
        {
            Array.Clear(PixelLayerHasContent);
            return;
        }

        Type? iface = _pixelRendererInterface;
        Func<object, int>? getMask = _getPixelLayerMask;
        Action<object, SpriteBatch, int>? renderPrim = _renderPixelatedPrimitives;
        Action<bool>? setCurr = _setPixelCurrentlyRendering;
        if (iface is null || getMask is null || renderPrim is null || setCurr is null)
        {
            Array.Fill(PixelLayerHasContent, true);
            orig(self);
            return;
        }

        for (int i = 0; i < PixelLayerCount; i++)
        {
            PixelLayerLists[i].Clear();
            PixelLayerHasContent[i] = false;
        }

        bool anyQueued = false;

        foreach (Projectile proj in Main.ActiveProjectiles)
        {
            ModProjectile? mp = proj.ModProjectile;
            if (mp is not null && iface.IsInstanceOfType(mp))
            {
                int mask = getMask(mp);
                if (mask != 0)
                {
                    anyQueued |= BucketRenderer(mp, mask);
                }
            }
        }

        foreach (NPC npc in Main.ActiveNPCs)
        {
            ModNPC? mn = npc.ModNPC;
            if (mn is not null && iface.IsInstanceOfType(mn))
            {
                int mask = getMask(mn);
                if (mask != 0)
                {
                    anyQueued |= BucketRenderer(mn, mask);
                }
            }
        }

        if (!anyQueued)
        {
            return;
        }

        GraphicsDevice gd = Main.instance.GraphicsDevice;
        RenderTargetBinding[]? savedTargets = null;
        bool hadRt = DeviceRenderTargetCountRef(gd) > 0;
        if (hadRt)
        {
            savedTargets = gd.GetRenderTargets();
        }

        bool swappedAny = false;
        setCurr(true);
        try
        {
            for (int bit = 0; bit < PixelLayerCount; bit++)
            {
                List<object> list = PixelLayerLists[bit];
                if (list.Count == 0)
                {
                    continue;
                }

                RenderTarget2D? rt = PixelTargetGetters[bit]?.Invoke();
                if (rt is null || rt.IsDisposed || rt.IsContentLost)
                {
                    continue;
                }

                swappedAny = true;
                gd.SetRenderTarget(rt);
                gd.Clear(Color.Transparent);

                int layerBit = 1 << bit;
                Main.spriteBatch.Begin(
                    SpriteSortMode.Immediate,
                    BlendState.AlphaBlend,
                    Main.DefaultSamplerState,
                    DepthStencilState.None,
                    Main.Rasterizer,
                    null);
                try
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        renderPrim(list[i], Main.spriteBatch, layerBit);
                    }
                }
                finally
                {
                    Main.spriteBatch.End();
                }
                PixelLayerHasContent[bit] = true;
            }
        }
        finally
        {
            setCurr(false);
            if (swappedAny)
            {
                if (savedTargets is not null)
                {
                    gd.SetRenderTargets(savedTargets);
                }
                else
                {
                    gd.SetRenderTarget(null);
                }
            }

            for (int i = 0; i < PixelLayerCount; i++)
            {
                PixelLayerLists[i].Clear();
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool BucketRenderer(object renderer, int mask)
    {
        bool added = false;
        int remaining = mask & ((1 << PixelLayerCount) - 1);
        while (remaining != 0)
        {
            int bit = TrailingZeroBit(remaining);
            PixelLayerLists[bit].Add(renderer);
            remaining &= remaining - 1;
            added = true;
        }

        return added;
    }

    // =========================================================================
    // 2. GeneralParticleHandler: shader bugfix, Rasterizer isolation, O(N) Update
    // =========================================================================

    private static int InstallGeneralParticleHandler(
        Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        int count = 0;
        try
        {
            Type? handlerType = asm.GetType("CalamityMod.Particles.GeneralParticleHandler");
            Type? particleType = asm.GetType("CalamityMod.Particles.Particle");
            Type? drawLayerType = asm.GetType("CalamityMod.Enums.GeneralDrawLayer");
            Type? pixelMgrType = asm.GetType("CalamityMod.Systems.Graphic.PixelationSystem.PixelationManager");
            if (handlerType is null || particleType is null || drawLayerType is null)
            {
                return 0;
            }

            FieldInfo? activeF = handlerType.GetField("activeParticles", AnyFlags);
            FieldInfo? killF = handlerType.GetField("particlesToKill", AnyFlags);
            FieldInfo? spawnF = handlerType.GetField("particlesToSpawnNextFrame", AnyFlags);
            FieldInfo? spawnPixF = handlerType.GetField("particlesToSpawnNextFrame_Pixelated", AnyFlags);
            FieldInfo? drawF = handlerType.GetField("particlesToDraw", AnyFlags);
            FieldInfo? drawPixF = handlerType.GetField("particlesToDraw_Pixelated", AnyFlags);
            FieldInfo? drawShaderF = handlerType.GetField("particlesToDraw_CustomShader", AnyFlags);
            MethodInfo? drawInstM = handlerType.GetMethod("DrawParticleInstance", AnyFlags, null, new[] { particleType }, null);
            MethodInfo? prepShaderM = particleType.GetMethod("PrepareCustomShader", AnyFlags, null, new[] { typeof(Effect) }, null);
            FieldInfo? drawLayerF = particleType.GetField("DrawLayer", AnyFlags);

            if (activeF is null || killF is null || spawnF is null || spawnPixF is null ||
                drawF is null || drawPixF is null || drawShaderF is null ||
                drawInstM is null || prepShaderM is null || drawLayerF is null)
            {
                return 0;
            }

            _getActiveParticles = CompileStaticRefGetter<IList>(activeF);
            _getParticlesToKill = CompileStaticRefGetter<IList>(killF);
            _getSpawnNextFrame = CompileStaticRefGetter<IDictionary>(spawnF);
            _getSpawnNextFramePixelated = CompileStaticRefGetter<IDictionary>(spawnPixF);
            _getParticlesToDraw = CompileStaticRefGetter<IDictionary>(drawF);
            _getParticlesToDrawPixelated = CompileStaticRefGetter<IDictionary>(drawPixF);
            _getParticlesToDrawCustomShader = CompileStaticRefGetter<IDictionary>(drawShaderF);
            _drawParticleInstance = CompileStaticObjectAction(drawInstM, particleType);
            _prepareCustomShader = CompileInstanceObjectArgAction(particleType, prepShaderM, typeof(Effect));
            _getParticleDrawLayer = CompileInstanceIntFieldGetter(particleType, drawLayerF);

            // 2a. DrawParticleCollection (ILHook replacement: avoids enum boxing + isolates RasterizerState + skips empty layers)
            MethodInfo? drawCollectionM = handlerType.GetMethod("DrawParticleCollection", AnyFlags);
            MethodInfo? addPixelatedM = pixelMgrType?.GetMethod(
                "AddPixelatedDrawer",
                AnyFlags,
                null,
                new[] { typeof(Action<Matrix>), drawLayerType, typeof(BlendState) },
                null);
            if (drawCollectionM is not null && addPixelatedM is not null)
            {
                _addPixelatedDrawer = CompileAddPixelatedDrawer(addPixelatedM, drawLayerType);
                MethodInfo replacement = typeof(CalamityPerfPatch).GetMethod(
                    nameof(DrawParticleCollectionFast), BindingFlags.Static | BindingFlags.NonPublic)!;
                GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                    "Calamity.GeneralParticleHandler.DrawParticleCollectionFast",
                    drawCollectionM,
                    il =>
                    {
                        if (il.Instrs.Count == 0)
                        {
                            return false;
                        }

                        var c = new ILCursor(il);
                        c.Emit(CecilOpCodes.Ldarg_0);
                        c.Emit(CecilOpCodes.Ldarg_1);
                        c.Emit(CecilOpCodes.Ldarg_2);
                        c.Emit(CecilOpCodes.Call, il.Import(replacement));
                        c.Emit(CecilOpCodes.Ret);
                        return true;
                    },
                    config: order);
                if (res.Hook is not null)
                {
                    created.Add(res.Hook);
                    count++;
                }
            }

            // 2b. DrawParticlesWithShaders (fixes `if (Count == 0) return;` VFX bug + skips empty SpriteBatch passes)
            MethodInfo? drawShadersM = handlerType.GetMethod("DrawParticlesWithShaders", AnyFlags, null, new[] { drawLayerType }, null);
            if (drawShadersM is not null)
            {
                MethodInfo replacement = typeof(CalamityPerfPatch).GetMethod(
                    nameof(DrawParticlesWithShadersFast), BindingFlags.Static | BindingFlags.NonPublic)!;
                GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                    "Calamity.GeneralParticleHandler.DrawParticlesWithShadersFast",
                    drawShadersM,
                    il =>
                    {
                        if (il.Instrs.Count == 0)
                        {
                            return false;
                        }

                        var c = new ILCursor(il);
                        c.Emit(CecilOpCodes.Ldarg_0);
                        c.Emit(CecilOpCodes.Call, il.Import(replacement));
                        c.Emit(CecilOpCodes.Ret);
                        return true;
                    },
                    config: order);
                if (res.Hook is not null)
                {
                    created.Add(res.Hook);
                    count++;
                }
            }

            // 2c. Update (O(N) compaction instead of O(N^2) RemoveAll + particlesToKill.Contains + List.Remove)
            MethodInfo? updateM = handlerType.GetMethod("Update", AnyFlags, null, Type.EmptyTypes, null);
            Type nullableLayerType = typeof(Nullable<>).MakeGenericType(drawLayerType);
            MethodInfo? spawnM = handlerType.GetMethod(
                "SpawnParticle", AnyFlags, null, new[] { particleType, typeof(bool), nullableLayerType }, null);
            MethodInfo? stepDead = CompileStepAndCheckParticleDeadMethod(particleType);
            if (updateM is not null && spawnM is not null && stepDead is not null)
            {
                _spawnParticle = CompileSpawnParticle(spawnM, particleType, drawLayerType);
                _stepAndCheckParticleDead = (Func<object, bool>)stepDead.CreateDelegate(typeof(Func<object, bool>));
                created.Add(new Hook(updateM, (VoidStaticHook)OnParticleHandlerUpdate, order));
                count++;
            }

            // 2d. Synchronize OnWorldUnload (runs on a TP worker during Save & Exit) with main-thread particle draws/updates.
            MethodInfo? worldUnloadM = handlerType.GetMethod("OnWorldUnload", AnyFlags, null, Type.EmptyTypes, null);
            if (worldUnloadM is not null)
            {
                created.Add(new Hook(worldUnloadM, (VoidInstanceHook)OnParticleHandlerWorldUnload, order));
                count++;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfCalamity] particles skipped: {ex.Message}");
        }

        return count;
    }

    private static void OnParticleHandlerWorldUnload(Action<object> orig, object self)
    {
        lock (ParticleSyncLock)
        {
            orig(self);
        }
    }

    internal static void RunWithParticleSyncLock(Action action)
    {
        lock (ParticleSyncLock)
        {
            action();
        }
    }

    internal static bool TrySnapshotBlendLists(IDictionary drawCollection, List<(BlendState Blend, IList List)> dst)
    {
        dst.Clear();
        lock (ParticleSyncLock)
        {
            if (drawCollection.Count == 0)
            {
                return false;
            }

            try
            {
                IDictionaryEnumerator enumerator = drawCollection.GetEnumerator();
                while (enumerator.MoveNext())
                {
                    if (enumerator.Key is BlendState blend && enumerator.Value is IList list && list.Count > 0)
                    {
                        dst.Add((blend, list));
                    }
                }
            }
            catch (InvalidOperationException)
            {
                // Concurrent Clear() on a background thread (e.g. world unload) invalidated the enumerator.
                dst.Clear();
                return false;
            }
        }

        return dst.Count > 0;
    }

    internal static bool TrySnapshotShaderLists(IDictionary shaderMap, List<(Effect Effect, BlendState Blend, IList List)> dst)
    {
        dst.Clear();
        lock (ParticleSyncLock)
        {
            if (shaderMap.Count == 0)
            {
                return false;
            }

            try
            {
                IDictionaryEnumerator shaderEnum = shaderMap.GetEnumerator();
                while (shaderEnum.MoveNext())
                {
                    if (shaderEnum.Key is not Effect effect || shaderEnum.Value is not IDictionary blendMap || blendMap.Count == 0)
                    {
                        continue;
                    }

                    IDictionaryEnumerator blendEnum = blendMap.GetEnumerator();
                    while (blendEnum.MoveNext())
                    {
                        if (blendEnum.Key is BlendState blend && blendEnum.Value is IList list && list.Count > 0)
                        {
                            dst.Add((effect, blend, list));
                        }
                    }
                }
            }
            catch (InvalidOperationException)
            {
                dst.Clear();
                return false;
            }
        }

        return dst.Count > 0;
    }

    private static void DrawParticleCollectionFast(IDictionary? drawCollection, int drawLayer, bool pixelated)
    {
        if (drawCollection is null)
        {
            return;
        }

        Func<object, int>? getLayer = _getParticleDrawLayer;
        Action<object>? drawInst = _drawParticleInstance;
        if (getLayer is null || drawInst is null)
        {
            return;
        }

        bool usingSharedScratch = !_drawBlendScratchInUse;
        List<(BlendState Blend, IList List)> snapshot = usingSharedScratch ? DrawBlendScratch : new List<(BlendState, IList)>(4);
        if (usingSharedScratch)
        {
            _drawBlendScratchInUse = true;
        }

        try
        {
            if (!TrySnapshotBlendLists(drawCollection, snapshot))
            {
                return;
            }

            bool scissorPrepared = false;
            RasterizerState? isolatedRaster = null;

            for (int entryIdx = 0; entryIdx < snapshot.Count; entryIdx++)
            {
                (BlendState blend, IList list) = snapshot[entryIdx];
                int listCount = list.Count;
                bool hasAnyAtLayer = false;
                for (int i = 0; i < listCount && i < list.Count; i++)
                {
                    object? p = list[i];
                    if (p is not null && getLayer(p) == drawLayer)
                    {
                        hasAnyAtLayer = true;
                        break;
                    }
                }

                if (!hasAnyAtLayer)
                {
                    continue;
                }

                if (pixelated)
                {
                    Action<Action<Matrix>, int, BlendState?>? addDrawer = _addPixelatedDrawer;
                    if (addDrawer is null)
                    {
                        continue;
                    }

                    IList capturedList = list;
                    int capturedLayer = drawLayer;
                    addDrawer(_ =>
                    {
                        int n = capturedList.Count;
                        for (int i = 0; i < n && i < capturedList.Count; i++)
                        {
                            object? p = capturedList[i];
                            if (p is not null && getLayer(p) == capturedLayer)
                            {
                                drawInst(p);
                            }
                        }
                    }, drawLayer, blend);
                    continue;
                }

                if (!scissorPrepared)
                {
                    scissorPrepared = true;
                    isolatedRaster = Main.Rasterizer.CullMode == CullMode.CullClockwiseFace
                        ? IsolatedCullClockwiseScreen
                        : IsolatedCullCounterClockwiseScreen;
                    Main.graphics.GraphicsDevice.ScissorRectangle = Main.graphics.GraphicsDevice.Viewport.Bounds;
                }

                Main.spriteBatch.Begin(
                    SpriteSortMode.Deferred,
                    blend,
                    SamplerState.LinearClamp,
                    DepthStencilState.None,
                    isolatedRaster,
                    null,
                    Main.GameViewMatrix.TransformationMatrix);
                try
                {
                    for (int i = 0; i < listCount && i < list.Count; i++)
                    {
                        object? p = list[i];
                        if (p is not null && getLayer(p) == drawLayer)
                        {
                            drawInst(p);
                        }
                    }
                }
                finally
                {
                    Main.spriteBatch.End();
                }
            }
        }
        finally
        {
            snapshot.Clear();
            if (usingSharedScratch)
            {
                _drawBlendScratchInUse = false;
            }
        }
    }

    private static void DrawParticlesWithShadersFast(int drawLayer)
    {
        IDictionary? shaderMap = _getParticlesToDrawCustomShader?.Invoke();
        if (shaderMap is null)
        {
            return;
        }

        Func<object, int>? getLayer = _getParticleDrawLayer;
        Action<object, Effect>? prepShader = _prepareCustomShader;
        Action<object>? drawInst = _drawParticleInstance;
        if (getLayer is null || prepShader is null || drawInst is null)
        {
            return;
        }

        bool usingSharedScratch = !_drawShaderScratchInUse;
        List<(Effect Effect, BlendState Blend, IList List)> snapshot = usingSharedScratch ? DrawShaderScratch : new List<(Effect, BlendState, IList)>(8);
        if (usingSharedScratch)
        {
            _drawShaderScratchInUse = true;
        }

        try
        {
            if (!TrySnapshotShaderLists(shaderMap, snapshot))
            {
                return;
            }

            for (int entryIdx = 0; entryIdx < snapshot.Count; entryIdx++)
            {
                (Effect effect, BlendState blend, IList list) = snapshot[entryIdx];
                int listCount = list.Count;
                int firstMatch = -1;
                for (int i = 0; i < listCount && i < list.Count; i++)
                {
                    object? p = list[i];
                    if (p is not null && getLayer(p) == drawLayer)
                    {
                        firstMatch = i;
                        break;
                    }
                }

                if (firstMatch < 0)
                {
                    continue;
                }

                Main.spriteBatch.Begin(
                    SpriteSortMode.Immediate,
                    blend,
                    SamplerState.LinearClamp,
                    DepthStencilState.None,
                    RasterizerState.CullNone,
                    effect,
                    Main.GameViewMatrix.TransformationMatrix);
                try
                {
                    for (int i = firstMatch; i < listCount && i < list.Count; i++)
                    {
                        object? p = list[i];
                        if (p is not null && getLayer(p) == drawLayer)
                        {
                            prepShader(p, effect);
                            drawInst(p);
                        }
                    }
                }
                finally
                {
                    Main.spriteBatch.End();
                }
            }
        }
        finally
        {
            snapshot.Clear();
            if (usingSharedScratch)
            {
                _drawShaderScratchInUse = false;
            }
        }
    }

    private static void OnParticleHandlerUpdate(Action orig)
    {
        if (Main.dedServ)
        {
            return;
        }

        lock (ParticleSyncLock)
        {
            IList? active = _getActiveParticles?.Invoke();
            IList? toKill = _getParticlesToKill?.Invoke();
            Action<object, bool, int>? spawn = _spawnParticle;
            Func<object, bool>? stepDead = _stepAndCheckParticleDead;
            if (active is null || toKill is null || spawn is null || stepDead is null)
            {
                orig();
                return;
            }

            DrainSpawnQueue(_getSpawnNextFrame?.Invoke(), pixelated: false, spawn);
            DrainSpawnQueue(_getSpawnNextFramePixelated?.Invoke(), pixelated: true, spawn);

            int count = active.Count;
            if (count == 0)
            {
                if (toKill.Count > 0)
                {
                    toKill.Clear();
                }

                return;
            }

            // Note: particle.Update() may enqueue into particlesToKill, so collect kill set after update loop.
            bool anyDeadByLifetime = false;
            DeadParticlesSet.Clear();
            for (int i = 0; i < count && i < active.Count; i++)
            {
                object? p = active[i];
                if (p is null)
                {
                    anyDeadByLifetime = true;
                    continue;
                }

                if (stepDead(p))
                {
                    DeadParticlesSet.Add(p);
                    anyDeadByLifetime = true;
                }
            }

            int killCount = toKill.Count;
            bool hasKills = killCount > 0;
            if (hasKills)
            {
                KillParticlesSet.Clear();
                for (int i = 0; i < killCount && i < toKill.Count; i++)
                {
                    object? kp = toKill[i];
                    if (kp is not null)
                    {
                        KillParticlesSet.Add(kp);
                        DeadParticlesSet.Add(kp);
                    }
                }
            }

            if (anyDeadByLifetime || hasKills)
            {
                // O(N) compaction of activeParticles (may have grown if Update spawned particles).
                int totalNow = active.Count;
                int write = 0;
                for (int i = 0; i < totalNow; i++)
                {
                    object? p = active[i];
                    if (p is null || DeadParticlesSet.Contains(p))
                    {
                        continue;
                    }

                    if (write != i)
                    {
                        active[write] = p;
                    }

                    write++;
                }

                for (int i = totalNow - 1; i >= write; i--)
                {
                    active.RemoveAt(i);
                }

                if (DeadParticlesSet.Count > 0)
                {
                    CompactBlendDict(_getParticlesToDraw?.Invoke(), DeadParticlesSet);
                    CompactBlendDict(_getParticlesToDrawPixelated?.Invoke(), DeadParticlesSet);
                    IDictionary? shaderDict = _getParticlesToDrawCustomShader?.Invoke();
                    if (shaderDict is not null && shaderDict.Count > 0)
                    {
                        IDictionaryEnumerator e = shaderDict.GetEnumerator();
                        while (e.MoveNext())
                        {
                            CompactBlendDict(e.Value as IDictionary, DeadParticlesSet);
                        }
                    }
                }

                DeadParticlesSet.Clear();
                KillParticlesSet.Clear();
            }

            if (toKill.Count > 0)
            {
                toKill.Clear();
            }
        }
    }

    private static void DrainSpawnQueue(IDictionary? queueDict, bool pixelated, Action<object, bool, int> spawn)
    {
        if (queueDict is null || queueDict.Count == 0)
        {
            return;
        }

        IDictionaryEnumerator e = queueDict.GetEnumerator();
        while (e.MoveNext())
        {
            if (e.Value is not ICollection col || col.Count == 0)
            {
                continue;
            }

            int layerVal = Convert.ToInt32(e.Key);
            // Queue<Particle> does not implement non-generic Dequeue; copy to scratch then Clear.
            try
            {
                foreach (object? item in col)
                {
                    if (item is not null)
                    {
                        DeadCollectionCleanupScratch.Add(item);
                    }
                }

                Action<object>? clearQueue = GetOrCompileQueueClear(col.GetType());
                clearQueue?.Invoke(col);

                for (int i = 0; i < DeadCollectionCleanupScratch.Count; i++)
                {
                    spawn(DeadCollectionCleanupScratch[i], pixelated, layerVal);
                }
            }
            finally
            {
                DeadCollectionCleanupScratch.Clear();
            }
        }
    }

    private static void CompactBlendDict(IDictionary? dict, HashSet<object> deadSet)
    {
        if (dict is null || dict.Count == 0)
        {
            return;
        }

        IDictionaryEnumerator e = dict.GetEnumerator();
        while (e.MoveNext())
        {
            if (e.Value is not IList list || list.Count == 0)
            {
                continue;
            }

            int count = list.Count;
            int write = 0;
            for (int i = 0; i < count; i++)
            {
                object? p = list[i];
                if (p is null || deadSet.Contains(p))
                {
                    continue;
                }

                if (write != i)
                {
                    list[write] = p;
                }

                write++;
            }

            for (int i = count - 1; i >= write; i--)
            {
                list.RemoveAt(i);
            }
        }
    }

    // =========================================================================
    // 3. MetaballManager: skip empty per-layer SpriteBatch + zero-LINQ updates
    // =========================================================================

    private static int InstallMetaballManager(
        Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        int count = 0;
        try
        {
            Type? mgrType = asm.GetType("CalamityMod.Graphics.Metaballs.MetaballManager");
            Type? metaballType = asm.GetType("CalamityMod.Graphics.Metaballs.Metaball");
            Type? drawLayerType = asm.GetType("CalamityMod.Enums.GeneralDrawLayer");
            Type? leaseType = asm.GetType("CalamityMod.Utilities.Daybreak.Buffers.RenderTargetLease");
            if (mgrType is null || metaballType is null || drawLayerType is null)
            {
                return 0;
            }

            FieldInfo? listF = mgrType.GetField("metaballs", AnyFlags);
            PropertyInfo? anythingProp = metaballType.GetProperty("AnythingToDraw", AnyFlags);
            PropertyInfo? drawLayerProp = metaballType.GetProperty("DrawLayer", AnyFlags);
            PropertyInfo? ignoreFpsProp = metaballType.GetProperty("IgnoreFPS", AnyFlags);
            MethodInfo? updateM = metaballType.GetMethod("Update", AnyFlags, null, Type.EmptyTypes, null);
            if (listF?.GetValue(null) is not IList metaballs ||
                anythingProp?.GetGetMethod(true) is null ||
                drawLayerProp?.GetGetMethod(true) is null ||
                ignoreFpsProp?.GetGetMethod(true) is null ||
                updateM is null)
            {
                return 0;
            }

            _metaballsList = metaballs;
            _getMetaballAnythingToDraw = CompileInstanceBoolGetter(metaballType, anythingProp.GetGetMethod(true)!);
            _getMetaballDrawLayer = CompileInstanceIntGetter(metaballType, drawLayerProp.GetGetMethod(true)!);
            _getMetaballIgnoreFps = CompileInstanceBoolGetter(metaballType, ignoreFpsProp.GetGetMethod(true)!);
            _metaballUpdate = CompileInstanceVoidAction(metaballType, updateM);

            // 3a. DrawMetaballs(GeneralDrawLayer): skip Begin(Immediate)/End + LINQ when 0 active metaballs on layer.
            MethodInfo? drawMetaballsM = mgrType.GetMethod("DrawMetaballs", AnyFlags, null, new[] { drawLayerType }, null);
            if (drawMetaballsM is not null)
            {
                MethodInfo hasActive = typeof(CalamityPerfPatch).GetMethod(
                    nameof(HasActiveMetaballAtLayer), BindingFlags.Static | BindingFlags.NonPublic)!;
                GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                    "Calamity.MetaballManager.DrawMetaballsEmptySkip",
                    drawMetaballsM,
                    il =>
                    {
                        if (il.Instrs.Count == 0)
                        {
                            return false;
                        }

                        Mono.Cecil.Cil.Instruction originalFirst = il.Instrs[0];
                        var c = new ILCursor(il);
                        c.Emit(CecilOpCodes.Ldarg_0);
                        c.Emit(CecilOpCodes.Call, il.Import(hasActive));
                        c.Emit(CecilOpCodes.Brtrue, originalFirst);
                        c.Emit(CecilOpCodes.Ret);
                        return true;
                    },
                    config: order);
                if (res.Hook is not null)
                {
                    created.Add(res.Hook);
                    count++;
                }
            }

            // 3b. PostUpdateEverything: zero-LINQ loop.
            MethodInfo? postUpdateM = mgrType.GetMethod("PostUpdateEverything", AnyFlags, null, Type.EmptyTypes, null);
            if (postUpdateM is not null)
            {
                created.Add(new Hook(postUpdateM, (VoidInstanceHook)OnMetaballPostUpdate, order));
                count++;
            }

            // 3c. PrepareMetaballTargets: zero-LINQ idle fast-exit.
            MethodInfo? prepTargetsM = mgrType.GetMethod("PrepareMetaballTargets", AnyFlags, null, Type.EmptyTypes, null);
            if (prepTargetsM is not null)
            {
                created.Add(new Hook(prepTargetsM, (VoidInstanceHook)OnPrepareMetaballTargets, order));
                count++;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfCalamity] metaballs skipped: {ex.Message}");
        }

        return count;
    }

    private static bool HasActiveMetaballAtLayer(int drawLayer)
    {
        IList? list = _metaballsList;
        Func<object, bool>? getAnything = _getMetaballAnythingToDraw;
        Func<object, int>? getLayer = _getMetaballDrawLayer;
        if (list is null || getAnything is null || getLayer is null)
        {
            return true;
        }

        int count = list.Count;
        for (int i = 0; i < count; i++)
        {
            object? m = list[i];
            if (m is not null && getLayer(m) == drawLayer && getAnything(m))
            {
                return true;
            }
        }

        return false;
    }

    private static void OnMetaballPostUpdate(Action<object> orig, object self)
    {
        IList? list = _metaballsList;
        Func<object, bool>? getAnything = _getMetaballAnythingToDraw;
        Func<object, bool>? getIgnoreFps = _getMetaballIgnoreFps;
        Action<object>? update = _metaballUpdate;
        if (list is null || getAnything is null || getIgnoreFps is null || update is null)
        {
            orig(self);
            return;
        }

        int count = list.Count;
        for (int i = 0; i < count; i++)
        {
            object? m = list[i];
            if (m is not null && getAnything(m) && getIgnoreFps(m))
            {
                update(m);
            }
        }
    }

    private static void OnPrepareMetaballTargets(Action<object> orig, object self)
    {
        IList? list = _metaballsList;
        Func<object, bool>? getAnything = _getMetaballAnythingToDraw;
        if (list is null || getAnything is null)
        {
            orig(self);
            return;
        }

        int count = list.Count;
        bool anyActive = false;
        for (int i = 0; i < count; i++)
        {
            object? m = list[i];
            if (m is not null && getAnything(m))
            {
                anyActive = true;
                break;
            }
        }

        if (!anyActive)
        {
            PerfFixes.ModPackFixesCalamity.MaintainIdleMetaballTargets();
            return;
        }

        // Delegate actual active drawing to Calamity's original so any custom LayerTarget scopes stay 100% identical.
        orig(self);
    }

    // =========================================================================
    // 4. PrimitiveRenderer.PrivateRender: Rasterizer isolation + NoOverwrite ring
    // =========================================================================

    private static bool TryInstallPrimitiveRendererRing(
        Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type? primType = asm.GetType("CalamityMod.Graphics.Primitives.PrimitiveRenderer");
            if (primType is null)
            {
                return false;
            }

            MethodInfo? privateRender = primType.GetMethod("PrivateRender", AnyFlags, null, Type.EmptyTypes, null);
            FieldInfo? vbF = primType.GetField("VertexBuffer", AnyFlags);
            FieldInfo? ibF = primType.GetField("IndexBuffer", AnyFlags);
            FieldInfo? vertsF = primType.GetField("MainVertices", AnyFlags);
            FieldInfo? indicesF = primType.GetField("MainIndices", AnyFlags);
            FieldInfo? vertIdxF = primType.GetField("VerticesIndex", AnyFlags);
            FieldInfo? idxIdxF = primType.GetField("IndicesIndex", AnyFlags);
            FieldInfo? topoF = primType.GetField("ActiveTopology", AnyFlags);
            if (privateRender is null || vbF is null || ibF is null ||
                vertsF is null || indicesF is null || vertIdxF is null || idxIdxF is null || topoF is null)
            {
                return false;
            }

            Type? vertexElementType = vertsF.FieldType.GetElementType();
            if (vertexElementType is null)
            {
                return false;
            }

            if (topoF.FieldType.IsEnum)
            {
                try
                {
                    _triangleStripTopologyValue = Convert.ToInt32(Enum.Parse(topoF.FieldType, "TriangleStrip"));
                }
                catch
                {
                    _triangleStripTopologyValue = 1;
                }
            }

            _getPrimVb = CompileStaticRefGetter<DynamicVertexBuffer>(vbF);
            _getPrimIb = CompileStaticRefGetter<DynamicIndexBuffer>(ibF);
            _getPrimMainVerts = CompileStaticRefGetter<Array>(vertsF);
            _getPrimMainIndices = CompileStaticRefGetter<short[]>(indicesF);
            _getPrimVertIdx = CompileStaticInt32FieldGetter(vertIdxF);
            _getPrimIdxIdx = CompileStaticInt32FieldGetter(idxIdxF);
            _getPrimActiveTopology = CompileStaticInt32FieldGetter(topoF);
            _setDynamicVbData = CompileSetDynamicVbData(vertexElementType);

            FieldInfo isolatedCullNoneF = typeof(CalamityPerfPatch).GetField(
                nameof(IsolatedCullNoneScreen), BindingFlags.Static | BindingFlags.NonPublic)!;
            MethodInfo uploadAndDrawM = typeof(CalamityPerfPatch).GetMethod(
                nameof(UploadAndDrawCalamityIndexed), BindingFlags.Static | BindingFlags.NonPublic)!;

            GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                "Calamity.PrimitiveRenderer.PrivateRenderRing",
                privateRender,
                il =>
                {
                    var c = new ILCursor(il);
                    bool patchedRaster = false;

                    // Replace `RasterizerState.CullNone` + `.ScissorTestEnable = true` with isolated state.
                    if (c.TryGotoNext(MoveType.Before,
                        i => i.OpCode == CecilOpCodes.Ldsfld &&
                             i.Operand is FieldReference fr &&
                             fr.Name == "CullNone" &&
                             fr.DeclaringType.Name == "RasterizerState"))
                    {
                        c.Next!.Operand = il.Import(isolatedCullNoneF);
                        patchedRaster = true;

                        // Neutralize the immediately following `GraphicsDevice.RasterizerState.ScissorTestEnable = true`
                        // by removing the callvirt set_ScissorTestEnable sequence if present within 10 instrs.
                        var sc = new ILCursor(c);
                        int startIdx = sc.Index;
                        if (sc.TryGotoNext(MoveType.Before,
                            i => i.OpCode == CecilOpCodes.Callvirt &&
                                 i.Operand is MethodReference mr &&
                                 mr.Name == "set_ScissorTestEnable") &&
                            sc.Index - startIdx <= 12)
                        {
                            // Stack before set_ScissorTestEnable has [RasterizerState, bool]; pop both instead of mutating!
                            sc.Next!.OpCode = CecilOpCodes.Pop;
                            sc.Next.Operand = null;
                            sc.Emit(CecilOpCodes.Pop);
                        }
                    }

                    // Locate [ldsfld VertexBuffer .. callvirt DrawIndexedPrimitives] and replace with ring-buffer call.
                    c.Index = 0;
                    if (!c.TryGotoNext(MoveType.Before,
                        i => i.OpCode == CecilOpCodes.Ldsfld &&
                             i.Operand is FieldReference fr &&
                             fr.Name == "VertexBuffer"))
                    {
                        return patchedRaster;
                    }

                    int startDraw = c.Index;
                    if (!c.TryGotoNext(MoveType.After,
                        i => i.OpCode == CecilOpCodes.Callvirt &&
                             i.Operand is MethodReference mr &&
                             mr.Name == "DrawIndexedPrimitives"))
                    {
                        return patchedRaster;
                    }

                    int endDraw = c.Index;
                    if (endDraw <= startDraw)
                    {
                        return patchedRaster;
                    }

                    c.Index = startDraw;
                    c.RemoveRange(endDraw - startDraw);
                    c.Emit(CecilOpCodes.Call, il.Import(uploadAndDrawM));
                    return true;
                },
                config: order);

            if (res.Hook is not null)
            {
                created.Add(res.Hook);
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfCalamity] primRing skipped: {ex.Message}");
            return false;
        }
    }

    private static void UploadAndDrawCalamityIndexed()
    {
        DynamicVertexBuffer? vb = _getPrimVb?.Invoke();
        DynamicIndexBuffer? ib = _getPrimIb?.Invoke();
        Array? verts = _getPrimMainVerts?.Invoke();
        short[]? indices = _getPrimMainIndices?.Invoke();
        if (vb is null || ib is null || verts is null || indices is null || _setDynamicVbData is null)
        {
            return;
        }

        int vertCount = _getPrimVertIdx?.Invoke() ?? 0;
        int idxCount = _getPrimIdxIdx?.Invoke() ?? 0;
        if (vertCount <= 0 || idxCount <= 0)
        {
            return;
        }

        bool isStrip = (_getPrimActiveTopology?.Invoke() ?? 0) == _triangleStripTopologyValue;
        PrimitiveType primType = isStrip ? PrimitiveType.TriangleStrip : PrimitiveType.TriangleList;
        int primCount = isStrip ? Math.Max(idxCount - 2, 0) : idxCount / 3;
        if (primCount <= 0)
        {
            return;
        }

        if (!ReferenceEquals(_lastPrimVb, vb) || vb.IsContentLost || vb.IsDisposed)
        {
            _lastPrimVb = vb;
            _primVertCursor = 0;
        }

        if (!ReferenceEquals(_lastPrimIb, ib) || ib.IsContentLost || ib.IsDisposed)
        {
            _lastPrimIb = ib;
            _primIdxCursor = 0;
        }

        int vbCap = vb.VertexCount;
        int ibCap = ib.IndexCount;
        int stride = vb.VertexDeclaration.VertexStride;

        SetDataOptions vbOpt;
        int baseVertex;
        if (_primVertCursor > 0 && _primVertCursor + vertCount <= vbCap)
        {
            baseVertex = _primVertCursor;
            vbOpt = SetDataOptions.NoOverwrite;
        }
        else
        {
            baseVertex = 0;
            vbOpt = SetDataOptions.Discard;
        }

        _setDynamicVbData(vb, baseVertex * stride, verts, 0, vertCount, stride, vbOpt);
        _primVertCursor = baseVertex + vertCount;

        SetDataOptions ibOpt;
        int startIndex;
        if (_primIdxCursor > 0 && _primIdxCursor + idxCount <= ibCap)
        {
            startIndex = _primIdxCursor;
            ibOpt = SetDataOptions.NoOverwrite;
        }
        else
        {
            startIndex = 0;
            ibOpt = SetDataOptions.Discard;
        }

        ib.SetData(startIndex * sizeof(short), indices, 0, idxCount, ibOpt);
        _primIdxCursor = startIndex + idxCount;

        GraphicsDevice gd = Main.instance.GraphicsDevice;
        gd.SetVertexBuffer(vb);
        gd.Indices = ib;
        gd.DrawIndexedPrimitives(primType, baseVertex, 0, vertCount, startIndex, primCount);
    }

    // =========================================================================
    // DynamicMethod compiled accessor builders (zero reflection per frame)
    // =========================================================================

    private static Func<RenderTarget2D?> CompileStaticLeaseTargetGetter(FieldInfo leaseField, MethodInfo targetGetter)
    {
        var dm = new DynamicMethod(
            "Cal_GetLeaseRt_" + leaseField.Name,
            typeof(RenderTarget2D),
            Type.EmptyTypes,
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        Label retNull = il.DefineLabel();
        LocalBuilder loc = il.DeclareLocal(leaseField.FieldType);

        il.Emit(EmitOpCodes.Ldsfld, leaseField);
        il.Emit(EmitOpCodes.Stloc, loc);
        if (!leaseField.FieldType.IsValueType)
        {
            il.Emit(EmitOpCodes.Ldloc, loc);
            il.Emit(EmitOpCodes.Brfalse, retNull);
            il.Emit(EmitOpCodes.Ldloc, loc);
            il.Emit(EmitOpCodes.Callvirt, targetGetter);
            il.Emit(EmitOpCodes.Ret);
        }
        else
        {
            il.Emit(EmitOpCodes.Ldloca, loc);
            il.Emit(EmitOpCodes.Call, targetGetter);
            il.Emit(EmitOpCodes.Ret);
        }

        il.MarkLabel(retNull);
        il.Emit(EmitOpCodes.Ldnull);
        il.Emit(EmitOpCodes.Ret);
        return (Func<RenderTarget2D?>)dm.CreateDelegate(typeof(Func<RenderTarget2D?>));
    }

    private static Func<object, int> CompileInstanceIntGetter(Type ownerType, MethodInfo getter)
    {
        var dm = new DynamicMethod(
            "Cal_GetInt_" + getter.Name,
            typeof(int),
            new[] { typeof(object) },
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, ownerType);
        il.Emit(EmitOpCodes.Callvirt, getter);
        il.Emit(EmitOpCodes.Ret);
        return (Func<object, int>)dm.CreateDelegate(typeof(Func<object, int>));
    }

    private static Func<object, bool> CompileInstanceBoolGetter(Type ownerType, MethodInfo getter)
    {
        var dm = new DynamicMethod(
            "Cal_GetBool_" + getter.Name,
            typeof(bool),
            new[] { typeof(object) },
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, ownerType);
        il.Emit(EmitOpCodes.Callvirt, getter);
        il.Emit(EmitOpCodes.Ret);
        return (Func<object, bool>)dm.CreateDelegate(typeof(Func<object, bool>));
    }

    private static Func<object, int> CompileInstanceIntFieldGetter(Type ownerType, FieldInfo field)
    {
        var dm = new DynamicMethod(
            "Cal_GetIntF_" + field.Name,
            typeof(int),
            new[] { typeof(object) },
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, ownerType);
        il.Emit(EmitOpCodes.Ldfld, field);
        il.Emit(EmitOpCodes.Ret);
        return (Func<object, int>)dm.CreateDelegate(typeof(Func<object, int>));
    }

    private static Action<object, SpriteBatch, int> CompileRenderPixelatedPrimitives(
        Type ifaceType, MethodInfo method, Type drawLayerType)
    {
        var dm = new DynamicMethod(
            "Cal_RenderPixelatedPrims",
            typeof(void),
            new[] { typeof(object), typeof(SpriteBatch), typeof(int) },
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, ifaceType);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Ldarg_2);
        il.Emit(EmitOpCodes.Callvirt, method);
        il.Emit(EmitOpCodes.Ret);
        return (Action<object, SpriteBatch, int>)dm.CreateDelegate(typeof(Action<object, SpriteBatch, int>));
    }

    private static Func<T?> CompileStaticRefGetter<T>(FieldInfo field) where T : class
    {
        var dm = new DynamicMethod(
            "Cal_StaticRef_" + field.Name,
            typeof(T),
            Type.EmptyTypes,
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldsfld, field);
        il.Emit(EmitOpCodes.Ret);
        return (Func<T?>)dm.CreateDelegate(typeof(Func<T?>));
    }

    private static Func<int> CompileStaticInt32FieldGetter(FieldInfo field)
    {
        var dm = new DynamicMethod(
            "Cal_StaticI32_" + field.Name,
            typeof(int),
            Type.EmptyTypes,
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldsfld, field);
        il.Emit(EmitOpCodes.Conv_I4);
        il.Emit(EmitOpCodes.Ret);
        return (Func<int>)dm.CreateDelegate(typeof(Func<int>));
    }

    private static Action<object> CompileStaticObjectAction(MethodInfo method, Type paramType)
    {
        var dm = new DynamicMethod(
            "Cal_StaticAct_" + method.Name,
            typeof(void),
            new[] { typeof(object) },
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, paramType);
        il.Emit(EmitOpCodes.Call, method);
        il.Emit(EmitOpCodes.Ret);
        return (Action<object>)dm.CreateDelegate(typeof(Action<object>));
    }

    private static Action<object> CompileInstanceVoidAction(Type ownerType, MethodInfo method)
    {
        var dm = new DynamicMethod(
            "Cal_InstVoid_" + method.Name,
            typeof(void),
            new[] { typeof(object) },
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, ownerType);
        il.Emit(EmitOpCodes.Callvirt, method);
        il.Emit(EmitOpCodes.Ret);
        return (Action<object>)dm.CreateDelegate(typeof(Action<object>));
    }

    private static Action<object, TArg> CompileInstanceObjectArgAction<TArg>(
        Type ownerType, MethodInfo method, Type argType)
    {
        var dm = new DynamicMethod(
            "Cal_InstArg_" + method.Name,
            typeof(void),
            new[] { typeof(object), typeof(TArg) },
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, ownerType);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Callvirt, method);
        il.Emit(EmitOpCodes.Ret);
        return (Action<object, TArg>)dm.CreateDelegate(typeof(Action<object, TArg>));
    }

    private static Action<object, Effect> CompileInstanceObjectArgAction(
        Type ownerType, MethodInfo method, Type argType) =>
        CompileInstanceObjectArgAction<Effect>(ownerType, method, argType);

    private static Func<object, T?> CompileInstanceRefFieldGetter<T>(Type ownerType, FieldInfo field) where T : class
    {
        var dm = new DynamicMethod(
            "Cal_InstField_" + field.Name,
            typeof(T),
            new[] { typeof(object) },
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, ownerType);
        il.Emit(EmitOpCodes.Ldfld, field);
        il.Emit(EmitOpCodes.Ret);
        return (Func<object, T?>)dm.CreateDelegate(typeof(Func<object, T?>));
    }

    private static Func<object, T?> CompileInstanceRefGetter<T>(Type ownerType, MethodInfo getter) where T : class
    {
        var dm = new DynamicMethod(
            "Cal_InstRef_" + getter.Name,
            typeof(T),
            new[] { typeof(object) },
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, ownerType);
        il.Emit(EmitOpCodes.Callvirt, getter);
        il.Emit(EmitOpCodes.Ret);
        return (Func<object, T?>)dm.CreateDelegate(typeof(Func<object, T?>));
    }

    private static Action<Action<Matrix>, int, BlendState?> CompileAddPixelatedDrawer(
        MethodInfo method, Type drawLayerType)
    {
        var dm = new DynamicMethod(
            "Cal_AddPixelatedDrawer",
            typeof(void),
            new[] { typeof(Action<Matrix>), typeof(int), typeof(BlendState) },
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Ldarg_2);
        il.Emit(EmitOpCodes.Call, method);
        il.Emit(EmitOpCodes.Ret);
        return (Action<Action<Matrix>, int, BlendState?>)dm.CreateDelegate(typeof(Action<Action<Matrix>, int, BlendState?>));
    }

    private static Action<object, bool, int> CompileSpawnParticle(
        MethodInfo spawnMethod, Type particleType, Type drawLayerType)
    {
        Type nullableLayer = typeof(Nullable<>).MakeGenericType(drawLayerType);
        ConstructorInfo nullableCtor = nullableLayer.GetConstructor(new[] { drawLayerType })!;

        var dm = new DynamicMethod(
            "Cal_SpawnParticle",
            typeof(void),
            new[] { typeof(object), typeof(bool), typeof(int) },
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, particleType);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Ldarg_2);
        il.Emit(EmitOpCodes.Newobj, nullableCtor);
        il.Emit(EmitOpCodes.Call, spawnMethod);
        il.Emit(EmitOpCodes.Ret);
        return (Action<object, bool, int>)dm.CreateDelegate(typeof(Action<object, bool, int>));
    }

    private static DynamicMethod? CompileStepAndCheckParticleDeadMethod(Type particleType)
    {
        FieldInfo? posF = particleType.GetField("Position", AnyFlags);
        FieldInfo? velF = particleType.GetField("Velocity", AnyFlags);
        FieldInfo? timeF = particleType.GetField("Time", AnyFlags);
        FieldInfo? lifeF = particleType.GetField("Lifetime", AnyFlags);
        PropertyInfo? setLifeP = particleType.GetProperty("SetLifetime", AnyFlags);
        MethodInfo? updateM = particleType.GetMethod("Update", AnyFlags, null, Type.EmptyTypes, null);
        MethodInfo? vecAdd = typeof(Vector2).GetMethod("op_Addition", new[] { typeof(Vector2), typeof(Vector2) });
        if (posF is null || velF is null || timeF is null || lifeF is null ||
            setLifeP?.GetGetMethod(true) is null || updateM is null || vecAdd is null)
        {
            return null;
        }

        var dm = new DynamicMethod(
            "Cal_StepAndCheckParticleDead",
            typeof(bool),
            new[] { typeof(object) },
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        LocalBuilder p = il.DeclareLocal(particleType);
        Label notDead = il.DefineLabel();

        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, particleType);
        il.Emit(EmitOpCodes.Stloc, p);

        // p.Position = p.Position + p.Velocity;
        il.Emit(EmitOpCodes.Ldloc, p);
        il.Emit(EmitOpCodes.Ldloc, p);
        il.Emit(EmitOpCodes.Ldfld, posF);
        il.Emit(EmitOpCodes.Ldloc, p);
        il.Emit(EmitOpCodes.Ldfld, velF);
        il.Emit(EmitOpCodes.Call, vecAdd);
        il.Emit(EmitOpCodes.Stfld, posF);

        // p.Time++;
        il.Emit(EmitOpCodes.Ldloc, p);
        il.Emit(EmitOpCodes.Ldloc, p);
        il.Emit(EmitOpCodes.Ldfld, timeF);
        il.Emit(EmitOpCodes.Ldc_I4_1);
        il.Emit(EmitOpCodes.Add);
        il.Emit(EmitOpCodes.Stfld, timeF);

        // p.Update();
        il.Emit(EmitOpCodes.Ldloc, p);
        il.Emit(EmitOpCodes.Callvirt, updateM);

        // return p.Time >= p.Lifetime && p.SetLifetime;
        il.Emit(EmitOpCodes.Ldloc, p);
        il.Emit(EmitOpCodes.Ldfld, timeF);
        il.Emit(EmitOpCodes.Ldloc, p);
        il.Emit(EmitOpCodes.Ldfld, lifeF);
        il.Emit(EmitOpCodes.Blt_S, notDead);

        il.Emit(EmitOpCodes.Ldloc, p);
        il.Emit(EmitOpCodes.Callvirt, setLifeP.GetGetMethod(true)!);
        il.Emit(EmitOpCodes.Ret);

        il.MarkLabel(notDead);
        il.Emit(EmitOpCodes.Ldc_I4_0);
        il.Emit(EmitOpCodes.Ret);
        return dm;
    }

    private static SetDynamicVbDataDelegate CompileSetDynamicVbData(Type vertexType)
    {
        MethodInfo? genericSetData = null;
        foreach (MethodInfo m in typeof(DynamicVertexBuffer).GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (m.Name != nameof(DynamicVertexBuffer.SetData) || !m.IsGenericMethodDefinition)
            {
                continue;
            }

            ParameterInfo[] ps = m.GetParameters();
            if (ps.Length == 6 &&
                ps[0].ParameterType == typeof(int) &&
                ps[2].ParameterType == typeof(int) &&
                ps[3].ParameterType == typeof(int) &&
                ps[4].ParameterType == typeof(int) &&
                ps[5].ParameterType == typeof(SetDataOptions))
            {
                genericSetData = m;
                break;
            }
        }

        if (genericSetData is null)
        {
            throw new MissingMethodException(nameof(DynamicVertexBuffer), nameof(DynamicVertexBuffer.SetData));
        }

        MethodInfo closedSetData = genericSetData.MakeGenericMethod(vertexType);
        var dm = new DynamicMethod(
            "Cal_SetDynamicVbData",
            typeof(void),
            new[] { typeof(DynamicVertexBuffer), typeof(int), typeof(Array), typeof(int), typeof(int), typeof(int), typeof(SetDataOptions) },
            typeof(CalamityPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Ldarg_2);
        il.Emit(EmitOpCodes.Castclass, vertexType.MakeArrayType());
        il.Emit(EmitOpCodes.Ldarg_3);
        il.Emit(EmitOpCodes.Ldarg_S, (byte)4);
        il.Emit(EmitOpCodes.Ldarg_S, (byte)5);
        il.Emit(EmitOpCodes.Ldarg_S, (byte)6);
        il.Emit(EmitOpCodes.Callvirt, closedSetData);
        il.Emit(EmitOpCodes.Ret);
        return (SetDynamicVbDataDelegate)dm.CreateDelegate(typeof(SetDynamicVbDataDelegate));
    }

    private static Action<object>? GetOrCompileQueueClear(Type collectionType)
    {
        if (ReferenceEquals(_cachedQueueClearType, collectionType))
        {
            return _cachedQueueClear;
        }

        if (!QueueClearCache.TryGetValue(collectionType, out Action<object>? compiled))
        {
            MethodInfo? clearM = collectionType.GetMethod("Clear", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
            if (clearM is not null)
            {
                var dm = new DynamicMethod(
                    $"CalamityQueueClear_{collectionType.Name}",
                    typeof(void),
                    new[] { typeof(object) },
                    typeof(CalamityPerfPatch).Module,
                    skipVisibility: true);
                ILGenerator il = dm.GetILGenerator();
                il.Emit(EmitOpCodes.Ldarg_0);
                il.Emit(EmitOpCodes.Castclass, collectionType);
                il.Emit(EmitOpCodes.Callvirt, clearM);
                il.Emit(EmitOpCodes.Ret);
                compiled = (Action<object>)dm.CreateDelegate(typeof(Action<object>));
            }

            QueueClearCache[collectionType] = compiled;
        }

        _cachedQueueClearType = collectionType;
        _cachedQueueClear = compiled;
        return compiled;
    }

    private static void ResetState()
    {
        Array.Clear(PixelLayerHasContent);
        Array.Clear(PixelTargetGetters);
        for (int i = 0; i < PixelLayerCount; i++)
        {
            PixelLayerLists[i].Clear();
        }

        _pixelRendererInterface = null;
        _getPixelLayerMask = null;
        _renderPixelatedPrimitives = null;
        _setPixelCurrentlyRendering = null;
        _pixelationHookActive = false;

        _getActiveParticles = null;
        _getParticlesToKill = null;
        _getSpawnNextFrame = null;
        _getSpawnNextFramePixelated = null;
        _getParticlesToDraw = null;
        _getParticlesToDrawPixelated = null;
        _getParticlesToDrawCustomShader = null;
        _spawnParticle = null;
        _drawParticleInstance = null;
        _prepareCustomShader = null;
        _getParticleDrawLayer = null;
        _stepAndCheckParticleDead = null;
        _cachedQueueClearType = null;
        _cachedQueueClear = null;
        QueueClearCache.Clear();
        _addPixelatedDrawer = null;
        DeadParticlesSet.Clear();
        KillParticlesSet.Clear();
        DeadCollectionCleanupScratch.Clear();
        DrawBlendScratch.Clear();
        _drawBlendScratchInUse = false;
        DrawShaderScratch.Clear();
        _drawShaderScratchInUse = false;

        _metaballsList = null;
        _getMetaballAnythingToDraw = null;
        _getMetaballDrawLayer = null;
        _getMetaballIgnoreFps = null;
        _metaballUpdate = null;

        _getPrimVb = null;
        _getPrimIb = null;
        _getPrimMainVerts = null;
        _getPrimMainIndices = null;
        _getPrimVertIdx = null;
        _getPrimIdxIdx = null;
        _getPrimActiveTopology = null;
        _triangleStripTopologyValue = 1;
        _setDynamicVbData = null;
        _lastPrimVb = null;
        _lastPrimIb = null;
        _primVertCursor = 0;
        _primIdxCursor = 0;
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose()
        {
            ResetState();
            RestoreVanillaRasterizerSingletons();
        }
    }
}
