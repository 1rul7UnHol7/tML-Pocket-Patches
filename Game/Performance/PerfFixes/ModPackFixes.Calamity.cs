using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.ModLoader;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;

namespace MobileLauncher.Patches.Performance.PerfFixes;

/// <summary>
/// Ported PerformanceFixes optimizations for CalamityMod, Luminance, CalamityEntropy, and CalamityOverhaul,
/// with Android EGL <c>IsContentLost</c> safety and complete mod-reload ALC reference cleanup.
/// </summary>
internal static class ModPackFixesCalamity
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    // ---- BossMusicScan ----
    private sealed class MusicSceneInfo
    {
        public int NpcType;
        public int? ProjType;
        public bool HasMusic;
        public int Distance;
        public int[] Additional = Array.Empty<int>();
        public uint Stamp;
    }

    private const uint BossMusicLifetime = 600u;
    private static readonly Dictionary<ModSceneEffect, MusicSceneInfo> BossMusicScenes = new(ReferenceEqualityComparer.Instance);
    private static readonly HashSet<ModSceneEffect> BossMusicUnreadable = new(ReferenceEqualityComparer.Instance);
    private static Func<ModSceneEffect, bool>? _bossMusicAdditionalCheck;
    private static MethodInfo? _bmNpcType, _bmProjType, _bmMusicModMusic, _bmVanillaMusic, _bmMusicDistance, _bmAdditionalNpcs;

    // ---- FlamethrowerBackpack ----
    private static bool[] _isFlamethrower = Array.Empty<bool>();
    private static Func<Player, bool>? _wearsCarapace;

    // ---- MetaballTargets ----
    private sealed class MetaballSpec
    {
        public object? SizeCallback;
        public object? Descriptor;
        public Point BackBuffer;
    }

    private const double MetaballIdleSeconds = 15.0;
    private static Func<IList>? _metaballs;
    private static Func<object, IList>? _layerTargets;
    private static Func<object, bool>? _anythingToDraw;
    private static Func<object, RenderTarget2D>? _leaseTarget;
    private static object? _metaballPool;
    private static IDictionary? _metaballPoolCache;
    private static MethodInfo? _metaballRent;
    private static MethodInfo? _metaballDescriptorFrom;
    private static Type? _metaballDescriptorType;
    private static readonly Dictionary<object, double> MetaballLastActive = new(ReferenceEqualityComparer.Instance);
    private static readonly Dictionary<object, List<MetaballSpec>> MetaballReleased = new(ReferenceEqualityComparer.Instance);
    private static readonly Stopwatch MetaballClock = Stopwatch.StartNew();
    private static double _lastIdleMetaballMaintenanceSec;

    // ---- PixelationLayers (Luminance + CalamityMod) ----
    private static readonly RenderTarget2D?[] ClearPixelTargets = new RenderTarget2D?[32];

    // ---- InvisibleRain (CalamityMod) ----
    private const string NuclearTorrentForegroundName = "CalamityMod.ForegroundDrawing.LoopingTextures.NuclearTorrentForeground";
    private static Type? _rainType;
    private static Func<object, float>? _getRainIntensity;
    private static float _rainIntensityMax = -1f;

    // ---- SubworldCheckCache (CalamityMod) ----
    private static uint _subworldCachedAt = uint.MaxValue;
    private static bool _subworldCached;

    // ---- TileBlendRemoval (CalamityMod) ----
    private static Func<int, bool>? _tileBlendContainsKey;

    // ---- CalamityEntropy: ShieldReflectCheck, DotBuffTable, OverlayPaths, BossbarColors ----
    private static int _welkingShieldType = -1;
    private static Func<object>? _dotBuffBuild;
    private static Func<int>? _dotBuffInstanceCount;
    private static object? _dotBuffTable;
    private static int _dotBuffBuiltFor = -1;

    private sealed class RefPairComparer : IEqualityComparer<(string, string)>
    {
        public bool Equals((string, string) x, (string, string) y) => ReferenceEquals(x.Item1, y.Item1) && ReferenceEquals(x.Item2, y.Item2);
        public int GetHashCode((string, string) p) => RuntimeHelpers.GetHashCode(p.Item1) * 31 + RuntimeHelpers.GetHashCode(p.Item2);
    }

    private static readonly Dictionary<(string, string), string> OverlayPathCache = new(new RefPairComparer());
    private static Func<string>? _overlayLifePath;
    private static Func<string>? _overlayManaPath;

    private static Dictionary<int, Color>? _entropyBossbarColors;
    private static Func<Color[], Color>? _entropyCountBossbarColor;
    private static readonly HashSet<int> EntropyBossbarTried = new();

    // ---- CalamityOverhaul: StrokeRotation & EmptyAmmoItem ----
    private static int _strokeLastBits = int.MinValue;
    private static float _strokeLastCos = 1f;
    private static float _strokeLastSin;
    private static Item? _sharedEmptyAmmo;

    internal static int Install(List<IDisposable> created, DetourConfig order)
    {
        int count = 0;
        count += ModPackFixesCoordinator.Try("Calamity.PolarityPulses", () => ApplyPolarityPulses(created, order));
        count += ModPackFixesCoordinator.Try("Calamity.BossMusicScan", () => ApplyBossMusicScan(created, order));
        count += ModPackFixesCoordinator.Try("Calamity.InvisibleRain", () => ApplyInvisibleRain(created, order));
        count += ModPackFixesCoordinator.Try("Calamity.FlamethrowerBackpack", () => ApplyFlamethrowerBackpack(created, order));
        count += ModPackFixesCoordinator.Try("Calamity.MetaballTargets", () => ApplyMetaballTargets(created, order));
        count += ModPackFixesCoordinator.Try("Calamity.SubworldCheckCache", () => ApplySubworldCheckCache(created, order));
        count += ModPackFixesCoordinator.Try("Calamity.TileBlendRemoval", () => ApplyTileBlendRemoval(created, order));
        count += ModPackFixesCoordinator.Try("Luminance.PixelationLayers", () => ApplyLuminancePixelation(created, order));
        count += ModPackFixesCoordinator.Try("Calamity.PixelationLayers", () => ApplyCalamityPixelation(created, order));
        count += ModPackFixesCoordinator.Try("Entropy.ShieldReflectCheck", () => ApplyShieldReflectCheck(created, order));
        count += ModPackFixesCoordinator.Try("Entropy.DotBuffTable", () => ApplyDotBuffTable(created, order));
        count += ModPackFixesCoordinator.Try("Entropy.OverlayPaths", () => ApplyOverlayPaths(created, order));
        count += ModPackFixesCoordinator.Try("Entropy.BossbarColors", () => ApplyEntropyBossbarColors(created, order));
        count += ModPackFixesCoordinator.Try("Overhaul.StrokeRotation", () => ApplyOverhaulStrokeRotation(created, order));
        count += ModPackFixesCoordinator.Try("Overhaul.EmptyAmmoItem", () => ApplyOverhaulEmptyAmmoItem(created, order));
        return count;
    }

    internal static void InvalidateWorld() => _subworldCachedAt = uint.MaxValue;

    internal static void Clear()
    {
        BossMusicScenes.Clear();
        BossMusicUnreadable.Clear();
        _bossMusicAdditionalCheck = null;
        _bmNpcType = _bmProjType = _bmMusicModMusic = _bmVanillaMusic = _bmMusicDistance = _bmAdditionalNpcs = null;

        _isFlamethrower = Array.Empty<bool>();
        _wearsCarapace = null;

        MetaballLastActive.Clear();
        MetaballReleased.Clear();
        _lastIdleMetaballMaintenanceSec = 0.0;
        _metaballs = null;
        _layerTargets = null;
        _anythingToDraw = null;
        _leaseTarget = null;
        _metaballPool = null;
        _metaballPoolCache = null;
        _metaballRent = null;
        _metaballDescriptorFrom = null;
        _metaballDescriptorType = null;

        Array.Clear(ClearPixelTargets);

        _rainType = null;
        _getRainIntensity = null;
        _rainIntensityMax = -1f;

        _subworldCachedAt = uint.MaxValue;
        _tileBlendContainsKey = null;

        _welkingShieldType = -1;
        _dotBuffBuild = null;
        _dotBuffInstanceCount = null;
        _dotBuffTable = null;
        _dotBuffBuiltFor = -1;

        OverlayPathCache.Clear();
        _overlayLifePath = _overlayManaPath = null;

        _entropyBossbarColors = null;
        _entropyCountBossbarColor = null;
        EntropyBossbarTried.Clear();

        _strokeLastBits = int.MinValue;
        _sharedEmptyAmmo = null;
    }

    // ---- 1. PolarityPulses ----
    private static bool ApplyPolarityPulses(List<IDisposable> created, DetourConfig order)
    {
        MethodInfo? target = ModPackFixesCoordinator.FindMethod("CalamityMod", "CalamityMod.NPCs.CalamityPolarityNPC", "PostDraw",
            new[] { typeof(NPC), typeof(SpriteBatch), typeof(Vector2), typeof(Color) });
        if (target is null) return false;
        FieldInfo? pulses = target.DeclaringType?.GetField("pulses", AnyFlags);
        MethodInfo? countGet = pulses?.FieldType.GetProperty("Count")?.GetGetMethod();
        if (pulses is null || countGet is null) return false;

        created.Add(new ILHook(target, il =>
        {
            var c = new ILCursor(il);
            ILLabel proceed = c.DefineLabel();
            c.Emit(CecilOpCodes.Ldarg_0);
            c.Emit(CecilOpCodes.Ldfld, il.Import(pulses));
            c.Emit(CecilOpCodes.Dup);
            ILLabel nonNull = c.DefineLabel();
            c.Emit(CecilOpCodes.Brtrue, nonNull);
            c.Emit(CecilOpCodes.Pop);
            c.Emit(CecilOpCodes.Ret);
            c.MarkLabel(nonNull);
            c.Emit(CecilOpCodes.Callvirt, il.Import(countGet));
            c.Emit(CecilOpCodes.Brtrue, proceed);
            c.Emit(CecilOpCodes.Ret);
            c.MarkLabel(proceed);
        }, order));
        return true;
    }

    // ---- 2. BossMusicScan ----
    private static bool ApplyBossMusicScan(List<IDisposable> created, DetourConfig order)
    {
        if (!ModLoader.TryGetMod("CalamityMod", out Mod calamity) || calamity.Code is null) return false;
        Type? baseType = calamity.Code.GetType("CalamityMod.Systems.BaseMusicSceneEffect");
        MethodInfo? target = baseType?.GetMethod("SetSceneEffect", new[] { typeof(Player) });
        if (baseType is null || target is null || target.ReturnType != typeof(bool)) return false;

        static MethodInfo? PropGet(Type t, string name, Type ret)
        {
            MethodInfo? g = t.GetProperty(name)?.GetMethod;
            return g is not null && g.ReturnType == ret ? g : null;
        }

        _bmNpcType = PropGet(baseType, "NPCType", typeof(int));
        _bmProjType = PropGet(baseType, "ProjType", typeof(int?));
        _bmMusicModMusic = PropGet(baseType, "MusicModMusic", typeof(int?));
        _bmVanillaMusic = PropGet(baseType, "VanillaMusic", typeof(int));
        _bmMusicDistance = PropGet(baseType, "MusicDistance", typeof(int));
        _bmAdditionalNpcs = PropGet(baseType, "AdditionalNPCs", typeof(int[]));
        MethodInfo? check = baseType.GetMethod("AdditionalCheck", Type.EmptyTypes);

        if (_bmNpcType is null || _bmProjType is null || _bmMusicModMusic is null ||
            _bmVanillaMusic is null || _bmMusicDistance is null || _bmAdditionalNpcs is null ||
            check is null || check.ReturnType != typeof(bool))
        {
            return false;
        }

        ParameterExpression selfParam = Expression.Parameter(typeof(ModSceneEffect));
        _bossMusicAdditionalCheck = Expression.Lambda<Func<ModSceneEffect, bool>>(
            Expression.Call(Expression.Convert(selfParam, baseType), check), selfParam).Compile();

        created.Add(new ILHook(target, il =>
        {
            var c = new ILCursor(il);
            var resVar = new VariableDefinition(il.Module.TypeSystem.Boolean);
            il.Body.Variables.Add(resVar);
            ILLabel fallback = c.DefineLabel();
            c.Emit(CecilOpCodes.Ldarg_0);
            c.Emit(CecilOpCodes.Ldarg_1);
            c.Emit(CecilOpCodes.Ldloca, resVar);
            c.Emit(CecilOpCodes.Call, il.Import(typeof(ModPackFixesCalamity).GetMethod(nameof(TryBossMusicScan), AnyFlags)!));
            c.Emit(CecilOpCodes.Brfalse, fallback);
            c.Emit(CecilOpCodes.Ldloc, resVar);
            c.Emit(CecilOpCodes.Ret);
            c.MarkLabel(fallback);
        }, order));
        return true;
    }

    private static bool TryBossMusicScan(ModSceneEffect self, Player player, out bool result)
    {
        result = false;
        if (_bossMusicAdditionalCheck is null || !Program.IsMainThread) return false;
        MusicSceneInfo? s = FetchMusicScene(self);
        if (s is null) return false;
        if (!_bossMusicAdditionalCheck(self) || !s.HasMusic) return true;

        var screen = new Rectangle((int)Main.screenPosition.X, (int)Main.screenPosition.Y, Main.screenWidth, Main.screenHeight);
        int d = s.Distance;
        int size = d * 2;
        foreach (NPC npc in Main.ActiveNPCs)
        {
            if (npc.type == s.NpcType || Array.IndexOf(s.Additional, npc.type) >= 0)
            {
                Vector2 center = npc.Center;
                if (screen.Intersects(new Rectangle((int)center.X - d, (int)center.Y - d, size, size)))
                {
                    result = true;
                    return true;
                }
            }
        }

        if (s.ProjType.HasValue)
        {
            int projType = s.ProjType.Value;
            foreach (Projectile p in Main.ActiveProjectiles)
            {
                if (p.type == projType)
                {
                    Vector2 center = p.Center;
                    if (screen.Intersects(new Rectangle((int)center.X - d, (int)center.Y - d, size, size)))
                    {
                        result = true;
                        return true;
                    }
                }
            }
        }

        return true;
    }

    private static MusicSceneInfo? FetchMusicScene(ModSceneEffect self)
    {
        if (BossMusicScenes.TryGetValue(self, out MusicSceneInfo? s) && Main.GameUpdateCount - s.Stamp < BossMusicLifetime)
        {
            return s;
        }
        if (BossMusicUnreadable.Contains(self))
        {
            return null;
        }

        try
        {
            s ??= new MusicSceneInfo();
            s.NpcType = (int)_bmNpcType!.Invoke(self, null)!;
            s.ProjType = (int?)_bmProjType!.Invoke(self, null);
            s.HasMusic = ((int?)_bmMusicModMusic!.Invoke(self, null)).HasValue || (int)_bmVanillaMusic!.Invoke(self, null)! != -1;
            s.Distance = (int)_bmMusicDistance!.Invoke(self, null)!;
            s.Additional = (int[]?)_bmAdditionalNpcs!.Invoke(self, null) ?? Array.Empty<int>();
            s.Stamp = Main.GameUpdateCount;
            BossMusicScenes[self] = s;
            return s;
        }
        catch
        {
            BossMusicScenes.Remove(self);
            BossMusicUnreadable.Add(self);
            return null;
        }
    }

    // ---- 3. InvisibleRain ----
    private static bool ApplyInvisibleRain(List<IDisposable> created, DetourConfig order)
    {
        if (Main.dedServ || !ModLoader.TryGetMod("CalamityMod", out Mod calamity) || calamity.Code is null) return false;
        Type? baseType = calamity.Code.GetType("CalamityMod.ForegroundDrawing.LoopingTextures.LoopingTextureForeground");
        Type? rainType = calamity.Code.GetType(NuclearTorrentForegroundName);
        MethodInfo? target = baseType?.GetMethod("PostDrawTiles", Type.EmptyTypes);
        FieldInfo? rainIntensityField = baseType?.GetField("Intensity");
        if (baseType is null || rainType is null || target is null ||
            rainIntensityField?.FieldType != typeof(float) || rainType.GetProperty("IntensityMaximum") is null)
        {
            return false;
        }

        ParameterExpression objParam = Expression.Parameter(typeof(object), "self");
        _getRainIntensity = Expression.Lambda<Func<object, float>>(
            Expression.Field(Expression.Convert(objParam, baseType), rainIntensityField), objParam).Compile();
        _rainType = rainType;

        GuardedHookResult res = IlConflictGuard.TryInstallILHook(
            "PerfFixes.Calamity.InvisibleRain",
            target,
            il =>
            {
                var c = new ILCursor(il);
                if (!c.TryGotoNext(MoveType.Before,
                    i => i.MatchLdsfld<Main>(nameof(Main.spriteBatch)),
                    i => i.MatchCallvirt<SpriteBatch>(nameof(SpriteBatch.Begin)) && ((MethodReference)i.Operand).Parameters.Count == 0))
                {
                    return false;
                }

                ILCursor begin = c.Clone();
                if (!c.TryGotoNext(MoveType.After,
                    i => i.MatchLdsfld<Main>(nameof(Main.spriteBatch)),
                    i => i.MatchCallvirt<SpriteBatch>(nameof(SpriteBatch.End)) && ((MethodReference)i.Operand).Parameters.Count == 0))
                {
                    return false;
                }

                ILLabel afterEnd = c.MarkLabel();
                begin.Emit(CecilOpCodes.Ldarg_0);
                begin.Emit(CecilOpCodes.Call, il.Import(typeof(ModPackFixesCalamity).GetMethod(nameof(ShouldDrawRainForeground), AnyFlags)!));
                begin.Emit(CecilOpCodes.Brfalse, afterEnd);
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

    private static bool ShouldDrawRainForeground(ModSystem self)
    {
        Func<object, float>? getIntensity = _getRainIntensity;
        if (getIntensity is null || self.GetType() != _rainType)
        {
            return true;
        }

        if (_rainIntensityMax < 0f)
        {
            _rainIntensityMax = (float)(self.GetType().GetProperty("IntensityMaximum")?.GetValue(self) ?? 1f);
        }

        float intensity = getIntensity(self);
        if (intensity >= 0.0019607844f) return true;
        return _rainIntensityMax > 0f && intensity / _rainIntensityMax / 4f >= 0.0019607844f;
    }

    // ---- 4. FlamethrowerBackpack ----
    private static bool ApplyFlamethrowerBackpack(List<IDisposable> created, DetourConfig order)
    {
        if (Main.dedServ || !ModLoader.TryGetMod("CalamityMod", out Mod calamity) || calamity.Code is null) return false;
        Type? playerType = calamity.Code.GetType("CalamityMod.CalPlayer.CalamityPlayer");
        MethodInfo? target = playerType?.GetMethod("ModifyDrawInfo", new[] { typeof(PlayerDrawSet).MakeByRefType() });
        FieldInfo? carapace = playerType?.GetField("plaguebringerCarapace");
        if (playerType is null || target is null || carapace?.FieldType != typeof(bool)) return false;

        ParameterExpression p = Expression.Parameter(typeof(Player));
        MethodInfo getModPlayer = typeof(Player).GetMethods()
            .First(m => m.Name == nameof(Player.GetModPlayer) && m.IsGenericMethod && m.GetParameters().Length == 0)
            .MakeGenericMethod(playerType);
        _wearsCarapace = Expression.Lambda<Func<Player, bool>>(
            Expression.Field(Expression.Call(p, getModPlayer), carapace), p).Compile();

        Dictionary<string, int> itemsByClass = ModContent.GetContent<ModItem>()
            .Where(i => i.Mod == calamity)
            .GroupBy(i => i.GetType().FullName!)
            .ToDictionary(g => g.Key, g => g.First().Type);

        GuardedHookResult res = IlConflictGuard.TryInstallILHook(
            "PerfFixes.Calamity.FlamethrowerBackpack",
            target,
            il =>
            {
                var found = new List<int>();
                foreach (Instruction ins in il.Body.Instructions)
                {
                    if (ins.OpCode == CecilOpCodes.Call && ins.Operand is GenericInstanceMethod gim &&
                        gim.Name == "ItemType" && gim.DeclaringType.FullName == "Terraria.ModLoader.ModContent" &&
                        gim.GenericArguments.Count == 1 &&
                        itemsByClass.TryGetValue(gim.GenericArguments[0].FullName.Replace('/', '+'), out int id))
                    {
                        found.Add(id);
                    }
                }

                if (found.Count == 0) return false;
                bool[] flags = new bool[ItemLoader.ItemCount];
                foreach (int id in found)
                {
                    if ((uint)id < (uint)flags.Length) flags[id] = true;
                }
                _isFlamethrower = flags;

                var c = new ILCursor(il);
                ILLabel proceed = c.DefineLabel();
                c.Emit(CecilOpCodes.Ldarg_1);
                c.Emit(CecilOpCodes.Call, il.Import(typeof(ModPackFixesCalamity).GetMethod(nameof(MayDrawBackpack), AnyFlags)!));
                c.Emit(CecilOpCodes.Brtrue, proceed);
                c.Emit(CecilOpCodes.Ret);
                c.MarkLabel(proceed);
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

    private static bool MayDrawBackpack(ref PlayerDrawSet drawInfo)
    {
        if (drawInfo.shadow != 0f) return false;
        Player? player = drawInfo.drawPlayer;
        if (player is null || _wearsCarapace is null) return true;
        int held = player.HeldItem?.type ?? 0;
        if ((uint)held < (uint)_isFlamethrower.Length && _isFlamethrower[held]) return true;
        return _wearsCarapace(player);
    }

    // ---- 5. MetaballTargets ----
    private static bool ApplyMetaballTargets(List<IDisposable> created, DetourConfig order)
    {
        if (Main.dedServ || !ModLoader.TryGetMod("CalamityMod", out Mod calamity) || calamity.Code is null) return false;
        Type? manager = calamity.Code.GetType("CalamityMod.Graphics.Metaballs.MetaballManager");
        Type? metaball = calamity.Code.GetType("CalamityMod.Graphics.Metaballs.Metaball");
        Type? poolType = calamity.Code.GetType("CalamityMod.Utilities.Daybreak.Buffers.ScreenspaceTargetPool");
        Type? leaseType = calamity.Code.GetType("CalamityMod.Utilities.Daybreak.Buffers.RenderTargetLease");
        _metaballDescriptorType = calamity.Code.GetType("CalamityMod.Utilities.Daybreak.Buffers.RenderTargetDescriptor");

        FieldInfo? listField = manager?.GetField("metaballs", AnyFlags);
        FieldInfo? targetsField = metaball?.GetField("LayerTargets", AnyFlags);
        PropertyInfo? anythingProp = metaball?.GetProperty("AnythingToDraw", AnyFlags);
        PropertyInfo? targetProp = leaseType?.GetProperty("Target", AnyFlags);
        PropertyInfo? sharedProp = poolType?.GetProperty("Shared", BindingFlags.DeclaredOnly | AnyFlags);
        FieldInfo? cacheField = poolType?.GetField("cache", AnyFlags);
        Type? sizeType = poolType?.GetNestedType("GetTargetSize", AnyFlags);
        MethodInfo? prepare = manager?.GetMethod("PrepareMetaballTargets", AnyFlags);

        if (manager is null || metaball is null || poolType is null || leaseType is null || _metaballDescriptorType is null ||
            listField is null || targetsField is null || anythingProp?.PropertyType != typeof(bool) ||
            targetProp?.PropertyType != typeof(RenderTarget2D) || sharedProp is null || cacheField is null ||
            sizeType is null || prepare is null || prepare.GetParameters().Length != 0)
        {
            return false;
        }

        _metaballRent = poolType.GetMethod("Rent", AnyFlags, null,
            new[] { typeof(GraphicsDevice), sizeType, typeof(Nullable<>).MakeGenericType(_metaballDescriptorType) }, null);
        _metaballDescriptorFrom = _metaballDescriptorType.GetMethod("From", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null,
            new[] { typeof(RenderTarget2D) }, null);
        _metaballPool = sharedProp.GetValue(null);
        _metaballPoolCache = _metaballPool is not null ? cacheField.GetValue(_metaballPool) as IDictionary : null;

        if (_metaballRent is null || _metaballDescriptorFrom is null || _metaballPool is null || _metaballPoolCache is null)
        {
            return false;
        }

        ParameterExpression self = Expression.Parameter(typeof(object));
        _metaballs = Expression.Lambda<Func<IList>>(Expression.Convert(Expression.Field(null, listField), typeof(IList))).Compile();
        _layerTargets = Expression.Lambda<Func<object, IList>>(Expression.Convert(Expression.Field(Expression.Convert(self, metaball), targetsField), typeof(IList)), self).Compile();
        _anythingToDraw = Expression.Lambda<Func<object, bool>>(Expression.Property(Expression.Convert(self, metaball), anythingProp), self).Compile();
        _leaseTarget = Expression.Lambda<Func<object, RenderTarget2D>>(Expression.Property(Expression.Convert(self, leaseType), targetProp), self).Compile();

        created.Add(new ILHook(prepare, il =>
        {
            new ILCursor(il).Emit(CecilOpCodes.Call, il.Import(typeof(ModPackFixesCalamity).GetMethod(nameof(BeforePrepareMetaballs), AnyFlags)!));
        }, order));
        return true;
    }

    internal static void MaintainIdleMetaballTargets()
    {
        if (_metaballs is null) return;
        double now = MetaballClock.Elapsed.TotalSeconds;
        if (now - _lastIdleMetaballMaintenanceSec < 1.0) return;
        _lastIdleMetaballMaintenanceSec = now;
        BeforePrepareMetaballs();
    }

    private static void BeforePrepareMetaballs()
    {
        if (_metaballs is null || _layerTargets is null || _anythingToDraw is null || !Program.IsMainThread)
        {
            return;
        }

        try
        {
            double now = MetaballClock.Elapsed.TotalSeconds;
            IList all = _metaballs();
            for (int i = 0; i < all.Count; i++)
            {
                object? m = all[i];
                if (m is null) continue;
                try
                {
                    IList leases = _layerTargets(m);
                    if (_anythingToDraw(m))
                    {
                        MetaballLastActive[m] = now;
                        if (leases.Count == 0 && MetaballReleased.TryGetValue(m, out List<MetaballSpec>? specs))
                        {
                            if (RecreateMetaballTargets(leases, specs)) MetaballReleased.Remove(m);
                        }
                        continue;
                    }

                    if (!MetaballLastActive.TryGetValue(m, out double since))
                    {
                        since = MetaballLastActive[m] = now;
                    }

                    if (leases.Count > 0 && now - since > MetaballIdleSeconds)
                    {
                        ReleaseMetaballTargets(m, leases);
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[MobilePerfCalamity] Retrying {m.GetType().Name} targets later: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfCalamity] metaball target maintenance deferred: {ex.Message}");
        }
    }

    private static void ReleaseMetaballTargets(object m, IList leases)
    {
        if (_metaballPoolCache is null || _leaseTarget is null || _metaballDescriptorFrom is null) return;
        foreach (object? lease in leases)
        {
            if (lease is null || !_metaballPoolCache.Contains(lease)) return;
        }

        var specs = new List<MetaballSpec>(leases.Count);
        PresentationParameters pp = Main.instance.GraphicsDevice.PresentationParameters;
        foreach (object? lease in leases)
        {
            RenderTarget2D rt = _leaseTarget(lease!);
            specs.Add(new MetaballSpec
            {
                SizeCallback = _metaballPoolCache[lease!],
                BackBuffer = new Point(pp.BackBufferWidth, pp.BackBufferHeight),
                Descriptor = _metaballDescriptorFrom.Invoke(null, new object[] { rt }),
            });
        }
        MetaballReleased[m] = specs;
        while (leases.Count > 0)
        {
            var lease = (IDisposable)leases[leases.Count - 1]!;
            leases.RemoveAt(leases.Count - 1);
            try { lease.Dispose(); }
            catch (Exception ex) { Console.WriteLine($"[MobilePerfCalamity] Lease disposal failed: {ex.Message}"); }
        }
    }

    internal static bool TryRestoreLayers(IList leases, int count, Func<int, object?> rent)
    {
        try
        {
            for (int i = 0; i < count; i++)
            {
                object lease = rent(i) ?? throw new InvalidOperationException("No metaball lease");
                leases.Add(lease);
            }
            return true;
        }
        catch
        {
            while (leases.Count > 0)
            {
                int last = leases.Count - 1;
                var lease = leases[last] as IDisposable;
                leases.RemoveAt(last);
                lease?.Dispose();
            }
            throw;
        }
    }

    private static bool RecreateMetaballTargets(IList leases, List<MetaballSpec> specs)
    {
        if (_metaballDescriptorType is null || _metaballRent is null || _metaballPool is null || _leaseTarget is null) return false;
        GraphicsDevice device = Main.instance.GraphicsDevice;
        PresentationParameters pp = device.PresentationParameters;
        var backBuffer = new Point(pp.BackBufferWidth, pp.BackBufferHeight);
        return TryRestoreLayers(leases, specs.Count, i =>
        {
            MetaballSpec s = specs[i];
            // A null descriptor lets ScreenspaceTargetPool query the size callback after resize.
            object? descriptor = s.BackBuffer == backBuffer ? s.Descriptor : null;
            object? lease = _metaballRent.Invoke(_metaballPool, new[] { (object)device, s.SizeCallback!, descriptor });
            if (lease is null) return null;
            try
            {
                _leaseTarget(lease);
                return lease;
            }
            catch
            {
                (lease as IDisposable)?.Dispose();
                throw;
            }
        });
    }

    // ---- 6. SubworldCheckCache ----
    private static bool ApplySubworldCheckCache(List<IDisposable> created, DetourConfig order)
    {
        MethodInfo? target = ModPackFixesCoordinator.FindMethod("CalamityMod", "CalamityMod.WeakReferenceSupport", "InAnySubworld", Type.EmptyTypes);
        if (target is null || target.ReturnType != typeof(bool)) return false;

        created.Add(new Hook(target, (Func<Func<bool>, bool>)(orig =>
        {
            if (Main.gameMenu || !Program.IsMainThread) return orig();
            if (_subworldCachedAt != Main.GameUpdateCount)
            {
                _subworldCached = orig();
                _subworldCachedAt = Main.GameUpdateCount;
            }
            return _subworldCached;
        }), order));
        return true;
    }

    // ---- 7. TileBlendRemoval ----
    private static bool ApplyTileBlendRemoval(List<IDisposable> created, DetourConfig order)
    {
        MethodInfo? target = ModPackFixesCoordinator.FindMethod("CalamityMod", "CalamityMod.Systems.TileBlendMergeSystem", "RemoveBlendingRefData",
            new[] { typeof(int), typeof(int) });
        FieldInfo? field = target?.DeclaringType?.GetField("_TileBlendingRefs", BindingFlags.Static | BindingFlags.NonPublic);
        object? refs = field?.GetValue(null);
        MethodInfo? containsKey = refs?.GetType().GetMethod("ContainsKey", new[] { typeof(int) });
        if (target is null || field is null || !field.IsInitOnly || refs is null || containsKey is null ||
            !refs.GetType().Name.StartsWith("ConcurrentDictionary", StringComparison.Ordinal))
        {
            return false;
        }

        _tileBlendContainsKey = containsKey.CreateDelegate<Func<int, bool>>(refs);
        created.Add(new Hook(target, (Action<Action<int, int>, int, int>)((orig, x, y) =>
        {
            Func<int, bool>? check = _tileBlendContainsKey;
            if (check is null || !WorldGen.InWorld(x, y) || check(x + Main.tile.Width * y))
            {
                orig(x, y);
            }
        }), order));
        return true;
    }

    // ---- 8 & 9. PixelationLayers (Luminance + CalamityMod, Android IsContentLost safe) ----
    private static bool ApplyLuminancePixelation(List<IDisposable> created, DetourConfig order)
    {
        if (Main.dedServ || LuminancePerfPatch.IsPixelationHookActive) return false;
        Type? system = ModPackFixesCoordinator.FindType("Luminance", "Luminance.Core.Graphics.PrimitivePixelationSystem");
        Type? managed = ModPackFixesCoordinator.FindType("Luminance", "Luminance.Core.Graphics.ManagedRenderTarget");
        MethodInfo? fill = FindStaticByParamCount(system, "DrawPrimsToRenderTarget", 3);
        MethodInfo? show = FindStaticByParamCount(system, "DrawTargetScaled", 1);
        FieldInfo? target = managed?.GetField("target", BindingFlags.Instance | BindingFlags.NonPublic);
        if (fill is null || show is null || target?.FieldType != typeof(RenderTarget2D) ||
            fill.GetParameters()[0].ParameterType != typeof(RenderTarget2D) ||
            show.GetParameters()[0].ParameterType != managed)
        {
            return false;
        }

        created.Add(new ILHook(fill, il =>
        {
            var c = new ILCursor(il);
            ILLabel proceed = c.DefineLabel();
            c.Emit(CecilOpCodes.Ldarg_0);
            c.Emit(CecilOpCodes.Ldarg_1);
            c.Emit(CecilOpCodes.Call, il.Import(typeof(ModPackFixesCalamity).GetMethod(nameof(CollectionCount), AnyFlags)!));
            c.Emit(CecilOpCodes.Ldarg_2);
            c.Emit(CecilOpCodes.Call, il.Import(typeof(ModPackFixesCalamity).GetMethod(nameof(CollectionCount), AnyFlags)!));
            c.Emit(CecilOpCodes.Add);
            c.Emit(CecilOpCodes.Call, il.Import(typeof(ModPackFixesCalamity).GetMethod(nameof(PixelTargetStaysClear), AnyFlags)!));
            c.Emit(CecilOpCodes.Brfalse, proceed);
            c.Emit(CecilOpCodes.Ret);
            c.MarkLabel(proceed);
        }, order));

        created.Add(new ILHook(show, il =>
        {
            var c = new ILCursor(il);
            ILLabel proceed = c.DefineLabel();
            c.Emit(CecilOpCodes.Ldarg_0);
            c.Emit(CecilOpCodes.Ldfld, il.Import(target));
            c.Emit(CecilOpCodes.Call, il.Import(typeof(ModPackFixesCalamity).GetMethod(nameof(PixelTargetShowsNothing), AnyFlags)!));
            c.Emit(CecilOpCodes.Brfalse, proceed);
            c.Emit(CecilOpCodes.Ret);
            c.MarkLabel(proceed);
        }, order));
        return true;
    }

    private static bool ApplyCalamityPixelation(List<IDisposable> created, DetourConfig order)
    {
        if (Main.dedServ || CalamityPerfPatch.IsPixelationHookActive) return false;
        Type? system = ModPackFixesCoordinator.FindType("CalamityMod", "CalamityMod.Graphics.Primitives.PrimitivePixelationSystem");
        MethodInfo? fill = FindStaticByParamCount(system, "DrawPrimsToRenderTarget", 3);
        MethodInfo? show = FindStaticByParamCount(system, "DrawTargetScaled", 1);
        MethodInfo? targetOf = FindStaticByParamCount(system, "ReturnAssociatedRenderTarget", 1);
        if (fill is null || show is null || targetOf is null ||
            fill.GetParameters()[0].ParameterType != typeof(RenderTarget2D) ||
            targetOf.ReturnType != typeof(RenderTarget2D) ||
            targetOf.GetParameters()[0].ParameterType != show.GetParameters()[0].ParameterType)
        {
            return false;
        }

        created.Add(new ILHook(fill, il =>
        {
            var c = new ILCursor(il);
            ILLabel proceed = c.DefineLabel();
            c.Emit(CecilOpCodes.Ldarg_0);
            c.Emit(CecilOpCodes.Ldarg_2);
            c.Emit(CecilOpCodes.Call, il.Import(typeof(ModPackFixesCalamity).GetMethod(nameof(CollectionCount), AnyFlags)!));
            c.Emit(CecilOpCodes.Call, il.Import(typeof(ModPackFixesCalamity).GetMethod(nameof(PixelTargetStaysClear), AnyFlags)!));
            c.Emit(CecilOpCodes.Brfalse, proceed);
            c.Emit(CecilOpCodes.Ret);
            c.MarkLabel(proceed);
        }, order));

        created.Add(new ILHook(show, il =>
        {
            var c = new ILCursor(il);
            ILLabel proceed = c.DefineLabel();
            c.Emit(CecilOpCodes.Ldarg_0);
            c.Emit(CecilOpCodes.Call, il.Import(targetOf));
            c.Emit(CecilOpCodes.Call, il.Import(typeof(ModPackFixesCalamity).GetMethod(nameof(PixelTargetShowsNothing), AnyFlags)!));
            c.Emit(CecilOpCodes.Brfalse, proceed);
            c.Emit(CecilOpCodes.Ret);
            c.MarkLabel(proceed);
        }, order));
        return true;
    }

    private static MethodInfo? FindStaticByParamCount(Type? type, string name, int paramCount) =>
        type?.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .SingleOrDefault(m => m.Name == name && m.GetParameters().Length == paramCount);

    private static int CollectionCount(object? collection) => collection is ICollection c ? c.Count : 1;

    private static bool PixelTargetStaysClear(RenderTarget2D? target, int pending)
    {
        if (target is null || target.IsDisposed || target.IsContentLost || !Program.IsMainThread)
        {
            return false;
        }

        int at = PixelTargetIndexOf(target);
        if (pending > 0)
        {
            if (at >= 0) ClearPixelTargets[at] = null;
            return false;
        }

        if (at >= 0) return true;
        for (int i = 0; i < ClearPixelTargets.Length; i++)
        {
            RenderTarget2D? existing = ClearPixelTargets[i];
            if (existing is null || existing.IsDisposed || existing.IsContentLost)
            {
                ClearPixelTargets[i] = target;
                break;
            }
        }
        return false;
    }

    private static bool PixelTargetShowsNothing(RenderTarget2D? target) =>
        target is not null && !target.IsDisposed && !target.IsContentLost && Program.IsMainThread && PixelTargetIndexOf(target) >= 0;

    private static int PixelTargetIndexOf(RenderTarget2D target)
    {
        for (int i = 0; i < ClearPixelTargets.Length; i++)
        {
            if (ReferenceEquals(ClearPixelTargets[i], target)) return i;
        }
        return -1;
    }

    // ---- 10. CalamityEntropy ShieldReflectCheck ----
    private static bool ApplyShieldReflectCheck(List<IDisposable> created, DetourConfig order)
    {
        if (!ModLoader.TryGetMod("CalamityEntropy", out Mod entropy) || entropy.Code is null) return false;
        Type? global = entropy.Code.GetType("CalamityEntropy.Content.Projectiles.WelkingShieldGProj");
        MethodInfo? preAI = global?.GetMethod("PreAI", new[] { typeof(Projectile) });
        MethodInfo? canHit = global?.GetMethod("CanHitPlayer", new[] { typeof(Projectile), typeof(Player) });
        if (preAI is null || canHit is null || preAI.ReturnType != typeof(bool) || canHit.ReturnType != typeof(bool)) return false;
        if (!ModContent.TryFind<ModProjectile>("CalamityEntropy", "WelkingShield", out ModProjectile shield)) return false;

        byte[]? baseIl = typeof(GlobalProjectile).GetMethod("CanHitPlayer", new[] { typeof(Projectile), typeof(Player) })?.GetMethodBody()?.GetILAsByteArray();
        if (baseIl is null || baseIl.Length != 2 || baseIl[0] != 23 || baseIl[1] != 42) return false;

        _welkingShieldType = shield.Type;
        created.Add(PrefixTrueReturn(preAI, CecilOpCodes.Ldarg_1, nameof(AnyWelkingShieldFor), order));
        created.Add(PrefixTrueReturn(canHit, CecilOpCodes.Ldarg_2, nameof(PlayerHasWelkingShield), order));
        return true;
    }

    private static ILHook PrefixTrueReturn(MethodInfo target, OpCode loadArg, string checkName, DetourConfig order) =>
        new(target, il =>
        {
            var c = new ILCursor(il);
            ILLabel proceed = c.DefineLabel();
            c.Emit(loadArg);
            c.Emit(CecilOpCodes.Call, il.Import(typeof(ModPackFixesCalamity).GetMethod(checkName, AnyFlags)!));
            c.Emit(CecilOpCodes.Brtrue, proceed);
            c.Emit(CecilOpCodes.Ldc_I4_1);
            c.Emit(CecilOpCodes.Ret);
            c.MarkLabel(proceed);
        }, order);

    private static bool AnyWelkingShieldFor(Projectile projectile)
    {
        if (_welkingShieldType < 0) return true;
        if (projectile.damage <= 0 || !projectile.hostile) return false;
        foreach (Player p in Main.ActivePlayers)
        {
            if (p.ownedProjectileCounts[_welkingShieldType] > 0) return true;
        }
        return false;
    }

    private static bool PlayerHasWelkingShield(Player target) =>
        _welkingShieldType < 0 || target.ownedProjectileCounts[_welkingShieldType] > 0;

    // ---- 11. CalamityEntropy DotBuffTable ----
    private static bool ApplyDotBuffTable(List<IDisposable> created, DetourConfig order)
    {
        if (!ModLoader.TryGetMod("CalamityEntropy", out Mod entropy) || entropy.Code is null) return false;
        Type? dot = entropy.Code.GetType("CalamityEntropy.Content.Buffs.DotBuff");
        MethodInfo? instanceByType = dot?.GetMethod("InstanceByType", BindingFlags.Static | BindingFlags.Public, Type.EmptyTypes);
        FieldInfo? instances = dot?.GetField("Instances", BindingFlags.Static | BindingFlags.Public);
        MethodInfo? target = entropy.Code.GetType("CalamityEntropy.Common.EDamageOverTimeNPC")
            ?.GetMethod("UpdateLifeRegen", new[] { typeof(NPC), typeof(int).MakeByRefType() });
        if (dot is null || instanceByType is null || instances is null || target is null || !typeof(IList).IsAssignableFrom(instances.FieldType))
        {
            return false;
        }

        _dotBuffBuild = Expression.Lambda<Func<object>>(Expression.Convert(Expression.Call(instanceByType), typeof(object))).Compile();
        _dotBuffInstanceCount = Expression.Lambda<Func<int>>(
            Expression.Condition(
                Expression.Equal(Expression.Field(null, instances), Expression.Constant(null, instances.FieldType)),
                Expression.Constant(-1),
                Expression.Property(Expression.Convert(Expression.Field(null, instances), typeof(ICollection)), "Count"))).Compile();

        GuardedHookResult res = IlConflictGuard.TryInstallILHook(
            "PerfFixes.Entropy.DotBuffTable",
            target,
            il =>
            {
                int replaced = 0;
                foreach (Instruction ins in il.Body.Instructions.ToArray())
                {
                    if (ins.OpCode == CecilOpCodes.Call && ins.Operand is MethodReference mr &&
                        mr.Name == "InstanceByType" && mr.DeclaringType.FullName == dot.FullName)
                    {
                        TypeReference retType = mr.ReturnType;
                        ins.Operand = il.Import(typeof(ModPackFixesCalamity).GetMethod(nameof(GetCachedDotBuffTable), AnyFlags)!);
                        il.IL.InsertAfter(ins, il.IL.Create(CecilOpCodes.Castclass, retType));
                        replaced++;
                    }
                }
                return replaced > 0;
            },
            config: order);

        if (res.Hook is not null)
        {
            created.Add(res.Hook);
            return true;
        }
        return false;
    }

    private static object GetCachedDotBuffTable()
    {
        int count = _dotBuffInstanceCount!();
        if (_dotBuffTable is null || count != _dotBuffBuiltFor)
        {
            _dotBuffTable = _dotBuffBuild!();
            _dotBuffBuiltFor = count;
        }
        return _dotBuffTable;
    }

    // ---- 12. CalamityEntropy OverlayPaths ----
    private static bool ApplyOverlayPaths(List<IDisposable> created, DetourConfig order)
    {
        if (Main.dedServ || !ModLoader.TryGetMod("CalamityEntropy", out Mod entropy) || entropy.Code is null) return false;
        Type? overlay = entropy.Code.GetType("CalamityEntropy.Content.UI.EResourceOverlay");
        if (overlay is null) return false;

        MethodInfo? life = overlay.GetMethod("LifeTexturePath", BindingFlags.DeclaredOnly | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, Type.EmptyTypes);
        MethodInfo? mana = overlay.GetMethod("ManaTexturePath", BindingFlags.DeclaredOnly | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, Type.EmptyTypes);
        if (life?.ReturnType == typeof(string) && mana?.ReturnType == typeof(string))
        {
            _overlayLifePath = life.CreateDelegate<Func<string>>();
            _overlayManaPath = mana.CreateDelegate<Func<string>>();
        }

        MethodInfo cachedConcat = typeof(ModPackFixesCalamity).GetMethod(nameof(CachedOverlayConcat), AnyFlags)!;
        int patched = 0;
        foreach (string name in new[] { "PostDrawResource", "LifeTexturePath", "ManaTexturePath" })
        {
            MethodInfo? m = overlay.GetMethod(name, BindingFlags.DeclaredOnly | AnyFlags);
            if (m is null) continue;

            created.Add(new ILHook(m, il =>
            {
                foreach (Instruction ins in il.Body.Instructions)
                {
                    if (ins.OpCode != CecilOpCodes.Call || ins.Operand is not MethodReference mr) continue;
                    if (mr.DeclaringType.FullName == "System.String" && mr.Name == "Concat" &&
                        mr.Parameters.Count == 2 &&
                        mr.Parameters[0].ParameterType.FullName == "System.String" &&
                        mr.Parameters[1].ParameterType.FullName == "System.String")
                    {
                        ins.Operand = il.Import(cachedConcat);
                    }
                    else if (name == "PostDrawResource" && _overlayLifePath is not null &&
                             mr.DeclaringType.FullName == overlay.FullName && mr.Parameters.Count == 0 &&
                             (mr.Name == "LifeTexturePath" || mr.Name == "ManaTexturePath"))
                    {
                        ins.Operand = il.Import(typeof(ModPackFixesCalamity).GetMethod(
                            mr.Name == "LifeTexturePath" ? nameof(GetOverlayLifePath) : nameof(GetOverlayManaPath), AnyFlags)!);
                    }
                }
            }, order));
            patched++;
        }
        return patched > 0;
    }

    private static string GetOverlayLifePath() => _overlayLifePath!();
    private static string GetOverlayManaPath() => _overlayManaPath!();

    private static string CachedOverlayConcat(string a, string b)
    {
        if (a is null || b is null || !Program.IsMainThread) return a + b;
        if (OverlayPathCache.TryGetValue((a, b), out string? s)) return s;
        s = a + b;
        if (OverlayPathCache.Count < 512) OverlayPathCache[(a, b)] = s;
        return s;
    }

    // ---- 13. CalamityEntropy BossbarColors ----
    private static bool ApplyEntropyBossbarColors(List<IDisposable> created, DetourConfig order)
    {
        if (Main.dedServ || !ModLoader.TryGetMod("CalamityEntropy", out Mod entropy) || entropy.Code is null) return false;
        Type? bar = entropy.Code.GetType("CalamityEntropy.Common.EntropyBossbar");
        Type? sys = entropy.Code.GetType("CalamityEntropy.Common.EModSys");
        Type? mainType = entropy.Code.GetType("CalamityEntropy.CalamityEntropy");
        MethodInfo? getColor = bar?.GetMethod("getNpcBarColor", BindingFlags.Static | BindingFlags.Public, new[] { typeof(NPC) });
        MethodInfo? counter = sys?.GetMethod("GetColorForNPCBossbarFromTexture", BindingFlags.Static | BindingFlags.Public, new[] { typeof(Color[]) });
        FieldInfo? table = bar?.GetField("bossbarColor", BindingFlags.Static | BindingFlags.Public);
        FieldInfo? flag = mainType?.GetField("SetupBossbarClrAuto", BindingFlags.Static | BindingFlags.Public);
        if (getColor is null || counter is null || table?.FieldType != typeof(Dictionary<int, Color>) || flag?.FieldType != typeof(bool))
        {
            return false;
        }

        _entropyCountBossbarColor = counter.CreateDelegate<Func<Color[], Color>>();
        _entropyBossbarColors = table.GetValue(null) as Dictionary<int, Color>;
        if (_entropyBossbarColors is null) return false;

        flag.SetValue(null, false);
        created.Add(new Hook(getColor, (Func<Func<NPC, Color>, NPC, Color>)((orig, npc) =>
        {
            FillEntropyBossbarColor(npc.type);
            return orig(npc);
        }), order));
        return true;
    }

    private static void FillEntropyBossbarColor(int type)
    {
        if (_entropyBossbarColors is null || _entropyCountBossbarColor is null ||
            _entropyBossbarColors.ContainsKey(type) || !EntropyBossbarTried.Add(type) ||
            !ContentSamples.NpcsByNetId.TryGetValue(type, out NPC? sample) || !sample.boss)
        {
            return;
        }

        try
        {
            Main.instance.LoadNPC(type);
            Texture2D texture = LazyTexturesPatch.Real(TextureAssets.Npc[type].Value);
            Color[] pixels = new Color[texture.Width * texture.Height];
            texture.GetData(pixels);
            Color color = _entropyCountBossbarColor(pixels);
            if (color.A > 0)
            {
                _entropyBossbarColors[type] = color;
            }
        }
        catch
        {
        }
    }

    // ---- 14. CalamityOverhaul StrokeRotation ----
    private static bool ApplyOverhaulStrokeRotation(List<IDisposable> created, DetourConfig order)
    {
        if (Main.dedServ || !ModLoader.TryGetMod("CalamityOverhaul", out Mod overhaul) || overhaul.Code is null) return false;
        Type? pen = overhaul.Code.GetType("CalamityOverhaul.Content.UIs.UIEffect.SvgPathPen");
        MethodInfo? stroke = pen?.GetMethod("Stroke", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        MethodInfo? transform = pen?.GetMethod("Transform", BindingFlags.Static | BindingFlags.NonPublic, null,
            new[] { typeof(Vector2), typeof(Vector2), typeof(float), typeof(float) }, null);
        if (stroke is null || transform is null || transform.ReturnType != typeof(Vector2)) return false;

        GuardedHookResult res = IlConflictGuard.TryInstallILHook(
            "PerfFixes.Overhaul.StrokeRotation",
            stroke,
            il =>
            {
                var c = new ILCursor(il);
                int replaced = 0;
                while (c.TryGotoNext(MoveType.Before, i => i.MatchCall(transform)))
                {
                    c.Next!.Operand = il.Import(typeof(ModPackFixesCalamity).GetMethod(nameof(CachedStrokeTransform), AnyFlags)!);
                    replaced++;
                    c.Index++;
                }
                return replaced > 0;
            },
            config: order);

        if (res.Hook is not null)
        {
            created.Add(res.Hook);
            return true;
        }
        return false;
    }

    private static Vector2 CachedStrokeTransform(Vector2 point, Vector2 center, float scale, float rotation)
    {
        int bits = BitConverter.SingleToInt32Bits(rotation);
        if (bits != _strokeLastBits)
        {
            _strokeLastCos = MathF.Cos(rotation);
            _strokeLastSin = MathF.Sin(rotation);
            _strokeLastBits = bits;
        }
        Vector2 spun = point * scale;
        return new Vector2(
            center.X + spun.X * _strokeLastCos - spun.Y * _strokeLastSin,
            center.Y + spun.X * _strokeLastSin + spun.Y * _strokeLastCos);
    }

    // ---- 15. CalamityOverhaul EmptyAmmoItem ----
    private static bool ApplyOverhaulEmptyAmmoItem(List<IDisposable> created, DetourConfig order)
    {
        MethodInfo? target = ModPackFixesCoordinator.FindMethod("CalamityOverhaul", "CalamityOverhaul.Content.CWRItem", "PreSetDefaults", new[] { typeof(Item) });
        if (target is null || !target.IsStatic) return false;

        GuardedHookResult res = IlConflictGuard.TryInstallILHook(
            "PerfFixes.Overhaul.EmptyAmmoItem",
            target,
            il =>
            {
                var c = new ILCursor(il);
                int replaced = 0;
                FieldReference? fld = null;
                while (c.TryGotoNext(MoveType.Before,
                    i => i.MatchNewobj<Item>(),
                    i => i.MatchStfld(out fld) && fld.Name == "TargetLockAmmo"))
                {
                    c.Next!.OpCode = CecilOpCodes.Call;
                    c.Next.Operand = il.Import(typeof(ModPackFixesCalamity).GetMethod(nameof(GetSharedEmptyAmmo), AnyFlags)!);
                    replaced++;
                }
                return replaced == 1;
            },
            config: order);

        if (res.Hook is not null)
        {
            created.Add(res.Hook);
            return true;
        }
        return false;
    }

    private static Item GetSharedEmptyAmmo() => _sharedEmptyAmmo ??= new Item();
}
