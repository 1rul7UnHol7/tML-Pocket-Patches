using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using ReLogic.Content;
using Terraria;
using Terraria.Audio;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.Graphics.Shaders;
using Terraria.Graphics.Effects;
using Terraria.ID;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Eliminates per-tick simulation, shader, multiplayer compression, and underground background overhead:
/// <list type="bullet">
/// <item><c>#33 Item.CombineWithNearbyItems</c>: throttles O(N^2) combine scans to 1/8 ticks for
/// stationary resting dropped items while keeping newly spawned/moving items instant.</item>
/// <item><c>#43 ArmorShaderData / ScreenShaderData</c>: caches <see cref="EffectParameter"/> slots per
/// <see cref="Effect"/>, eliminates <c>Enum.HasFlag</c> boxing and <c>"uImageSize" + i</c> string
/// allocations, and uses <see cref="SamplerState.LinearClamp"/> instead of mobile <c>AnisotropicClamp</c>.</item>
/// <item><c>#44 Chest.UpdateChestFrames</c>: tracks only currently open/animating chests instead of
/// scanning all 8,000 chest slots and 255 player slots every tick.</item>
/// <item><c>#48 NetMessage.CompressTileBlock</c>: uses .NET native zlib-ng <see cref="DeflateStream"/>
/// at <see cref="CompressionLevel.Fastest"/> instead of managed Ionic.Zlib.</item>
/// <item><c>#55 PressurePlateHelper.UpdatePlayerPosition</c>: skips stationary players and performs a
/// zero-allocation tile pre-scan so the 2x <c>List&lt;Point&gt;</c> allocations only run when near
/// an actual pressure plate.</item>
/// <item><c>#58 Main.DrawSurfaceBG</c>: early-exits when deep underground (non-remix, non-Martian).</item>
/// </list>
/// </summary>
internal static class SimulationAndWorldFastPathPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private delegate void CombineNearbyOrig(Item self, int myItemIndex);
    private delegate void CombineNearbyHook(CombineNearbyOrig orig, Item self, int myItemIndex);

    private delegate void VoidOrig();
    private delegate void VoidHook(VoidOrig orig);
    private delegate void AskEatOrig(Vector2 worldPosition, int duration);
    private delegate void AskEatHook(AskEatOrig orig, Vector2 worldPosition, int duration);

    private delegate void CompressTileBlockOrig(int xStart, int yStart, short width, short height, Stream stream);
    private delegate void CompressTileBlockHook(CompressTileBlockOrig orig, int xStart, int yStart, short width, short height, Stream stream);

    private delegate void PressurePlateOrig(Player player);
    private delegate void PressurePlateHook(PressurePlateOrig orig, Player player);

    // ---- #43 ArmorShaderData & ScreenShaderData parameter caches ----
    private sealed class ArmorParamCache
    {
        public readonly EffectParameter? UColor;
        public readonly EffectParameter? USaturation;
        public readonly EffectParameter? USecondaryColor;
        public readonly EffectParameter? UTime;
        public readonly EffectParameter? UOpacity;
        public readonly EffectParameter? UTargetPosition;
        public readonly EffectParameter? USourceRect;
        public readonly EffectParameter? ULegacyArmorSourceRect;
        public readonly EffectParameter? UWorldPosition;
        public readonly EffectParameter? UImageSize0;
        public readonly EffectParameter? ULegacyArmorSheetSize;
        public readonly EffectParameter? URotation;
        public readonly EffectParameter? UDirection;
        public readonly EffectParameter? UImageSize1;

        public ArmorParamCache(Effect effect)
        {
            EffectParameterCollection p = effect.Parameters;
            UColor = p["uColor"];
            USaturation = p["uSaturation"];
            USecondaryColor = p["uSecondaryColor"];
            UTime = p["uTime"];
            UOpacity = p["uOpacity"];
            UTargetPosition = p["uTargetPosition"];
            USourceRect = p["uSourceRect"];
            ULegacyArmorSourceRect = p["uLegacyArmorSourceRect"];
            UWorldPosition = p["uWorldPosition"];
            UImageSize0 = p["uImageSize0"];
            ULegacyArmorSheetSize = p["uLegacyArmorSheetSize"];
            URotation = p["uRotation"];
            UDirection = p["uDirection"];
            UImageSize1 = p["uImageSize1"];
        }
    }

    private sealed class ScreenParamCache
    {
        public readonly EffectParameter? UColor;
        public readonly EffectParameter? UOpacity;
        public readonly EffectParameter? USecondaryColor;
        public readonly EffectParameter? UTime;
        public readonly EffectParameter? UScreenResolution;
        public readonly EffectParameter? UScreenPosition;
        public readonly EffectParameter? UTargetPosition;
        public readonly EffectParameter? UImageOffset;
        public readonly EffectParameter? UIntensity;
        public readonly EffectParameter? UProgress;
        public readonly EffectParameter? UDirection;
        public readonly EffectParameter? UZoom;
        public readonly EffectParameter?[] UImageSize = new EffectParameter?[3];

        public ScreenParamCache(Effect effect)
        {
            EffectParameterCollection p = effect.Parameters;
            UColor = p["uColor"];
            UOpacity = p["uOpacity"];
            USecondaryColor = p["uSecondaryColor"];
            UTime = p["uTime"];
            UScreenResolution = p["uScreenResolution"];
            UScreenPosition = p["uScreenPosition"];
            UTargetPosition = p["uTargetPosition"];
            UImageOffset = p["uImageOffset"];
            UIntensity = p["uIntensity"];
            UProgress = p["uProgress"];
            UDirection = p["uDirection"];
            UZoom = p["uZoom"];
            UImageSize[0] = p["uImageSize1"];
            UImageSize[1] = p["uImageSize2"];
            UImageSize[2] = p["uImageSize3"];
        }
    }

    private static readonly ConditionalWeakTable<Effect, ArmorParamCache> ArmorParamCaches = new();
    private static readonly ConditionalWeakTable<Effect, ScreenParamCache> ScreenParamCaches = new();

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uColor")]
    private static extern ref Vector3 ArmorColorRef(ArmorShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uSecondaryColor")]
    private static extern ref Vector3 ArmorSecondaryColorRef(ArmorShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uSaturation")]
    private static extern ref float ArmorSaturationRef(ArmorShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uOpacity")]
    private static extern ref float ArmorOpacityRef(ArmorShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uImage")]
    private static extern ref Asset<Texture2D>? ArmorImageRef(ArmorShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uTargetPosition")]
    private static extern ref Vector2 ArmorTargetPosRef(ArmorShaderData s);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uColor")]
    private static extern ref Vector3 ScreenColorRef(ScreenShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uSecondaryColor")]
    private static extern ref Vector3 ScreenSecondaryColorRef(ScreenShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uIntensity")]
    private static extern ref float ScreenIntensityRef(ScreenShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uTargetPosition")]
    private static extern ref Vector2 ScreenTargetPosRef(ScreenShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uDirection")]
    private static extern ref Vector2 ScreenDirectionRef(ScreenShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uProgress")]
    private static extern ref float ScreenProgressRef(ScreenShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uImageOffset")]
    private static extern ref Vector2 ScreenImageOffsetRef(ScreenShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uAssetImages")]
    private static extern ref Asset<Texture2D>?[] ScreenAssetImagesRef(ScreenShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uCustomImages")]
    private static extern ref Texture2D?[] ScreenCustomImagesRef(ScreenShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_samplerStates")]
    private static extern ref SamplerState?[] ScreenSamplerStatesRef(ScreenShaderData s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_imageScales")]
    private static extern ref Vector2[] ScreenImageScalesRef(ScreenShaderData s);

    // Non-virtual call to ShaderData.Apply() so ScreenShaderData.Apply doesn't infinitely recurse.
    private static Action<ShaderData>? _baseShaderDataApply;

    // ---- #44 Chest.UpdateChestFrames active tracker ----
    private const int MaxChests = 8000;
    private static readonly List<int> AnimatingChests = new(16);
    private static readonly bool[] IsChestTracked = new bool[MaxChests];
    private static readonly bool[] IsChestInUse = new bool[MaxChests];
    private static Chest[]? _lastChestArrayRef;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "eatingAnimationTime")]
    private static extern ref int ChestEatingTimeRef(Chest chest);

    // ---- #55 PressurePlateHelper accessor ----
    private static Vector2[]? _platePlayerLastPos;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var created = new List<IDisposable>();
        ResetState();

        var order = new DetourConfig("app.com.tmlpocket.perf.simworld", priority: 896);

        bool itemCombineOk = TryInstallItemCombineThrottle(created, order);
        int shaderParamHooks = InstallShaderParamCaches(created, order);
        bool chestOk = TryInstallChestActiveTracking(created, order);
        bool netCompressOk = TryInstallFastTileCompress(created, order);
        bool plateOk = TryInstallPressurePlateFast(created, order);
        bool surfBgOk = TryInstallUndergroundSurfaceBgSkip(created, order);

        if (created.Count > 0)
        {
            created.Insert(0, new StateResetDisposable());
            Console.WriteLine(
                $"[MobilePerfSimWorld] Active: itemCombine={(itemCombineOk ? "on" : "off")}, " +
                $"shaderParamCache={shaderParamHooks}/2, " +
                $"chestActive={(chestOk ? "on" : "off")}, " +
                $"fastTileCompress={(netCompressOk ? "on" : "off")}, " +
                $"pressurePlateFast={(plateOk ? "on" : "off")}, " +
                $"surfaceBgUgSkip={(surfBgOk ? "on" : "off")}.");
        }

        return created;
    }

    // =========================================================================
    // #33: Item.CombineWithNearbyItems resting-item throttle
    // =========================================================================

    private static bool TryInstallItemCombineThrottle(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? combine = typeof(Item).GetMethod(
                "CombineWithNearbyItems", AnyFlags, null, new[] { typeof(int) }, null);
            if (combine is null || HasExternalHooks(combine))
            {
                return false;
            }

            created.Add(new Hook(combine, (CombineNearbyHook)OnCombineWithNearbyItems, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSimWorld] itemCombine skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnCombineWithNearbyItems(CombineNearbyOrig orig, Item self, int myItemIndex)
    {
        if (self.velocity.X == 0f && self.velocity.Y == 0f &&
            ((myItemIndex + (int)Main.GameUpdateCount) & 7) != 0)
        {
            return;
        }

        orig(self, myItemIndex);
    }

    // =========================================================================
    // #43: ArmorShaderData & ScreenShaderData parameter caches + LinearClamp
    // =========================================================================

    private static int InstallShaderParamCaches(List<IDisposable> created, DetourConfig order)
    {
        int count = 0;
        try
        {
            MethodInfo? baseApply = typeof(ShaderData).GetMethod(
                nameof(ShaderData.Apply), AnyFlags, null, Type.EmptyTypes, null);
            if (baseApply is null)
            {
                return 0;
            }

            // Emit non-virtual Call to ShaderData.Apply so ScreenShaderData.Apply calls base cleanly.
            var dm = new System.Reflection.Emit.DynamicMethod(
                "SimWorld_BaseShaderDataApply",
                typeof(void),
                new[] { typeof(ShaderData) },
                typeof(ShaderData),
                skipVisibility: true);
            System.Reflection.Emit.ILGenerator il = dm.GetILGenerator();
            il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
            il.Emit(System.Reflection.Emit.OpCodes.Call, baseApply);
            il.Emit(System.Reflection.Emit.OpCodes.Ret);
            _baseShaderDataApply = (Action<ShaderData>)dm.CreateDelegate(typeof(Action<ShaderData>));

            Type armorType = typeof(ArmorShaderData);
            MethodInfo? armorApply = armorType.GetMethod(
                nameof(ArmorShaderData.Apply), AnyFlags, null, new[] { typeof(Entity), typeof(DrawData?) }, null);
            MethodInfo? armorFast = typeof(SimulationAndWorldFastPathPatch).GetMethod(
                nameof(TryFastArmorShaderApply), AnyFlags, null, new[] { typeof(ArmorShaderData), typeof(Entity), typeof(DrawData?) }, null);
            if (armorApply is not null && armorFast is not null &&
                armorType.GetField("_uColor", AnyFlags) is not null &&
                armorType.GetField("_uSecondaryColor", AnyFlags) is not null &&
                armorType.GetField("_uSaturation", AnyFlags) is not null &&
                armorType.GetField("_uOpacity", AnyFlags) is not null &&
                armorType.GetField("_uImage", AnyFlags) is not null &&
                armorType.GetField("_uTargetPosition", AnyFlags) is not null)
            {
                GuardedHookResult res = IlConflictGuard.TryInstallFastPathILHook(
                    "SimWorld.ArmorShaderApplyFast", armorApply, armorFast, config: order);
                if (res.Hook is not null)
                {
                    created.Add(res.Hook);
                    count++;
                }
            }

            Type screenType = typeof(ScreenShaderData);
            MethodInfo? screenApply = screenType.GetMethod(
                nameof(ScreenShaderData.Apply), AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? screenFast = typeof(SimulationAndWorldFastPathPatch).GetMethod(
                nameof(TryFastScreenShaderApply), AnyFlags, null, new[] { typeof(ScreenShaderData) }, null);
            if (screenApply is not null && screenFast is not null &&
                screenType.GetField("_uColor", AnyFlags) is not null &&
                screenType.GetField("_uSecondaryColor", AnyFlags) is not null &&
                screenType.GetField("_uIntensity", AnyFlags) is not null &&
                screenType.GetField("_uTargetPosition", AnyFlags) is not null &&
                screenType.GetField("_uDirection", AnyFlags) is not null &&
                screenType.GetField("_uProgress", AnyFlags) is not null &&
                screenType.GetField("_uImageOffset", AnyFlags) is not null &&
                screenType.GetField("_uAssetImages", AnyFlags) is not null &&
                screenType.GetField("_uCustomImages", AnyFlags) is not null &&
                screenType.GetField("_samplerStates", AnyFlags) is not null &&
                screenType.GetField("_imageScales", AnyFlags) is not null)
            {
                GuardedHookResult res = IlConflictGuard.TryInstallFastPathILHook(
                    "SimWorld.ScreenShaderApplyFast", screenApply, screenFast, config: order);
                if (res.Hook is not null)
                {
                    created.Add(res.Hook);
                    count++;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSimWorld] shaderParamCache skipped: {ex.Message}");
        }

        return count;
    }

    private static bool TryFastArmorShaderApply(ArmorShaderData self, Entity? entity, DrawData? drawData)
    {
        Effect? shader = self.Shader;
        if (shader is null)
        {
            return false;
        }

        ArmorParamCache p = ArmorParamCaches.GetValue(shader, static e => new ArmorParamCache(e));
        p.UColor?.SetValue(ArmorColorRef(self));
        p.USaturation?.SetValue(ArmorSaturationRef(self));
        p.USecondaryColor?.SetValue(ArmorSecondaryColorRef(self));
        p.UTime?.SetValue(Main.GlobalTimeWrappedHourly);
        p.UOpacity?.SetValue(ArmorOpacityRef(self));
        p.UTargetPosition?.SetValue(ArmorTargetPosRef(self));

        if (drawData.HasValue)
        {
            DrawData value = drawData.Value;
            Vector4 src = value.sourceRect.HasValue
                ? new Vector4(value.sourceRect.Value.X, value.sourceRect.Value.Y, value.sourceRect.Value.Width, value.sourceRect.Value.Height)
                : new Vector4(0f, 0f, value.texture.Width, value.texture.Height);
            p.USourceRect?.SetValue(src);
            p.ULegacyArmorSourceRect?.SetValue(src);
            p.UWorldPosition?.SetValue(Main.screenPosition + value.position);
            Vector2 texSize = new Vector2(value.texture.Width, value.texture.Height);
            p.UImageSize0?.SetValue(texSize);
            p.ULegacyArmorSheetSize?.SetValue(texSize);
            bool flipH = (value.effect & SpriteEffects.FlipHorizontally) != 0;
            p.URotation?.SetValue(flipH ? -value.rotation : value.rotation);
            p.UDirection?.SetValue(flipH ? -1 : 1);
        }
        else
        {
            Vector4 src = new Vector4(0f, 0f, 4f, 4f);
            p.USourceRect?.SetValue(src);
            p.ULegacyArmorSourceRect?.SetValue(src);
            p.URotation?.SetValue(0f);
        }

        Asset<Texture2D>? img = ArmorImageRef(self);
        if (img is not null)
        {
            Main.graphics.GraphicsDevice.Textures[1] = img.Value;
            p.UImageSize1?.SetValue(new Vector2(img.Width(), img.Height()));
        }

        if (entity is not null)
        {
            p.UDirection?.SetValue((float)entity.direction);
            if (entity is Player player)
            {
                Rectangle bf = player.bodyFrame;
                p.ULegacyArmorSourceRect?.SetValue(new Vector4(bf.X, bf.Y, bf.Width, bf.Height));
                p.ULegacyArmorSheetSize?.SetValue(new Vector2(40f, 1120f));
            }
        }

        self.Apply();
        return true;
    }

    private static bool TryFastScreenShaderApply(ScreenShaderData self)
    {
        Effect? shader = self.Shader;
        if (shader is null || _baseShaderDataApply is null)
        {
            return false;
        }

        ScreenParamCache p = ScreenParamCaches.GetValue(shader, static e => new ScreenParamCache(e));
        Vector2 zoom = Main.GameViewMatrix.Zoom;
        Vector2 offScreen = new Vector2(Main.offScreenRange, Main.offScreenRange);
        Vector2 screenSize = new Vector2(Main.screenWidth, Main.screenHeight);
        Vector2 screenRes = screenSize / zoom;
        Vector2 screenPos = Main.screenPosition + screenSize * 0.5f * (Vector2.One - Vector2.One / zoom);

        p.UColor?.SetValue(ScreenColorRef(self));
        p.UOpacity?.SetValue(self.CombinedOpacity);
        p.USecondaryColor?.SetValue(ScreenSecondaryColorRef(self));
        p.UTime?.SetValue(Main.GlobalTimeWrappedHourly);
        p.UScreenResolution?.SetValue(screenRes);
        p.UScreenPosition?.SetValue(screenPos - offScreen);
        p.UTargetPosition?.SetValue(ScreenTargetPosRef(self) - offScreen);
        p.UImageOffset?.SetValue(ScreenImageOffsetRef(self));
        p.UIntensity?.SetValue(ScreenIntensityRef(self));
        p.UProgress?.SetValue(ScreenProgressRef(self));
        p.UDirection?.SetValue(ScreenDirectionRef(self));
        p.UZoom?.SetValue(zoom);

        Asset<Texture2D>?[] assetImages = ScreenAssetImagesRef(self);
        Texture2D?[] customImages = ScreenCustomImagesRef(self);
        SamplerState?[] samplers = ScreenSamplerStatesRef(self);
        Vector2[] scales = ScreenImageScalesRef(self);
        GraphicsDevice gd = Main.graphics.GraphicsDevice;

        int imgLen = Math.Min(assetImages.Length, 3);
        for (int i = 0; i < imgLen; i++)
        {
            Texture2D? tex = customImages[i];
            Asset<Texture2D>? asset = assetImages[i];
            if (asset is not null && asset.IsLoaded)
            {
                tex = asset.Value;
            }

            if (tex is not null)
            {
                gd.Textures[i + 1] = tex;
                int w = tex.Width;
                int h = tex.Height;
                SamplerState? customSampler = samplers[i];
                if (customSampler is not null)
                {
                    gd.SamplerStates[i + 1] = customSampler;
                }
                else if (Utils.IsPowerOfTwo(w) && Utils.IsPowerOfTwo(h))
                {
                    gd.SamplerStates[i + 1] = SamplerState.LinearWrap;
                }
                else
                {
                    gd.SamplerStates[i + 1] = SamplerState.LinearClamp;
                }

                p.UImageSize[i]?.SetValue(new Vector2(w, h) * scales[i]);
            }
        }

        _baseShaderDataApply(self);
        return true;
    }

    // =========================================================================
    // #44: Active-chest tracking for Chest.UpdateChestFrames
    // =========================================================================

    private static bool TryInstallChestActiveTracking(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type chestType = typeof(Chest);
            MethodInfo? updateFrames = chestType.GetMethod(
                nameof(Chest.UpdateChestFrames), AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? askEat = chestType.GetMethod(
                nameof(Chest.AskForChestToEatItem), AnyFlags, null, new[] { typeof(Vector2), typeof(int) }, null);
            if (updateFrames is null || HasExternalHooks(updateFrames) ||
                chestType.GetField("eatingAnimationTime", AnyFlags) is null)
            {
                return false;
            }

            created.Add(new Hook(updateFrames, (VoidHook)OnUpdateChestFrames, order));
            if (askEat is not null)
            {
                created.Add(new Hook(askEat, (AskEatHook)OnAskForChestToEatItem, order));
            }

            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSimWorld] chestActive skipped: {ex.Message}");
            return false;
        }
    }

    private static void TrackChestIndex(int idx)
    {
        if ((uint)idx < MaxChests && !IsChestTracked[idx])
        {
            IsChestTracked[idx] = true;
            AnimatingChests.Add(idx);
        }
    }

    private static void OnAskForChestToEatItem(AskEatOrig orig, Vector2 worldPosition, int duration)
    {
        orig(worldPosition, duration);
        int idx = Chest.FindChest((int)worldPosition.X / 16, (int)worldPosition.Y / 16);
        if (idx >= 0)
        {
            TrackChestIndex(idx);
        }
    }

    private static void OnUpdateChestFrames(VoidOrig orig)
    {
        Chest[]? chests = Main.chest;
        if (chests is null)
        {
            return;
        }

        if (!ReferenceEquals(chests, _lastChestArrayRef))
        {
            _lastChestArrayRef = chests;
            AnimatingChests.Clear();
            Array.Clear(IsChestTracked, 0, IsChestTracked.Length);
            int scanLen = Math.Min(chests.Length, MaxChests);
            for (int i = 0; i < scanLen; i++)
            {
                Chest? c = chests[i];
                if (c is not null && (c.frameCounter != 0 || c.frame != 0 || ChestEatingTimeRef(c) > 0))
                {
                    TrackChestIndex(i);
                }
            }
        }

        int playerCount = Main.netMode == 0 ? 1 : 255;
        Player[] players = Main.player;
        int openCount = 0;
        Span<int> openIds = stackalloc int[16];
        for (int i = 0; i < playerCount; i++)
        {
            int pIdx = Main.netMode == 0 ? Main.myPlayer : i;
            Player p = players[pIdx];
            if (p is not null && p.active)
            {
                int cIdx = p.chest;
                if ((uint)cIdx < MaxChests)
                {
                    if (!IsChestInUse[cIdx])
                    {
                        IsChestInUse[cIdx] = true;
                        if (openCount < openIds.Length) openIds[openCount] = cIdx;
                        openCount++;
                    }
                    TrackChestIndex(cIdx);
                }
            }
        }

        for (int k = AnimatingChests.Count - 1; k >= 0; k--)
        {
            int idx = AnimatingChests[k];
            Chest? chest = (uint)idx < (uint)chests.Length ? chests[idx] : null;
            if (chest is null)
            {
                IsChestTracked[idx] = false;
                AnimatingChests.RemoveAt(k);
                continue;
            }

            bool inUse = IsChestInUse[idx];
            if (inUse) chest.frameCounter++;
            else chest.frameCounter--;

            ref int eatTime = ref ChestEatingTimeRef(chest);
            if (eatTime == 9 && chest.frame == 1)
            {
                SoundEngine.PlaySound(SoundID.Grab, new Vector2(chest.x * 16 + 16, chest.y * 16 + 16));
            }
            if (eatTime > 0) eatTime--;
            if (chest.frameCounter < eatTime) chest.frameCounter = eatTime;
            if (chest.frameCounter < 0) chest.frameCounter = 0;
            if (chest.frameCounter > 10) chest.frameCounter = 10;

            if (chest.frameCounter == 0) chest.frame = 0;
            else if (chest.frameCounter == 10) chest.frame = 2;
            else chest.frame = 1;

            if (!inUse && chest.frameCounter == 0 && eatTime == 0)
            {
                IsChestTracked[idx] = false;
                AnimatingChests.RemoveAt(k);
            }
        }

        if (openCount <= openIds.Length)
        {
            for (int i = 0; i < openCount; i++) IsChestInUse[openIds[i]] = false;
        }
        else
        {
            Array.Clear(IsChestInUse, 0, IsChestInUse.Length);
        }
    }

    // =========================================================================
    // #48: Native zlib-ng DeflateStream for NetMessage.CompressTileBlock
    // =========================================================================

    private static bool TryInstallFastTileCompress(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? compress = typeof(NetMessage).GetMethod(
                nameof(NetMessage.CompressTileBlock),
                AnyFlags,
                null,
                new[] { typeof(int), typeof(int), typeof(short), typeof(short), typeof(Stream) },
                null);
            if (compress is null || HasExternalHooks(compress))
            {
                return false;
            }

            created.Add(new Hook(compress, (CompressTileBlockHook)OnCompressTileBlock, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSimWorld] fastTileCompress skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnCompressTileBlock(
        CompressTileBlockOrig orig, int xStart, int yStart, short width, short height, Stream stream)
    {
        using var deflate = new DeflateStream(stream, CompressionLevel.Fastest, leaveOpen: true);
        using var writer = new BinaryWriter(deflate, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write(xStart);
        writer.Write(yStart);
        writer.Write(width);
        writer.Write(height);
        NetMessage.CompressTileBlock_Inner(writer, xStart, yStart, width, height);
    }

    // =========================================================================
    // #55: Zero-alloc PressurePlateHelper.UpdatePlayerPosition fast path
    // =========================================================================

    private static bool TryInstallPressurePlateFast(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            FieldInfo? lastPosField = typeof(PressurePlateHelper).GetField("PlayerLastPosition", AnyFlags);
            MethodInfo? updatePos = typeof(PressurePlateHelper).GetMethod(
                nameof(PressurePlateHelper.UpdatePlayerPosition), AnyFlags, null, new[] { typeof(Player) }, null);
            if (lastPosField?.GetValue(null) is not Vector2[] lastPosArr ||
                updatePos is null || HasExternalHooks(updatePos))
            {
                return false;
            }

            _platePlayerLastPos = lastPosArr;
            created.Add(new Hook(updatePos, (PressurePlateHook)OnUpdatePressurePlatePosition, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSimWorld] pressurePlateFast skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnUpdatePressurePlatePosition(PressurePlateOrig orig, Player player)
    {
        Vector2[]? lastPosArr = _platePlayerLastPos;
        if (lastPosArr is null || player is null)
        {
            orig(player!);
            return;
        }

        int who = player.whoAmI;
        if ((uint)who >= (uint)lastPosArr.Length)
        {
            orig(player);
            return;
        }

        Vector2 lastPos = lastPosArr[who];
        Vector2 curPos = player.position;
        if (lastPos == curPos)
        {
            return;
        }

        if (!HasPressurePlateInBox(lastPos, player.width, player.height) &&
            !HasPressurePlateInBox(curPos, player.width, player.height))
        {
            lastPosArr[who] = curPos;
            return;
        }

        orig(player);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasPressurePlateInBox(Vector2 pos, int width, int height)
    {
        int minX = Math.Max(0, (int)((pos.X + 1f) / 16f));
        int maxX = Math.Min(Main.maxTilesX - 1, (int)((pos.X + width - 1f) / 16f));
        int minY = Math.Max(0, (int)((pos.Y + 1f) / 16f));
        int maxY = Math.Min(Main.maxTilesY - 1, (int)((pos.Y + height - 1f) / 16f));
        Tilemap tilemap = Main.tile;
        int[] plates = TileID.Sets.PressurePlate;

        for (int x = minX; x <= maxX; x++)
        {
            for (int y = minY; y <= maxY; y++)
            {
                Tile t = tilemap[x, y];
                if (t.HasTile && plates[t.TileType] == -3)
                {
                    return true;
                }
            }
        }

        return false;
    }

    // =========================================================================
    // #58: Main.DrawSurfaceBG deep-underground early exit
    // =========================================================================

    private static bool TryInstallUndergroundSurfaceBgSkip(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? drawSurfaceBg = typeof(Main).GetMethod("DrawSurfaceBG", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? trySkip = typeof(SimulationAndWorldFastPathPatch).GetMethod(
                nameof(TrySkipDrawSurfaceBG), AnyFlags, null, new[] { typeof(Main) }, null);
            if (drawSurfaceBg is null || trySkip is null || HasExternalHooks(drawSurfaceBg))
            {
                return false;
            }

            GuardedHookResult res = IlConflictGuard.TryInstallFastPathILHook(
                "SimWorld.DrawSurfaceBgSkip", drawSurfaceBg, trySkip, config: order);
            if (res.Hook is null)
            {
                return false;
            }

            created.Add(res.Hook);
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfSimWorld] surfaceBgUgSkip skipped: {ex.Message}");
            return false;
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_activeSkies")]
    private static extern ref LinkedList<CustomSky> ActiveSkies(SkyManager manager);

    internal static bool CanSkipSurfaceSky(float topY, double worldSurface, int activeSkies) =>
        activeSkies == 0 && topY > worldSurface * 16.0 + 400.0;

    private static bool TrySkipDrawSurfaceBG(Main self)
    {
        if (Main.gameMenu ||
            Main.remixWorld ||
            WorldGen.remixWorldGen ||
            Main.invasionType == 4 ||
            Main.shimmerAlpha != 0f ||
            Main.worldSurface <= 0.0)
        {
            return false;
        }

        float topY = Main.screenPosition.Y;
        if (Main.Camera is not null && Main.Camera.ScaledSize.Y > 0f && Main.Camera.ScaledPosition.Y < topY)
        {
            topY = Main.Camera.ScaledPosition.Y;
        }

        return CanSkipSurfaceSky(topY, Main.worldSurface,
            SkyManager.Instance is { } manager ? ActiveSkies(manager).Count : 0);
    }

    // ---- Helpers & cleanup ------------------------------------------------------------------

    private static bool HasExternalHooks(MethodInfo method)
    {
        IlInspectionResult info = IlConflictGuard.Inspect(method);
        return info.HasExternalDetours || info.HasExternalILHooks;
    }

    internal static void OnWorldUnload() => ResetState();

    private static void ResetState()
    {
        AnimatingChests.Clear();
        Array.Clear(IsChestTracked, 0, IsChestTracked.Length);
        Array.Clear(IsChestInUse, 0, IsChestInUse.Length);
        _lastChestArrayRef = null;
        _platePlayerLastPos = null;
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
