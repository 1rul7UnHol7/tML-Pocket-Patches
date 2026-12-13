using System;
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
using Terraria.DataStructures;
using Terraria.GameContent.Drawing;
using Terraria.Graphics;
using Terraria.ID;
using Terraria.ModLoader;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;
using EmitOpCodes = System.Reflection.Emit.OpCodes;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Eliminates per-draw allocations, redundant dynamic-buffer stalls, and empty draw passes in
/// tile/wall/scene hot paths: avoids <see cref="GraphicsDevice.GetVertexBuffers"/> array allocation
/// inside <see cref="TileBatch"/> flush loops, upgrades <see cref="TileBatch"/> sorted buffer uploads
/// to <see cref="SetDataOptions.Discard"/>, skips empty <c>SpriteSortMode.Immediate</c> / deferred
/// passes in <see cref="TileDrawing"/>, guards <see cref="SceneMetrics"/> music-box dictionary probes,
/// and bypasses unhooked tile/wall loader callbacks (all IL edits guarded by
/// <see cref="IlConflictGuard"/>).
/// </summary>
public static class TileDrawBatchPatch
{
    private const BindingFlags AnyFlags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private delegate void TileDrawingNoArgOrig(TileDrawing self);
    private delegate void TileDrawingNoArgHook(TileDrawingNoArgOrig orig, TileDrawing self);

    private delegate void TileDrawingDrawCustomOrig(TileDrawing self, bool solidLayer);
    private delegate void TileDrawingDrawCustomHook(TileDrawingDrawCustomOrig orig, TileDrawing self, bool solidLayer);

    private static Func<TileBatch, GraphicsDevice>? _getTileBatchGraphicsDevice;
    private static Func<GraphicsDevice, VertexBufferBinding[]?>? _getDeviceVertexBufferBindings;
    private static Func<GraphicsDevice, int>? _getDeviceVertexBufferCount;

    private static Func<TileDrawing, Dictionary<Point, int>>? _getHatRackPositions;
    private static Func<TileDrawing, Dictionary<Point, int>>? _getDisplayDollPositions;
    private static Func<TileDrawing, int[]>? _getSpecialsCount;

    private static bool[] _tilePreDrawMask = Array.Empty<bool>();
    private static bool[] _tilePostDrawMask = Array.Empty<bool>();
    private static bool[] _tileDrawEffectsMask = Array.Empty<bool>();
    private static bool[] _tileModifyLightMask = Array.Empty<bool>();
    private static bool[] _tileNearbyEffectsMask = Array.Empty<bool>();
    private static bool[] _wallPreDrawMask = Array.Empty<bool>();
    private static bool[] _wallPostDrawMask = Array.Empty<bool>();
    private static bool[] _wallModifyLightMask = Array.Empty<bool>();
    private static bool[] _modMusicBoxMask = Array.Empty<bool>();
    private static bool _hasModMusicBoxes;
    private static bool _hasGlobalTilePreDraw;
    private static bool _hasGlobalTilePostDraw;
    private static bool _hasGlobalTileDrawEffects;
    private static bool _hasGlobalWallPreDraw;
    private static bool _hasGlobalWallPostDraw;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var created = new List<IDisposable>();
        if (!config.TileBatching)
        {
            ResetState();
            return created;
        }

        ResetState();

