using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;
using ReLogic.Peripherals.RGB;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.GameContent.Liquid;
using Terraria.GameContent.Shaders;
using Terraria.GameContent.UI;
using Terraria.Graphics;
using Terraria.Graphics.Renderers;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ObjectData;

namespace MobileLauncher.Patches.Performance;

internal static partial class EngineFastPathPatch
{
    private const BindingFlags AnyMember =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private delegate void MapHeadDrawOrig(
        MapHeadRenderer self,
        Camera camera,
        Player drawPlayer,
        Vector2 position,
        float alpha,
        float scale,
        Color borderColor);

    private delegate void MapHeadDrawHook(
        MapHeadDrawOrig orig,
        MapHeadRenderer self,
        Camera camera,
        Player drawPlayer,
        Vector2 position,
        float alpha,
        float scale,
        Color borderColor);

    private delegate void MapHeadResetOrig(MapHeadRenderer self);
    private delegate void MapHeadResetHook(MapHeadResetOrig orig, MapHeadRenderer self);
    private delegate void MapHeadPrepareOrig(MapHeadRenderer self, GraphicsDevice device, SpriteBatch spriteBatch);
    private delegate void MapHeadPrepareHook(MapHeadPrepareOrig orig, MapHeadRenderer self, GraphicsDevice device, SpriteBatch spriteBatch);

    private delegate void WaterPreDrawOrig(WaterShaderData self, GameTime gameTime);
    private delegate void WaterPreDrawHook(WaterPreDrawOrig orig, WaterShaderData self, GameTime gameTime);
    private delegate void RevengeCheckOrig(CoinLossRevengeSystem self);
    private delegate void RevengeCheckHook(RevengeCheckOrig orig, CoinLossRevengeSystem self);
    private delegate void EmoteUpdateAllOrig();
    private delegate void EmoteUpdateAllHook(EmoteUpdateAllOrig orig);
    private delegate void EmoteDrawAllOrig(SpriteBatch sb);
    private delegate void EmoteDrawAllHook(EmoteDrawAllOrig orig, SpriteBatch sb);
    private delegate void AnimateItemIconsOrig();
    private delegate void AnimateItemIconsHook(AnimateItemIconsOrig orig);
    private delegate bool IsPlayerNearPylonOrig(Player player);
    private delegate bool IsPlayerNearPylonHook(IsPlayerNearPylonOrig orig, Player player);
    private delegate void ChromaUpdateOrig(ChromaEngine self, float totalTime);
    private delegate void ChromaUpdateHook(ChromaUpdateOrig orig, ChromaEngine self, float totalTime);
    private delegate void PlayerAdjTilesOrig(Player self);
    private delegate void PlayerAdjTilesHook(PlayerAdjTilesOrig orig, Player self);
    private delegate void SceneEffectUpdateOrig(SceneEffectLoader self, Player player);
    private delegate void SceneEffectUpdateHook(SceneEffectUpdateOrig orig, SceneEffectLoader self, Player player);
    private delegate void TrySpawnTownNpcOrig(int x, int y);
    private delegate void TrySpawnTownNpcHook(TrySpawnTownNpcOrig orig, int x, int y);
    private delegate double GetWorldUpdateRateOrig();
    private delegate double GetWorldUpdateRateHook(GetWorldUpdateRateOrig orig);
    private delegate void LiquidPrepareOrig(LiquidRenderer self, Rectangle drawArea);
    private delegate void LiquidPrepareHook(LiquidPrepareOrig orig, LiquidRenderer self, Rectangle drawArea);
    private delegate void LiquidDrawNormalOrig(LiquidRenderer self, SpriteBatch spriteBatch, Vector2 drawOffset, int waterStyle, float globalAlpha, bool isBackgroundDraw);
    private delegate void LiquidDrawNormalHook(LiquidDrawNormalOrig orig, LiquidRenderer self, SpriteBatch spriteBatch, Vector2 drawOffset, int waterStyle, float globalAlpha, bool isBackgroundDraw);
    private delegate void LiquidDrawShimmerOrig(LiquidRenderer self, SpriteBatch spriteBatch, Vector2 drawOffset, bool isBackgroundDraw);
    private delegate void LiquidDrawShimmerHook(LiquidDrawShimmerOrig orig, LiquidRenderer self, SpriteBatch spriteBatch, Vector2 drawOffset, bool isBackgroundDraw);
    private delegate void DecompressTileBlockOrig(Stream stream);
    private delegate void DecompressTileBlockHook(DecompressTileBlockOrig orig, Stream stream);
    private delegate void SectionTileFrameOrig(int startX, int startY, int endX, int endY);
    private delegate void SectionTileFrameHook(SectionTileFrameOrig orig, int startX, int startY, int endX, int endY);
    private delegate void MessageBufferGetDataOrig(MessageBuffer self, int start, int length, out int messageType);
    private delegate void MessageBufferGetDataHook(MessageBufferGetDataOrig orig, MessageBuffer self, int start, int length, out int messageType);

