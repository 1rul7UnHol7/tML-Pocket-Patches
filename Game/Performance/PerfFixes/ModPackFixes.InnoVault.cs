using System;
using System.Collections;
using System.Collections.Generic;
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
using Terraria.Localization;
using Terraria.ModLoader;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;

namespace MobileLauncher.Patches.Performance.PerfFixes;

/// <summary>
/// Ported PerformanceFixes optimizations for InnoVault:
/// <list type="bullet">
/// <item><c>ItemOverrideReject</c>: O(1) per-item-type &amp; per-hook-slot early reject across 18 hot <c>ItemRebuildLoader</c> hooks.</item>
/// <item><c>TileOverrideLookup</c>: O(1) per-tile-type early reject in <c>TileRebuildLoader.PreDraw</c>.</item>
/// <item><c>ScenarioKeys</c>: caches <c>NarrativeScenario.Key</c> per concrete type.</item>
/// <item><c>VaultDisplayNames</c>: culture-aware <c>ItemOverride.DisplayName</c> cache.</item>
/// <item><c>VaultInventoryDraw</c> &amp; <c>VaultNameHooks</c>: zero-alloc pooled walkers with full ALC cleanup on unload and separate Name/AffixName <c>orig</c> delegate invokers.</item>
/// </list>
/// </summary>
internal static class ModPackFixesInnoVault
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_nameOverride")]
    private static extern ref string? NameOverride(Item item);

    internal sealed class OverrideTypes
    {
        private readonly Func<IDictionary> _table;
        private readonly Func<int> _typeCount;
        private readonly Func<ICollection>? _universal;
        private IDictionary? _builtFrom;
        private int _builtCount = -1;
        private bool[] _has = Array.Empty<bool>();
        private bool[]?[] _hasFor = Array.Empty<bool[]?>();

        internal OverrideTypes(Func<IDictionary> table, Func<int> typeCount, Func<ICollection>? universal)
        {
            _universal = universal;
            _table = table;
            _typeCount = typeCount;
        }

        public static OverrideTypes? Of(string overrideType, Func<int> typeCount, bool requireUniversal = true)
        {
            if (!ModLoader.TryGetMod("InnoVault", out Mod vault) || vault.Code is null) return null;
            return Of(vault.Code.GetType(overrideType), typeCount, requireUniversal);
        }

        internal static OverrideTypes? Of(Type? type, Func<int> typeCount, bool requireUniversal = true)
        {
            const BindingFlags flags = BindingFlags.DeclaredOnly | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            PropertyInfo? universal = type?.GetProperty("UniversalInstances", flags);
            if (universal is not null && (universal.GetMethod is null || !typeof(ICollection).IsAssignableFrom(universal.PropertyType)))
            {
                return null;
            }
            if (requireUniversal && universal is null)
            {
                return null;
            }

            PropertyInfo? byId = type?.GetProperty("ByID", flags);
            if (byId?.GetMethod is null || !typeof(IDictionary).IsAssignableFrom(byId.PropertyType) ||
                !byId.PropertyType.IsGenericType || byId.PropertyType.GetGenericArguments()[0] != typeof(int))
            {
                return null;
            }

            Func<IDictionary> getter = Expression.Lambda<Func<IDictionary>>(
                Expression.Convert(Expression.Property(null, byId), typeof(IDictionary))).Compile();
            Func<ICollection>? getAll = universal is null
                ? null
                : Expression.Lambda<Func<ICollection>>(
                    Expression.Convert(Expression.Property(null, universal), typeof(ICollection))).Compile();
            return new OverrideTypes(getter, typeCount, getAll);
        }

        public bool Has(int type)
        {
            if (_universal is not null && _universal() is not { Count: 0 }) return true;
            return HasById(type);
        }

        private bool HasById(int type)
        {
            IDictionary? current = _table();
            if (current is null) return true;
            if (!ReferenceEquals(current, _builtFrom) || current.Count != _builtCount)
            {
                bool[] flags = new bool[Math.Max(_typeCount(), 1)];
                foreach (int id in current.Keys)
                {
                    if ((uint)id < (uint)flags.Length) flags[id] = true;
                }
                _has = flags;
                _hasFor = Array.Empty<bool[]?>();
                _builtCount = current.Count;
                _builtFrom = current;
            }
            return (uint)type < (uint)_has.Length ? _has[type] : true;
        }

        public bool Has(int type, int slot, MethodInfo baseMethod)
        {
            if (_universal is not null && _universal() is not { Count: 0 }) return true;
            if (!HasById(type)) return false;
            bool[]?[] bySlot = _hasFor;
            bool[]? flags = slot < bySlot.Length ? bySlot[slot] : null;
            if (flags is null)
            {
                flags = new bool[_has.Length];
                IDictionary? current = _builtFrom;
                if (current is null) return true;
                var replaces = new Dictionary<Type, bool>();
                foreach (DictionaryEntry pair in current)
                {
                    int id = (int)pair.Key;
                    if ((uint)id >= (uint)flags.Length) continue;
                    if (pair.Value is not IDictionary overrides) return true;
                    foreach (object? o in overrides.Values)
                    {
                        if (o is null) continue;
                        Type t = o.GetType();
                        if (!replaces.TryGetValue(t, out bool r))
                        {
                            r = replaces[t] = DoesReplace(t, baseMethod);
                        }
                        flags[id] |= r;
                    }
                }

                bool[]?[] grown = new bool[Math.Max(bySlot.Length, slot + 1)][];
                Array.Copy(bySlot, grown, bySlot.Length);
                grown[slot] = flags;
                if (ReferenceEquals(current, _builtFrom) && ReferenceEquals(bySlot, _hasFor))
                {
                    _hasFor = grown;
                }
            }

            return (uint)type < (uint)flags.Length ? flags[type] : true;
        }

        private static bool DoesReplace(Type type, MethodInfo baseMethod)
        {
            try
            {
                MethodInfo? m = type.GetMethod(
                    baseMethod.Name,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    baseMethod.GetParameters().Select(p => p.ParameterType).ToArray(),
                    null);
                return m is null || m.GetBaseDefinition() != baseMethod.GetBaseDefinition() || m.DeclaringType != baseMethod.DeclaringType;
            }
            catch (AmbiguousMatchException)
            {
                return true;
            }
        }
    }

    // ---- State ----
    private static readonly string[] HotItemHooks =
    {
        "Update", "CanPickup", "CanStackInWorld", "UpdateInventory", "UpdateEquip", "UpdateAccessory",
        "HoldItem", "HoldItemFrame", "UseItemFrame", "UseStyle", "UseItemHitbox", "ModifyItemScale",
        "ModifyWeaponDamage", "ModifyWeaponCrit", "ModifyWeaponKnockback", "ModifyManaCost",
        "PreDrawInInventory", "PostDrawInInventory",
    };

    private static OverrideTypes? _itemOverrides;
    private static readonly List<MethodInfo?> ItemBaseMethods = new();
    private static OverrideTypes? _tileOverrides;
    private static Dictionary<Type, string> _scenarioKeys = new();

    private sealed class KeptDisplayName
    {
        public readonly GameCulture Culture;
        public readonly LocalizedText Text;
        public KeptDisplayName(GameCulture culture, LocalizedText text) { Culture = culture; Text = text; }
    }

    private static readonly ConditionalWeakTable<object, KeptDisplayName> DisplayNameCache = new();
    private static readonly List<Action> GenericWalkerCleanups = new();

    public static class InventoryWalker<TOverride> where TOverride : class
    {
        private delegate bool? PreCall(TOverride o, Item item, SpriteBatch sb, Vector2 position, Rectangle frame, Color drawColor, Color itemColor, Vector2 origin, float scale);
        private delegate void PostCall(TOverride o, Item item, SpriteBatch sb, Vector2 position, Rectangle frame, Color drawColor, Color itemColor, Vector2 origin, float scale);

        private static Func<List<TOverride>>? _universal;
        private static Func<Dictionary<int, Dictionary<Type, TOverride>>>? _byId;
        private static Func<TOverride, bool>? _canOverride;
        private static PreCall? _preCall;
        private static PostCall? _postCall;

        [ThreadStatic]
        private static List<TOverride>?[]? _buffers;
        [ThreadStatic]
        private static int _depth;

        public static bool Bind(Type type)
        {
            MethodInfo? universalGet = type.GetProperty("UniversalInstances", BindingFlags.DeclaredOnly | AnyFlags)?.GetMethod;
            MethodInfo? byIdGet = type.GetProperty("ByID", BindingFlags.DeclaredOnly | AnyFlags)?.GetMethod;
            MethodInfo? can = type.GetMethod("CanOverride", BindingFlags.Instance | BindingFlags.Public, Type.EmptyTypes);
            Type[] args = { typeof(Item), typeof(SpriteBatch), typeof(Vector2), typeof(Rectangle), typeof(Color), typeof(Color), typeof(Vector2), typeof(float) };
            MethodInfo? onPre = type.GetMethod("On_PreDrawInInventory", BindingFlags.Instance | BindingFlags.Public, args);
            MethodInfo? onPost = type.GetMethod("On_PostDrawInInventory", BindingFlags.Instance | BindingFlags.Public, args);

            if (universalGet?.ReturnType != typeof(List<TOverride>) ||
                byIdGet?.ReturnType != typeof(Dictionary<int, Dictionary<Type, TOverride>>) ||
                can?.ReturnType != typeof(bool) || onPre?.ReturnType != typeof(bool?) || onPost?.ReturnType != typeof(void))
            {
                return false;
            }

            _universal = universalGet.CreateDelegate<Func<List<TOverride>>>();
            _byId = byIdGet.CreateDelegate<Func<Dictionary<int, Dictionary<Type, TOverride>>>>();
            _canOverride = can.CreateDelegate<Func<TOverride, bool>>();
            _preCall = onPre.CreateDelegate<PreCall>();
            _postCall = onPost.CreateDelegate<PostCall>();
            return true;
        }

        public static void Clear()
        {
            _universal = null;
            _byId = null;
            _canOverride = null;
            _preCall = null;
            _postCall = null;
            _buffers = null;
            _depth = 0;
        }

        public static bool? Pre(Item item, SpriteBatch sb, Vector2 position, Rectangle frame, Color drawColor, Color itemColor, Vector2 origin, float scale)
        {
            bool? result = null;
            List<TOverride> all = _universal!();
            for (int j = 0; j < all.Count; j++)
            {
                bool? ans = _preCall!(all[j], item, sb, position, frame, drawColor, itemColor, origin, scale);
                if (ans.HasValue) result = ans;
            }
            if (result.HasValue) return result;

            List<TOverride>? own = CollectApplying(item.type);
            if (own is null) return null;
            try
            {
                for (int i = 0; i < own.Count; i++)
                {
                    bool? ans = _preCall!(own[i], item, sb, position, frame, drawColor, itemColor, origin, scale);
                    if (ans.HasValue) result = ans;
                }
                return result;
            }
            finally
            {
                own.Clear();
                _depth--;
            }
        }

        public static void Post(Item item, SpriteBatch sb, Vector2 position, Rectangle frame, Color drawColor, Color itemColor, Vector2 origin, float scale)
        {
            List<TOverride>? own = CollectApplying(item.type);
            if (own is not null)
            {
                try
                {
                    for (int j = 0; j < own.Count; j++)
                    {
                        _postCall!(own[j], item, sb, position, frame, drawColor, itemColor, origin, scale);
                    }
                }
                finally
                {
                    own.Clear();
                    _depth--;
                }
            }

            List<TOverride> all = _universal!();
            for (int i = 0; i < all.Count; i++)
            {
                _postCall!(all[i], item, sb, position, frame, drawColor, itemColor, origin, scale);
            }
        }

        private static List<TOverride>? CollectApplying(int type)
        {
            if (!_byId!().TryGetValue(type, out Dictionary<Type, TOverride>? overrides)) return null;
            _buffers ??= new List<TOverride>?[8];
            if (_depth >= _buffers.Length) Array.Resize(ref _buffers, _depth * 2);
            List<TOverride> list = _buffers[_depth] ??= new List<TOverride>();
            list.Clear();
            foreach (TOverride o in overrides.Values)
            {
                if (_canOverride!(o)) list.Add(o);
            }
            if (list.Count == 0) return null;
            _depth++;
            return list;
        }
    }

    public static class NameWalker<TOverride> where TOverride : class
    {
        private delegate void ModifyCall(TOverride o, Item item, ref string name);

        private static Func<bool>? _loaded;
        private static Func<List<TOverride>>? _universal;
        private static Func<Dictionary<int, Dictionary<Type, TOverride>>>? _byId;
        private static Func<TOverride, bool>? _canOverride;
        private static Func<TOverride, bool>? _canLocalize;
        private static Func<TOverride, LocalizedText>? _displayName;
        private static ModifyCall? _modifyName;
        private static ModifyCall? _modifyAffixName;
        // Separate orig invokers prevent InvalidCastException if On_Name_Get_Hook and OnAffixNameHook use distinct delegate types.
        private static Func<Delegate, Item, string>? _invokeNameOrig;
        private static Func<Delegate, Item, string>? _invokeAffixOrig;

        [ThreadStatic]
        private static List<TOverride>?[]? _buffers;
        [ThreadStatic]
        private static int _depth;

        public static bool Bind(Type type, Type vaultLoad)
        {
            MethodInfo? loadedGet = vaultLoad.GetProperty("LoadenContent", BindingFlags.DeclaredOnly | AnyFlags)?.GetMethod;
            MethodInfo? universalGet = type.GetProperty("UniversalInstances", BindingFlags.DeclaredOnly | AnyFlags)?.GetMethod;
            MethodInfo? byIdGet = type.GetProperty("ByID", BindingFlags.DeclaredOnly | AnyFlags)?.GetMethod;
            MethodInfo? can = type.GetMethod("CanOverride", BindingFlags.Instance | BindingFlags.Public, Type.EmptyTypes);
            MethodInfo? localize = type.GetProperty("CanLoadLocalization", BindingFlags.Instance | BindingFlags.Public)?.GetMethod;
            MethodInfo? name = type.GetProperty("DisplayName", BindingFlags.Instance | BindingFlags.Public)?.GetMethod;
            Type[] args = { typeof(Item), typeof(string).MakeByRefType() };
            MethodInfo? modify = type.GetMethod("ModifyName", BindingFlags.Instance | BindingFlags.Public, args);
            MethodInfo? modifyAffix = type.GetMethod("ModifyAffixName", BindingFlags.Instance | BindingFlags.Public, args);

            if (loadedGet?.ReturnType != typeof(bool) || universalGet?.ReturnType != typeof(List<TOverride>) ||
                byIdGet?.ReturnType != typeof(Dictionary<int, Dictionary<Type, TOverride>>) ||
                can?.ReturnType != typeof(bool) || localize?.ReturnType != typeof(bool) ||
                name?.ReturnType != typeof(LocalizedText) || modify is null || modifyAffix is null)
            {
                return false;
            }

            _loaded = loadedGet.CreateDelegate<Func<bool>>();
            _universal = universalGet.CreateDelegate<Func<List<TOverride>>>();
            _byId = byIdGet.CreateDelegate<Func<Dictionary<int, Dictionary<Type, TOverride>>>>();
            _canOverride = can.CreateDelegate<Func<TOverride, bool>>();
            _canLocalize = localize.CreateDelegate<Func<TOverride, bool>>();
            _displayName = name.CreateDelegate<Func<TOverride, LocalizedText>>();
            _modifyName = modify.CreateDelegate<ModifyCall>();
            _modifyAffixName = modifyAffix.CreateDelegate<ModifyCall>();
            return true;
        }

        public static void BindOrig(Type origType, bool isAffix)
        {
            ParameterExpression d = Expression.Parameter(typeof(Delegate));
            ParameterExpression item = Expression.Parameter(typeof(Item));
            Func<Delegate, Item, string> invoker = Expression.Lambda<Func<Delegate, Item, string>>(
                Expression.Invoke(Expression.Convert(d, origType), item), d, item).Compile();
            if (isAffix) _invokeAffixOrig = invoker;
            else _invokeNameOrig = invoker;
        }

        public static void Clear()
        {
            _loaded = null;
            _universal = null;
            _byId = null;
            _canOverride = null;
            _canLocalize = null;
            _displayName = null;
            _modifyName = null;
            _modifyAffixName = null;
            _invokeNameOrig = null;
            _invokeAffixOrig = null;
            _buffers = null;
            _depth = 0;
        }

        public static string Name(Delegate orig, Item item)
        {
            if (!_loaded!()) return _invokeNameOrig!(orig, item);
            string result = ComputeOverridden(item, affix: false);
            return result.Length > 0 ? result : _invokeNameOrig!(orig, item);
        }

        public static string AffixName(Delegate orig, Item item)
        {
            if (!_loaded!()) return _invokeAffixOrig!(orig, item);
            string result = ComputeOverridden(item, affix: true);
            if (result.Length == 0) return _invokeAffixOrig!(orig, item);
            string? previous = NameOverride(item);
            item.SetNameOverride(result);
            try
            {
                return _invokeAffixOrig!(orig, item);
            }
            finally
            {
                NameOverride(item) = previous;
            }
        }

        private static string ComputeOverridden(Item item, bool affix)
        {
            string result = string.Empty;
            if (_byId!().TryGetValue(item.type, out Dictionary<Type, TOverride>? overrides))
            {
                _buffers ??= new List<TOverride>?[8];
                if (_depth >= _buffers.Length) Array.Resize(ref _buffers, _depth * 2);
                List<TOverride> list = _buffers[_depth] ??= new List<TOverride>();
                _depth++;
                try
                {
                    foreach (TOverride o in overrides.Values)
                    {
                        if (_canOverride!(o)) list.Add(o);
                    }

                    for (int j = 0; j < list.Count; j++)
                    {
                        TOverride o = list[j];
                        if (_canLocalize!(o))
                        {
                            result = _displayName!(o).Value;
                            (affix ? _modifyAffixName! : _modifyName!)(o, item, ref result);
                        }
                    }
                }
                finally
                {
                    list.Clear();
                    _depth--;
                }
            }

            List<TOverride> all = _universal!();
            for (int i = 0; i < all.Count; i++)
            {
                (affix ? _modifyAffixName! : _modifyName!)(all[i], item, ref result);
            }
            return result;
        }
    }

    internal static int Install(List<IDisposable> created, DetourConfig order)
    {
        if (!ModLoader.HasMod("InnoVault")) return 0;

        int count = 0;
        count += ModPackFixesCoordinator.Try("InnoVault.ItemOverrideReject", () => ApplyItemOverrideReject(created, order));
        count += ModPackFixesCoordinator.Try("InnoVault.TileOverrideLookup", () => ApplyTileOverrideLookup(created, order));
        count += ModPackFixesCoordinator.Try("InnoVault.ScenarioKeys", () => ApplyScenarioKeys(created, order));
        count += ModPackFixesCoordinator.Try("InnoVault.DisplayNames", () => ApplyVaultDisplayNames(created, order));
        count += ModPackFixesCoordinator.Try("InnoVault.InventoryDraw", () => ApplyVaultInventoryDraw(created, order));
        count += ModPackFixesCoordinator.Try("InnoVault.NameHooks", () => ApplyVaultNameHooks(created, order));
        return count;
    }

    internal static void Clear()
    {
        _itemOverrides = null;
        ItemBaseMethods.Clear();
        _tileOverrides = null;
        _scenarioKeys = new Dictionary<Type, string>();
        DisplayNameCache.Clear();
        foreach (Action cleanup in GenericWalkerCleanups)
        {
            try { cleanup(); } catch { }
        }
        GenericWalkerCleanups.Clear();
    }

    private static bool ApplyItemOverrideReject(List<IDisposable> created, DetourConfig order)
    {
        if (!ModLoader.TryGetMod("InnoVault", out Mod vault) || vault.Code is null) return false;
        Type? loader = vault.Code.GetType("InnoVault.GameSystem.ItemRebuildLoader");
        Type? overrideType = vault.Code.GetType("InnoVault.GameSystem.ItemOverride");
        _itemOverrides = OverrideTypes.Of("InnoVault.GameSystem.ItemOverride", () => ItemLoader.ItemCount);
        if (loader is null || _itemOverrides is null) return false;

        MethodInfo hasFor = typeof(ModPackFixesInnoVault).GetMethod(nameof(HasItemOverrideFor), AnyFlags)!;
        FieldInfo itemTypeField = typeof(Item).GetField(nameof(Item.type))!;
        int patched = 0;

        foreach (string name in HotItemHooks)
        {
            MethodInfo[] found = loader.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public)
                .Where(m => m.Name == name).ToArray();
            if (found.Length != 1) continue;
            MethodInfo method = found[0];
            ParameterInfo[] ps = method.GetParameters();
            bool returnsBool = method.ReturnType == typeof(bool);
            if (ps.Length == 0 || ps[0].ParameterType != typeof(Item) ||
                (method.ReturnType != typeof(void) && !returnsBool) ||
                (returnsBool && !BaseReturnsTrue(name, ps.Select(p => p.ParameterType).ToArray())))
            {
                continue;
            }

            MethodInfo? own = overrideType?.GetMethod(name, BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public,
                null, ps.Select(p => p.ParameterType).ToArray(), null);
            int slot = ItemBaseMethods.Count;
            ItemBaseMethods.Add(own is not null && own.IsVirtual && BaseDoesNothing(own) ? own : null);

            GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                $"PerfFixes.InnoVault.Item.{name}",
                method,
                il =>
                {
                    if (!OnlyForwardsToRemake(il, name)) return false;
                    var c = new ILCursor(il);
                    ILLabel proceed = c.DefineLabel();
                    c.Emit(CecilOpCodes.Ldarg_1);
                    c.Emit(CecilOpCodes.Ldfld, il.Import(itemTypeField));
                    c.Emit(CecilOpCodes.Ldc_I4, slot);
                    c.Emit(CecilOpCodes.Call, il.Import(hasFor));
                    c.Emit(CecilOpCodes.Brtrue, proceed);
                    if (returnsBool) c.Emit(CecilOpCodes.Ldc_I4_1);
                    c.Emit(CecilOpCodes.Ret);
                    c.MarkLabel(proceed);
                    return true;
                },
                config: order);

            if (res.Hook is not null)
            {
                created.Add(res.Hook);
                patched++;
            }
        }

        return patched > 0;
    }

    private static bool HasItemOverrideFor(int type, int slot)
    {
        if (_itemOverrides is null || !Program.IsMainThread) return true;
        MethodInfo? m = (uint)slot < (uint)ItemBaseMethods.Count ? ItemBaseMethods[slot] : null;
        return m is not null ? _itemOverrides.Has(type, slot, m) : _itemOverrides.Has(type);
    }

    private static bool BaseDoesNothing(MethodInfo m)
    {
        byte[]? il = m.GetMethodBody()?.GetILAsByteArray();
        if (il is null) return false;
        if (m.ReturnType == typeof(void))
        {
            return (il.Length == 1 && il[0] == 42) || (il.Length == 2 && il[0] == 0 && il[1] == 42);
        }
        if (m.ReturnType != typeof(bool?)) return false;
        if (il.Length == 10 && il[0] == 18 && il[1] == 0 && il[2] == 254 && il[3] == 21 && il[8] == 6 && il[9] == 42) return true;
        if (il.Length == 15 && il[0] == 0 && il[1] == 18 && il[2] == 0 && il[3] == 254 && il[4] == 21 && il[9] == 6 && il[10] == 10 && il[11] == 43 && il[12] == 0 && il[13] == 7 && il[14] == 42) return true;
        return false;
    }

    private static bool BaseReturnsTrue(string name, Type[] args)
    {
        byte[]? il = typeof(GlobalItem).GetMethod(name, args)?.GetMethodBody()?.GetILAsByteArray();
        return il is not null && il.Length == 2 && il[0] == 23 && il[1] == 42;
    }

    private static bool OnlyForwardsToRemake(ILContext il, string name)
    {
        bool forwards = false;
        foreach (Instruction ins in il.Instrs)
        {
            if (ins.Operand is not MethodReference mr) continue;
            string owner = mr.DeclaringType.FullName;
            if (mr.Name == "ProcessRemakeAction")
            {
                forwards = true;
            }
            else if (ins.OpCode != CecilOpCodes.Ldftn &&
                     !(mr.Name == ".ctor" && (owner.Contains("<>c__DisplayClass") || owner.StartsWith("System.Action") || owner.StartsWith("System.Func"))) &&
                     !owner.StartsWith("System.Nullable`1") &&
                     !(owner == "Terraria.ModLoader.GlobalItem" && mr.Name == name))
            {
                return false;
            }
        }
        return forwards;
    }

    private static bool ApplyTileOverrideLookup(List<IDisposable> created, DetourConfig order)
    {
        if (!ModLoader.TryGetMod("InnoVault", out Mod vault) || vault.Code is null) return false;
        MethodInfo? target = vault.Code.GetType("InnoVault.GameSystem.TileRebuildLoader")
            ?.GetMethod("PreDraw", new[] { typeof(int), typeof(int), typeof(int), typeof(SpriteBatch) });
        if (target is null || target.IsStatic || target.ReturnType != typeof(bool)) return false;

        // InnoVault TileOverride registers TargetID == -2 universal overrides directly into ByID
        // for all tile types and does not declare UniversalInstances (unlike ItemOverride).
        _tileOverrides = OverrideTypes.Of("InnoVault.GameSystem.TileOverride", () => TileLoader.TileCount, requireUniversal: false);
        if (_tileOverrides is null) return false;

        GuardedHookResult res = IlConflictGuard.TryInstallILHook(
            "PerfFixes.InnoVault.TileOverrideLookup",
            target,
            il =>
            {
                var c = new ILCursor(il);
                ILLabel proceed = c.DefineLabel();
                c.Emit(CecilOpCodes.Ldarg_3);
                c.Emit(CecilOpCodes.Call, il.Import(typeof(ModPackFixesInnoVault).GetMethod(nameof(HasTileOverride), AnyFlags)!));
                c.Emit(CecilOpCodes.Brtrue, proceed);
                c.Emit(CecilOpCodes.Ldc_I4_1);
                c.Emit(CecilOpCodes.Ret);
                c.MarkLabel(proceed);
                return true;
            },
            config: order);

        if (res.Hook is null) return false;
        created.Add(res.Hook);
        return true;
    }

    private static bool HasTileOverride(int type) => !Program.IsMainThread || (_tileOverrides?.Has(type) ?? true);

    private static bool ApplyScenarioKeys(List<IDisposable> created, DetourConfig order)
    {
        if (!ModLoader.TryGetMod("InnoVault", out Mod vault) || vault.Code is null) return false;
        MethodInfo? get = vault.Code.GetType("InnoVault.Narrative.Core.NarrativeScenario")
            ?.GetProperty("Key", BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public)?.GetMethod;
        if (get is null || get.ReturnType != typeof(string)) return false;

        MethodInfo known = typeof(ModPackFixesInnoVault).GetMethod(nameof(GetKnownScenarioKey), AnyFlags)!;
        MethodInfo remember = typeof(ModPackFixesInnoVault).GetMethod(nameof(RememberScenarioKey), AnyFlags)!;

        GuardedHookResult res = IlConflictGuard.TryInstallILHook(
            "PerfFixes.InnoVault.ScenarioKeys",
            get,
            il =>
            {
                var c = new ILCursor(il);
                ILLabel compute = c.DefineLabel();
                c.Emit(CecilOpCodes.Ldarg_0);
                c.Emit(CecilOpCodes.Call, il.Import(known));
                c.Emit(CecilOpCodes.Dup);
                c.Emit(CecilOpCodes.Brfalse, compute);
                c.Emit(CecilOpCodes.Ret);
                c.MarkLabel(compute);
                c.Emit(CecilOpCodes.Pop);

                int returns = 0;
                while (c.TryGotoNext(MoveType.Before, i => i.OpCode == CecilOpCodes.Ret))
                {
                    c.MoveAfterLabels();
                    c.Emit(CecilOpCodes.Dup);
                    c.Emit(CecilOpCodes.Ldarg_0);
                    c.Emit(CecilOpCodes.Call, il.Import(remember));
                    c.Index++;
                    returns++;
                }
                return returns > 0;
            },
            config: order);

        if (res.Hook is not null)
        {
            created.Add(res.Hook);
            return true;
        }
        return false;
    }

    private static string? GetKnownScenarioKey(object scenario) =>
        _scenarioKeys.TryGetValue(scenario.GetType(), out string? key) ? key : null;

    private static void RememberScenarioKey(string? key, object scenario)
    {
        if (key is not null)
        {
            var copy = new Dictionary<Type, string>(_scenarioKeys) { [scenario.GetType()] = key };
            _scenarioKeys = copy;
        }
    }

    private static bool ApplyVaultDisplayNames(List<IDisposable> created, DetourConfig order)
    {
        if (!ModLoader.TryGetMod("InnoVault", out Mod vault) || vault.Code is null) return false;
        MethodInfo? getter = vault.Code.GetType("InnoVault.GameSystem.ItemOverride")
            ?.GetProperty("DisplayName", BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public)?.GetMethod;
        if (getter is null || getter.ReturnType != typeof(LocalizedText)) return false;

        MethodInfo lookup = typeof(ModPackFixesInnoVault).GetMethod(nameof(LookupDisplayName), AnyFlags)!;
        MethodInfo keep = typeof(ModPackFixesInnoVault).GetMethod(nameof(KeepDisplayName), AnyFlags)!;

        GuardedHookResult res = IlConflictGuard.TryInstallILHook(
            "PerfFixes.InnoVault.DisplayNames",
            getter,
            il =>
            {
                var c = new ILCursor(il);
                Instruction[] rets = il.Instrs.Where(i => i.OpCode == CecilOpCodes.Ret).ToArray();
                if (rets.Length == 0) return false;

                foreach (Instruction ret in rets)
                {
                    c.Goto(ret, MoveType.AfterLabel);
                    c.Emit(CecilOpCodes.Ldarg_0);
                    c.Emit(CecilOpCodes.Call, il.Import(keep));
                }

                c.Index = 0;
                ILLabel miss = c.DefineLabel();
                c.Emit(CecilOpCodes.Ldarg_0);
                c.Emit(CecilOpCodes.Call, il.Import(lookup));
                c.Emit(CecilOpCodes.Dup);
                c.Emit(CecilOpCodes.Brfalse, miss);
                c.Emit(CecilOpCodes.Ret);
                c.MarkLabel(miss);
                c.Emit(CecilOpCodes.Pop);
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

    private static LocalizedText? LookupDisplayName(object owner) =>
        DisplayNameCache.TryGetValue(owner, out KeptDisplayName? kept) && kept.Culture == Language.ActiveCulture ? kept.Text : null;

    private static LocalizedText KeepDisplayName(LocalizedText? text, object owner)
    {
        if (text is not null)
        {
            DisplayNameCache.AddOrUpdate(owner, new KeptDisplayName(Language.ActiveCulture, text));
        }
        return text!;
    }

    private static bool ApplyVaultInventoryDraw(List<IDisposable> created, DetourConfig order)
    {
        if (Main.dedServ || !ModLoader.TryGetMod("InnoVault", out Mod vault) || vault.Code is null) return false;
        Type? loader = vault.Code.GetType("InnoVault.GameSystem.ItemRebuildLoader");
        Type? overrideType = vault.Code.GetType("InnoVault.GameSystem.ItemOverride");
        if (loader is null || overrideType is null) return false;

        Type walker = typeof(InventoryWalker<>).MakeGenericType(overrideType);
        if (walker.GetMethod("Bind")?.Invoke(null, new object[] { overrideType }) is not true) return false;
        MethodInfo? clearMethod = walker.GetMethod("Clear");
        if (clearMethod is not null) GenericWalkerCleanups.Add(() => clearMethod.Invoke(null, null));

        MethodInfo? preHook = loader.GetMethod("OnPreDrawInInventoryHook", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        MethodInfo? postHook = loader.GetMethod("OnPostDrawInInventoryHook", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        MethodInfo? pre = walker.GetMethod("Pre");
        MethodInfo? post = walker.GetMethod("Post");
        if (preHook is null || postHook is null || pre is null || post is null) return false;

        int done = 0;
        GuardedHookResult preRes = IlConflictGuard.TryInstallILHook(
            "PerfFixes.InnoVault.InventoryPreDraw",
            preHook,
            il =>
            {
                if (!IsExpectedInventoryDrawHook(il, "On_PreDrawInInventory")) return false;
                MethodInfo? invoke = preHook.GetParameters()[0].ParameterType.GetMethod("Invoke");
                if (invoke is null) return false;

                il.Body.Instructions.Clear();
                il.Body.ExceptionHandlers.Clear();
                il.Body.Variables.Clear();
                var resVar = new VariableDefinition(il.Import(typeof(bool?)));
                il.Body.Variables.Add(resVar);
                var c = new ILCursor(il);
                for (int k = 1; k <= 8; k++) c.Emit(CecilOpCodes.Ldarg, k);
                c.Emit(CecilOpCodes.Call, il.Import(pre));
                c.Emit(CecilOpCodes.Stloc, resVar);
                c.Emit(CecilOpCodes.Ldloca, resVar);
                c.Emit(CecilOpCodes.Call, il.Import(typeof(bool?).GetProperty(nameof(Nullable<bool>.HasValue))!.GetMethod!));
                ILLabel callOrig = c.DefineLabel();
                c.Emit(CecilOpCodes.Brfalse, callOrig);
                c.Emit(CecilOpCodes.Ldloca, resVar);
                c.Emit(CecilOpCodes.Call, il.Import(typeof(bool?).GetMethod(nameof(Nullable<bool>.GetValueOrDefault), Type.EmptyTypes)!));
                c.Emit(CecilOpCodes.Ret);
                c.MarkLabel(callOrig);
                for (int l = 0; l <= 8; l++) c.Emit(CecilOpCodes.Ldarg, l);
                c.Emit(CecilOpCodes.Callvirt, il.Import(invoke));
                c.Emit(CecilOpCodes.Ret);
                return true;
            },
            config: order);

        if (preRes.Hook is not null) { created.Add(preRes.Hook); done++; }

        GuardedHookResult postRes = IlConflictGuard.TryInstallILHook(
            "PerfFixes.InnoVault.InventoryPostDraw",
            postHook,
            il =>
            {
                if (!IsExpectedInventoryDrawHook(il, "On_PostDrawInInventory")) return false;
                MethodInfo? invoke = postHook.GetParameters()[0].ParameterType.GetMethod("Invoke");
                if (invoke is null) return false;

                il.Body.Instructions.Clear();
                il.Body.ExceptionHandlers.Clear();
                il.Body.Variables.Clear();
                var c = new ILCursor(il);
                for (int i = 0; i <= 8; i++) c.Emit(CecilOpCodes.Ldarg, i);
                c.Emit(CecilOpCodes.Callvirt, il.Import(invoke));
                for (int j = 1; j <= 8; j++) c.Emit(CecilOpCodes.Ldarg, j);
                c.Emit(CecilOpCodes.Call, il.Import(post));
                c.Emit(CecilOpCodes.Ret);
                return true;
            },
            config: order);

        if (postRes.Hook is not null) { created.Add(postRes.Hook); done++; }
        return done > 0;
    }

    private static bool IsExpectedInventoryDrawHook(ILContext il, string hook)
    {
        bool universal = false, fetch = false, calls = false, orig = false;
        foreach (Instruction ins in il.Instrs)
        {
            if (ins.Operand is not MethodReference mr) continue;
            string name = mr.Name;
            string owner = mr.DeclaringType.FullName;
            if (name == "UniversalForEach") universal = true;
            else if (name == "TryFetchByID") fetch = true;
            else if (name == hook) calls = true;
            else if (name == "Invoke" && mr.DeclaringType.Name.EndsWith("_Delegate", StringComparison.Ordinal)) orig = true;
            else if (!(name == ".ctor" && (owner.Contains("<>c__DisplayClass") || owner.StartsWith("System.Action") || owner.StartsWith("System.Func"))) &&
                     !owner.StartsWith("System.Collections.Generic.Dictionary") &&
                     !owner.StartsWith("System.Nullable`1") &&
                     !owner.StartsWith("System.IDisposable") &&
                     ins.OpCode != CecilOpCodes.Ldftn)
            {
                return false;
            }
        }
        return universal && fetch && calls && orig;
    }

    private static bool ApplyVaultNameHooks(List<IDisposable> created, DetourConfig order)
    {
        if (!ModLoader.TryGetMod("InnoVault", out Mod vault) || vault.Code is null) return false;
        Type? loader = vault.Code.GetType("InnoVault.GameSystem.ItemRebuildLoader");
        Type? overrideType = vault.Code.GetType("InnoVault.GameSystem.ItemOverride");
        Type? vaultLoad = vault.Code.GetType("InnoVault.VaultLoad");
        if (loader is null || overrideType is null || vaultLoad is null) return false;

        Type walker = typeof(NameWalker<>).MakeGenericType(overrideType);
        if (walker.GetMethod("Bind")?.Invoke(null, new object[] { overrideType, vaultLoad }) is not true) return false;
        MethodInfo? clearMethod = walker.GetMethod("Clear");
        if (clearMethod is not null) GenericWalkerCleanups.Add(() => clearMethod.Invoke(null, null));

        int done = 0;
        (string Hook, string Helper, string Modify, bool IsAffix)[] specs =
        {
            ("On_Name_Get_Hook", "Name", "ModifyName", false),
            ("OnAffixNameHook", "AffixName", "ModifyAffixName", true),
        };

        foreach ((string hookName, string helperName, string modifyName, bool isAffix) in specs)
        {
            MethodInfo? target = loader.GetMethod(hookName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (target is null || target.ReturnType != typeof(string) ||
                target.GetParameters().Length != 2 || target.GetParameters()[1].ParameterType != typeof(Item))
            {
                continue;
            }

            walker.GetMethod("BindOrig")?.Invoke(null, new object[] { target.GetParameters()[0].ParameterType, isAffix });
            MethodInfo? run = walker.GetMethod(helperName);
            if (run is null) continue;

            GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                $"PerfFixes.InnoVault.{hookName}",
                target,
                il =>
                {
                    if (!IsExpectedNameHook(il, modifyName)) return false;
                    il.Body.Instructions.Clear();
                    il.Body.ExceptionHandlers.Clear();
                    il.Body.Variables.Clear();
                    var c = new ILCursor(il);
                    c.Emit(CecilOpCodes.Ldarg_0);
                    c.Emit(CecilOpCodes.Ldarg_1);
                    c.Emit(CecilOpCodes.Call, il.Import(run));
                    c.Emit(CecilOpCodes.Ret);
                    return true;
                },
                config: order);

            if (res.Hook is not null) { created.Add(res.Hook); done++; }
        }

        return done > 0;
    }

    private static bool IsExpectedNameHook(ILContext il, string modify)
    {
        bool fetch = false, universal = false, calls = false, orig = false;
        foreach (Instruction ins in il.Instrs)
        {
            if (ins.Operand is not MethodReference mr) continue;
            string name = mr.Name;
            string owner = mr.DeclaringType.FullName;
            if (name == "TryFetchByID") { fetch = true; continue; }
            if (name == "UniversalForEach") { universal = true; continue; }
            if (name == modify) { calls = true; continue; }
            if (name == "Invoke" && mr.DeclaringType.Name.EndsWith("_Delegate", StringComparison.Ordinal)) { orig = true; continue; }

            bool allowed = name is "ClearNameOverride" or "get_LoadenContent" or "ModifyAffixName" or "SetNameOverride"
                or "get_DisplayName" or "GetEnumerator" or "op_Inequality" or "ModifyName" or "get_Values"
                or "get_CanLoadLocalization" or "get_Value" or "get_Current" or "MoveNext" or "Dispose";
            if (!allowed &&
                !(name == ".ctor" && (owner.Contains("<>c__DisplayClass") || owner.StartsWith("System.Action"))) &&
                ins.OpCode != CecilOpCodes.Ldftn)
            {
                return false;
            }
        }
        return fetch && universal && calls && orig;
    }
}