        try
        {
            var hookOrder = new DetourConfig("app.com.tmlpocket.perf.tilebatch", priority: 900);
            int vbHooks = 0;
            int discardHooks = 0;
            int tileDrawingHooks = 0;

            if (TryEnsureTileBatchAccessors())
            {
                GuardedHookResult drawBatchResult = IlConflictGuard.TryInstallILHook(
                    "TileBatch.DrawBatchVertexBuffer",
                    PerfPatchManager.Method(typeof(TileBatch), "DrawBatch"),
                    TryApplyZeroAllocVertexBufferLookup,
                    config: hookOrder);
                if (drawBatchResult.Hook is not null)
                {
                    created.Add(drawBatchResult.Hook);
                    vbHooks++;
                }

                GuardedHookResult sortedDrawBatchResult = IlConflictGuard.TryInstallILHook(
                    "TileBatch.SortedDrawBatchVertexBuffer",
                    PerfPatchManager.Method(typeof(TileBatch), "SortedDrawBatch"),
                    TryApplyZeroAllocVertexBufferLookup,
                    config: hookOrder);
                if (sortedDrawBatchResult.Hook is not null)
                {
                    created.Add(sortedDrawBatchResult.Hook);
                    vbHooks++;
                }
            }

            GuardedHookResult sortedVbDiscardResult = IlConflictGuard.TryInstallILHook(
                "TileBatch.SortedDrawBatchDiscard",
                PerfPatchManager.Method(typeof(TileBatch), "SortedDrawBatch"),
                TryApplySortedVertexBufferDiscard,
                config: hookOrder);
            if (sortedVbDiscardResult.Hook is not null)
            {
                created.Add(sortedVbDiscardResult.Hook);
                discardHooks++;
            }

            GuardedHookResult sortedIbDiscardResult = IlConflictGuard.TryInstallILHook(
                "TileBatch.SortAndApplyIndexDataDiscard",
                typeof(TileBatch).GetMethod("SortAndApplyIndexData", AnyFlags),
                TryApplySortedIndexBufferDiscard,
                config: hookOrder);
            if (sortedIbDiscardResult.Hook is not null)
            {
                created.Add(sortedIbDiscardResult.Hook);
                discardHooks++;
            }

            if (TryEnsureTileDrawingAccessors())
            {
                MethodInfo hatRacksMethod = PerfPatchManager.Method(typeof(TileDrawing), "DrawEntities_HatRacks");
                GuardedHookResult hatRackResult = IlConflictGuard.TryInstallILHook(
                    "TileDrawing.SkipEmptyHatRacks",
                    hatRacksMethod,
                    TryApplySkipEmptyHatRacks,
                    fallback: () => new Hook(hatRacksMethod, (TileDrawingNoArgHook)OnDrawEntitiesHatRacksFallback, hookOrder),
                    config: hookOrder);
                if (hatRackResult.Hook is not null)
                {
                    created.Add(hatRackResult.Hook);
                    tileDrawingHooks++;
                }

                MethodInfo displayDollsMethod = PerfPatchManager.Method(typeof(TileDrawing), "DrawEntities_DisplayDolls");
                GuardedHookResult displayDollResult = IlConflictGuard.TryInstallILHook(
                    "TileDrawing.SkipEmptyDisplayDolls",
                    displayDollsMethod,
                    TryApplySkipEmptyDisplayDolls,
                    fallback: () => new Hook(displayDollsMethod, (TileDrawingNoArgHook)OnDrawEntitiesDisplayDollsFallback, hookOrder),
                    config: hookOrder);
                if (displayDollResult.Hook is not null)
                {
                    created.Add(displayDollResult.Hook);
                    tileDrawingHooks++;
                }

                MethodInfo drawCustomMethod = PerfPatchManager.Method(typeof(TileDrawing), "DrawCustom", typeof(bool));
                GuardedHookResult drawCustomResult = IlConflictGuard.TryInstallILHook(
                    "TileDrawing.SkipEmptyDrawCustom",
                    drawCustomMethod,
                    TryApplySkipEmptyDrawCustom,
                    fallback: () => new Hook(drawCustomMethod, (TileDrawingDrawCustomHook)OnDrawCustomFallback, hookOrder),
                    config: hookOrder);
                if (drawCustomResult.Hook is not null)
                {
                    created.Add(drawCustomResult.Hook);
                    tileDrawingHooks++;
                }
            }

            int loaderMasks = InstallLoaderDrawHookBitmasks(created, hookOrder);
            bool musicMaskActive = TryInstallSceneMetricsMusicGuard(created, hookOrder);

            created.Insert(0, new StateResetDisposable());
            Console.WriteLine(
                $"[MobilePerfTileBatch] Active: zeroAllocVb={vbHooks}/2, sortedDiscard={discardHooks}/2, " +
                $"emptyPassGuards={tileDrawingHooks}/3, loaderBitmasks={loaderMasks}/8, " +
                $"musicBoxGuard={(musicMaskActive ? "on" : "off")}.");
            return created;
        }
        catch
        {
            for (int i = created.Count - 1; i >= 0; i--)
            {
                created[i].Dispose();
            }

            ResetState();
            throw;
        }
    }

    internal static VertexBuffer GetBoundVertexBuffer(TileBatch self)
    {
        // Read slot 0 from GraphicsDevice directly so a mid-batch SpriteBatch/mod VB switch
        // is never overridden with tileBatch._spriteBatch.vertexBuffer.
        GraphicsDevice device = _getTileBatchGraphicsDevice!(self);
        if (_getDeviceVertexBufferBindings is not null && _getDeviceVertexBufferCount is not null)
        {
            VertexBufferBinding[]? bindings = _getDeviceVertexBufferBindings(device);
            if (bindings is not null && _getDeviceVertexBufferCount(device) > 0 && bindings.Length > 0)
            {
                return bindings[0].VertexBuffer;
            }
        }

        return device.GetVertexBuffers()[0].VertexBuffer;
    }

    internal static bool HasHatRacks(TileDrawing self)
    {
        Dictionary<Point, int>? map = _getHatRackPositions?.Invoke(self);
        return map is null || map.Count > 0;
    }

    internal static bool HasDisplayDolls(TileDrawing self)
    {
        Dictionary<Point, int>? map = _getDisplayDollPositions?.Invoke(self);
        return map is null || map.Count > 0;
    }

    internal static bool HasCustomSpecialDraws(TileDrawing self, bool solidLayer)
    {
        int[]? counts = _getSpecialsCount?.Invoke(self);
        int index = solidLayer ? 14 : 13;
        return counts is null || (uint)index >= (uint)counts.Length || counts[index] > 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasTilePreDraw(int type)
    {
        bool[] mask = _tilePreDrawMask;
        return (uint)type >= (uint)mask.Length || mask[type];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasTilePostDraw(int type)
    {
        bool[] mask = _tilePostDrawMask;
        return (uint)type >= (uint)mask.Length || mask[type];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasTileDrawEffects(int type)
    {
        bool[] mask = _tileDrawEffectsMask;
        return (uint)type >= (uint)mask.Length || mask[type];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasWallPreDraw(int type)
    {
        bool[] mask = _wallPreDrawMask;
        return (uint)type >= (uint)mask.Length || mask[type];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasWallPostDraw(int type)
    {
        bool[] mask = _wallPostDrawMask;
        return (uint)type >= (uint)mask.Length || mask[type];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool MayHaveWallPreDraw(int type) => _hasGlobalWallPreDraw || HasWallPreDraw(type);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool MayHaveWallPostDraw(int type) => _hasGlobalWallPostDraw || HasWallPostDraw(type);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool MayHaveTileDrawHooks(int type) =>
        _hasGlobalTilePreDraw || _hasGlobalTilePostDraw || _hasGlobalTileDrawEffects ||
        HasTilePreDraw(type) || HasTilePostDraw(type) || HasTileDrawEffects(type);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasTileModifyLight(int type)
    {
        bool[] mask = _tileModifyLightMask;
        return (uint)type >= (uint)mask.Length || mask[type];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasWallModifyLight(int type)
    {
        bool[] mask = _wallModifyLightMask;
        return (uint)type >= (uint)mask.Length || mask[type];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasTileNearbyEffects(int type)
    {
        bool[] mask = _tileNearbyEffectsMask;
        return (uint)type >= (uint)mask.Length || mask[type];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsPotentialModMusicBox(Tile tile)
    {
        if (!_hasModMusicBoxes || tile.TileFrameX != 36)
        {
            return false;
        }

        bool[] mask = _modMusicBoxMask;
        ushort type = tile.TileType;
        return (uint)type < (uint)mask.Length && mask[type];
    }

    internal static void SetVertexDataDiscard(
        VertexBuffer buffer,
        VertexPositionColorTexture[] data,
        int startIndex,
        int elementCount)
    {
        if (buffer is DynamicVertexBuffer dynamicBuffer)
        {
            dynamicBuffer.SetData(data, startIndex, elementCount, SetDataOptions.Discard);
        }
        else
        {
            buffer.SetData(data, startIndex, elementCount);
        }
    }

    internal static void SetVertexDataDiscard4Arg(
        VertexBuffer buffer,
        VertexPositionColorTexture[] data,
        int startIndex,
        int elementCount,
        SetDataOptions options)
    {
        if (buffer is DynamicVertexBuffer dynamicBuffer)
        {
            dynamicBuffer.SetData(
                data,
                startIndex,
                elementCount,
                options == SetDataOptions.None ? SetDataOptions.Discard : options);
        }
        else
        {
            buffer.SetData(data, startIndex, elementCount, options);
        }
    }

    internal static void SetIndexDataDiscard(
        IndexBuffer buffer,
        short[] data,
        int startIndex,
        int elementCount)
    {
        if (buffer is DynamicIndexBuffer dynamicBuffer)
        {
            dynamicBuffer.SetData(data, startIndex, elementCount, SetDataOptions.Discard);
        }
        else
        {
            buffer.SetData(data, startIndex, elementCount);
        }
    }

    private static int InstallLoaderDrawHookBitmasks(List<IDisposable> created, DetourConfig order)
    {
        int installed = 0;

        if (TryInstallTileLoaderBitmask(
                created,
                order,
                "TileLoader.PreDrawBitmask",
                nameof(TileLoader.PreDraw),
                new[] { typeof(int), typeof(int), typeof(int), typeof(SpriteBatch) },
                "HookPreDraw",
                nameof(ModTile.PreDraw),
                new[] { typeof(int), typeof(int), typeof(SpriteBatch) },
                nameof(HasTilePreDraw),
                returnsTrueOnSkip: true,
                ref _tilePreDrawMask,
                out _hasGlobalTilePreDraw))
        {
            installed++;
        }

        if (TryInstallTileLoaderBitmask(
                created,
                order,
                "TileLoader.PostDrawBitmask",
                nameof(TileLoader.PostDraw),
                new[] { typeof(int), typeof(int), typeof(int), typeof(SpriteBatch) },
                "HookPostDraw",
                nameof(ModTile.PostDraw),
                new[] { typeof(int), typeof(int), typeof(SpriteBatch) },
                nameof(HasTilePostDraw),
                returnsTrueOnSkip: false,
                ref _tilePostDrawMask,
                out _hasGlobalTilePostDraw))
        {
            installed++;
        }

        if (TryInstallTileLoaderBitmask(
                created,
                order,
                "TileLoader.DrawEffectsBitmask",
                nameof(TileLoader.DrawEffects),
                new[] { typeof(int), typeof(int), typeof(int), typeof(SpriteBatch), typeof(TileDrawInfo).MakeByRefType() },
                "HookDrawEffects",
                nameof(ModTile.DrawEffects),
                new[] { typeof(int), typeof(int), typeof(SpriteBatch), typeof(TileDrawInfo).MakeByRefType() },
                nameof(HasTileDrawEffects),
                returnsTrueOnSkip: false,
                ref _tileDrawEffectsMask,
                out _hasGlobalTileDrawEffects))
        {
            installed++;
        }

        if (TryInstallWallLoaderBitmask(
                created,
                order,
                "WallLoader.PreDrawBitmask",
                nameof(WallLoader.PreDraw),
                new[] { typeof(int), typeof(int), typeof(int), typeof(SpriteBatch) },
                "HookPreDraw",
                nameof(ModWall.PreDraw),
                new[] { typeof(int), typeof(int), typeof(SpriteBatch) },
                nameof(HasWallPreDraw),
                returnsTrueOnSkip: true,
                ref _wallPreDrawMask,
                out _hasGlobalWallPreDraw))
        {
            installed++;
        }

        if (TryInstallWallLoaderBitmask(
                created,
                order,
                "WallLoader.PostDrawBitmask",
                nameof(WallLoader.PostDraw),
                new[] { typeof(int), typeof(int), typeof(int), typeof(SpriteBatch) },
                "HookPostDraw",
                nameof(ModWall.PostDraw),
                new[] { typeof(int), typeof(int), typeof(SpriteBatch) },
                nameof(HasWallPostDraw),
                returnsTrueOnSkip: false,
                ref _wallPostDrawMask,
                out _hasGlobalWallPostDraw))
        {
            installed++;
        }

        if (TryInstallTileLoaderBitmask(
                created,
                order,
                "TileLoader.ModifyLightBitmask",
                nameof(TileLoader.ModifyLight),
                new[] { typeof(int), typeof(int), typeof(int), typeof(float).MakeByRefType(), typeof(float).MakeByRefType(), typeof(float).MakeByRefType() },
                "HookModifyLight",
                nameof(ModBlockType.ModifyLight),
                new[] { typeof(int), typeof(int), typeof(float).MakeByRefType(), typeof(float).MakeByRefType(), typeof(float).MakeByRefType() },
                nameof(HasTileModifyLight),
                returnsTrueOnSkip: false,
                ref _tileModifyLightMask,
                out _,
                guardBeforeGetEntryOnGlobals: true))
        {
            installed++;
        }

        if (TryInstallWallLoaderBitmask(
                created,
                order,
                "WallLoader.ModifyLightBitmask",
                nameof(WallLoader.ModifyLight),
                new[] { typeof(int), typeof(int), typeof(int), typeof(float).MakeByRefType(), typeof(float).MakeByRefType(), typeof(float).MakeByRefType() },
                "HookModifyLight",
                nameof(ModBlockType.ModifyLight),
                new[] { typeof(int), typeof(int), typeof(float).MakeByRefType(), typeof(float).MakeByRefType(), typeof(float).MakeByRefType() },
                nameof(HasWallModifyLight),
                returnsTrueOnSkip: false,
                ref _wallModifyLightMask,
                out _))
        {
            installed++;
        }

        if (TryInstallTileLoaderBitmask(
                created,
                order,
                "TileLoader.NearbyEffectsBitmask",
                nameof(TileLoader.NearbyEffects),
                new[] { typeof(int), typeof(int), typeof(int), typeof(bool) },
                "HookNearbyEffects",
                nameof(ModTile.NearbyEffects),
                new[] { typeof(int), typeof(int), typeof(bool) },
                nameof(HasTileNearbyEffects),
                returnsTrueOnSkip: false,
                ref _tileNearbyEffectsMask,
                out _))
        {
            installed++;
        }

        return installed;
    }

    private static bool TryInstallSceneMetricsMusicGuard(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            FieldInfo? musicField = typeof(MusicLoader).GetField("tileToMusic", AnyFlags);
            if (musicField?.GetValue(null) is not Dictionary<int, Dictionary<int, int>> tileToMusic)
            {
                return false;
            }

            int maxTileType = Math.Max(TileLoader.TileCount, TileID.Count);
            bool hasEntries = false;
            foreach (int tileType in tileToMusic.Keys)
            {
                if (tileType >= 0)
                {
                    hasEntries = true;
                    if (tileType + 1 > maxTileType)
                    {
                        maxTileType = tileType + 1;
                    }
                }
            }

            bool[] mask = hasEntries ? new bool[maxTileType] : Array.Empty<bool>();
            if (hasEntries)
            {
                foreach (int tileType in tileToMusic.Keys)
                {
                    if ((uint)tileType < (uint)mask.Length)
                    {
                        mask[tileType] = true;
                    }
                }
            }

            _modMusicBoxMask = mask;
            _hasModMusicBoxes = hasEntries;

            MethodInfo? scanMethod = typeof(SceneMetrics).GetMethod(
                nameof(SceneMetrics.ScanAndExportToMain),
                AnyFlags,
                null,
                new[] { typeof(SceneMetricsScanSettings) },
                null);
            GuardedHookResult result = IlConflictGuard.TryInstallILHook(
                "SceneMetrics.ModMusicBoxGuard",
                scanMethod,
                TryApplySceneMetricsMusicGuard,
                config: order);
            if (result.Hook is null)
            {
                _modMusicBoxMask = Array.Empty<bool>();
                _hasModMusicBoxes = false;
                return false;
            }

            created.Add(result.Hook);
            return true;
        }
        catch (Exception ex)
        {
            _modMusicBoxMask = Array.Empty<bool>();
            _hasModMusicBoxes = false;
            Console.WriteLine($"[MobilePerfTileBatch] Skipped SceneMetrics.ModMusicBoxGuard ({ex.Message}).");
            return false;
        }
    }

    private static bool TryInstallTileLoaderBitmask(
        List<IDisposable> created,
        DetourConfig order,
        string patchName,
        string loaderMethodName,
        Type[] loaderArgs,
        string globalHookFieldName,
        string modTileMethodName,
        Type[] modTileArgs,
        string predicateName,
        bool returnsTrueOnSkip,
        ref bool[] maskField,
        out bool hasGlobalHooksOut,
        bool guardBeforeGetEntryOnGlobals = false)
    {
        hasGlobalHooksOut = true;
        try
        {
            FieldInfo? hookField = typeof(TileLoader).GetField(globalHookFieldName, BindingFlags.Static | BindingFlags.NonPublic);
            if (hookField?.GetValue(null) is not Delegate[] globalHooks)
            {
                return false;
            }

            bool hasGlobalHooks = globalHooks.Length > 0;
            hasGlobalHooksOut = hasGlobalHooks;

            int tileCount = TileLoader.TileCount;
            if (tileCount <= 0)
            {
                return false;
            }

            var mask = new bool[tileCount];
            for (int t = TileID.Count; t < tileCount; t++)
            {
                ModTile? modTile = TileLoader.GetTile(t);
                if (modTile is null)
                {
                    continue;
                }

                MethodInfo? impl = modTile.GetType().GetMethod(modTileMethodName, AnyFlags, null, modTileArgs, null);
                // PreDraw/PostDraw are declared on ModBlockType, so compare against GetBaseDefinition().
                if (impl is not null && impl.DeclaringType != impl.GetBaseDefinition().DeclaringType)
                {
                    mask[t] = true;
                }
            }

            MethodInfo? target = typeof(TileLoader).GetMethod(loaderMethodName, AnyFlags, null, loaderArgs, null);
            MethodInfo predicate = PerfPatchManager.Method(typeof(TileDrawBatchPatch), predicateName, typeof(int));

            maskField = mask;
            GuardedHookResult result = IlConflictGuard.TryInstallILHook(
                patchName,
                target,
                il => hasGlobalHooks
                    ? TryEmitTypeMaskGuardWithGlobals(il, predicate, returnsTrueOnSkip, typeof(TileLoader), nameof(TileLoader.GetTile), globalHookFieldName, guardBeforeGetEntryOnGlobals)
                    : TryEmitTypeMaskGuardAtEntry(il, predicate, returnsTrueOnSkip),
                config: order);
            if (result.Hook is null)
            {
                maskField = Array.Empty<bool>();
                return false;
            }

            created.Add(result.Hook);
            return true;
        }
        catch (Exception ex)
        {
            maskField = Array.Empty<bool>();
            Console.WriteLine($"[MobilePerfTileBatch] Skipped {patchName} ({ex.Message}).");
            return false;
        }
    }

    private static bool TryInstallWallLoaderBitmask(
        List<IDisposable> created,
        DetourConfig order,
        string patchName,
        string loaderMethodName,
        Type[] loaderArgs,
        string globalHookFieldName,
        string modWallMethodName,
        Type[] modWallArgs,
        string predicateName,
        bool returnsTrueOnSkip,
        ref bool[] maskField,
        out bool hasGlobalHooksOut)
    {
        hasGlobalHooksOut = true;
        try
        {
            FieldInfo? hookField = typeof(WallLoader).GetField(globalHookFieldName, BindingFlags.Static | BindingFlags.NonPublic);
            if (hookField?.GetValue(null) is not Delegate[] globalHooks)
            {
                return false;
            }

            bool hasGlobalHooks = globalHooks.Length > 0;
            hasGlobalHooksOut = hasGlobalHooks;

            int wallCount = WallLoader.WallCount;
            if (wallCount <= 0)
            {
                return false;
            }

            var mask = new bool[wallCount];
            for (int w = WallID.Count; w < wallCount; w++)
            {
                ModWall? modWall = WallLoader.GetWall(w);
                if (modWall is null)
                {
                    continue;
                }

                MethodInfo? impl = modWall.GetType().GetMethod(modWallMethodName, AnyFlags, null, modWallArgs, null);
                if (impl is not null && impl.DeclaringType != impl.GetBaseDefinition().DeclaringType)
                {
                    mask[w] = true;
                }
            }

            MethodInfo? target = typeof(WallLoader).GetMethod(
                loaderMethodName,
                AnyFlags,
                null,
                loaderArgs,
                null);
            MethodInfo predicate = PerfPatchManager.Method(typeof(TileDrawBatchPatch), predicateName, typeof(int));

            maskField = mask;
            GuardedHookResult result = IlConflictGuard.TryInstallILHook(
                patchName,
                target,
                il => hasGlobalHooks
                    ? TryEmitTypeMaskGuardWithGlobals(il, predicate, returnsTrueOnSkip, typeof(WallLoader), nameof(WallLoader.GetWall), globalHookFieldName)
                    : TryEmitTypeMaskGuardAtEntry(il, predicate, returnsTrueOnSkip),
                config: order);
            if (result.Hook is null)
            {
                maskField = Array.Empty<bool>();
                return false;
            }

            created.Add(result.Hook);
            return true;
        }
        catch (Exception ex)
        {
            maskField = Array.Empty<bool>();
            Console.WriteLine($"[MobilePerfTileBatch] Skipped {patchName} ({ex.Message}).");
            return false;
        }
    }

    private static bool TryEmitTypeMaskGuardAtEntry(ILContext il, MethodInfo predicate, bool returnsTrueOnSkip)
    {
        if (il.Instrs.Count == 0)
        {
            return false;
        }

        var cursor = new ILCursor(il);
        ILLabel continueLabel = cursor.DefineLabel();
        cursor.Index = 0;
        cursor.MoveAfterLabels();
        // Arg 2 is `int type` on TileLoader.{PreDraw,PostDraw,DrawEffects} and WallLoader.{PreDraw,PostDraw}.
        cursor.Emit(CecilOpCodes.Ldarg_2);
        cursor.Emit(CecilOpCodes.Call, il.Import(predicate));
        cursor.Emit(CecilOpCodes.Brtrue_S, continueLabel);
        if (returnsTrueOnSkip)
        {
            cursor.Emit(CecilOpCodes.Ldc_I4_1);
        }

        cursor.Emit(CecilOpCodes.Ret);
        cursor.MarkLabel(continueLabel);
        return true;
    }

    internal static bool TryEmitTypeMaskGuardWithGlobals(
        ILContext il,
        MethodInfo predicate,
        bool returnsTrueOnSkip,
        Type loaderType,
        string getEntryMethodName,
        string globalHookFieldName,
        bool guardBeforeGetEntry = false)
    {
        if (il.Instrs.Count == 0)
        {
            return false;
        }

        var cursor = new ILCursor(il);
        if (returnsTrueOnSkip)
        {
            // PreDraw runs Global hooks first, then calls GetTile/GetWall(type). Guard right before GetTile/GetWall.
            if (!cursor.TryGotoNext(
                    MoveType.Before,
                    i => i.MatchLdarg(2),
                    i => i.MatchCall(loaderType, getEntryMethodName)))
            {
                return false;
            }

            ILLabel continueLabel = cursor.DefineLabel();
            cursor.MoveAfterLabels();
            cursor.Emit(CecilOpCodes.Ldarg_2);
            cursor.Emit(CecilOpCodes.Call, il.Import(predicate));
            cursor.Emit(CecilOpCodes.Brtrue_S, continueLabel);
            cursor.Emit(CecilOpCodes.Ldc_I4_1);
            cursor.Emit(CecilOpCodes.Ret);
            cursor.MarkLabel(continueLabel);
            return true;
        }

        // PostDraw/DrawEffects/ModifyLight calls GetTile/GetWall(type) first, then loops ldsfld Hook*.
        // Skip only the ModTile/ModWall lookup when predicate(type) is false, jumping to the global loop.
        if (!cursor.TryGotoNext(
                MoveType.Before,
                i => i.MatchLdsfld(loaderType, globalHookFieldName)))
        {
            return false;
        }

        ILLabel globalLoopLabel = cursor.DefineLabel();
        cursor.MarkLabel(globalLoopLabel);

        cursor.Index = 0;
        if (guardBeforeGetEntry)
        {
            // Preserve leading early-return guards (e.g., Main.tileLighted[type] in TileLoader.ModifyLight).
            if (!cursor.TryGotoNext(
                    MoveType.Before,
                    i => i.MatchLdarg(2),
                    i => i.MatchCall(loaderType, getEntryMethodName)))
            {
                return false;
            }
        }

        cursor.MoveAfterLabels();
        cursor.Emit(CecilOpCodes.Ldarg_2);
        cursor.Emit(CecilOpCodes.Call, il.Import(predicate));
        cursor.Emit(CecilOpCodes.Brfalse_S, globalLoopLabel);
        return true;
    }

    internal static bool TryApplyZeroAllocVertexBufferLookup(ILContext il)
    {
        var cursor = new ILCursor(il);
        if (!cursor.TryGotoNext(
                MoveType.Before,
                i => i.MatchLdarg(0),
                i => i.MatchLdfld(typeof(TileBatch), "_graphicsDevice"),
                i => i.MatchCallvirt(typeof(GraphicsDevice), nameof(GraphicsDevice.GetVertexBuffers)),
                i => i.MatchLdcI4(0),
                i => i.OpCode == CecilOpCodes.Ldelema,
                i => i.MatchCall(typeof(VertexBufferBinding), "get_VertexBuffer")))
        {
            return false;
        }

        // Keep the leading `ldarg.0` intact (preserving any incoming labels) and replace
        // the 5 subsequent instructions with a direct call to GetBoundVertexBuffer(TileBatch).
        cursor.Index++;
        cursor.Next!.OpCode = CecilOpCodes.Call;
        cursor.Next.Operand = il.Import(PerfPatchManager.Method(typeof(TileDrawBatchPatch), nameof(GetBoundVertexBuffer), typeof(TileBatch)));
        cursor.Index++;
        cursor.RemoveRange(4);
        return true;
    }

    internal static bool TryApplySortedVertexBufferDiscard(ILContext il) =>
        TryReplaceBufferSetData(
            il,
            expectedTypeName: typeof(VertexBuffer).FullName!,
            altTypeName: typeof(DynamicVertexBuffer).FullName!,
            expectedArgCount: 4,
            replacement: PerfPatchManager.Method(
                typeof(TileDrawBatchPatch),
                nameof(SetVertexDataDiscard4Arg),
                typeof(VertexBuffer),
                typeof(VertexPositionColorTexture[]),
                typeof(int),
                typeof(int),
                typeof(SetDataOptions))) ||
        TryReplaceBufferSetData(
            il,
            expectedTypeName: typeof(VertexBuffer).FullName!,
            altTypeName: typeof(DynamicVertexBuffer).FullName!,
            expectedArgCount: 3,
            replacement: PerfPatchManager.Method(
                typeof(TileDrawBatchPatch),
                nameof(SetVertexDataDiscard),
                typeof(VertexBuffer),
                typeof(VertexPositionColorTexture[]),
                typeof(int),
                typeof(int)));

    internal static bool TryApplySortedIndexBufferDiscard(ILContext il) =>
        TryReplaceBufferSetData(
            il,
            expectedTypeName: typeof(IndexBuffer).FullName!,
            altTypeName: typeof(DynamicIndexBuffer).FullName!,
            expectedArgCount: 3,
            replacement: PerfPatchManager.Method(
                typeof(TileDrawBatchPatch),
                nameof(SetIndexDataDiscard),
                typeof(IndexBuffer),
                typeof(short[]),
                typeof(int),
                typeof(int)));

    private static bool TryReplaceBufferSetData(
        ILContext il,
        string expectedTypeName,
        string altTypeName,
        int expectedArgCount,
        MethodInfo replacement)
    {
        var cursor = new ILCursor(il);
        if (!cursor.TryGotoNext(
                MoveType.Before,
                instr => instr.OpCode == CecilOpCodes.Callvirt &&
                    instr.Operand is MethodReference mr &&
                    string.Equals(mr.Name, "SetData", StringComparison.Ordinal) &&
                    mr.Parameters.Count == expectedArgCount &&
                    mr.DeclaringType is not null &&
                    (string.Equals(mr.DeclaringType.FullName, expectedTypeName, StringComparison.Ordinal) ||
                     string.Equals(mr.DeclaringType.FullName, altTypeName, StringComparison.Ordinal))))
        {
            return false;
        }

        cursor.Next!.OpCode = CecilOpCodes.Call;
        cursor.Next.Operand = il.Import(replacement);
        return true;
    }

    internal static bool TryApplySceneMetricsMusicGuard(ILContext il)
    {
        var cursor = new ILCursor(il);
        if (!cursor.TryGotoNext(
                MoveType.Before,
                i => i.MatchLdsfld(typeof(MusicLoader), "tileToMusic")))
        {
            return false;
        }

        int ldsfldIdx = cursor.Index;
        if (ldsfldIdx + 3 >= il.Instrs.Count)
        {
            return false;
        }

        Mono.Cecil.Cil.Instruction nextInstr = il.Instrs[ldsfldIdx + 1];
        if ((nextInstr.OpCode != CecilOpCodes.Ldloca && nextInstr.OpCode != CecilOpCodes.Ldloca_S) ||
            nextInstr.Operand is not Mono.Cecil.Cil.VariableDefinition tileVar ||
            !string.Equals(tileVar.VariableType.FullName, typeof(Tile).FullName, StringComparison.Ordinal))
        {
            return false;
        }

        // Locate the ContainsKey(...) + brfalse sequence immediately following ldsfld tileToMusic.
        int scanEnd = Math.Min(ldsfldIdx + 8, il.Instrs.Count - 1);
        Mono.Cecil.Cil.Instruction? branchInstr = null;
        for (int k = ldsfldIdx + 2; k < scanEnd; k++)
        {
            Mono.Cecil.Cil.Instruction cur = il.Instrs[k];
            if (cur.OpCode == CecilOpCodes.Callvirt &&
                cur.Operand is MethodReference mr &&
                string.Equals(mr.Name, "ContainsKey", StringComparison.Ordinal))
            {
                Mono.Cecil.Cil.Instruction maybeBranch = il.Instrs[k + 1];
                if (maybeBranch.OpCode == CecilOpCodes.Brfalse || maybeBranch.OpCode == CecilOpCodes.Brfalse_S)
                {
                    branchInstr = maybeBranch;
                    break;
                }
            }
        }

        if (branchInstr is null)
        {
            return false;
        }

        ILLabel skipLabel;
        if (branchInstr.Operand is ILLabel existingLabel)
        {
            skipLabel = existingLabel;
        }
        else if (branchInstr.Operand is Mono.Cecil.Cil.Instruction targetInstr)
        {
            var targetCursor = new ILCursor(il);
            targetCursor.Goto(targetInstr);
            skipLabel = targetCursor.MarkLabel();
        }
        else
        {
            return false;
        }

        // Mutate the ldsfld instruction in place so every incoming switch break label lands
        // on our fast guard before touching MusicLoader.tileToMusic.
        cursor.Index = ldsfldIdx;
        if (cursor.Next?.Operand is not FieldReference ldsfldField)
        {
            return false;
        }

        cursor.Next.OpCode = CecilOpCodes.Ldloc;
        cursor.Next.Operand = tileVar;
        cursor.Index++;
        cursor.Emit(
            CecilOpCodes.Call,
            il.Import(PerfPatchManager.Method(typeof(TileDrawBatchPatch), nameof(IsPotentialModMusicBox), typeof(Tile))));
        cursor.Emit(CecilOpCodes.Brfalse, skipLabel);
        cursor.Emit(CecilOpCodes.Ldsfld, ldsfldField);
        return true;
    }

    internal static bool TryApplySkipEmptyHatRacks(ILContext il) =>
        TryEmitEmptyGuardAtEntry(
            il,
            PerfPatchManager.Method(typeof(TileDrawBatchPatch), nameof(HasHatRacks), typeof(TileDrawing)),
            passArg1: false);

    internal static bool TryApplySkipEmptyDisplayDolls(ILContext il) =>
        TryEmitEmptyGuardAtEntry(
            il,
            PerfPatchManager.Method(typeof(TileDrawBatchPatch), nameof(HasDisplayDolls), typeof(TileDrawing)),
            passArg1: false);

    internal static bool TryApplySkipEmptyDrawCustom(ILContext il) =>
        TryEmitEmptyGuardAtEntry(
            il,
            PerfPatchManager.Method(typeof(TileDrawBatchPatch), nameof(HasCustomSpecialDraws), typeof(TileDrawing), typeof(bool)),
            passArg1: true);

    private static bool TryEmitEmptyGuardAtEntry(ILContext il, MethodInfo predicate, bool passArg1)
    {
        if (il.Instrs.Count == 0)
        {
            return false;
        }

        var cursor = new ILCursor(il);
        if (!IlConflictGuard.HasExpectedPattern(
                il,
                i => i.MatchCallvirt(typeof(SpriteBatch), nameof(SpriteBatch.Begin))))
        {
            return false;
        }

        ILLabel continueLabel = cursor.DefineLabel();
        cursor.Index = 0;
        cursor.MoveAfterLabels();
        cursor.Emit(CecilOpCodes.Ldarg_0);
        if (passArg1)
        {
            cursor.Emit(CecilOpCodes.Ldarg_1);
        }

        cursor.Emit(CecilOpCodes.Call, il.Import(predicate));
        cursor.Emit(CecilOpCodes.Brtrue, continueLabel);
        cursor.Emit(CecilOpCodes.Ret);
        cursor.MarkLabel(continueLabel);
        return true;
    }

    private static void OnDrawEntitiesHatRacksFallback(TileDrawingNoArgOrig orig, TileDrawing self)
    {
        if (HasHatRacks(self))
        {
            orig(self);
        }
    }

    private static void OnDrawEntitiesDisplayDollsFallback(TileDrawingNoArgOrig orig, TileDrawing self)
    {
        if (HasDisplayDolls(self))
        {
            orig(self);
        }
    }

    private static void OnDrawCustomFallback(TileDrawingDrawCustomOrig orig, TileDrawing self, bool solidLayer)
    {
        if (HasCustomSpecialDraws(self, solidLayer))
        {
            orig(self, solidLayer);
        }
    }

    private static bool TryEnsureTileBatchAccessors()
    {
        if (_getTileBatchGraphicsDevice is not null &&
            _getDeviceVertexBufferBindings is not null &&
            _getDeviceVertexBufferCount is not null)
        {
            return true;
        }

        FieldInfo? graphicsDeviceField = typeof(TileBatch).GetField("_graphicsDevice", AnyFlags);
        FieldInfo? bindingsField = typeof(GraphicsDevice).GetField("vertexBufferBindings", AnyFlags);
        FieldInfo? countField = typeof(GraphicsDevice).GetField("vertexBufferCount", AnyFlags);

        if (graphicsDeviceField is null ||
            bindingsField is null ||
            bindingsField.FieldType != typeof(VertexBufferBinding[]) ||
            countField is null ||
            countField.FieldType != typeof(int))
        {
            return false;
        }

        _getTileBatchGraphicsDevice = CreateInstanceFieldGetter<TileBatch, GraphicsDevice>(graphicsDeviceField);
        _getDeviceVertexBufferBindings = CreateInstanceFieldGetter<GraphicsDevice, VertexBufferBinding[]?>(bindingsField);
        _getDeviceVertexBufferCount = CreateInstanceFieldGetter<GraphicsDevice, int>(countField);

        return _getTileBatchGraphicsDevice is not null &&
            _getDeviceVertexBufferBindings is not null &&
            _getDeviceVertexBufferCount is not null;
    }

    private static bool TryEnsureTileDrawingAccessors()
    {
        if (_getHatRackPositions is not null &&
            _getDisplayDollPositions is not null &&
            _getSpecialsCount is not null)
        {
            return true;
        }

        FieldInfo? hatRackField = typeof(TileDrawing).GetField("_hatRackTileEntityPositions", AnyFlags);
        FieldInfo? displayDollField = typeof(TileDrawing).GetField("_displayDollTileEntityPositions", AnyFlags);
        FieldInfo? specialsCountField = typeof(TileDrawing).GetField("_specialsCount", AnyFlags);

        if (hatRackField is null || displayDollField is null || specialsCountField is null)
        {
            return false;
        }

        _getHatRackPositions = CreateInstanceFieldGetter<TileDrawing, Dictionary<Point, int>>(hatRackField);
        _getDisplayDollPositions = CreateInstanceFieldGetter<TileDrawing, Dictionary<Point, int>>(displayDollField);
        _getSpecialsCount = CreateInstanceFieldGetter<TileDrawing, int[]>(specialsCountField);
        return _getHatRackPositions is not null &&
            _getDisplayDollPositions is not null &&
            _getSpecialsCount is not null;
    }

    private static Func<TOwner, TField>? CreateInstanceFieldGetter<TOwner, TField>(FieldInfo field)
    {
        try
        {
            var dm = new DynamicMethod(
                $"GetField_{typeof(TOwner).Name}_{field.Name}",
                typeof(TField),
                new[] { typeof(TOwner) },
                typeof(TOwner),
                skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(EmitOpCodes.Ldarg_0);
            il.Emit(EmitOpCodes.Ldfld, field);
            il.Emit(EmitOpCodes.Ret);
            return dm.CreateDelegate<Func<TOwner, TField>>();
        }
        catch
        {
            return null;
        }
    }

    private static void ResetState()
    {
        _tilePreDrawMask = Array.Empty<bool>();
        _tilePostDrawMask = Array.Empty<bool>();
        _tileDrawEffectsMask = Array.Empty<bool>();
        _tileModifyLightMask = Array.Empty<bool>();
        _tileNearbyEffectsMask = Array.Empty<bool>();
        _wallPreDrawMask = Array.Empty<bool>();
        _wallPostDrawMask = Array.Empty<bool>();
        _wallModifyLightMask = Array.Empty<bool>();
        _modMusicBoxMask = Array.Empty<bool>();
        _hasModMusicBoxes = false;
        _hasGlobalTilePreDraw = false;
        _hasGlobalTilePostDraw = false;
        _hasGlobalTileDrawEffects = false;
        _hasGlobalWallPreDraw = false;
        _hasGlobalWallPostDraw = false;
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