    internal readonly struct MapHeadCacheKey : IEquatable<MapHeadCacheKey>
    {
        public readonly int Head;
        public readonly int Hair;
        public readonly uint HairColor;
        public readonly uint SkinColor;
        public readonly uint EyeColor;
        public readonly int CHead;
        public readonly int HairDye;
        public readonly int Direction;
        public readonly int SkinVariant;
        public readonly bool Invis;
        public readonly float Stealth;
        public readonly uint BorderColor;
        public readonly int Face;
        public readonly int Beard;
        public readonly int FaceFlower;
        public readonly int CBeard;
        public readonly int CFaceFlower;
        public readonly int FaceHead;
        public readonly int CFace;
        public readonly int CFaceHead;
        public readonly bool Male;
        public readonly bool Dead;
        public readonly bool Ghost;
        public readonly bool ShouldNotDraw;
        public readonly int ImmuneAlpha;

        public MapHeadCacheKey(Player p, Color borderColor)
        {
            Head = p.head;
            Hair = p.hair;
            HairColor = p.hairColor.PackedValue;
            SkinColor = p.skinColor.PackedValue;
            EyeColor = p.eyeColor.PackedValue;
            CHead = p.cHead;
            HairDye = p.hairDye;
            Direction = p.direction;
            SkinVariant = p.skinVariant;
            Invis = p.invis;
            Stealth = p.stealth;
            BorderColor = borderColor.PackedValue;
            Face = p.face;
            Beard = p.beard;
            FaceFlower = p.faceFlower;
            CBeard = p.cBeard;
            CFaceFlower = p.cFaceFlower;
            FaceHead = p.faceHead;
            CFace = p.cFace;
            CFaceHead = p.cFaceHead;
            Male = p.Male;
            Dead = p.dead;
            Ghost = p.ghost;
            ShouldNotDraw = p.ShouldNotDraw;
            ImmuneAlpha = p.immuneAlpha;
        }

        public bool Equals(MapHeadCacheKey other) =>
            Head == other.Head &&
            Hair == other.Hair &&
            HairColor == other.HairColor &&
            SkinColor == other.SkinColor &&
            EyeColor == other.EyeColor &&
            CHead == other.CHead &&
            HairDye == other.HairDye &&
            Direction == other.Direction &&
            SkinVariant == other.SkinVariant &&
            Invis == other.Invis &&
            Stealth == other.Stealth &&
            BorderColor == other.BorderColor &&
            Face == other.Face &&
            Beard == other.Beard &&
            FaceFlower == other.FaceFlower &&
            CBeard == other.CBeard &&
            CFaceFlower == other.CFaceFlower &&
            FaceHead == other.FaceHead &&
            CFace == other.CFace &&
            CFaceHead == other.CFaceHead &&
            Male == other.Male &&
            Dead == other.Dead &&
            Ghost == other.Ghost &&
            ShouldNotDraw == other.ShouldNotDraw &&
            ImmuneAlpha == other.ImmuneAlpha;

        public override bool Equals(object? obj) => obj is MapHeadCacheKey other && Equals(other);

        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(Head);
            hc.Add(Hair);
            hc.Add(HairColor);
            hc.Add(SkinColor);
            hc.Add(EyeColor);
            hc.Add(CHead);
            hc.Add(BorderColor);
            hc.Add(Face);
            hc.Add(Beard);
            hc.Add(FaceFlower);
            hc.Add(CBeard);
            hc.Add(CFaceFlower);
            hc.Add(FaceHead);
            hc.Add(ImmuneAlpha);
            return hc.ToHashCode();
        }
    }

    // Wave 2.4: MapHeadRenderer dirty-key cache
    private static Func<MapHeadRenderer, PlayerHeadDrawRenderTargetContent[]?>? _getMapHeadRenders;
    private static Func<MapHeadRenderer, List<DrawData>?>? _getMapHeadDrawData;
    private static Func<MapHeadRenderer, bool>? _getMapHeadAnyDirty;
    private static Action<MapHeadRenderer, bool>? _setMapHeadAnyDirty;
    private static Func<ARenderTargetContentByRequest, bool>? _getContentWasRequested;
    private static Action<MapHeadRenderer, Player>? _renderMapHeadDrawData;
    private static readonly MapHeadCacheKey[] MapHeadKeys = new MapHeadCacheKey[255];
    private static readonly bool[] MapHeadKeyValid = new bool[255];
    private static readonly uint[] MapHeadLastRefreshTick = new uint[255];
    private static WeakReference<MapHeadRenderer>? _lastMapHeadRenderer;

    // Wave 2.8b: WaterShaderData.PreDraw idle skip
    private static Func<WaterShaderData, bool>? _waterGetUsingRts;
    private static Func<WaterShaderData, RenderTarget2D?>? _waterGetDistortionTarget;
    private static Func<WaterShaderData, RenderTarget2D?>? _waterGetDistortionTargetSwap;
    private static Func<WaterShaderData, int>? _waterGetRippleCount;
    private static Func<WaterShaderData, bool>? _waterGetDirty;
    private static Action<WaterShaderData, bool>? _waterSetDirty;
    private static Func<WaterShaderData, bool>? _waterGetClearNext;
    private static Action<WaterShaderData, bool>? _waterSetClearNext;
    private static Action<WaterShaderData, int>? _waterSetQueuedSteps;
    private static Func<WaterShaderData, Action<TileBatch>?>? _waterGetOnWaveDraw;

    // Wave 3.9: Empty-guard Monitor.Enter_Slowpath locks
    private static Func<CoinLossRevengeSystem, int>? _getRevengeMarkerCount;
    private static Func<Dictionary<int, EmoteBubble>?>? _getEmoteById;
    private static Action? _animateItemIconsInner;

    // Wave 3.12: Player.AdjTiles() & SceneEffectLoader.UpdateSceneEffect() throttles
    private static readonly int[] AdjLastTileX = new int[255];
    private static readonly int[] AdjLastTileY = new int[255];
    private static readonly bool[] AdjLastArtisan = new bool[255];
    private static readonly int[] AdjLastZoneFlags = new int[255];
    private static readonly int[] AdjLastLiquidEpoch = new int[255];
    private static readonly uint[] AdjLastTick = new uint[255];
    private static readonly int[] AdjLastEpoch = new int[255];
    private static readonly bool[] AdjValid = new bool[255];
    private static int _adjTileEpoch;

    private static uint _sceneLastTick;
    private static int _sceneLastCoarseX;
    private static int _sceneLastCoarseY;
    private static bool _sceneLastDead;
    private static bool _sceneLastBossActive;
    private static bool _sceneValid;

    // V6.3: LiquidRenderer dry-viewport + per-type (normal/shimmer) skip + same-tick dedup
    private static Func<LiquidRenderer, Delegate?>? _liquidGetWaveFilters;
    private static Action<LiquidRenderer, Rectangle>? _liquidSetDrawArea;
    private static bool _liquidPrepareHookActive;
    private static long _liquidPrepareRunCount;
    internal sealed class LiquidVisibility
    {
        internal bool Normal = true;
        internal bool Shimmer = true;
        internal bool WasActive = true;
    }
    private static readonly ConditionalWeakTable<LiquidRenderer, LiquidVisibility> LiquidStates = new();
    internal static LiquidVisibility VisibilityFor(LiquidRenderer renderer) => LiquidStates.GetOrCreateValue(renderer);
    private static bool _liquidViewportHasAny = true;
    private static bool _liquidViewportHasNormal = true;
    private static bool _liquidViewportHasShimmer = true;
    private static Rectangle _lastLiquidDrawArea;
    private static uint _lastLiquidScanTick;
    private static int _lastLiquidScanEpoch;
    private static int _liquidMutationEpoch;
    private static bool _hasLiquidScanCache;
    private static LiquidRenderer? _lastPreparedLiquidRenderer;
    private static Rectangle _lastPreparedLiquidArea;
    private static uint _lastPreparedLiquidTick;
    private static int _lastPreparedLiquidEpoch;
    private static bool _hasPreparedLiquidCache;

    internal static bool LiquidPrepareHookActive => _liquidPrepareHookActive;
    internal static long LiquidPrepareRunCount => _liquidPrepareRunCount;

    // Batch 1 (#63): TimeLogger idle syscall gate
    private static Func<bool>? _getTimeLoggerCurrentlyLogging;
    private static Func<bool>? _getTimeLoggerStartNext;

    private static void InstallV4Wave2FastPaths(List<IDisposable> created, DetourConfig order, out bool mapHeadOk, out bool waterSkipOk)
    {
        mapHeadOk = TryInstallGroup("mapHeadCache", created, g => InstallMapHeadCache(g, order), ResetMapHeadState);
        waterSkipOk = TryInstallGroup("waterShaderIdleSkip", created, g => InstallWaterShaderIdleSkip(g, order), ResetWaterShaderState);
    }

    private static void InstallV4Wave3FastPaths(
        List<IDisposable> created,
        DetourConfig order,
        out bool locksOk,
        out bool pylonOk,
        out bool chromaOk,
        out bool adjOk,
        out bool sceneOk)
    {
        locksOk = TryInstallGroup("emptyLockGuards", created, g => InstallEmptyLockGuards(g, order), ResetEmptyLockState);
        pylonOk = TryInstallGroup("pylonRangeO1", created, g => InstallPylonRangeFastPath(g, order), static () => { });
        chromaOk = TryInstallGroup("chromaDisable", created, g => InstallChromaDisable(g, order), static () => { });
        adjOk = TryInstallGroup("adjTilesThrottle", created, g => InstallAdjTilesThrottle(g, order), ResetAdjTilesState);
        // Keep ModSceneEffect.SpecialVisuals at 60 Hz so custom boss/biome skies & screen shaders never stutter.
        sceneOk = false;
    }

    private static void ResetV4State()
    {
        ResetMapHeadState();
        ResetWaterShaderState();
        ResetEmptyLockState();
        ResetAdjTilesState();
        ResetSceneEffectState();
        ResetLiquidDryState();
        ResetTimeLoggerState();
    }

    internal static void OnWorldUnload()
    {
        ResetNpcState();
        Array.Clear(MapHeadKeyValid, 0, MapHeadKeyValid.Length);
        Array.Clear(MapHeadLastRefreshTick, 0, MapHeadLastRefreshTick.Length);
        _lastMapHeadRenderer = null;

        Array.Clear(AdjValid, 0, AdjValid.Length);
        Array.Clear(AdjLastTick, 0, AdjLastTick.Length);
        Array.Clear(AdjLastEpoch, 0, AdjLastEpoch.Length);
        Array.Clear(AdjLastLiquidEpoch, 0, AdjLastLiquidEpoch.Length);
        Array.Clear(AdjLastZoneFlags, 0, AdjLastZoneFlags.Length);

        _sceneValid = false;

        LiquidStates.Clear();
        _liquidViewportHasAny = true;
        _liquidViewportHasNormal = true;
        _liquidViewportHasShimmer = true;
        _hasLiquidScanCache = false;
        _lastLiquidDrawArea = default;
        _lastLiquidScanTick = 0;
        _lastLiquidScanEpoch = 0;
        _lastPreparedLiquidRenderer = null;
        _lastPreparedLiquidArea = default;
        _lastPreparedLiquidTick = 0;
        _lastPreparedLiquidEpoch = 0;
        _hasPreparedLiquidCache = false;
    }

    // ---- Field/accessor IL emitters ----------------------------------------------------------

    private static Func<TOwner, TField> EmitFieldGetter<TOwner, TField>(FieldInfo field)
    {
        var dm = new DynamicMethod(
            $"EngineFast_Get_{typeof(TOwner).Name}_{field.Name}",
            typeof(TField),
            new[] { typeof(TOwner) },
            typeof(TOwner),
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, field);
        il.Emit(OpCodes.Ret);
        return (Func<TOwner, TField>)dm.CreateDelegate(typeof(Func<TOwner, TField>));
    }

    private static Action<TOwner, TField> EmitFieldSetter<TOwner, TField>(FieldInfo field)
    {
        var dm = new DynamicMethod(
            $"EngineFast_Set_{typeof(TOwner).Name}_{field.Name}",
            typeof(void),
            new[] { typeof(TOwner), typeof(TField) },
            typeof(TOwner),
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stfld, field);
        il.Emit(OpCodes.Ret);
        return (Action<TOwner, TField>)dm.CreateDelegate(typeof(Action<TOwner, TField>));
    }

    // ---- Wave 2.4: MapHeadRenderer dirty-key cache ------------------------------------------

    private static void InstallMapHeadCache(List<IDisposable> group, DetourConfig order)
    {
        FieldInfo? rendersField = typeof(MapHeadRenderer).GetField("_playerRenders", AnyMember);
        FieldInfo? drawDataField = typeof(MapHeadRenderer).GetField("_drawData", AnyMember);
        FieldInfo? anyDirtyField = typeof(MapHeadRenderer).GetField("_anyDirty", AnyMember);
        FieldInfo? wasRequestedField = typeof(ARenderTargetContentByRequest).GetField("_wasRequested", AnyMember);
        MethodInfo? renderDrawData = typeof(MapHeadRenderer).GetMethod("RenderDrawData", AnyMember, null, new[] { typeof(Player) }, null);
        if (rendersField is null || drawDataField is null || anyDirtyField is null || wasRequestedField is null || renderDrawData is null)
        {
            throw new InvalidOperationException("MapHeadRenderer fields/methods not found");
        }

        _getMapHeadRenders = EmitFieldGetter<MapHeadRenderer, PlayerHeadDrawRenderTargetContent[]?>(rendersField);
        _getMapHeadDrawData = EmitFieldGetter<MapHeadRenderer, List<DrawData>?>(drawDataField);
        _getMapHeadAnyDirty = EmitFieldGetter<MapHeadRenderer, bool>(anyDirtyField);
        _setMapHeadAnyDirty = EmitFieldSetter<MapHeadRenderer, bool>(anyDirtyField);
        _getContentWasRequested = EmitFieldGetter<ARenderTargetContentByRequest, bool>(wasRequestedField);
        _renderMapHeadDrawData = (Action<MapHeadRenderer, Player>)Delegate.CreateDelegate(typeof(Action<MapHeadRenderer, Player>), renderDrawData);

        group.Add(new Hook(
            PerfPatchManager.Method(
                typeof(MapHeadRenderer),
                nameof(MapHeadRenderer.DrawPlayerHead),
                typeof(Camera),
                typeof(Player),
                typeof(Vector2),
                typeof(float),
                typeof(float),
                typeof(Color)),
            (MapHeadDrawHook)OnMapHeadDrawPlayerHead,
            order));

        group.Add(new Hook(
            PerfPatchManager.Method(
                typeof(MapHeadRenderer),
                nameof(MapHeadRenderer.PrepareRenderTarget),
                typeof(GraphicsDevice),
                typeof(SpriteBatch)),
            (MapHeadPrepareHook)OnMapHeadPrepareRenderTarget,
            order));

        group.Add(new Hook(
            PerfPatchManager.Method(typeof(MapHeadRenderer), nameof(MapHeadRenderer.Reset)),
            (MapHeadResetHook)OnMapHeadReset,
            order));
    }

    private static void OnMapHeadDrawPlayerHead(
        MapHeadDrawOrig orig,
        MapHeadRenderer self,
        Camera camera,
        Player drawPlayer,
        Vector2 position,
        float alpha,
        float scale,
        Color borderColor)
    {
        if (Main.gameMenu ||
            self is null ||
            drawPlayer is null ||
            (uint)drawPlayer.whoAmI >= 255u ||
            Main.player is null ||
            !ReferenceEquals(Main.player[drawPlayer.whoAmI], drawPlayer) ||
            _getMapHeadRenders is null ||
            _getMapHeadDrawData is null ||
            _renderMapHeadDrawData is null)
        {
            orig(self!, camera, drawPlayer!, position, alpha, scale, borderColor);
            return;
        }

        if (_lastMapHeadRenderer is null || !_lastMapHeadRenderer.TryGetTarget(out MapHeadRenderer? last) || !ReferenceEquals(last, self))
        {
            Array.Clear(MapHeadKeyValid, 0, MapHeadKeyValid.Length);
            _lastMapHeadRenderer = new WeakReference<MapHeadRenderer>(self);
        }

        int slot = drawPlayer.whoAmI;
        var key = new MapHeadCacheKey(drawPlayer, borderColor);
        PlayerHeadDrawRenderTargetContent[]? renders = _getMapHeadRenders(self);
        List<DrawData>? drawData = _getMapHeadDrawData(self);

        if (renders is not null &&
            drawData is not null &&
            (uint)slot < (uint)renders.Length)
        {
            PlayerHeadDrawRenderTargetContent? content = renders[slot];
            if (content is not null &&
                content.IsReady &&
                MapHeadKeyValid[slot] &&
                MapHeadKeys[slot].Equals(key) &&
                unchecked(Main.GameUpdateCount - MapHeadLastRefreshTick[slot]) < 60u)
            {
                RenderTarget2D? target = content.GetTarget();
                if (target is not null && !target.IsDisposed && !target.IsContentLost)
                {
                    drawData.Clear();
                    drawData.Add(new DrawData(target, position, null, Color.White * alpha, 0f, target.Size() / 2f, scale, SpriteEffects.None));
                    _renderMapHeadDrawData(self, drawPlayer);
                    return;
                }
            }
        }

        orig(self, camera, drawPlayer, position, alpha, scale, borderColor);
        MapHeadKeys[slot] = key;
        MapHeadKeyValid[slot] = true;
        MapHeadLastRefreshTick[slot] = Main.GameUpdateCount;
    }

    private static void OnMapHeadPrepareRenderTarget(
        MapHeadPrepareOrig orig,
        MapHeadRenderer self,
        GraphicsDevice device,
        SpriteBatch spriteBatch)
    {
        if (self is null ||
            _getMapHeadAnyDirty is null ||
            _setMapHeadAnyDirty is null ||
            _getMapHeadRenders is null ||
            _getContentWasRequested is null)
        {
            orig(self!, device, spriteBatch);
            return;
        }

        if (!_getMapHeadAnyDirty(self))
        {
            return;
        }

        // Only prepare slots that actually requested a refresh this frame.
        // Vanilla loops all 255 slots and clears _wasPrepared = false on unrequested cached
        // players, which caused alternating 1-frame head disappearances (strobing) in multiplayer.
        PlayerHeadDrawRenderTargetContent[]? renders = _getMapHeadRenders(self);
        if (renders is not null)
        {
            for (int i = 0; i < renders.Length; i++)
            {
                PlayerHeadDrawRenderTargetContent? content = renders[i];
                if (content is not null && _getContentWasRequested(content))
                {
                    content.PrepareRenderTarget(device, spriteBatch);
                }
            }
        }

        _setMapHeadAnyDirty(self, false);
    }

    private static void OnMapHeadReset(MapHeadResetOrig orig, MapHeadRenderer self)
    {
        Array.Clear(MapHeadKeyValid, 0, MapHeadKeyValid.Length);
        orig(self);
    }

    private static void ResetMapHeadState()
    {
        Array.Clear(MapHeadKeyValid, 0, MapHeadKeyValid.Length);
        Array.Clear(MapHeadLastRefreshTick, 0, MapHeadLastRefreshTick.Length);
        _lastMapHeadRenderer = null;
        _getMapHeadRenders = null;
        _getMapHeadDrawData = null;
        _getMapHeadAnyDirty = null;
        _setMapHeadAnyDirty = null;
        _getContentWasRequested = null;
        _renderMapHeadDrawData = null;
    }

    // ---- Wave 2.8b: WaterShaderData.PreDraw idle skip ---------------------------------------

    private static void InstallWaterShaderIdleSkip(List<IDisposable> group, DetourConfig order)
    {
        FieldInfo? usingRts = typeof(WaterShaderData).GetField("_usingRenderTargets", AnyMember);
        FieldInfo? target = typeof(WaterShaderData).GetField("_distortionTarget", AnyMember);
        FieldInfo? swap = typeof(WaterShaderData).GetField("_distortionTargetSwap", AnyMember);
        FieldInfo? rippleCount = typeof(WaterShaderData).GetField("_rippleQueueCount", AnyMember);
        FieldInfo? dirty = typeof(WaterShaderData).GetField("_isWaveBufferDirty", AnyMember);
        FieldInfo? clearNext = typeof(WaterShaderData).GetField("_clearNextFrame", AnyMember);
        FieldInfo? queuedSteps = typeof(WaterShaderData).GetField("_queuedSteps", AnyMember);
        FieldInfo? onWaveDraw = typeof(WaterShaderData).GetField("OnWaveDraw", AnyMember);
        MethodInfo? preDraw = typeof(WaterShaderData).GetMethod("PreDraw", AnyMember, null, new[] { typeof(GameTime) }, null);

        if (usingRts is null || target is null || swap is null || rippleCount is null ||
            dirty is null || clearNext is null || queuedSteps is null || onWaveDraw is null || preDraw is null)
        {
            throw new InvalidOperationException("WaterShaderData fields/methods not found");
        }

        _waterGetUsingRts = EmitFieldGetter<WaterShaderData, bool>(usingRts);
        _waterGetDistortionTarget = EmitFieldGetter<WaterShaderData, RenderTarget2D?>(target);
        _waterGetDistortionTargetSwap = EmitFieldGetter<WaterShaderData, RenderTarget2D?>(swap);
        _waterGetRippleCount = EmitFieldGetter<WaterShaderData, int>(rippleCount);
        _waterGetDirty = EmitFieldGetter<WaterShaderData, bool>(dirty);
        _waterSetDirty = EmitFieldSetter<WaterShaderData, bool>(dirty);
        _waterGetClearNext = EmitFieldGetter<WaterShaderData, bool>(clearNext);
        _waterSetClearNext = EmitFieldSetter<WaterShaderData, bool>(clearNext);
        _waterSetQueuedSteps = EmitFieldSetter<WaterShaderData, int>(queuedSteps);
        _waterGetOnWaveDraw = EmitFieldGetter<WaterShaderData, Action<TileBatch>?>(onWaveDraw);

        group.Add(new Hook(preDraw, (WaterPreDrawHook)OnWaterShaderPreDraw, order));
    }

    private static void OnWaterShaderPreDraw(WaterPreDrawOrig orig, WaterShaderData self, GameTime gameTime)
    {
        if (Main.gameMenu)
        {
            LiquidStates.Clear();
            orig(self!, gameTime);
            return;
        }

        if (Main.drawToScreen ||
            !Main.IsGraphicsDeviceAvailable ||
            self is null ||
            Main.SceneMetrics is null ||
            _waterGetUsingRts is null ||
            !_waterGetUsingRts(self))
        {
            orig(self!, gameTime);
            return;
        }

        RenderTarget2D? rt = _waterGetDistortionTarget!(self);
        RenderTarget2D? rtSwap = _waterGetDistortionTargetSwap!(self);
        if (rt is null || rt.IsDisposed || rt.IsContentLost ||
            rtSwap is null || rtSwap.IsDisposed || rtSwap.IsContentLost)
        {
            orig(self, gameTime);
            return;
        }

        SceneMetrics metrics = Main.SceneMetrics;
        bool hasAnyLiquid =
            metrics.GetLiquidCount(0) > 0 ||
            metrics.GetLiquidCount(1) > 0 ||
            metrics.GetLiquidCount(2) > 0 ||
            metrics.GetLiquidCount(3) > 0;

        Player? localPlayer = Main.LocalPlayer;
        bool playerInLiquid = localPlayer is not null && (localPlayer.wet || localPlayer.wetCount > 0);

        if (hasAnyLiquid ||
            playerInLiquid ||
            _waterGetRippleCount!(self) > 0 ||
            _waterGetOnWaveDraw!(self) is not null)
        {
            orig(self, gameTime);
            return;
        }

        if (_waterGetDirty!(self) || _waterGetClearNext!(self))
        {
            GraphicsDevice gd = Main.instance.GraphicsDevice;
            RenderTargetBinding[] previous = gd.GetRenderTargets();
            try
            {
                gd.SetRenderTarget(rt);
                gd.Clear(new Color(0.5f, 0.5f, 0f, 1f));
                gd.SetRenderTarget(rtSwap);
                gd.Clear(new Color(0.5f, 0.5f, 0f, 1f));
            }
            finally
            {
                gd.SetRenderTargets(previous);
            }
            _waterSetClearNext!(self, false);
            _waterSetDirty!(self, false);
        }

        _waterSetQueuedSteps!(self, 0);
    }

    private static void ResetWaterShaderState()
    {
        _waterGetUsingRts = null;
        _waterGetDistortionTarget = null;
        _waterGetDistortionTargetSwap = null;
        _waterGetRippleCount = null;
        _waterGetDirty = null;
        _waterSetDirty = null;
        _waterGetClearNext = null;
        _waterSetClearNext = null;
        _waterSetQueuedSteps = null;
        _waterGetOnWaveDraw = null;
    }

    // ---- Wave 3.9: Empty-guard Monitor.Enter_Slowpath locks ---------------------------------

    private static void InstallEmptyLockGuards(List<IDisposable> group, DetourConfig order)
    {
        FieldInfo? markersField = typeof(CoinLossRevengeSystem).GetField("_markers", AnyMember);
        MethodInfo? listCountGetter = markersField?.FieldType.GetMethod("get_Count", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
        FieldInfo? emoteByIdField = typeof(EmoteBubble).GetField("byID", AnyMember);
        MethodInfo? animateInner = typeof(Main).GetMethod("DoUpdate_AnimateItemIcons_Inner", AnyMember, null, Type.EmptyTypes, null);

        if (markersField is null || listCountGetter is null ||
            emoteByIdField is null || !emoteByIdField.IsStatic ||
            animateInner is null || !animateInner.IsStatic)
        {
            throw new InvalidOperationException("Lock-guard target fields/methods not found");
        }

        var dmMarkers = new DynamicMethod(
            "EngineFast_GetRevengeMarkerCount",
            typeof(int),
            new[] { typeof(CoinLossRevengeSystem) },
            typeof(CoinLossRevengeSystem),
            skipVisibility: true);
        ILGenerator ilMarkers = dmMarkers.GetILGenerator();
        Label markersNull = ilMarkers.DefineLabel();
        ilMarkers.Emit(OpCodes.Ldarg_0);
        ilMarkers.Emit(OpCodes.Ldfld, markersField);
        ilMarkers.Emit(OpCodes.Dup);
        ilMarkers.Emit(OpCodes.Brfalse_S, markersNull);
        ilMarkers.Emit(OpCodes.Callvirt, listCountGetter);
        ilMarkers.Emit(OpCodes.Ret);
        ilMarkers.MarkLabel(markersNull);
        ilMarkers.Emit(OpCodes.Pop);
        ilMarkers.Emit(OpCodes.Ldc_I4_0);
        ilMarkers.Emit(OpCodes.Ret);
        _getRevengeMarkerCount = (Func<CoinLossRevengeSystem, int>)dmMarkers.CreateDelegate(typeof(Func<CoinLossRevengeSystem, int>));

        var dmEmote = new DynamicMethod(
            "EngineFast_GetEmoteById",
            typeof(Dictionary<int, EmoteBubble>),
            Type.EmptyTypes,
            typeof(EmoteBubble),
            skipVisibility: true);
        ILGenerator ilEmote = dmEmote.GetILGenerator();
        ilEmote.Emit(OpCodes.Ldsfld, emoteByIdField);
        ilEmote.Emit(OpCodes.Ret);
        _getEmoteById = (Func<Dictionary<int, EmoteBubble>?>)dmEmote.CreateDelegate(typeof(Func<Dictionary<int, EmoteBubble>?>));

        _animateItemIconsInner = (Action)Delegate.CreateDelegate(typeof(Action), animateInner);

        group.Add(new Hook(
            PerfPatchManager.Method(typeof(CoinLossRevengeSystem), nameof(CoinLossRevengeSystem.CheckRespawns)),
            (RevengeCheckHook)OnCoinLossCheckRespawns,
            order));
        group.Add(new Hook(
            PerfPatchManager.Method(typeof(EmoteBubble), nameof(EmoteBubble.UpdateAll)),
            (EmoteUpdateAllHook)OnEmoteUpdateAll,
            order));
        group.Add(new Hook(
            PerfPatchManager.Method(typeof(EmoteBubble), nameof(EmoteBubble.DrawAll), typeof(SpriteBatch)),
            (EmoteDrawAllHook)OnEmoteDrawAll,
            order));
        group.Add(new Hook(
            PerfPatchManager.Method(typeof(Main), nameof(Main.DoUpdate_AnimateItemIcons)),
            (AnimateItemIconsHook)OnAnimateItemIcons,
            order));
    }

    private static void OnCoinLossCheckRespawns(RevengeCheckOrig orig, CoinLossRevengeSystem self)
    {
        if (self is not null && _getRevengeMarkerCount is not null && _getRevengeMarkerCount(self) == 0)
        {
            return;
        }

        orig(self!);
    }

    private static void OnEmoteUpdateAll(EmoteUpdateAllOrig orig)
    {
        Dictionary<int, EmoteBubble>? byId = _getEmoteById?.Invoke();
        if (byId is not null && byId.Count == 0)
        {
            return;
        }

        orig();
    }

    private static void OnEmoteDrawAll(EmoteDrawAllOrig orig, SpriteBatch sb)
    {
        Dictionary<int, EmoteBubble>? byId = _getEmoteById?.Invoke();
        if (byId is not null && byId.Count == 0)
        {
            return;
        }

        orig(sb);
    }

    private static void OnAnimateItemIcons(AnimateItemIconsOrig orig)
    {
        if (Main.netMode == 0 && _animateItemIconsInner is not null)
        {
            _animateItemIconsInner();
            return;
        }

        orig();
    }

    private static void ResetEmptyLockState()
    {
        _getRevengeMarkerCount = null;
        _getEmoteById = null;
        _animateItemIconsInner = null;
    }

    // ---- Wave 3.10: O(1) TeleportPylonsSystem.IsPlayerNearAPylon ------------------------------

    private static void InstallPylonRangeFastPath(List<IDisposable> group, DetourConfig order)
    {
        // Vanilla checks TileID.Sets.CountsAsPylon (an int[] list of tile IDs); only ModPylon tiles
        // (and vanilla 597) are guaranteed to appear in Main.PylonSystem.Pylons. Fall back to vanilla
        // if any mod adds a custom non-ModPylon tile ID to CountsAsPylon.
        int[]? countsAsPylon = Terraria.ID.TileID.Sets.CountsAsPylon;
        if (countsAsPylon is not null)
        {
            for (int i = 0; i < countsAsPylon.Length; i++)
            {
                int tileId = countsAsPylon[i];
                if (tileId == Terraria.ID.TileID.TeleportationPylon)
                {
                    continue;
                }

                if (Terraria.ModLoader.TileLoader.GetTile(tileId) is not Terraria.ModLoader.ModPylon)
                {
                    return;
                }
            }
        }

        group.Add(new Hook(
            PerfPatchManager.Method(typeof(TeleportPylonsSystem), nameof(TeleportPylonsSystem.IsPlayerNearAPylon), typeof(Player)),
            (IsPlayerNearPylonHook)OnIsPlayerNearAPylon,
            order));
    }

    private static bool OnIsPlayerNearAPylon(IsPlayerNearPylonOrig orig, Player player)
    {
        IReadOnlyList<TeleportPylonInfo>? pylons = Main.PylonSystem?.Pylons;
        if (player is null || pylons is null)
        {
            return orig(player!);
        }

        int count = pylons.Count;
        if (count == 0)
        {
            return false;
        }

        Point tl = player.position.ToTileCoordinates();
        Point br = player.BottomRight.ToTileCoordinates();
        TileReachCheckSettings.Pylons.GetRanges(player, out int rx, out int ry);
        int minX = Utils.Clamp(tl.X - rx + 1, 0, Main.maxTilesX - 1);
        int maxX = Utils.Clamp(br.X + rx - 1, 0, Main.maxTilesX - 1);
        int minY = Utils.Clamp(tl.Y - ry + 1, 0, Main.maxTilesY - 1);
        int maxY = Utils.Clamp(br.Y + ry - 2, 0, Main.maxTilesY - 1);

        for (int idx = 0; idx < count; idx++)
        {
            TeleportPylonInfo info = pylons[idx];
            int px = info.PositionInTiles.X;
            int py = info.PositionInTiles.Y;
            // Generous pre-check (max reasonable pylon footprint <= 16x16 tiles) skips distant TileObjectData lookups.
            if (px > maxX || px + 16 < minX || py > maxY || py + 16 < minY || !WorldGen.InWorld(px, py))
            {
                continue;
            }

            Tile originTile = Main.tile[px, py];
            if (originTile == null || !originTile.HasTile)
            {
                continue;
            }

            TileObjectData? data = TileObjectData.GetTileData(originTile);
            int w = data?.Width ?? 3;
            int h = data?.Height ?? 4;

            if (px + w - 1 < minX || px > maxX || py + h - 1 < minY || py > maxY)
            {
                continue;
            }

            int xStart = Math.Max(px, minX);
            int xEnd = Math.Min(px + w - 1, maxX);
            int yStart = Math.Max(py, minY);
            int yEnd = Math.Min(py + h - 1, maxY);
            ushort pylonTileType = originTile.TileType;

            for (int x = xStart; x <= xEnd; x++)
            {
                for (int y = yStart; y <= yEnd; y++)
                {
                    Tile t = Main.tile[x, y];
                    if (t != null && t.HasTile && t.TileType == pylonTileType)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    // ---- Wave 3.11: Disable ChromaEngine.Update on Android ----------------------------------

    private static void InstallChromaDisable(List<IDisposable> group, DetourConfig order)
    {
        if (!OperatingSystem.IsAndroid() &&
            !string.Equals(Environment.GetEnvironmentVariable("TML_ANDROID"), "1", StringComparison.Ordinal))
        {
            return;
        }

        group.Add(new Hook(
            PerfPatchManager.Method(typeof(ChromaEngine), nameof(ChromaEngine.Update), typeof(float)),
            (ChromaUpdateHook)OnChromaUpdate,
            order));
    }

    private static void OnChromaUpdate(ChromaUpdateOrig orig, ChromaEngine self, float totalTime)
    {
        // Android devices have no desktop RGB keyboard peripherals.
    }

    // ---- Wave 3.12a: Player.AdjTiles() throttle ---------------------------------------------

    private delegate void AdjSquareTileFrameOrig(int i, int j, bool resetFrame);
    private delegate void AdjSquareTileFrameHook(AdjSquareTileFrameOrig orig, int i, int j, bool resetFrame);
    private delegate bool PlaceLiquidOrig(int x, int y, byte liquidType, byte amount);
    private delegate bool PlaceLiquidHook(PlaceLiquidOrig orig, int x, int y, byte liquidType, byte amount);

    private static void InstallAdjTilesThrottle(List<IDisposable> group, DetourConfig order)
    {
        group.Add(new Hook(
            PerfPatchManager.Method(typeof(Player), nameof(Player.AdjTiles)),
            (PlayerAdjTilesHook)OnPlayerAdjTiles,
            order));
        group.Add(new Hook(
            PerfPatchManager.Method(typeof(WorldGen), nameof(WorldGen.SquareTileFrame), typeof(int), typeof(int), typeof(bool)),
            (AdjSquareTileFrameHook)OnAdjSquareTileFrame,
            order));
        MethodInfo? placeLiquid = typeof(WorldGen).GetMethod(
            nameof(WorldGen.PlaceLiquid), AnyMember, null,
            new[] { typeof(int), typeof(int), typeof(byte), typeof(byte) }, null);
        if (placeLiquid is not null)
        {
            group.Add(new Hook(placeLiquid, (PlaceLiquidHook)OnPlaceLiquid, order));
        }
    }

    private static void OnAdjSquareTileFrame(AdjSquareTileFrameOrig orig, int i, int j, bool resetFrame)
    {
        unchecked
        {
            _adjTileEpoch++;
            _liquidMutationEpoch++;
        }
        orig(i, j, resetFrame);
    }

    private static bool OnPlaceLiquid(PlaceLiquidOrig orig, int x, int y, byte liquidType, byte amount)
    {
        bool result = orig(x, y, liquidType, amount);
        unchecked
        {
            _liquidMutationEpoch++;
        }
        _hasLiquidScanCache = false;
        _hasPreparedLiquidCache = false;
        return result;
    }

    internal static bool CanReuseAdjTilesCache(
        bool valid,
        bool playerInventory,
        int lastEpoch,
        int currentEpoch,
        int lastLiquidEpoch,
        int currentLiquidEpoch,
        int lastTileX,
        int tileX,
        int lastTileY,
        int tileY,
        bool lastArtisan,
        bool artisan,
        int lastZoneFlags,
        int zoneFlags,
        int numLiquid,
        uint lastTick,
        uint currentTick)
    {
        return valid &&
               !playerInventory &&
               numLiquid == 0 &&
               lastEpoch == currentEpoch &&
               lastLiquidEpoch == currentLiquidEpoch &&
               lastTileX == tileX &&
               lastTileY == tileY &&
               lastArtisan == artisan &&
               lastZoneFlags == zoneFlags &&
               unchecked(currentTick - lastTick) < 15u;
    }

    private static void OnPlayerAdjTiles(PlayerAdjTilesOrig orig, Player self)
    {
        if (self is null || (uint)self.whoAmI >= 255u)
        {
            orig(self!);
            return;
        }

        int id = self.whoAmI;
        if (Main.playerInventory)
        {
            AdjValid[id] = false;
            orig(self);
            return;
        }

        int tx = (int)((self.position.X + (self.width / 2)) / 16f);
        int ty = (int)((self.position.Y + self.height) / 16f);
        bool bread = self.ateArtisanBread;
        int zoneFlags =
            (self.ZoneSnow ? 1 : 0) |
            (self.ZoneGraveyard ? 2 : 0) |
            (self.ZoneShimmer ? 4 : 0);
        uint tick = Main.GameUpdateCount;
        int epoch = _adjTileEpoch;
        int liquidEpoch = _liquidMutationEpoch;

        if (CanReuseAdjTilesCache(
                AdjValid[id],
                Main.playerInventory,
                AdjLastEpoch[id],
                epoch,
                AdjLastLiquidEpoch[id],
                liquidEpoch,
                AdjLastTileX[id],
                tx,
                AdjLastTileY[id],
                ty,
                AdjLastArtisan[id],
                bread,
                AdjLastZoneFlags[id],
                zoneFlags,
                Liquid.numLiquid,
                AdjLastTick[id],
                tick))
        {
            return;
        }

        orig(self);
        AdjLastTileX[id] = tx;
        AdjLastTileY[id] = ty;
        AdjLastArtisan[id] = bread;
        AdjLastZoneFlags[id] = zoneFlags;
        AdjLastTick[id] = tick;
        AdjLastEpoch[id] = epoch;
        AdjLastLiquidEpoch[id] = liquidEpoch;
        AdjValid[id] = true;
    }

    private static void ResetAdjTilesState()
    {
        Array.Clear(AdjValid, 0, AdjValid.Length);
        Array.Clear(AdjLastTick, 0, AdjLastTick.Length);
        Array.Clear(AdjLastEpoch, 0, AdjLastEpoch.Length);
        Array.Clear(AdjLastLiquidEpoch, 0, AdjLastLiquidEpoch.Length);
        Array.Clear(AdjLastZoneFlags, 0, AdjLastZoneFlags.Length);
        _adjTileEpoch = 0;
    }

    // ---- Wave 3.12b: SceneEffectLoader.UpdateSceneEffect() 4-tick cadence -------------------

    private static void InstallSceneEffectCadence(List<IDisposable> group, DetourConfig order)
    {
        group.Add(new Hook(
            PerfPatchManager.Method(typeof(SceneEffectLoader), nameof(SceneEffectLoader.UpdateSceneEffect), typeof(Player)),
            (SceneEffectUpdateHook)OnSceneEffectUpdate,
            order));
    }

    private static void OnSceneEffectUpdate(SceneEffectUpdateOrig orig, SceneEffectLoader self, Player player)
    {
        if (!Main.gameMenu &&
            player is not null &&
            player.whoAmI == Main.myPlayer &&
            player.CurrentSceneEffect is not null)
        {
            int cx = (int)(player.Center.X / 64f);
            int cy = (int)(player.Center.Y / 64f);
            bool dead = player.dead;
            bool boss = Main.CurrentFrameFlags.AnyActiveBossNPC;
            uint tick = Main.GameUpdateCount;

            if (_sceneValid &&
                cx == _sceneLastCoarseX &&
                cy == _sceneLastCoarseY &&
                dead == _sceneLastDead &&
                boss == _sceneLastBossActive &&
                (tick & 3u) != 3u &&
                unchecked(tick - _sceneLastTick) < 4u)
            {
                return;
            }

            _sceneLastCoarseX = cx;
            _sceneLastCoarseY = cy;
            _sceneLastDead = dead;
            _sceneLastBossActive = boss;
            _sceneLastTick = tick;
            _sceneValid = true;
        }

        orig(self, player!);
    }

    private static void ResetSceneEffectState()
    {
        _sceneValid = false;
        _sceneLastTick = 0;
        _sceneLastCoarseX = 0;
        _sceneLastCoarseY = 0;
        _sceneLastDead = false;
        _sceneLastBossActive = false;
    }

    // ---- V5: Terraria.Cloud.UpdateClouds zero-alloc reference swap ---------------------------

    private static void InstallCloudSwapFastPath(List<IDisposable> group, DetourConfig order)
    {
        MethodInfo updateClouds = PerfPatchManager.Method(typeof(Cloud), nameof(Cloud.UpdateClouds));
        GuardedHookResult result = IlConflictGuard.TryInstallILHook(
            "EngineFast.CloudUpdateSwap",
            updateClouds,
            TryApplyCloudUpdateSwap,
            config: order);
        if (result.Hook is null)
        {
            throw new InvalidOperationException("Cloud.UpdateClouds IL pattern did not match");
        }

        group.Add(result.Hook);
    }

    private static bool TryApplyCloudUpdateSwap(ILContext il)
    {
        var cursor = new ILCursor(il);
        int patched = 0;

        // Vanilla bubble-sorts Main.cloud[] by calling Cloud.Clone() (MemberwiseClone) twice per swap.
        // Removing callvirt Cloud::Clone() + castclass Cloud leaves the distinct Cloud reference on stack.
        while (cursor.TryGotoNext(
                   MoveType.Before,
                   i => i.MatchCallvirt(typeof(Cloud), nameof(Cloud.Clone)),
                   i => i.MatchCastclass<Cloud>()))
        {
            cursor.Next!.OpCode = CecilOpCodes.Nop;
            cursor.Next.Operand = null;
            cursor.Index++;
            cursor.Next!.OpCode = CecilOpCodes.Nop;
            cursor.Next.Operand = null;
            cursor.Index++;
            patched++;
        }

        return patched == 4;
    }

    // ---- V6: Stability & Spike Elimination (WorldGen boss throttle + LiquidRenderer dry skip) ----

    private static void InstallV6StabilityFastPaths(
        List<IDisposable> created,
        DetourConfig order,
        out bool worldBossOk,
        out bool liquidDryOk)
    {
        worldBossOk = TryInstallGroup("worldBossThrottle", created, group => InstallWorldGenBossThrottle(group, order), static () => { });
        liquidDryOk = TryInstallGroup("liquidDrySkip", created, group => InstallLiquidDrySkip(group, order), ResetLiquidDryState);
    }

    private static void InstallWorldGenBossThrottle(List<IDisposable> group, DetourConfig order)
    {
        MethodInfo? trySpawnTownNpc = typeof(WorldGen).GetMethod(
            "TrySpawningTownNPC",
            AnyMember,
            null,
            new[] { typeof(int), typeof(int) },
            null);
        MethodInfo? getWorldRate = typeof(WorldGen).GetMethod(
            "GetWorldUpdateRate",
            AnyMember,
            null,
            Type.EmptyTypes,
            null);

        if (trySpawnTownNpc is null && getWorldRate is null)
        {
            throw new InvalidOperationException("WorldGen boss throttle targets not found");
        }

        if (trySpawnTownNpc is not null && trySpawnTownNpc.IsStatic)
        {
            group.Add(new Hook(trySpawnTownNpc, (TrySpawnTownNpcHook)OnTrySpawningTownNpc, order));
        }

        if (getWorldRate is not null && getWorldRate.IsStatic && getWorldRate.ReturnType == typeof(double))
        {
            group.Add(new Hook(getWorldRate, (GetWorldUpdateRateHook)OnGetWorldUpdateRate, order));
        }
    }

    private static void OnTrySpawningTownNpc(TrySpawnTownNpcOrig orig, int x, int y)
    {
        // Defer town NPC recursive CheckRoom flood-fills (up to 61ms single-frame stutter) until after active boss fights.
        if (Main.netMode == 0 && Main.CurrentFrameFlags.AnyActiveBossNPC)
        {
            return;
        }

        orig(x, y);
    }

    private static double OnGetWorldUpdateRate(GetWorldUpdateRateOrig orig)
    {
        double rate = orig();
        if (rate > 0.0 && Main.netMode == 0 && !Main.gameMenu && Main.CurrentFrameFlags.AnyActiveBossNPC)
        {
            // Pause background tile/biome spread during active boss fights; resumes immediately after.
            return 0.0;
        }

        return rate;
    }

    private static void InstallLiquidDrySkip(List<IDisposable> group, DetourConfig order)
    {
        Type lrType = typeof(LiquidRenderer);
        MethodInfo? internalPrepare = lrType.GetMethod("InternalPrepareDraw", AnyMember, null, new[] { typeof(Rectangle) }, null);
        MethodInfo? drawNormal = lrType.GetMethod(
            nameof(LiquidRenderer.DrawNormalLiquids),
            AnyMember,
            null,
            new[] { typeof(SpriteBatch), typeof(Vector2), typeof(int), typeof(float), typeof(bool) },
            null);
        MethodInfo? drawShimmer = lrType.GetMethod(
            nameof(LiquidRenderer.DrawShimmer),
            AnyMember,
            null,
            new[] { typeof(SpriteBatch), typeof(Vector2), typeof(bool) },
            null);
        FieldInfo? waveFiltersField = lrType.GetField("WaveFilters", AnyMember);
        FieldInfo? drawAreaField = lrType.GetField("_drawArea", AnyMember);

        if (internalPrepare is null || drawNormal is null || drawShimmer is null)
        {
            throw new InvalidOperationException("LiquidRenderer dry-skip targets not found");
        }

        _liquidGetWaveFilters = waveFiltersField is not null ? EmitFieldGetter<LiquidRenderer, Delegate?>(waveFiltersField) : null;
        _liquidSetDrawArea = drawAreaField is not null && drawAreaField.FieldType == typeof(Rectangle)
            ? EmitFieldSetter<LiquidRenderer, Rectangle>(drawAreaField)
            : null;
        LiquidStates.Clear();
        _liquidViewportHasAny = true;
        _liquidViewportHasNormal = true;
        _liquidViewportHasShimmer = true;
        _hasPreparedLiquidCache = false;
        _lastPreparedLiquidRenderer = null;

        group.Add(new Hook(internalPrepare, (LiquidPrepareHook)OnLiquidInternalPrepareDraw, order));
        group.Add(new Hook(drawNormal, (LiquidDrawNormalHook)OnLiquidDrawNormal, order));
        group.Add(new Hook(drawShimmer, (LiquidDrawShimmerHook)OnLiquidDrawShimmer, order));

        MethodInfo? decompressTileBlock = typeof(NetMessage).GetMethod(
            nameof(NetMessage.DecompressTileBlock), AnyMember, null, new[] { typeof(Stream) }, null);
        if (decompressTileBlock is not null)
        {
            group.Add(new Hook(decompressTileBlock, (DecompressTileBlockHook)OnDecompressTileBlock, order));
        }

        MethodInfo? sectionTileFrame = typeof(WorldGen).GetMethod(
            nameof(WorldGen.SectionTileFrame), AnyMember, null,
            new[] { typeof(int), typeof(int), typeof(int), typeof(int) }, null);
        if (sectionTileFrame is not null)
        {
            group.Add(new Hook(sectionTileFrame, (SectionTileFrameHook)OnSectionTileFrame, order));
        }

        MethodInfo? getData = typeof(MessageBuffer).GetMethod(
            nameof(MessageBuffer.GetData), AnyMember, null,
            new[] { typeof(int), typeof(int), typeof(int).MakeByRefType() }, null);
        if (getData is not null)
        {
            group.Add(new Hook(getData, (MessageBufferGetDataHook)OnMessageBufferGetData, order));
        }

        _liquidPrepareHookActive = true;
    }

    internal static void NotifyWorldTilesMutated(bool liquidChanged)
    {
        unchecked
        {
            _adjTileEpoch++;
            if (liquidChanged)
            {
                _liquidMutationEpoch++;
            }
        }

        if (liquidChanged)
        {
            _hasLiquidScanCache = false;
            _hasPreparedLiquidCache = false;
        }

        RenderTargetCachePatch.NotifyWorldTilesMutated(includeLiquid: liquidChanged);
    }

    internal static bool IsMpTileOrLiquidMutationMessage(int messageType, out bool liquidChanged)
    {
        switch (messageType)
        {
            case MessageID.TileSection:
            case MessageID.TileFrameSection:
            case MessageID.TileSquare:
            case MessageID.LiquidUpdate:
                liquidChanged = true;
                return true;
            case MessageID.TileManipulation:
            case MessageID.PaintTile:
            case MessageID.PaintWall:
                liquidChanged = false;
                return true;
            default:
                liquidChanged = false;
                return false;
        }
    }

    private static void OnDecompressTileBlock(DecompressTileBlockOrig orig, Stream stream)
    {
        orig(stream);
        NotifyWorldTilesMutated(liquidChanged: true);
    }

    private static void OnSectionTileFrame(SectionTileFrameOrig orig, int startX, int startY, int endX, int endY)
    {
        orig(startX, startY, endX, endY);
        NotifyWorldTilesMutated(liquidChanged: true);
    }

    private static void OnMessageBufferGetData(MessageBufferGetDataOrig orig, MessageBuffer self, int start, int length, out int messageType)
    {
        orig(self, start, length, out messageType);
        if (Main.netMode == 1 && IsMpTileOrLiquidMutationMessage(messageType, out bool liquidChanged))
        {
            NotifyWorldTilesMutated(liquidChanged);
        }
    }

    internal static bool CanReuseLiquidScanCache(
        bool hasCache,
        Rectangle lastArea,
        Rectangle drawArea,
        uint lastTick,
        uint currentTick,
        int lastEpoch,
        int currentEpoch,
        bool viewportHasAny,
        int netMode,
        int numLiquid)
    {
        if (!hasCache || lastArea != drawArea || lastEpoch != currentEpoch)
        {
            return false;
        }

        if (lastTick == currentTick)
        {
            return true;
        }

        // On MP clients (netMode == 1), Liquid.numLiquid is always 0; do not extend dry cache across ticks.
        return !viewportHasAny &&
               netMode != 1 &&
               numLiquid == 0 &&
               unchecked(currentTick - lastTick) < 15u;
    }

    internal static bool CanReusePreparedLiquid(
        bool hasPreparedCache,
        bool sameRenderer,
        Rectangle lastArea,
        Rectangle drawArea,
        uint lastTick,
        uint currentTick,
        int lastEpoch,
        int currentEpoch,
        Rectangle cachedArea)
    {
        return hasPreparedCache &&
               sameRenderer &&
               lastArea == drawArea &&
               lastTick == currentTick &&
               lastEpoch == currentEpoch &&
               cachedArea == drawArea;
    }

    private static void OnLiquidInternalPrepareDraw(LiquidPrepareOrig orig, LiquidRenderer self, Rectangle drawArea)
    {
        if (self is null || (_liquidGetWaveFilters is not null && _liquidGetWaveFilters(self) is not null))
        {
            if (self is not null) LiquidStates.Remove(self);
            _hasLiquidScanCache = false;
            _hasPreparedLiquidCache = false;
            orig(self!, drawArea);
            _liquidPrepareRunCount++;
            return;
        }

        uint tick = Main.GameUpdateCount;
        int epoch = unchecked(_adjTileEpoch ^ (_liquidMutationEpoch * 397));
        if (CanReusePreparedLiquid(
                _hasPreparedLiquidCache,
                ReferenceEquals(_lastPreparedLiquidRenderer, self),
                _lastPreparedLiquidArea,
                drawArea,
                _lastPreparedLiquidTick,
                tick,
                _lastPreparedLiquidEpoch,
                epoch,
                self.GetCachedDrawArea()))
        {
            return;
        }

        bool hasLiquid = ViewportHasAnyLiquid(drawArea, out bool hasNormal, out bool hasShimmer);
        LiquidVisibility state = VisibilityFor(self);
        state.Normal = hasNormal;
        state.Shimmer = hasShimmer;
        _liquidViewportHasAny = hasLiquid;
        _liquidViewportHasNormal = hasNormal;
        _liquidViewportHasShimmer = hasShimmer;

        if (hasLiquid)
        {
            state.WasActive = true;
            orig(self, drawArea);
            _liquidPrepareRunCount++;
            _lastPreparedLiquidRenderer = self;
            _lastPreparedLiquidArea = drawArea;
            _lastPreparedLiquidTick = tick;
            _lastPreparedLiquidEpoch = epoch;
            _hasPreparedLiquidCache = true;
            return;
        }

        Rectangle cachedArea = self.GetCachedDrawArea();
        if (state.WasActive ||
            cachedArea.Width != drawArea.Width ||
            cachedArea.Height != drawArea.Height ||
            (_liquidSetDrawArea is null && cachedArea != drawArea))
        {
            // Prepare the draw area and its backing arrays together on transitions and resize changes.
            state.WasActive = false;
            orig(self, drawArea);
            _liquidPrepareRunCount++;
            _lastPreparedLiquidRenderer = self;
            _lastPreparedLiquidArea = drawArea;
            _lastPreparedLiquidTick = tick;
            _lastPreparedLiquidEpoch = epoch;
            _hasPreparedLiquidCache = true;
            return;
        }

        if (_liquidSetDrawArea is not null && cachedArea != drawArea)
        {
            _liquidSetDrawArea(self, drawArea);
        }

        _hasPreparedLiquidCache = false;
    }

    private static bool ViewportHasAnyLiquid(Rectangle drawArea, out bool hasNormal, out bool hasShimmer)
    {
        uint tick = Main.GameUpdateCount;
        int epoch = _liquidMutationEpoch;
        if (CanReuseLiquidScanCache(
                _hasLiquidScanCache,
                _lastLiquidDrawArea,
                drawArea,
                _lastLiquidScanTick,
                tick,
                _lastLiquidScanEpoch,
                epoch,
                _liquidViewportHasAny,
                Main.netMode,
                Liquid.numLiquid))
        {
            hasNormal = _liquidViewportHasNormal;
            hasShimmer = _liquidViewportHasShimmer;
            return _liquidViewportHasAny;
        }

        int x0 = Math.Max(0, drawArea.X - 2);
        int y0 = Math.Max(0, drawArea.Y - 2);
        int x1 = Math.Min(Main.maxTilesX, drawArea.X + drawArea.Width + 2);
        int y1 = Math.Min(Main.maxTilesY, drawArea.Y + drawArea.Height + 2);
        hasNormal = false;
        hasShimmer = false;
        Tilemap worldTiles = Main.tile;
        if (x1 <= worldTiles.Width &&
            y1 <= worldTiles.Height &&
            NativeRenderKernels.TryGetTileDataPointers(worldTiles.Width, worldTiles.Height, out NativeRenderKernels.TileDataPointers td))
        {
            unsafe
            {
                uint flags = NativeRenderKernels.ScanViewportLiquids(td.Liquids, worldTiles.Height, x0, x1, y0, y1);
                if (flags != NativeRenderKernels.ViewportScanError)
                {
                    hasNormal = (flags & NativeRenderKernels.ViewportFlagHasNormalLiquid) != 0u;
                    hasShimmer = (flags & NativeRenderKernels.ViewportFlagHasShimmerLiquid) != 0u;
                    _lastLiquidDrawArea = drawArea;
                    _lastLiquidScanTick = tick;
                    _lastLiquidScanEpoch = epoch;
                    _hasLiquidScanCache = true;
                    return hasNormal || hasShimmer;
                }
            }
        }

        for (int x = x0; x < x1; x++)
        {
            for (int y = y0; y < y1; y++)
            {
                Tile tile = Main.tile[x, y];
                if (tile.LiquidAmount != 0)
                {
                    if (tile.LiquidType == LiquidID.Shimmer)
                    {
                        hasShimmer = true;
                    }
                    else
                    {
                        hasNormal = true;
                    }

                    if (hasNormal && hasShimmer)
                    {
                        _lastLiquidDrawArea = drawArea;
                        _lastLiquidScanTick = tick;
                        _lastLiquidScanEpoch = epoch;
                        _hasLiquidScanCache = true;
                        return true;
                    }
                }
            }
        }

        _lastLiquidDrawArea = drawArea;
        _lastLiquidScanTick = tick;
        _lastLiquidScanEpoch = epoch;
        _hasLiquidScanCache = true;
        return hasNormal || hasShimmer;
    }

    private static void OnLiquidDrawNormal(
        LiquidDrawNormalOrig orig,
        LiquidRenderer self,
        SpriteBatch spriteBatch,
        Vector2 drawOffset,
        int waterStyle,
        float globalAlpha,
        bool isBackgroundDraw)
    {
        if (!VisibilityFor(self).Normal)
        {
            return;
        }

        orig(self, spriteBatch, drawOffset, waterStyle, globalAlpha, isBackgroundDraw);
    }

    private static void OnLiquidDrawShimmer(
        LiquidDrawShimmerOrig orig,
        LiquidRenderer self,
        SpriteBatch spriteBatch,
        Vector2 drawOffset,
        bool isBackgroundDraw)
    {
        if (!VisibilityFor(self).Shimmer)
        {
            return;
        }

        orig(self, spriteBatch, drawOffset, isBackgroundDraw);
    }

    private static void ResetLiquidDryState()
    {
        _liquidGetWaveFilters = null;
        _liquidSetDrawArea = null;
        _liquidPrepareHookActive = false;
        LiquidStates.Clear();
        _liquidViewportHasAny = true;
        _liquidViewportHasNormal = true;
        _liquidViewportHasShimmer = true;
        _hasLiquidScanCache = false;
        _lastLiquidDrawArea = default;
        _lastLiquidScanTick = 0;
        _lastLiquidScanEpoch = 0;
        _liquidMutationEpoch = 0;
        _lastPreparedLiquidRenderer = null;
        _lastPreparedLiquidArea = default;
        _lastPreparedLiquidTick = 0;
        _lastPreparedLiquidEpoch = 0;
        _hasPreparedLiquidCache = false;
    }

    // ---- Batch 1 (#63): TimeLogger idle syscall gate ----------------------------------------

    private static Func<bool> EmitStaticBoolGetter(FieldInfo field)
    {
        var dm = new DynamicMethod(
            $"EngineFast_GetStatic_{field.DeclaringType?.Name}_{field.Name}",
            typeof(bool),
            Type.EmptyTypes,
            field.DeclaringType ?? typeof(TimeLogger),
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldsfld, field);
        il.Emit(OpCodes.Ret);
        return (Func<bool>)dm.CreateDelegate(typeof(Func<bool>));
    }

    private static void InstallTimeLoggerIdleSkip(List<IDisposable> group, DetourConfig order)
    {
        FieldInfo? currentlyLogging = typeof(TimeLogger).GetField("currentlyLogging", AnyMember);
        FieldInfo? startNext = typeof(TimeLogger).GetField("startLoggingNextFrame", AnyMember);
        if (currentlyLogging is null || !currentlyLogging.IsStatic || currentlyLogging.FieldType != typeof(bool) ||
            startNext is null || !startNext.IsStatic || startNext.FieldType != typeof(bool))
        {
            throw new InvalidOperationException("TimeLogger logging state fields not found");
        }

        _getTimeLoggerCurrentlyLogging = EmitStaticBoolGetter(currentlyLogging);
        _getTimeLoggerStartNext = EmitStaticBoolGetter(startNext);

        // Install as EndOfChain ILHooks so every mod On_TimeLogger detour (including no-config
        // hooks such as NoxusBoss DetailedDrawTime VFX) runs before our idle early-return, while
        // vanilla TimeLogger's Stopwatch syscalls are still skipped when idle.
        TryAddTimeLoggerIdleILHook(group, "TimeLogger.NewDrawFrameIdle", PerfPatchManager.Method(typeof(TimeLogger), nameof(TimeLogger.NewDrawFrame)), order);
        TryAddTimeLoggerIdleILHook(group, "TimeLogger.EndDrawFrameIdle", PerfPatchManager.Method(typeof(TimeLogger), nameof(TimeLogger.EndDrawFrame)), order);
        TryAddTimeLoggerIdleILHook(group, "TimeLogger.DetailedDrawResetIdle", PerfPatchManager.Method(typeof(TimeLogger), nameof(TimeLogger.DetailedDrawReset)), order);
        TryAddTimeLoggerIdleILHook(group, "TimeLogger.DetailedDrawTimeIdle", PerfPatchManager.Method(typeof(TimeLogger), nameof(TimeLogger.DetailedDrawTime), typeof(int)), order);
        TryAddTimeLoggerIdleILHook(group, "TimeLogger.DrawTimeIdle", PerfPatchManager.Method(typeof(TimeLogger), nameof(TimeLogger.DrawTime), typeof(int), typeof(double)), order);
        TryAddTimeLoggerIdleILHook(group, "TimeLogger.RenderTimeIdle", PerfPatchManager.Method(typeof(TimeLogger), nameof(TimeLogger.RenderTime), typeof(int), typeof(double)), order);
        TryAddTimeLoggerIdleILHook(group, "TimeLogger.LightingTimeIdle", PerfPatchManager.Method(typeof(TimeLogger), nameof(TimeLogger.LightingTime), typeof(int), typeof(double)), order);
    }

    private static void TryAddTimeLoggerIdleILHook(
        List<IDisposable> group,
        string patchName,
        MethodInfo target,
        DetourConfig order)
    {
        GuardedHookResult res = IlConflictGuard.TryInstallILHook(
            patchName,
            target,
            TryApplyTimeLoggerIdleSkip,
            config: order);
        if (res.Hook is not null)
        {
            group.Add(res.Hook);
        }
    }

    private static bool TryApplyTimeLoggerIdleSkip(ILContext il)
    {
        if (il.Instrs.Count == 0)
        {
            return false;
        }

        MethodInfo? isNeeded = typeof(EngineFastPathPatch).GetMethod(nameof(IsTimeLoggerNeeded), AnyMember);
        if (isNeeded is null)
        {
            return false;
        }

        Mono.Cecil.Cil.Instruction first = il.Instrs[0];
        var cursor = new ILCursor(il);
        cursor.Emit(CecilOpCodes.Call, il.Import(isNeeded));
        cursor.Emit(CecilOpCodes.Brtrue, first);
        cursor.Emit(CecilOpCodes.Ret);
        return true;
    }

    private static bool IsTimeLoggerNeeded() =>
        Main.showFrameRate ||
        (_getTimeLoggerCurrentlyLogging is not null && _getTimeLoggerCurrentlyLogging()) ||
        (_getTimeLoggerStartNext is not null && _getTimeLoggerStartNext());

    private static void ResetTimeLoggerState()
    {
        _getTimeLoggerCurrentlyLogging = null;
        _getTimeLoggerStartNext = null;
    }
}
