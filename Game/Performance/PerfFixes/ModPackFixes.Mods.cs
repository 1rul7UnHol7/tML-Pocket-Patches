using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using ReLogic.Content;
using Terraria;
using Terraria.GameContent;
using Terraria.Graphics.Light;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.UI;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;
using EmitOpCodes = System.Reflection.Emit.OpCodes;

namespace MobileLauncher.Patches.Performance.PerfFixes;

/// <summary>
/// Ported PerformanceFixes optimizations for Fargo's mods (Fargowiltas, FargowiltasSouls, FargowiltasCrossmod),
/// BannerBoost, MagicStorage, RecipeBrowser, RealisticSky, StarsAbove, OmniSwing, ThrowerUnification,
/// MasomodeEX, HighFPSSupport, and tModLoader's <see cref="EquipLoader"/>.
/// </summary>
internal static class ModPackFixesOtherMods
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    // ---- OmniSwingCache ----
    private const uint OmniSwingLifetime = 300u;
    private static readonly Dictionary<int, bool?> OmniSwingMap = new();
    private static uint _omniSwingStamp;

    // ---- CandleFilter ----
    private static bool[] _isCandle = Array.Empty<bool>();

    // ---- ShrapnelScan ----
    private static int _shrapnelType = -1;
    private static uint _shrapnelCheckedAt = uint.MaxValue;
    private static bool _anyShrapnel;

    // ---- BuffBarFastPath (Fargowiltas) ----
    private static Func<bool>? _fargoHideUnlimited;

    // ---- ConstantGetters ----
    private static readonly (string Mod, string Type, string Property)[] ConstantGetterTargets =
    {
        ("CalamityMod", "CalamityMod.NPCs.CalamityDrawParameterNPC", "MiracleBlightExcludedNPCs"),
        ("FargowiltasSouls", "FargowiltasSouls.Core.Globals.FargoSoulsGlobalNPC", "IllegalLootMultiplierNPCs"),
        ("FargowiltasSouls", "FargowiltasSouls.Content.Projectiles.EModeGlobalProjectile", "FancySwings"),
        ("BannerBoost", "BannerBoost.FargoGlobalNPC", "zombieIds"),
    };
    private static readonly object?[] ConstantGetterValues = new object?[ConstantGetterTargets.Length];

    // ---- InlineIdArrays (FargowiltasCrossmod) ----
    private static readonly int[]?[] InlineArrays = new int[]?[16];

    // ---- DlcPreAiConstants (FargowiltasCrossmod) ----
    private sealed record ParsedVersion(string Text, Version Value);
    private static ParsedVersion? _lastParsedVersion;
    [ThreadStatic]
    private static List<int>? _reusedDlcIntList;

    // ---- StorageGlowmask (MagicStorage) ----
    private static readonly Dictionary<int, Asset<Texture2D>> StorageGlowmaskCache = new();

    // ---- EquipSlotCache ----
    private sealed class EquipKeyComparer : IEqualityComparer<(Mod, string, EquipType)>
    {
        public bool Equals((Mod, string, EquipType) a, (Mod, string, EquipType) b) =>
            ReferenceEquals(a.Item1, b.Item1) && a.Item3 == b.Item3 && string.Equals(a.Item2, b.Item2, StringComparison.Ordinal);

        public int GetHashCode((Mod, string, EquipType) k) =>
            HashCode.Combine(RuntimeHelpers.GetHashCode(k.Item1), StringComparer.Ordinal.GetHashCode(k.Item2), (int)k.Item3);
    }

    private static readonly Dictionary<(Mod, string, EquipType), int> EquipSlots = new(new EquipKeyComparer());
    private static readonly Dictionary<(Mod, string, EquipType), EquipTexture> EquipTextures = new(new EquipKeyComparer());

    // ---- AstralZoneRead (RealisticSky + CalamityMod) ----
    private static Func<Player, bool>? _zoneAstral;

    // ---- RealisticSkyClouds ----
    private static long _skyCloudLastTs;

    // ---- DialogueArchiveCheck (StarsAbove) ----
    private static ModPlayer? _starsArchiveTemplate;
    private static Func<object, IList>? _starsIdle, _starsBoss, _starsWeapon;
    private static Func<object, int>? _starsDialogueId;

    // ---- BestiaryWhenShown (RecipeBrowser) ----
    private static Func<bool>? _rbBestiaryHidden;

    // ---- RecipeBrowserGrid ----
    private sealed class GridSeen
    {
        public bool Valid, Moved, Quiet;
        public int Still, Children, Count;
        public float Left, Top;
        public readonly float[] Frame = new float[17];
        public UIElement[] Items = Array.Empty<UIElement>();
        public float[] Sizes = Array.Empty<float>();
    }

    private sealed class GridShown
    {
        public readonly List<UIElement> Drawn = new();
        public List<UIElement>? Source;
        public int Count, Version;
        public bool Valid;
    }

    private static readonly ConditionalWeakTable<UIElement, GridShown> RbShownBy = new();
    private static readonly ConditionalWeakTable<UIElement, GridSeen> RbLastSeen = new();
    private static readonly Dictionary<Type, (FieldInfo Items, FieldInfo Inner)> RbGridFields = new();
    private static readonly float[] RbFrameScratch = new float[17];
    private static Action<UIElement, float, float>? _rbMoveOne;
    private static Func<UIElement, List<UIElement>>? _rbChildrenOf;
    private static Func<List<UIElement>, int>? _rbListVersionOf;

    // ---- ThrowerAllowedMods ----
    private static object? _throwerAllowedMods;

    // ---- WorldDataThrottle (MasomodeEX) ----
    private static Func<long>? _masoState;
    private static long _masoLastState = long.MinValue;
    private static uint _masoLastSent;

    // ---- SteadyLight (HighFPSSupport) ----
    private sealed class LightBucket
    {
        public long Tick = -1L;
        public readonly Dictionary<long, Vector3> Lights = new();
    }

    private delegate void LightAddOrig(LightingEngine self, int x, int y, Vector3 color);
    private delegate void LightAddHook(LightAddOrig orig, LightingEngine self, int x, int y, Vector3 color);
    private delegate void LightEngineOrig(LightingEngine self);
    private delegate void LightEngineHook(LightEngineOrig orig, LightingEngine self);

    private static readonly LightBucket?[] SteadyBuckets = new LightBucket?[8];
    private static readonly List<(int X, int Y, Vector3 Color)> SteadyOffThread = new();
    private static long _steadyLastApplied = -1L;
    private static bool _steadyActive;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_workingLightMap")]
    private static extern ref LightMap SteadyWorkingMap(LightingEngine engine);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_workingProcessedArea")]
    private static extern ref Rectangle SteadyWorkingArea(LightingEngine engine);

    internal static int Install(List<IDisposable> created, DetourConfig order)
    {
        int count = 0;
        count += ModPackFixesCoordinator.Try("OmniSwing.Cache", () => ApplyOmniSwingCache(created, order));
        count += ModPackFixesCoordinator.Try("FargoDLC.CandleFilter", () => ApplyCandleFilter(created, order));
        count += ModPackFixesCoordinator.Try("FargoSouls.ShrapnelScan", () => ApplyShrapnelScan(created, order));
        count += ModPackFixesCoordinator.Try("Fargo.BuffBarFastPath", () => ApplyBuffBarFastPath(created, order));
        count += ModPackFixesCoordinator.Try("ModPacks.ConstantGetters", () => ApplyConstantGetters(created, order));
        count += ModPackFixesCoordinator.Try("FargoDLC.InlineIdArrays", () => ApplyInlineIdArrays(created, order));
        count += ModPackFixesCoordinator.Try("FargoDLC.PreAiConstants", () => ApplyDlcPreAiConstants(created, order));
        count += ModPackFixesCoordinator.Try("FargoDLC.PerforatorSync", () => ApplyPerforatorSync(created, order));
        count += ModPackFixesCoordinator.Try("MagicStorage.Glowmask", () => ApplyStorageGlowmask(created, order));
        count += ModPackFixesCoordinator.Try("tML.EquipSlotCache", () => ApplyEquipSlotCache(created, order));
        count += ModPackFixesCoordinator.Try("RealisticSky.AstralZone", () => ApplyAstralZoneRead(created, order));
        count += ModPackFixesCoordinator.Try("RealisticSky.Clouds", () => ApplyRealisticSkyClouds(created, order));
        count += ModPackFixesCoordinator.Try("StarsAbove.DialogueArchive", () => ApplyDialogueArchiveCheck(created, order));
        count += ModPackFixesCoordinator.Try("RecipeBrowser.BestiaryWhenShown", () => ApplyBestiaryWhenShown(created, order));
        count += ModPackFixesCoordinator.Try("RecipeBrowser.Grid", () => ApplyRecipeBrowserGrid(created, order));
        count += ModPackFixesCoordinator.Try("ThrowerUnification.AllowedMods", () => ApplyThrowerAllowedMods(created, order));
        count += ModPackFixesCoordinator.Try("MasomodeEX.WorldDataThrottle", () => ApplyWorldDataThrottle(created, order));
        count += ModPackFixesCoordinator.Try("HighFPSSupport.TileChanges", () => ApplyHighFpsTileChanges(created, order));
        count += ModPackFixesCoordinator.Try("HighFPSSupport.SteadyLight", () => ApplySteadyLight(created, order));
        return count;
    }

    internal static void OnWorldUnload() => ForgetSteadyLight();

    internal static void Clear()
    {
        OmniSwingMap.Clear();
        _isCandle = Array.Empty<bool>();
        _shrapnelType = -1;
        _shrapnelCheckedAt = uint.MaxValue;
        _fargoHideUnlimited = null;
        Array.Clear(ConstantGetterValues);
        Array.Clear(InlineArrays);
        _lastParsedVersion = null;
        _reusedDlcIntList = null;
        StorageGlowmaskCache.Clear();
        EquipSlots.Clear();
        EquipTextures.Clear();
        _zoneAstral = null;
        _skyCloudLastTs = 0L;
        _starsArchiveTemplate = null;
        _starsIdle = _starsBoss = _starsWeapon = null;
        _starsDialogueId = null;
        _rbBestiaryHidden = null;
        RbLastSeen.Clear();
        RbShownBy.Clear();
        RbGridFields.Clear();
        _rbMoveOne = null;
        _rbChildrenOf = null;
        _rbListVersionOf = null;
        _throwerAllowedMods = null;
        _masoState = null;
        _masoLastState = long.MinValue;
        _steadyActive = false;
        ForgetSteadyLight();
    }

    // ---- 1. OmniSwingCache ----
    private static bool ApplyOmniSwingCache(List<IDisposable> created, DetourConfig order)
    {
        MethodInfo? target = ModPackFixesCoordinator.FindMethod("OmniSwing", "OmniSwing.SwingHandler", "ShouldForceAutoSwing", new[] { typeof(Item) });
        if (target is null || target.ReturnType != typeof(bool?)) return false;

        created.Add(new Hook(target, (Func<Func<Item, bool?>, Item, bool?>)((orig, item) =>
        {
            if (item is null || !Program.IsMainThread) return orig(item!);
            if (Main.GameUpdateCount - _omniSwingStamp >= OmniSwingLifetime)
            {
                OmniSwingMap.Clear();
                _omniSwingStamp = Main.GameUpdateCount;
            }
            if (OmniSwingMap.TryGetValue(item.type, out bool? res)) return res;
            res = orig(item);
            OmniSwingMap[item.type] = res;
            return res;
        }), order));
        return true;
    }

    // ---- 2. CandleFilter ----
    private static bool ApplyCandleFilter(List<IDisposable> created, DetourConfig order)
    {
        MethodInfo? target = ModPackFixesCoordinator.FindMethod("FargowiltasCrossmod", "FargowiltasCrossmod.Core.Calamity.Globals.CalDLCTileChanges", "NearbyEffects",
            new[] { typeof(int), typeof(int), typeof(int), typeof(bool) });
        if (target is null) return false;

        bool[] candles = new bool[TileLoader.TileCount];
        foreach (string name in new[] { "BlueCandle", "PurpleCandle", "PinkCandle", "YellowCandle" })
        {
            if (!ModContent.TryFind<ModTile>("CalamityMod", name, out ModTile tile)) return false;
            candles[tile.Type] = true;
        }
        _isCandle = candles;

        created.Add(new ILHook(target, il =>
        {
            var c = new ILCursor(il);
            ILLabel proceed = c.DefineLabel();
            c.Emit(CecilOpCodes.Ldarg_3);
            c.Emit(CecilOpCodes.Call, il.Import(typeof(ModPackFixesOtherMods).GetMethod(nameof(IsCalamityCandle), AnyFlags)!));
            c.Emit(CecilOpCodes.Brtrue, proceed);
            c.Emit(CecilOpCodes.Ret);
            c.MarkLabel(proceed);
        }, order));
        return true;
    }

    private static bool IsCalamityCandle(int type) => (uint)type < (uint)_isCandle.Length && _isCandle[type];

    // ---- 3. ShrapnelScan ----
    // This optimization skips the entire override. Only the reviewed 1.7.3.9 body
    // draws shrapnel alone. Returnal inherits GlobalNPC.PostDraw instead.
    internal static MethodInfo? ShrapnelDrawTarget(Type? globalNpc, Version version) =>
        version == new Version(1, 7, 3, 9)
            ? globalNpc?.GetMethod(nameof(GlobalNPC.PostDraw),
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly, null,
                [typeof(NPC), typeof(SpriteBatch), typeof(Vector2), typeof(Color)], null)
            : null;

    private static bool ApplyShrapnelScan(List<IDisposable> created, DetourConfig order)
    {
        if (Main.dedServ || !ModLoader.TryGetMod("FargowiltasSouls", out Mod souls)) return false;
        MethodInfo? target = ShrapnelDrawTarget(souls.Code?.GetType("FargowiltasSouls.Core.Globals.FargoSoulsGlobalNPC"), souls.Version);
        if (target is null || !ModContent.TryFind<ModProjectile>("FargowiltasSouls", "BaronTuskShrapnel", out ModProjectile shrapnel)) return false;

        _shrapnelType = shrapnel.Type;
        created.Add(new ILHook(target, il =>
        {
            var c = new ILCursor(il);
            ILLabel proceed = c.DefineLabel();
            c.Emit(CecilOpCodes.Call, il.Import(typeof(ModPackFixesOtherMods).GetMethod(nameof(MayHaveBaronShrapnel), AnyFlags)!));
            c.Emit(CecilOpCodes.Brtrue, proceed);
            c.Emit(CecilOpCodes.Ret);
            c.MarkLabel(proceed);
        }, order));
        return true;
    }

    private static bool MayHaveBaronShrapnel()
    {
        if (_shrapnelType < 0) return true;
        if (_shrapnelCheckedAt != Main.GameUpdateCount)
        {
            _shrapnelCheckedAt = Main.GameUpdateCount;
            _anyShrapnel = false;
            foreach (Projectile p in Main.ActiveProjectiles)
            {
                if (p.type == _shrapnelType && p.owner == Main.myPlayer)
                {
                    _anyShrapnel = true;
                    break;
                }
            }
        }
        return _anyShrapnel;
    }

    // ---- 4. BuffBarFastPath (Fargowiltas) ----
    private static bool ApplyBuffBarFastPath(List<IDisposable> created, DetourConfig order)
    {
        if (Main.dedServ || !ModLoader.TryGetMod("Fargowiltas", out Mod fargo) || fargo.Code is null) return false;
        Type? cfgType = fargo.Code.GetType("Fargowiltas.Common.Configs.FargoClientConfig");
        FieldInfo? instance = cfgType?.GetField("Instance", BindingFlags.Static | BindingFlags.Public);
        FieldInfo? hide = cfgType?.GetField("HideUnlimitedBuffs", BindingFlags.Instance | BindingFlags.Public);
        MethodInfo? target = fargo.Code.GetType("Fargowiltas.Buffs.FargoGlobalBuff")?.GetMethod("InterfaceResourcesCheck", BindingFlags.Static | BindingFlags.Public);
        if (instance is null || hide?.FieldType != typeof(bool) || target is null) return false;

        ParameterInfo[] ps = target.GetParameters();
        if (ps.Length != 2 || ps[0].ParameterType != typeof(On_Main.orig_DrawInterface_Resources_Buffs) || ps[1].ParameterType != typeof(Main))
        {
            return false;
        }

        _fargoHideUnlimited = Expression.Lambda<Func<bool>>(
            Expression.Condition(
                Expression.Equal(Expression.Field(null, instance), Expression.Constant(null, instance.FieldType)),
                Expression.Constant(true),
                Expression.Field(Expression.Field(null, instance), hide))).Compile();

        created.Add(new ILHook(target, il =>
        {
            var c = new ILCursor(il);
            ILLabel fallback = c.DefineLabel();
            c.Emit(CecilOpCodes.Ldarg_0);
            c.Emit(CecilOpCodes.Ldarg_1);
            c.Emit(CecilOpCodes.Call, il.Import(typeof(ModPackFixesOtherMods).GetMethod(nameof(DrawFargoBuffsDirectly), AnyFlags)!));
            c.Emit(CecilOpCodes.Brfalse, fallback);
            c.Emit(CecilOpCodes.Ret);
            c.MarkLabel(fallback);
        }, order));
        return true;
    }

    private static bool DrawFargoBuffsDirectly(On_Main.orig_DrawInterface_Resources_Buffs? orig, Main self)
    {
        if (_fargoHideUnlimited is null || orig is null || !BuffsNeedNoFargoChange(_fargoHideUnlimited())) return false;
        orig(self);
        return true;
    }

    private static bool BuffsNeedNoFargoChange(bool hideUnlimited)
    {
        Player p = Main.LocalPlayer;
        int[]? types = p.buffType;
        int[]? times = p.buffTime;
        if (types is null || times is null || types.Length != times.Length || types.Length < Player.MaxBuffs) return false;

        bool ended = false;
        for (int i = 0; i < types.Length; i++)
        {
            bool empty = types[i] == 0;
            if (empty != (times[i] == 0)) return false;
            if (empty) { ended = true; continue; }
            if (ended) return false;
            if (i < Player.MaxBuffs && hideUnlimited && times[i] <= 2 &&
                (!Main.debuff[types[i]] || types[i] == 25) &&
                !Main.buffNoTimeDisplay[types[i]] && !BuffID.Sets.TimeLeftDoesNotDecrease[types[i]])
            {
                return false;
            }
        }
        return true;
    }

    // ---- 5. ConstantGetters ----
    private static bool ApplyConstantGetters(List<IDisposable> created, DetourConfig order)
    {
        MethodInfo getter = typeof(ModPackFixesOtherMods).GetMethod(nameof(GetConstantValue), AnyFlags)!;
        int patched = 0;
        for (int i = 0; i < ConstantGetterTargets.Length; i++)
        {
            var (modName, typeName, propName) = ConstantGetterTargets[i];
            if (!ModLoader.TryGetMod(modName, out Mod mod) || mod.Code is null) continue;
            MethodInfo? get = mod.Code.GetType(typeName)?.GetProperty(propName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetMethod;
            if (get is null || !get.IsStatic || get.GetParameters().Length != 0) continue;

            int slot = i;
            ConstantGetterValues[slot] = null;
            GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                $"PerfFixes.ConstGetter.{propName}",
                get,
                il =>
                {
                    if (!BuildsConstantCollection(il)) return false;
                    object? cached;
                    try
                    {
                        cached = get.Invoke(null, null);
                    }
                    catch
                    {
                        return false;
                    }
                    if (cached is null) return false;
                    ConstantGetterValues[slot] = cached;
                    var c = new ILCursor(il);
                    c.Emit(CecilOpCodes.Ldc_I4, slot);
                    c.Emit(CecilOpCodes.Call, il.Import(getter));
                    c.Emit(CecilOpCodes.Castclass, il.Import(get.ReturnType));
                    c.Emit(CecilOpCodes.Ret);
                    return true;
                },
                config: order);

            if (res.Hook is not null)
            {
                created.Add(res.Hook);
                patched++;
            }
            else
            {
                ConstantGetterValues[slot] = null;
            }
        }
        return patched > 0;
    }

    private static object? GetConstantValue(int slot) => ConstantGetterValues[slot];

    internal static bool BuildsConstantCollection(ILContext il)
    {
        foreach (Instruction ins in il.Instrs)
        {
            switch (ins.OpCode.Code)
            {
                case Code.Call:
                    if ((ins.Operand is MethodReference mr2 && mr2.Name == "InitializeArray") ||
                        (ins.Operand is GenericInstanceMethod gm && gm.Parameters.Count == 0 &&
                         gm.DeclaringType.FullName == "Terraria.ModLoader.ModContent" && gm.Name.EndsWith("Type", StringComparison.Ordinal)))
                    {
                        continue;
                    }
                    return false;
                case Code.Callvirt:
                case Code.Newobj:
                    if (ins.Operand is MethodReference mr &&
                        mr.DeclaringType.FullName == "System.Collections.Generic.List`1<System.Int32>" &&
                        mr.Name is ".ctor" or "Add")
                    {
                        continue;
                    }
                    return false;
                case Code.Nop:
                case Code.Ldc_I4_M1:
                case Code.Ldc_I4_0:
                case Code.Ldc_I4_1:
                case Code.Ldc_I4_2:
                case Code.Ldc_I4_3:
                case Code.Ldc_I4_4:
                case Code.Ldc_I4_5:
                case Code.Ldc_I4_6:
                case Code.Ldc_I4_7:
                case Code.Ldc_I4_8:
                case Code.Ldc_I4_S:
                case Code.Ldc_I4:
                case Code.Dup:
                case Code.Ret:
                case Code.Newarr:
                case Code.Stelem_I4:
                case Code.Ldtoken:
                    continue;
                default:
                    return false;
            }
        }
        return true;
    }

    // ---- 6. InlineIdArrays (FargowiltasCrossmod) ----
    private static bool ApplyInlineIdArrays(List<IDisposable> created, DetourConfig order)
    {
        if (!ModLoader.TryGetMod("FargowiltasCrossmod", out Mod dlc) || dlc.Code is null) return false;
        MethodInfo? target = dlc.Code.GetType("FargowiltasCrossmod.Core.Calamity.Systems.CalDLCNPCDetours")
            ?.GetMethod("CalamityPreDraw_Detour", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        if (target is null) return false;

        MethodInfo shared = typeof(ModPackFixesOtherMods).GetMethod(nameof(GetSharedInlineArray), AnyFlags)!;
        GuardedHookResult res = IlConflictGuard.TryInstallILHook(
            "PerfFixes.FargoDLC.InlineIdArrays",
            target,
            il =>
            {
                var c = new ILCursor(il);
                int sites = 0;
                while (sites < InlineArrays.Length && c.TryGotoNext(MoveType.Before,
                    i => i.OpCode == CecilOpCodes.Newarr && ((TypeReference)i.Operand).FullName == "System.Int32",
                    i => i.OpCode == CecilOpCodes.Dup,
                    i => i.OpCode == CecilOpCodes.Ldtoken,
                    i => i.MatchCall("System.Runtime.CompilerServices.RuntimeHelpers", "InitializeArray")))
                {
                    Instruction? afterInit = c.Next?.Next?.Next?.Next?.Next;
                    int[]? filled = IsOnlySearched(afterInit)
                        ? FillInlineArray(dlc.Code, c.Prev, (FieldReference)c.Next!.Next!.Next!.Operand)
                        : null;
                    if (filled is null)
                    {
                        c.Index++;
                        continue;
                    }

                    InlineArrays[sites] = filled;
                    c.Next.OpCode = CecilOpCodes.Pop;
                    c.Next.Operand = null;
                    c.Index++;
                    c.Next!.OpCode = CecilOpCodes.Ldc_I4;
                    c.Next.Operand = sites++;
                    c.Index++;
                    c.Next!.OpCode = CecilOpCodes.Call;
                    c.Next.Operand = il.Import(shared);
                    c.Index++;
                    c.Remove();
                }
                return sites > 0;
            },
            config: order);

        if (res.Hook is not null) { created.Add(res.Hook); return true; }
        return false;
    }

    private static int[]? FillInlineArray(Assembly code, Instruction? length, FieldReference blob)
    {
        if (length is null || !length.MatchLdcI4(out int count) || count <= 0) return null;
        FieldInfo? field = code.GetType(blob.DeclaringType.FullName.Replace('/', '+'))?.GetField(blob.Name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        if (field is null) return null;
        int[] arr = new int[count];
        RuntimeHelpers.InitializeArray(arr, field.FieldHandle);
        return arr;
    }

    private static bool IsOnlySearched(Instruction? next)
    {
        if (next is null) return false;
        Code code = next.OpCode.Code;
        bool isLdarg = code is Code.Ldarg_0 or Code.Ldarg_1 or Code.Ldarg_2 or Code.Ldarg_3 or Code.Ldarg_S or Code.Ldarg;
        return isLdarg &&
               next.Next?.OpCode.Code == Code.Ldfld &&
               next.Next.Next?.Operand is MethodReference mr &&
               mr.Name == "Contains";
    }

    private static int[] GetSharedInlineArray(int site) => InlineArrays[site]!;

    // ---- 7. DlcPreAiConstants ----
    private static bool ApplyDlcPreAiConstants(List<IDisposable> created, DetourConfig order)
    {
        if (!ModLoader.TryGetMod("FargowiltasCrossmod", out Mod dlc) || dlc.Code is null) return false;
        MethodInfo? target = dlc.Code.GetType("FargowiltasCrossmod.Core.Calamity.Globals.CalDLCNPCChanges")
            ?.GetMethod("PreAI", BindingFlags.Instance | BindingFlags.Public, new[] { typeof(NPC) });
        if (target is null) return false;

        GuardedHookResult res = IlConflictGuard.TryInstallILHook(
            "PerfFixes.FargoDLC.PreAiConstants",
            target,
            il =>
            {
                int patched = 0;
                var c = new ILCursor(il);
                while (c.TryGotoNext(i =>
                    i.Operand is MethodReference mr && mr.Name == "Parse" &&
                    mr.DeclaringType?.FullName == "System.Version" &&
                    mr.Parameters.Count == 1 && mr.Parameters[0].ParameterType?.FullName == "System.String"))
                {
                    c.Next!.OpCode = CecilOpCodes.Call;
                    c.Next.Operand = il.Import(typeof(ModPackFixesOtherMods).GetMethod(nameof(ParseCachedVersion), AnyFlags)!);
                    patched++;
                }

                Instruction? listCtor = FindOnlySearchedIntList(il);
                if (listCtor is not null)
                {
                    listCtor.OpCode = CecilOpCodes.Call;
                    listCtor.Operand = il.Import(typeof(ModPackFixesOtherMods).GetMethod(nameof(GetReusedIntList), AnyFlags)!);
                    patched++;
                }
                return patched > 0;
            },
            config: order);

        if (res.Hook is not null) { created.Add(res.Hook); return true; }
        return false;
    }

    private static Instruction? FindOnlySearchedIntList(ILContext il)
    {
        Instruction[] makes = il.Instrs.Where(i =>
            i.OpCode == CecilOpCodes.Newobj && i.Operand is MethodReference mr &&
            mr.DeclaringType?.FullName == "System.Collections.Generic.List`1<System.Int32>" &&
            mr.Parameters.Count == 1).ToArray();
        if (makes.Length != 1) return null;

        Instruction make = makes[0];
        Instruction? dup1 = make.Next;
        if (dup1?.OpCode.Code != Code.Dup || dup1.Next is null || !dup1.Next.MatchLdloc(out _)) return null;
        Instruction? setCount = dup1.Next.Next;
        if (setCount?.Operand is not MethodReference sc || sc.Name != "SetCount") return null;
        Instruction? dup2 = setCount.Next;
        if (dup2?.OpCode.Code != Code.Dup) return null;
        Instruction? asSpan = dup2.Next;
        if (asSpan?.Operand is not MethodReference sp || sp.Name != "AsSpan" || asSpan.Next is null || !asSpan.Next.MatchStloc(out _)) return null;

        var targets = new HashSet<Instruction>();
        foreach (Instruction ins in il.Instrs)
        {
            if (ins.Operand is Instruction t) targets.Add(t);
            else if (ins.Operand is Instruction[] ts) targets.UnionWith(ts);
        }

        for (Instruction? ins = asSpan.Next.Next; ins is not null; ins = ins.Next)
        {
            if (targets.Contains(ins)) return null;
            if (ins.Operand is MethodReference mr && mr.Name == "Contains" &&
                mr.DeclaringType?.FullName == "System.Collections.Generic.List`1<System.Int32>")
            {
                Instruction? typeFld = ins.Previous;
                if (typeFld?.OpCode.Code == Code.Ldfld && typeFld.Operand is FieldReference fr &&
                    fr.Name == "type" && typeFld.Previous is not null && typeFld.Previous.MatchLdarg(out _))
                {
                    return make;
                }
                return null;
            }

            Mono.Cecil.Cil.FlowControl fc = ins.OpCode.FlowControl;
            if (fc is Mono.Cecil.Cil.FlowControl.Branch or Mono.Cecil.Cil.FlowControl.Cond_Branch or Mono.Cecil.Cil.FlowControl.Return or Mono.Cecil.Cil.FlowControl.Throw) return null;
            if (fc == Mono.Cecil.Cil.FlowControl.Call && !(ins.Operand is MethodReference m2 && m2.Name == "get_Item" && m2.DeclaringType?.Name == "Span`1"))
            {
                return null;
            }
        }
        return null;
    }

    private static Version ParseCachedVersion(string text)
    {
        ParsedVersion? p = _lastParsedVersion;
        if (p is null || !ReferenceEquals(p.Text, text))
        {
            p = _lastParsedVersion = new ParsedVersion(text, Version.Parse(text));
        }
        return p.Value;
    }

    private static List<int> GetReusedIntList(int capacity)
    {
        List<int> list = _reusedDlcIntList ??= new List<int>(capacity);
        list.Clear();
        return list;
    }

    // ---- 8. PerforatorSync ----
    private static bool ApplyPerforatorSync(List<IDisposable> created, DetourConfig order)
    {
        if (!ModLoader.TryGetMod("FargowiltasCrossmod", out Mod dlc) || dlc.Code is null) return false;
        MethodInfo? target = dlc.Code.GetType("FargowiltasCrossmod.Content.Calamity.Bosses.Perforators.PerfsEternity")
            ?.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public)
            .SingleOrDefault(m => m.Name == "ReceiveExtraAI" && m.GetParameters().Length == 2);
        if (target is null) return false;

        MethodInfo helper = typeof(ModPackFixesOtherMods).GetMethod(nameof(ListSetOrAppend), AnyFlags)!;
        GuardedHookResult res = IlConflictGuard.TryInstallILHook(
            "PerfFixes.FargoDLC.PerforatorSync",
            target,
            il =>
            {
                int patched = 0;
                foreach (Instruction ins in il.Instrs)
                {
                    if (ins.OpCode == CecilOpCodes.Callvirt && ins.Operand is MethodReference mr &&
                        mr.Name == "set_Item" && mr.DeclaringType is GenericInstanceType git &&
                        git.ElementType.FullName == "System.Collections.Generic.List`1")
                    {
                        var call = new GenericInstanceMethod(il.Import(helper));
                        call.GenericArguments.Add(git.GenericArguments[0]);
                        ins.OpCode = CecilOpCodes.Call;
                        ins.Operand = call;
                        patched++;
                    }
                }
                return patched > 0;
            },
            config: order);

        if (res.Hook is not null) { created.Add(res.Hook); return true; }
        return false;
    }

    private static void ListSetOrAppend<T>(List<T> list, int index, T value)
    {
        if (index < list.Count) list[index] = value;
        else list.Add(value);
    }

    // ---- 9. StorageGlowmask (MagicStorage) ----
    private static bool ApplyStorageGlowmask(List<IDisposable> created, DetourConfig order)
    {
        if (Main.dedServ) return false;
        MethodInfo? target = ModPackFixesCoordinator.FindMethod("MagicStorage", "MagicStorage.Components.StorageUnit", "GetGlowmask",
            new[] { typeof(int), typeof(int), typeof(int), typeof(int), typeof(int), typeof(Asset<Texture2D>).MakeByRefType(), typeof(Color).MakeByRefType() });
        if (target is null || target.ReturnType != typeof(bool) || !typeof(ModTile).IsAssignableFrom(target.DeclaringType)) return false;

        created.Add(new ILHook(target, il =>
        {
            var c = new ILCursor(il);
            for (int i = 0; i <= 7; i++) c.Emit(CecilOpCodes.Ldarg, i);
            c.Emit(CecilOpCodes.Call, il.Import(typeof(ModPackFixesOtherMods).GetMethod(nameof(GetStorageGlowmask), AnyFlags)!));
            c.Emit(CecilOpCodes.Ret);
        }, order));
        return true;
    }

    private static bool GetStorageGlowmask(ModTile self, int x, int y, int type, int frameX, int frameY, out Asset<Texture2D> asset, out Color drawColor)
    {
        if (!StorageGlowmaskCache.TryGetValue(type, out asset!))
        {
            asset = ModContent.Request<Texture2D>(self.Texture + "_Glow", AssetRequestMode.ImmediateLoad);
            StorageGlowmaskCache[type] = asset;
        }
        drawColor = Color.Lerp(Color.White, Lighting.GetColor(x, y, Color.White), 0.5f);
        return true;
    }

    // ---- 10. EquipSlotCache (detour EquipLoader directly — zero risky cross-mod IL scan) ----
    private static bool ApplyEquipSlotCache(List<IDisposable> created, DetourConfig order)
    {
        MethodInfo? slotMethod = typeof(EquipLoader).GetMethod(nameof(EquipLoader.GetEquipSlot), new[] { typeof(Mod), typeof(string), typeof(EquipType) });
        if (slotMethod is null || slotMethod.ReturnType != typeof(int)) return false;

        created.Add(new Hook(slotMethod, (Func<Func<Mod, string, EquipType, int>, Mod, string, EquipType, int>)((orig, mod, name, type) =>
        {
            if (mod is null || name is null || !Program.IsMainThread) return orig(mod!, name!, type);
            if (EquipSlots.TryGetValue((mod, name, type), out int slot)) return slot;
            slot = orig(mod, name, type);
            EquipSlots[(mod, name, type)] = slot;
            return slot;
        }), order));

        MethodInfo? texMethod = typeof(EquipLoader).GetMethod(nameof(EquipLoader.GetEquipTexture), new[] { typeof(Mod), typeof(string), typeof(EquipType) });
        if (texMethod is not null && texMethod.ReturnType == typeof(EquipTexture))
        {
            created.Add(new Hook(texMethod, (Func<Func<Mod, string, EquipType, EquipTexture>, Mod, string, EquipType, EquipTexture>)((orig, mod, name, type) =>
            {
                if (mod is null || name is null || !Program.IsMainThread) return orig(mod!, name!, type);
                if (EquipTextures.TryGetValue((mod, name, type), out EquipTexture? tex)) return tex;
                tex = orig(mod, name, type);
                EquipTextures[(mod, name, type)] = tex;
                return tex;
            }), order));
        }

        return true;
    }

    // ---- 11. AstralZoneRead (RealisticSky + CalamityMod) ----
    private static bool ApplyAstralZoneRead(List<IDisposable> created, DetourConfig order)
    {
        MethodInfo? target = ModPackFixesCoordinator.FindMethod("RealisticSky", "RealisticSky.Core.CrossCompatibility.Inbound.CalamityModCompatibility", "InAstralBiome", new[] { typeof(Player) });
        if (target is null || target.ReturnType != typeof(bool)) return false;
        if (!ModLoader.TryGetMod("CalamityMod", out Mod calamity) || calamity.Code is null) return false;

        Type[] types;
        try { types = calamity.Code.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t is not null).ToArray()!; }

        MethodInfo? getter = types
            .Where(t => t.IsAbstract && t.IsSealed && t.Namespace == "CalamityMod")
            .SelectMany(t => t.GetMethods(BindingFlags.Static | BindingFlags.Public))
            .FirstOrDefault(m => m.Name == "Calamity" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(Player));
        if (getter is null) return false;

        MemberInfo? zone = (MemberInfo?)getter.ReturnType.GetField("ZoneAstral") ?? getter.ReturnType.GetProperty("ZoneAstral");
        if (zone is null || (zone is FieldInfo f && f.FieldType != typeof(bool)) || (zone is PropertyInfo pi && pi.PropertyType != typeof(bool))) return false;

        ParameterExpression player = Expression.Parameter(typeof(Player));
        _zoneAstral = Expression.Lambda<Func<Player, bool>>(Expression.MakeMemberAccess(Expression.Call(getter, player), zone), player).Compile();
        created.Add(new Hook(target, (Func<Func<Player, bool>, Player, bool>)((orig, p) =>
            _zoneAstral is null || Main.gameMenu || p is null ? orig(p!) : _zoneAstral(p)), order));
        return true;
    }

    // ---- 12. RealisticSkyClouds ----
    private static bool ApplyRealisticSkyClouds(List<IDisposable> created, DetourConfig order)
    {
        if (Main.dedServ || !ModLoader.TryGetMod("RealisticSky", out Mod sky) || sky.Code is null) return false;
        MethodInfo? render = sky.Code.GetType("RealisticSky.Content.Clouds.CloudsRenderer")?.GetMethod("Render", BindingFlags.Static | BindingFlags.Public);
        if (render is null) return false;

        GuardedHookResult res = IlConflictGuard.TryInstallILHook(
            "PerfFixes.RealisticSky.Clouds",
            render,
            il =>
            {
                var c = new ILCursor(il);
                if (!c.TryGotoNext(MoveType.After,
                    i => i.MatchLdsfld("Terraria.Main", nameof(Main.windSpeedCurrent)),
                    i => i.MatchLdcR4(0.3f),
                    i => i.MatchMul()))
                {
                    return false;
                }

                c.Emit(CecilOpCodes.Call, il.Import(typeof(ModPackFixesOtherMods).GetMethod(nameof(SixtiethsSinceLastCloudFrame), AnyFlags)!));
                c.Emit(CecilOpCodes.Mul);
                return true;
            },
            config: order);

        if (res.Hook is not null) { created.Add(res.Hook); return true; }
        return false;
    }

    private static float SixtiethsSinceLastCloudFrame()
    {
        long now = Stopwatch.GetTimestamp();
        long then = _skyCloudLastTs;
        _skyCloudLastTs = now;
        return then == 0L ? 1f : Math.Clamp((float)((now - then) * 60.0 / Stopwatch.Frequency), 0f, 6f);
    }

    // ---- 13. DialogueArchiveCheck (StarsAbove) ----
    private static bool ApplyDialogueArchiveCheck(List<IDisposable> created, DetourConfig order)
    {
        MethodInfo? target = ModPackFixesCoordinator.FindMethod("StarsAbove", "StarsAbove.Dialogue.StarsAboveDialogueSystem", "WriteDialogue",
            new[]
            {
                typeof(bool), typeof(string), typeof(int),
                typeof(bool).MakeByRefType(), typeof(int).MakeByRefType(), typeof(int).MakeByRefType(),
                typeof(string).MakeByRefType(), typeof(bool).MakeByRefType(), typeof(string), typeof(string),
            });
        if (target is null || !target.IsStatic) return false;

        Mod stars = ModLoader.GetMod("StarsAbove");
        if (!stars.TryFind<ModPlayer>("ArchivePlayer", out _starsArchiveTemplate)) return false;

        static Func<object, IList>? CompileListGetter(Type owner, string fieldName)
        {
            FieldInfo? f = owner.GetField(fieldName);
            if (f is null || !typeof(IList).IsAssignableFrom(f.FieldType)) return null;
            ParameterExpression self = Expression.Parameter(typeof(object));
            return Expression.Lambda<Func<object, IList>>(Expression.Convert(Expression.Field(Expression.Convert(self, owner), f), typeof(IList)), self).Compile();
        }

        Type archiveType = _starsArchiveTemplate.GetType();
        Type? listing = stars.Code.GetType("StarsAbove.Systems.ArchiveListing");
        _starsIdle = CompileListGetter(archiveType, "IdleArchiveList");
        _starsBoss = CompileListGetter(archiveType, "BossArchiveList");
        _starsWeapon = CompileListGetter(archiveType, "WeaponArchiveList");
        PropertyInfo? idProp = listing?.GetProperty("DialogueID");
        if (_starsIdle is null || _starsBoss is null || _starsWeapon is null || listing is null || idProp?.PropertyType != typeof(int))
        {
            return false;
        }

        ParameterExpression entry = Expression.Parameter(typeof(object));
        _starsDialogueId = Expression.Lambda<Func<object, int>>(Expression.Property(Expression.Convert(entry, listing), idProp), entry).Compile();

        created.Add(new ILHook(target, il =>
        {
            var c = new ILCursor(il);
            ILLabel proceed = c.DefineLabel();
            c.Emit(CecilOpCodes.Ldarg_0);
            c.Emit(CecilOpCodes.Ldarg_1);
            c.Emit(CecilOpCodes.Ldarg_2);
            c.Emit(CecilOpCodes.Call, il.Import(typeof(ModPackFixesOtherMods).GetMethod(nameof(StarsDialogueAlreadyArchived), AnyFlags)!));
            c.Emit(CecilOpCodes.Brfalse, proceed);
            c.Emit(CecilOpCodes.Ret);
            c.MarkLabel(proceed);
        }, order));
        return true;
    }

    internal static bool StarsDialogueAlreadyArchived(bool writeToArchive, string? category, int dialogue)
    {
        if (!writeToArchive || _starsArchiveTemplate is null || _starsDialogueId is null) return false;
        Func<object, IList>? getter = category switch
        {
            "IdleDialogue" or "IdleDialogueHardmode" or "RegularIdleDialogue" => _starsIdle,
            "BossDialogue" or "CalamityBossDialogue" or "BossItemDialogue" => _starsBoss,
            "WeaponDialogue" => _starsWeapon,
            _ => null,
        };
        if (getter is null) return false;

        IList archive = getter(Main.LocalPlayer.GetModPlayer(_starsArchiveTemplate));
        for (int i = 0; i < archive.Count; i++)
        {
            object? item = archive[i];
            if (item is not null && _starsDialogueId(item) == dialogue) return true;
        }
        return false;
    }

    // ---- 14. BestiaryWhenShown (RecipeBrowser) ----
    private static bool ApplyBestiaryWhenShown(List<IDisposable> created, DetourConfig order)
    {
        if (Main.dedServ || !ModLoader.TryGetMod("RecipeBrowser", out Mod rb) || rb.Code is null) return false;
        Type? ui = rb.Code.GetType("RecipeBrowser.RecipeBrowserUI");
        Type? bestiary = rb.Code.GetType("RecipeBrowser.BestiaryUI");
        Type? tabs = rb.Code.GetType("RecipeBrowser.TabController");
        FieldInfo? instance = ui?.GetField("instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        PropertyInfo? shown = ui?.GetProperty("ShowRecipeBrowser");
        FieldInfo? tabCtrl = ui?.GetField("tabController", BindingFlags.Instance | BindingFlags.NonPublic);
        FieldInfo? curPanel = tabs?.GetField("currentPanel", BindingFlags.Instance | BindingFlags.NonPublic);
        FieldInfo? bestiaryIdx = ui?.GetField("Bestiary", BindingFlags.Static | BindingFlags.NonPublic);
        MethodInfo? update = bestiary?.GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic, Type.EmptyTypes);

        if (instance is null || shown?.PropertyType != typeof(bool) || tabCtrl is null || curPanel?.FieldType != typeof(int) ||
            bestiaryIdx is null || !bestiaryIdx.IsLiteral || update is null)
        {
            return false;
        }

        Expression self = Expression.Field(null, instance);
        Expression onTab = Expression.AndAlso(
            Expression.Property(self, shown),
            Expression.Equal(Expression.Field(Expression.Field(self, tabCtrl), curPanel), Expression.Constant((int)bestiaryIdx.GetRawConstantValue()!)));
        _rbBestiaryHidden = Expression.Lambda<Func<bool>>(
            Expression.Condition(Expression.Equal(self, Expression.Constant(null)), Expression.Constant(false), Expression.Not(onTab))).Compile();

        created.Add(new ILHook(update, il =>
        {
            var c = new ILCursor(il);
            ILLabel proceed = c.DefineLabel();
            c.Emit(CecilOpCodes.Call, il.Import(typeof(ModPackFixesOtherMods).GetMethod(nameof(IsRecipeBrowserBestiaryHidden), AnyFlags)!));
            c.Emit(CecilOpCodes.Brfalse, proceed);
            c.Emit(CecilOpCodes.Ret);
            c.MarkLabel(proceed);
        }, order));
        return true;
    }

    private static bool IsRecipeBrowserBestiaryHidden() => _rbBestiaryHidden is not null && _rbBestiaryHidden();

    // ---- 15. RecipeBrowserGrid ----
    private static bool ApplyRecipeBrowserGrid(List<IDisposable> created, DetourConfig order)
    {
        if (Main.dedServ || !ModLoader.TryGetMod("RecipeBrowser", out Mod rb) || rb.Code is null) return false;
        if (!BuildUiElementMover()) return false;

        int patched = 0;
        foreach (string name in new[] { "RecipeBrowser.UIGrid", "RecipeBrowser.UIHorizontalGrid" })
        {
            Type? grid = rb.Code.GetType(name);
            FieldInfo? items = grid?.GetField("_items", AnyFlags);
            FieldInfo? inner = grid?.GetField("_innerList", AnyFlags);
            MethodInfo? draw = grid?.GetMethod("DrawSelf", BindingFlags.Instance | BindingFlags.NonPublic);
            if (grid is null || items?.FieldType != typeof(List<UIElement>) || inner is null || draw is null) continue;

            RbGridFields[grid] = (items, inner);
            GuardedHookResult drawRes = IlConflictGuard.TryInstallILHook(
                $"PerfFixes.RecipeBrowser.{grid.Name}.DrawSelf",
                draw,
                il =>
                {
                    var c = new ILCursor(il);
                    Instruction? lastRecalc = null;
                    while (c.TryGotoNext(i => i.Operand is MethodReference mr && mr.Name == "Recalculate" && mr.Parameters.Count == 0))
                    {
                        lastRecalc = c.Next;
                    }
                    if (lastRecalc is null) return false;
                    lastRecalc.OpCode = CecilOpCodes.Call;
                    lastRecalc.Operand = il.Import(typeof(ModPackFixesOtherMods).GetMethod(nameof(RecalculateGridIfChanged), AnyFlags)!);
                    return true;
                },
                config: order);

            if (drawRes.Hook is not null) { created.Add(drawRes.Hook); patched++; }

            MethodInfo? children = rb.Code.GetType(name + "+UIInnerList")?.GetMethod("DrawChildren", BindingFlags.Instance | BindingFlags.NonPublic);
            if (children is not null && _rbListVersionOf is not null)
            {
                created.Add(new ILHook(children, il =>
                {
                    var c = new ILCursor(il);
                    ILLabel fallback = c.DefineLabel();
                    c.Emit(CecilOpCodes.Ldarg_0);
                    c.Emit(CecilOpCodes.Ldarg_1);
                    c.Emit(CecilOpCodes.Call, il.Import(typeof(ModPackFixesOtherMods).GetMethod(nameof(DrawVisibleGridChildren), AnyFlags)!));
                    c.Emit(CecilOpCodes.Brfalse, fallback);
                    c.Emit(CecilOpCodes.Ret);
                    c.MarkLabel(fallback);
                }, order));
            }
        }
        return patched > 0;
    }

    private static bool BuildUiElementMover()
    {
        if (_rbMoveOne is not null && _rbChildrenOf is not null) return true;
        FieldInfo? x = typeof(CalculatedStyle).GetField("X");
        FieldInfo? y = typeof(CalculatedStyle).GetField("Y");
        FieldInfo? list = typeof(UIElement).GetField("Elements", AnyFlags);
        FieldInfo?[] places = new[] { "_outerDimensions", "_dimensions", "_innerDimensions" }
            .Select(n => typeof(UIElement).GetField(n, AnyFlags)).ToArray();
        if (x is null || y is null || list?.FieldType != typeof(List<UIElement>) ||
            places.Any(f => f?.FieldType != typeof(CalculatedStyle)))
        {
            return false;
        }

        var move = new DynamicMethod("MobilePerf_MoveUIElement", null, new[] { typeof(UIElement), typeof(float), typeof(float) }, typeof(UIElement), skipVisibility: true);
        ILGenerator g = move.GetILGenerator();
        foreach (FieldInfo place in places!)
        {
            foreach ((FieldInfo axis, short arg) in new[] { (x, (short)1), (y, (short)2) })
            {
                g.Emit(EmitOpCodes.Ldarg_0);
                g.Emit(EmitOpCodes.Ldflda, place);
                g.Emit(EmitOpCodes.Dup);
                g.Emit(EmitOpCodes.Ldfld, axis);
                g.Emit(EmitOpCodes.Ldarg, arg);
                g.Emit(EmitOpCodes.Add);
                g.Emit(EmitOpCodes.Stfld, axis);
            }
        }
        g.Emit(EmitOpCodes.Ret);

        var read = new DynamicMethod("MobilePerf_UIElementChildren", typeof(List<UIElement>), new[] { typeof(UIElement) }, typeof(UIElement), skipVisibility: true);
        ILGenerator rg = read.GetILGenerator();
        rg.Emit(EmitOpCodes.Ldarg_0);
        rg.Emit(EmitOpCodes.Ldfld, list);
        rg.Emit(EmitOpCodes.Ret);

        FieldInfo? verField = typeof(List<UIElement>).GetField("_version", BindingFlags.Instance | BindingFlags.NonPublic);
        if (verField?.FieldType == typeof(int))
        {
            var ver = new DynamicMethod("MobilePerf_ListVersion", typeof(int), new[] { typeof(List<UIElement>) }, typeof(ModPackFixesOtherMods), skipVisibility: true);
            ILGenerator vg = ver.GetILGenerator();
            vg.Emit(EmitOpCodes.Ldarg_0);
            vg.Emit(EmitOpCodes.Ldfld, verField);
            vg.Emit(EmitOpCodes.Ret);
            _rbListVersionOf = ver.CreateDelegate<Func<List<UIElement>, int>>();
        }

        _rbMoveOne = move.CreateDelegate<Action<UIElement, float, float>>();
        _rbChildrenOf = read.CreateDelegate<Func<UIElement, List<UIElement>>>();
        return true;
    }

    private static void RecalculateGridIfChanged(UIElement grid)
    {
        if (RbLastSeen.TryGetValue(grid, out GridSeen? prev)) prev.Quiet = false;
        if (!RbGridFields.TryGetValue(grid.GetType(), out var f) ||
            f.Items.GetValue(grid) is not List<UIElement> items ||
            f.Inner.GetValue(grid) is not UIElement inner ||
            _rbChildrenOf is null || _rbMoveOne is null)
        {
            grid.Recalculate();
            return;
        }

        RbFrameScratch[0] = Main.UIScale;
        RbFrameScratch[1] = Main.screenWidth;
        RbFrameScratch[2] = Main.screenHeight;
        CalculatedStyle p = grid.Parent?.GetDimensions() ?? new CalculatedStyle(float.NaN, float.NaN, float.NaN, float.NaN);
        RbFrameScratch[3] = p.X;
        RbFrameScratch[4] = p.Y;
        RbFrameScratch[5] = p.Width;
        RbFrameScratch[6] = p.Height;
        RbFrameScratch[7] = grid.Left.Pixels;
        RbFrameScratch[8] = grid.Left.Precent;
        RbFrameScratch[9] = grid.Top.Pixels;
        RbFrameScratch[10] = grid.Top.Precent;
        RbFrameScratch[11] = grid.Width.Pixels;
        RbFrameScratch[12] = grid.Width.Precent;
        RbFrameScratch[13] = grid.Height.Pixels;
        RbFrameScratch[14] = grid.Height.Precent;
        RbFrameScratch[15] = inner.Left.Precent;
        RbFrameScratch[16] = inner.Top.Precent;

        int childCount = _rbChildrenOf(inner).Count;
        float left = inner.Left.Pixels;
        float top = inner.Top.Pixels;
        GridSeen seen = RbLastSeen.GetOrCreateValue(grid);

        if (IsGridUnchanged(seen, items, childCount))
        {
            if (left != seen.Left || top != seen.Top)
            {
                MoveUiSubtree(inner, left - seen.Left, top - seen.Top);
                seen.Left = left;
                seen.Top = top;
                seen.Moved = true;
                seen.Still = 0;
                return;
            }
            if (!seen.Moved || ++seen.Still < 30)
            {
                seen.Quiet = true;
                return;
            }
        }

        grid.Recalculate();
        RememberGrid(seen, items, childCount);
        seen.Valid = true;
        seen.Moved = false;
        seen.Still = 0;
        seen.Left = left;
        seen.Top = top;
    }

    private static bool IsGridUnchanged(GridSeen seen, List<UIElement> items, int children)
    {
        if (!seen.Valid || seen.Count != items.Count || seen.Children != children) return false;
        if (!MemoryMarshal.Cast<float, int>(RbFrameScratch.AsSpan()).SequenceEqual(MemoryMarshal.Cast<float, int>(seen.Frame.AsSpan())))
        {
            return false;
        }
        ReadOnlySpan<UIElement> now = CollectionsMarshal.AsSpan(items);
        UIElement[] then = seen.Items;
        float[] sizes = seen.Sizes;
        for (int i = 0, j = 0; i < now.Length; i++, j += 4)
        {
            UIElement item = now[i];
            if (!ReferenceEquals(item, then[i]) ||
                item.Width.Pixels != sizes[j] || item.Width.Precent != sizes[j + 1] ||
                item.Height.Pixels != sizes[j + 2] || item.Height.Precent != sizes[j + 3])
            {
                return false;
            }
        }
        return true;
    }

    private static void RememberGrid(GridSeen seen, List<UIElement> items, int children)
    {
        RbFrameScratch.CopyTo(seen.Frame, 0);
        int k = items.Count;
        if (seen.Items.Length < k)
        {
            seen.Items = new UIElement[k];
            seen.Sizes = new float[k * 4];
        }
        for (int i = 0, j = 0; i < k; i++, j += 4)
        {
            UIElement item = items[i];
            seen.Items[i] = item;
            seen.Sizes[j] = item.Width.Pixels;
            seen.Sizes[j + 1] = item.Width.Precent;
            seen.Sizes[j + 2] = item.Height.Pixels;
            seen.Sizes[j + 3] = item.Height.Precent;
        }
        Array.Clear(seen.Items, k, seen.Items.Length - k);
        seen.Count = k;
        seen.Children = children;
    }

    private static bool DrawVisibleGridChildren(UIElement inner, SpriteBatch spriteBatch)
    {
        UIElement? grid = inner.Parent;
        if (grid is null || _rbListVersionOf is null || _rbChildrenOf is null) return false;
        List<UIElement> elements = _rbChildrenOf(inner);
        GridShown shown = RbShownBy.GetOrCreateValue(inner);
        if (shown.Valid && RbLastSeen.TryGetValue(grid, out GridSeen? seen) && seen.Quiet &&
            ReferenceEquals(shown.Source, elements) && shown.Count == elements.Count &&
            shown.Version == _rbListVersionOf(elements))
        {
            foreach (UIElement item in shown.Drawn) item.Draw(spriteBatch);
            return true;
        }

        shown.Valid = false;
        shown.Drawn.Clear();
        CalculatedStyle box = grid.GetDimensions();
        var pos = new Vector2(box.X, box.Y);
        var size = new Vector2(box.Width, box.Height);
        foreach (UIElement element in elements)
        {
            CalculatedStyle d = element.GetDimensions();
            if (Collision.CheckAABBvAABBCollision(pos, size, new Vector2(d.X, d.Y), new Vector2(d.Width, d.Height)))
            {
                shown.Drawn.Add(element);
                element.Draw(spriteBatch);
            }
        }
        shown.Source = elements;
        shown.Count = elements.Count;
        shown.Version = _rbListVersionOf(elements);
        shown.Valid = true;
        return true;
    }

    private static void MoveUiSubtree(UIElement element, float dx, float dy)
    {
        _rbMoveOne!(element, dx, dy);
        List<UIElement> children = _rbChildrenOf!(element);
        for (int i = 0; i < children.Count; i++) MoveUiSubtree(children[i], dx, dy);
    }

    // ---- 16. ThrowerAllowedMods ----
    private static bool ApplyThrowerAllowedMods(List<IDisposable> created, DetourConfig order)
    {
        if (!ModLoader.TryGetMod("ThrowerUnification", out Mod thrower) || thrower.Code is null) return false;
        Type? type = thrower.Code.GetType("ThrowerUnification.Content.StealthStrikes.DefaultStealthStrike");
        FieldInfo? field = type?.GetField("allowedMods", BindingFlags.Instance | BindingFlags.NonPublic);
        ConstructorInfo? ctor = type?.GetConstructor(BindingFlags.Instance | BindingFlags.Public, Type.EmptyTypes);
        if (field?.FieldType != typeof(HashSet<string>) || ctor is null) return false;

        _throwerAllowedMods = field.GetValue(ctor.Invoke(null));
        if (_throwerAllowedMods is null) return false;

        GuardedHookResult res = IlConflictGuard.TryInstallILHook(
            "PerfFixes.Thrower.AllowedMods",
            ctor,
            il =>
            {
                var c = new ILCursor(il);
                if (!c.TryGotoNext(i => i.MatchNewobj(out MethodReference? mr) && mr.DeclaringType.Name.StartsWith("HashSet", StringComparison.Ordinal)))
                {
                    return false;
                }
                ILCursor store = c.Clone();
                if (!store.TryGotoNext(i => i.MatchStfld(out FieldReference? fr) && fr.Name == "allowedMods"))
                {
                    return false;
                }

                int removeCount = store.Index - c.Index - 1;
                c.Next!.OpCode = CecilOpCodes.Call;
                c.Next.Operand = il.Import(typeof(ModPackFixesOtherMods).GetMethod(nameof(GetThrowerAllowedMods), AnyFlags)!);
                c.Index++;
                if (removeCount > 0) c.RemoveRange(removeCount);
                return true;
            },
            config: order);

        if (res.Hook is not null) { created.Add(res.Hook); return true; }
        return false;
    }

    private static HashSet<string> GetThrowerAllowedMods() => (HashSet<string>)_throwerAllowedMods!;

    // ---- 17. WorldDataThrottle (MasomodeEX) ----
    private static bool ApplyWorldDataThrottle(List<IDisposable> created, DetourConfig order)
    {
        if (!ModLoader.TryGetMod("MasomodeEX", out Mod maso) || maso.Code is null) return false;
        Type? world = maso.Code.GetType("MasomodeEX.Common.Globals.MasomodeEXWorld");
        MethodInfo? target = world?.GetMethod("PreUpdateWorld", Type.EmptyTypes);
        if (world is null || target is null) return false;

        Expression state = Expression.Constant(0L);
        foreach (string name in new[] { "ForcedBM", "ForcedSE", "MutantSummons", "MutantDefeats", "MutantPlayerKills" })
        {
            FieldInfo? f = world.GetField(name, BindingFlags.Static | BindingFlags.Public);
            if (f is null || (f.FieldType != typeof(bool) && f.FieldType != typeof(int))) return false;
            Expression val = f.FieldType == typeof(bool)
                ? Expression.Condition(Expression.Field(null, f), Expression.Constant(1L), Expression.Constant(0L))
                : Expression.Convert(Expression.Field(null, f), typeof(long));
            state = Expression.Add(Expression.Multiply(state, Expression.Constant(1000003L)), val);
        }
        _masoState = Expression.Lambda<Func<long>>(state).Compile();

        MethodInfo? sendData = typeof(NetMessage).GetMethod(nameof(NetMessage.SendData));
        MethodInfo throttled = typeof(ModPackFixesOtherMods).GetMethod(nameof(ThrottledMasoSendData), AnyFlags)!;
        if (sendData is null) return false;

        int paramCount = sendData.GetParameters().Length;
        GuardedHookResult res = IlConflictGuard.TryInstallILHook(
            "PerfFixes.MasomodeEX.WorldDataThrottle",
            target,
            il =>
            {
                int replaced = 0;
                foreach (Instruction ins in il.Body.Instructions)
                {
                    if (ins.OpCode == CecilOpCodes.Call && ins.Operand is MethodReference mr &&
                        mr.DeclaringType.FullName == "Terraria.NetMessage" && mr.Name == "SendData" &&
                        mr.Parameters.Count == paramCount)
                    {
                        ins.Operand = il.Import(throttled);
                        replaced++;
                    }
                }
                return replaced > 0;
            },
            config: order);

        if (res.Hook is not null) { created.Add(res.Hook); return true; }
        return false;
    }

    private static void ThrottledMasoSendData(int msgType, int remoteClient, int ignoreClient, NetworkText text, int number, float number2, float number3, float number4, int number5, int number6, int number7)
    {
        if (msgType == 7 && Main.netMode == 2 && _masoState is not null)
        {
            long state = _masoState() * 31 + (Main.bloodMoon ? 2 : 0) + (Main.eclipse ? 1 : 0);
            if (state == _masoLastState && Main.GameUpdateCount - _masoLastSent < 60) return;
            _masoLastState = state;
            _masoLastSent = Main.GameUpdateCount;
        }
        NetMessage.SendData(msgType, remoteClient, ignoreClient, text, number, number2, number3, number4, number5, number6, number7);
    }

    // ---- 18. HighFpsTileChanges ----
    private static bool ApplyHighFpsTileChanges(List<IDisposable> created, DetourConfig order)
    {
        if (Main.dedServ || Unsafe.SizeOf<TileWallWireStateData>() != 8) return false;
        if (!ModLoader.TryGetMod("HighFPSSupport", out Mod highFps) || highFps.Code is null) return false;

        Type? map = highFps.Code.GetType("HighFPSSupport.Optimizations.SolidTileOptimization+MotionMap");
        MethodInfo? state = map?.GetMethod("GetStateFromWorld", BindingFlags.Static | BindingFlags.NonPublic, new[] { typeof(Tile), typeof(int), typeof(int) });
        MethodInfo? update = map?.GetMethod("Update", AnyFlags);
        if (state is null || state.ReturnType != typeof(ulong) || update is null) return false;

        MethodInfo replacement = typeof(ModPackFixesOtherMods).GetMethod(nameof(FastTileStateHash), AnyFlags)!;
        GuardedHookResult updRes = IlConflictGuard.TryInstallILHook(
            "PerfFixes.HighFPS.MotionMapUpdate",
            update,
            il =>
            {
                var c = new ILCursor(il);
                int sites = 0;
                while (c.TryGotoNext(i => i.MatchCall(state)))
                {
                    c.Next!.Operand = il.Import(replacement);
                    sites++;
                }
                return sites > 0;
            },
            config: order);

        if (updRes.Hook is null) return false;
        created.Add(updRes.Hook);
        created.Add(new ILHook(state, il =>
        {
            var c = new ILCursor(il);
            c.Emit(CecilOpCodes.Ldarg_0);
            c.Emit(CecilOpCodes.Ldarg_1);
            c.Emit(CecilOpCodes.Ldarg_2);
            c.Emit(CecilOpCodes.Call, il.Import(replacement));
            c.Emit(CecilOpCodes.Ret);
        }, order));
        return true;
    }

    private static ulong FastTileStateHash(Tile tile, int x, int y)
    {
        ulong raw = Unsafe.As<TileWallWireStateData, ulong>(ref tile.Get<TileWallWireStateData>());
        ushort type = tile.TileType;
        ulong kind = type | ((ulong)tile.LiquidAmount << 16) | ((ulong)(byte)tile.LiquidType << 24) |
                     ((ulong)tile.Get<TileWallBrightnessInvisibilityData>().Data << 32);
        if (type < TextureAssets.Tile.Length && TextureAssets.Tile[type].IsLoaded)
        {
            byte paint = tile.TileColor;
            if (paint == 0 || Main.instance.TilePaintSystem.TryGetTileAndRequestIfNotReady(type, 0, paint) is not null)
            {
                kind |= 0x10000000000uL;
            }
        }
        ulong light = Lighting.GetColor(x, y).PackedValue;
        return SplitMix64(SplitMix64(raw ^ (kind * 11400714819323198485uL)) ^ (light * 14029467366897019727uL)) | 1uL;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong SplitMix64(ulong z)
    {
        z ^= z >> 30;
        z *= 13787848793156543929uL;
        z ^= z >> 27;
        z *= 10723151780598845931uL;
        return z ^ (z >> 31);
    }

    // ---- 19. SteadyLight (HighFPSSupport dynamic light persistence) ----
    private static bool ApplySteadyLight(List<IDisposable> created, DetourConfig order)
    {
        if (Main.dedServ || !ModLoader.HasMod("HighFPSSupport")) return false;
        Type engine = typeof(LightingEngine);
        MethodInfo? add = engine.GetMethod(nameof(LightingEngine.AddLight), new[] { typeof(int), typeof(int), typeof(Vector3) });
        MethodInfo? apply = engine.GetMethod("ApplyPerFrameLights", AnyFlags, null, Type.EmptyTypes, null);
        MethodInfo? clear = engine.GetMethod(nameof(LightingEngine.Clear), Type.EmptyTypes);
        MethodInfo? rebuild = engine.GetMethod(nameof(LightingEngine.Rebuild), Type.EmptyTypes);
        if (add is null || apply is null || clear is null || rebuild is null ||
            engine.GetField("_workingLightMap", AnyFlags)?.FieldType != typeof(LightMap) ||
            engine.GetField("_workingProcessedArea", AnyFlags)?.FieldType != typeof(Rectangle))
        {
            return false;
        }

        for (int i = 0; i < SteadyBuckets.Length; i++) SteadyBuckets[i] = new LightBucket();

        created.Add(new Hook(add, (LightAddHook)OnSteadyAddLight, order));
        created.Add(new Hook(apply, (LightEngineHook)OnSteadyApplyLights, order));
        created.Add(new Hook(clear, (LightEngineHook)OnSteadyReset, order));
        created.Add(new Hook(rebuild, (LightEngineHook)OnSteadyReset, order));
        _steadyActive = true;
        return true;
    }

    private static void ForgetSteadyLight()
    {
        for (int i = 0; i < SteadyBuckets.Length; i++)
        {
            LightBucket? b = SteadyBuckets[i];
            if (b is not null)
            {
                b.Tick = -1L;
                b.Lights.Clear();
            }
        }
        lock (SteadyOffThread) SteadyOffThread.Clear();
        _steadyLastApplied = -1L;
    }

    private static void OnSteadyAddLight(LightAddOrig orig, LightingEngine self, int x, int y, Vector3 color)
    {
        if (!_steadyActive) { orig(self, x, y, color); return; }
        if (!Program.IsMainThread)
        {
            lock (SteadyOffThread) SteadyOffThread.Add((x, y, color));
            return;
        }
        PutSteadyLight(Main.GameUpdateCount, x, y, color);
    }

    private static void PutSteadyLight(long tick, int x, int y, Vector3 color)
    {
        LightBucket? bucket = SteadyBuckets[tick & 7];
        if (bucket is null) return;
        if (bucket.Tick != tick)
        {
            bucket.Lights.Clear();
            bucket.Tick = tick;
        }
        ref Vector3 slot = ref CollectionsMarshal.GetValueRefOrAddDefault(bucket.Lights, ((long)x << 32) | (uint)y, out bool exists);
        slot = exists ? Vector3.Max(slot, color) : color;
    }

    private static void OnSteadyApplyLights(LightEngineOrig orig, LightingEngine self)
    {
        orig(self);
        if (!_steadyActive) return;

        long now = Main.GameUpdateCount;
        lock (SteadyOffThread)
        {
            for (int i = 0; i < SteadyOffThread.Count; i++)
            {
                var (x, y, color) = SteadyOffThread[i];
                PutSteadyLight(now, x, y, color);
            }
            SteadyOffThread.Clear();
        }

        long startTick = Math.Max(Math.Min(now - 1, _steadyLastApplied < 0 ? now - 1 : _steadyLastApplied), now - 7);
        _steadyLastApplied = now;
        LightMap map = SteadyWorkingMap(self);
        Rectangle area = SteadyWorkingArea(self);

        for (long tick = Math.Max(startTick, 0L); tick <= now; tick++)
        {
            LightBucket? bucket = SteadyBuckets[tick & 7];
            if (bucket is null || bucket.Tick != tick) continue;
            foreach (KeyValuePair<long, Vector3> kv in bucket.Lights)
            {
                int x = (int)(kv.Key >> 32);
                int y = (int)kv.Key;
                if (area.Contains(x, y))
                {
                    Vector3 lit = map[x - area.X, y - area.Y];
                    map[x - area.X, y - area.Y] = Vector3.Max(lit, kv.Value);
                }
            }
        }
    }

    private static void OnSteadyReset(LightEngineOrig orig, LightingEngine self)
    {
        ForgetSteadyLight();
        orig(self);
    }
}
