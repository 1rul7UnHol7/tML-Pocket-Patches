using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.Xna.Framework;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using ReLogic.Content;
using ReLogic.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.GameContent.UI.Chat;
using Terraria.GameContent.UI.Elements;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.UI;
using Terraria.UI.Chat;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;

namespace MobileLauncher.Patches.Performance.PerfFixes;

/// <summary>
/// Ported zero-conflict text, UI, and vanilla/tML micro-optimizations from PerformanceFixes:
/// <list type="bullet">
/// <item><c>UITextSnippets</c>: caches parsed <see cref="TextSnippet"/>[] per <see cref="UIText"/> instance.</item>
/// <item><c>ItemTags</c>: memoizes <see cref="ItemTagHandler"/> item instantiation for <c>[i:...]</c> tags.</item>
/// <item><c>ListLoops</c>: pooled <see cref="IEnumerator{T}"/> replacing boxed <c>List&lt;T&gt;.Enumerator</c> in <c>ResourceOverlayLoader</c>, <c>PlayerDrawLayer</c>, and <c>InfoDisplayLoader</c>.</item>
/// <item><c>AssetPaths</c>: main-thread memoization of <see cref="AssetPathHelper.CleanPath"/>.</item>
/// <item><c>PaintCacheKeys</c>: zero-boxing <see cref="IEqualityComparer{T}"/> on <see cref="TilePaintSystemV2"/> dictionaries (complements <see cref="TilePaintFastPathPatch"/>).</item>
/// <item><c>ChatManager.GetStringSize</c>: memoized snippet parsing for <c>GetStringSize(DynamicSpriteFont, string, ...)</c>.</item>
/// <item><c>MenuLoader.KnownMenus</c> &amp; <c>ModType.FullName</c>: cached menu split and full-name lookup.</item>
/// <item><c>InterfaceListPerTick</c>: reuses the per-frame <see cref="List{GameInterfaceLayer}"/> in <c>Main.DrawInterface</c> and caches mod <c>SystemLoader.ModifyInterfaceLayers</c> per tick (inner to <c>MobileControlsSession</c> so mobile touch layers always stay live).</item>
/// </list>
/// </summary>
internal static class TextAndUiFastPathPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    // ---- UITextSnippets ----
    private sealed class ParsedUiText
    {
        public string? Text;
        public GameCulture? Culture;
        public Color Color;
        public TextSnippet[]? Snippets;
    }

    private static readonly ConditionalWeakTable<UIText, ParsedUiText> UiTextCache = new();
    private static readonly ConcurrentDictionary<Type, bool> StaticSnippetTypes = new();

    // ---- ItemTags ----
    private sealed class ItemKeyComparer : IEqualityComparer<(string, string?)>
    {
        public bool Equals((string, string?) a, (string, string?) b) =>
            string.Equals(a.Item1, b.Item1, StringComparison.Ordinal) &&
            string.Equals(a.Item2, b.Item2, StringComparison.Ordinal);

        public int GetHashCode((string, string?) k) =>
            HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(k.Item1),
                k.Item2 is not null ? StringComparer.Ordinal.GetHashCode(k.Item2) : 0);
    }

    private delegate TextSnippet ItemParseOrig(ItemTagHandler self, string text, Color baseColor, string options);
    private delegate TextSnippet ItemParseHook(ItemParseOrig orig, ItemTagHandler self, string text, Color baseColor, string options);

    internal sealed class ItemTagTemplates
    {
        private readonly Dictionary<(string, string?), Item> _items = new(new ItemKeyComparer());
        private GameCulture? _culture;

        internal Item? Get(string text, string? options, GameCulture culture)
        {
            if (!ReferenceEquals(culture, _culture))
            {
                _items.Clear();
                _culture = culture;
            }

            return _items.TryGetValue((text, options), out Item? template) ? template.Clone() : null;
        }

        internal void Remember(string text, string? options, Item fresh)
        {
            if (_items.Count >= 4096) _items.Clear();
            _items[(text, options)] = fresh.Clone();
        }
    }

    private static ItemTagTemplates _itemTags = new();
    private static Type? _itemSnippetType;
    private static FieldInfo? _itemSnippetField;
    private static Func<Item, TextSnippet>? _makeItemSnippet;

    // ---- AssetPaths ----
    private const int AssetPathLimit = 32768;
    private static readonly Dictionary<string, string> CleanPathCache = new(StringComparer.Ordinal);

    // ---- ChatManager.GetStringSize memo ----
    private delegate Vector2 GetStringSizeOrig(DynamicSpriteFont font, string text, Vector2 baseScale, float maxWidth);
    private delegate Vector2 GetStringSizeHook(GetStringSizeOrig orig, DynamicSpriteFont font, string text, Vector2 baseScale, float maxWidth);

    private const int ParseSizeLimit = 2048;
    private static GameCulture? _whiteSnippetCulture;
    private static readonly Dictionary<string, TextSnippet[]> WhiteSnippetCache = new(StringComparer.Ordinal);

    // ---- MenuLoader & ModType.FullName ----
    private static readonly ConditionalWeakTable<ModType, string> ModTypeFullNames = new();
    private static Func<string>? _knownMenuString;
    private static string? _knownFrom;
    private static string[]? _knownSplit;

    // ---- InterfaceListPerTick ----
    private delegate void ModifyLayersOrig(List<GameInterfaceLayer> layers);
    private delegate void ModifyLayersHook(ModifyLayersOrig orig, List<GameInterfaceLayer> layers);

    private static GameInterfaceLayer[]? _cachedLayers;
    private static bool[]? _cachedActive;
    private static uint _cachedLayerTick = uint.MaxValue;
    private static int _cachedBaseCount;
    private static readonly List<GameInterfaceLayer> ReusedLayerList = new(32);

    // ---- PaintCacheKeys ----
    private sealed class TileVariationKeyComparer : IEqualityComparer<TilePaintSystemV2.TileVariationkey>
    {
        public bool Equals(TilePaintSystemV2.TileVariationkey a, TilePaintSystemV2.TileVariationkey b) =>
            a.TileType == b.TileType && a.TileStyle == b.TileStyle && a.PaintColor == b.PaintColor;
        public int GetHashCode(TilePaintSystemV2.TileVariationkey k) => k.GetHashCode();
    }

    private sealed class WallVariationKeyComparer : IEqualityComparer<TilePaintSystemV2.WallVariationKey>
    {
        public bool Equals(TilePaintSystemV2.WallVariationKey a, TilePaintSystemV2.WallVariationKey b) =>
            a.WallType == b.WallType && a.PaintColor == b.PaintColor;
        public int GetHashCode(TilePaintSystemV2.WallVariationKey k) => k.GetHashCode();
    }

    private sealed class TreeFoliageKeyComparer : IEqualityComparer<TilePaintSystemV2.TreeFoliageVariantKey>
    {
        public bool Equals(TilePaintSystemV2.TreeFoliageVariantKey a, TilePaintSystemV2.TreeFoliageVariantKey b) =>
            a.TextureIndex == b.TextureIndex && a.TextureStyle == b.TextureStyle && a.PaintColor == b.PaintColor;
        public int GetHashCode(TilePaintSystemV2.TreeFoliageVariantKey k) => k.GetHashCode();
    }

    // ---- ListLoops Pooled<T> ----
    public sealed class PooledEnumerator<T> : IEnumerator<T>
    {
        [ThreadStatic]
        private static Stack<PooledEnumerator<T>>? _pool;

        private List<T>? _list;
        private int _index;
        private int _count;
        private T _current = default!;

        public T Current => _current;
        object? IEnumerator.Current => _current;

        public static IEnumerator<T> Of(IEnumerable<T> source)
        {
            if (source is not List<T> list)
            {
                return source.GetEnumerator();
            }

            PooledEnumerator<T> e = _pool is not null && _pool.Count > 0 ? _pool.Pop() : new PooledEnumerator<T>();
            e._list = list;
            e._index = 0;
            e._count = list.Count;
            return e;
        }

        public bool MoveNext()
        {
            if (_list is null || _list.Count != _count)
            {
                throw new InvalidOperationException("Collection was modified; enumeration operation may not execute.");
            }

            if (_index < _count)
            {
                _current = _list[_index++];
                return true;
            }

            _current = default!;
            return false;
        }

        public void Reset() => _index = 0;

        public void Dispose()
        {
            if (_list is null)
            {
                return;
            }

            _list = null;
            _current = default!;
            _pool ??= new Stack<PooledEnumerator<T>>();
            if (_pool.Count < 32)
            {
                _pool.Push(this);
            }
        }
    }

    private static readonly (Type Owner, string Method, Type Item)[] ListLoopTargets =
    {
        (typeof(ResourceOverlayLoader), "PreDrawResource", typeof(ModResourceOverlay)),
        (typeof(ResourceOverlayLoader), "PostDrawResource", typeof(ModResourceOverlay)),
        (typeof(ResourceOverlayLoader), "PreDrawResourceDisplay", typeof(ModResourceOverlay)),
        (typeof(ResourceOverlayLoader), "PostDrawResourceDisplay", typeof(ModResourceOverlay)),
        (typeof(ResourceOverlayLoader), "DisplayHoverText", typeof(ModResourceOverlay)),
        (typeof(PlayerDrawLayer), "DrawWithTransformationAndChildren", typeof(PlayerDrawLayer)),
        (typeof(PlayerDrawLayer), "ResetVisibility", typeof(PlayerDrawLayer)),
        (typeof(InfoDisplayLoader), "Active", typeof(GlobalInfoDisplay)),
        (typeof(InfoDisplayLoader), "ModifyDisplayParameters", typeof(GlobalInfoDisplay)),
    };

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var created = new List<IDisposable>();
        if (Main.dedServ)
        {
            return created;
        }

        int installed = 0;
        if (config.ModPackFixes || config.HotLoopPooling)
        {
            installed += InstallUiTextSnippets(created);
            installed += InstallItemTags(created);
            installed += InstallListLoops(created);
            installed += InstallAssetPaths(created);
            installed += InstallChatGetStringSizeMemo(created);
            installed += InstallMenuAndModTypeCache(created);
            ApplyPaintCacheKeys();
        }

        if (config.InterfaceListPerTick)
        {
            installed += InstallInterfaceListPerTick(created);
        }

        if (installed > 0)
        {
            created.Insert(0, new AssetMemoryPatch.CallbackDisposable(Reset));
            Console.WriteLine($"[MobilePerfUiText] Active ({installed} hooks).");
        }

        return created;
    }

    // =========================================================================
    // 1. UITextSnippets
    // =========================================================================

    private static int InstallUiTextSnippets(List<IDisposable> created)
    {
        MethodInfo? draw = typeof(UIText).GetMethod("DrawSelf", BindingFlags.Instance | BindingFlags.NonPublic);
        MethodInfo? getter = typeof(TextAndUiFastPathPatch).GetMethod(nameof(GetUiTextSnippets), AnyFlags);
        if (draw is null || getter is null)
        {
            return 0;
        }

        GuardedHookResult res = IlConflictGuard.TryInstallILHook(
            "PerfFixes.UITextSnippets",
            draw,
            il =>
            {
                var c = new ILCursor(il);
                if (!c.TryGotoNext(
                    i => i.MatchCall(typeof(ChatManager), nameof(ChatManager.ParseMessage)),
                    i => i.Operand is MethodReference mr && mr.Name == "ToArray" &&
                         (mr.Parameters.Count == 0 || mr.DeclaringType?.FullName == "System.Linq.Enumerable")))
                {
                    return false;
                }

                c.Emit(CecilOpCodes.Ldarg_0);
                c.Next!.Operand = il.Import(getter);
                c.Index++;
                c.Remove();
                return true;
            },
            config: new DetourConfig("app.com.tmlpocket.perf.uitext", priority: 890));

        if (res.Hook is not null)
        {
            created.Add(res.Hook);
            return 1;
        }
        return 0;
    }

    private static TextSnippet[] GetUiTextSnippets(string text, Color color, UIText owner)
    {
        if (!Program.IsMainThread)
        {
            return ChatManager.ParseMessage(text, color).ToArray();
        }

        ParsedUiText p = UiTextCache.GetOrCreateValue(owner);
        GameCulture culture = Language.ActiveCulture;
        if (p.Snippets is not null && ReferenceEquals(p.Text, text) && p.Color == color &&
            ReferenceEquals(p.Culture, culture))
        {
            return p.Snippets;
        }

        TextSnippet[] snippets = ChatManager.ParseMessage(text, color).ToArray();
        bool keep = IsCacheableSnippets(snippets);
        p.Text = text;
        p.Culture = culture;
        p.Color = color;
        p.Snippets = keep ? snippets : null;
        return snippets;
    }

    private static bool IsCacheableSnippets(TextSnippet[] snippets)
    {
        for (int i = 0; i < snippets.Length; i++)
        {
            TextSnippet? s = snippets[i];
            if (s is null || !IsStaticSnippetType(s.GetType()))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsStaticSnippetType(Type type) =>
        StaticSnippetTypes.GetOrAdd(type, static t =>
            t.GetMethod(nameof(TextSnippet.Update), BindingFlags.Instance | BindingFlags.Public, Type.EmptyTypes)?.DeclaringType == typeof(TextSnippet));

    // =========================================================================
    // 2. ItemTags
    // =========================================================================

    private static int InstallItemTags(List<IDisposable> created)
    {
        try
        {
            MethodInfo? parse = typeof(ItemTagHandler).GetMethod("Terraria.UI.Chat.ITagHandler.Parse", AnyFlags)
                ?? typeof(ItemTagHandler).GetMethod("Parse", AnyFlags, null, new[] { typeof(string), typeof(Color), typeof(string) }, null);
            _itemSnippetType = typeof(ItemTagHandler).GetNestedType("ItemSnippet", BindingFlags.Public | BindingFlags.NonPublic);
            _itemSnippetField = _itemSnippetType?.GetField("_item", AnyFlags);
            ConstructorInfo? ctor = _itemSnippetType?.GetConstructor(AnyFlags, null, new[] { typeof(Item) }, null);
            if (parse is null || parse.ReturnType != typeof(TextSnippet) || _itemSnippetField?.FieldType != typeof(Item) || ctor is null)
            {
                return 0;
            }

            ParameterExpression param = Expression.Parameter(typeof(Item));
            _makeItemSnippet = Expression.Lambda<Func<Item, TextSnippet>>(
                Expression.Convert(Expression.New(ctor, param), typeof(TextSnippet)),
                param).Compile();

            created.Add(new Hook(parse, (ItemParseHook)OnItemTagParse, new DetourConfig("app.com.tmlpocket.perf.itemtags", priority: 890)));
            return 1;
        }
        catch
        {
            return 0;
        }
    }

    // Save & Exit can run on a worker. Retire the main-thread cache without
    // mutating the dictionary underneath an in-progress parse.
    internal static void OnWorldUnload() => Interlocked.Exchange(ref _itemTags, new ItemTagTemplates());

    private static TextSnippet OnItemTagParse(ItemParseOrig orig, ItemTagHandler self, string text, Color baseColor, string options)
    {
        if (text is null || !Program.IsMainThread || _makeItemSnippet is null || _itemSnippetField is null)
        {
            return orig(self, text!, baseColor, options);
        }

        ItemTagTemplates templates = Volatile.Read(ref _itemTags);
        if (templates.Get(text, options, Language.ActiveCulture) is { } item)
        {
            string stack = item.stack > 1 ? $" ({item.stack})" : string.Empty;
            TextSnippet snippet = _makeItemSnippet(item);
            snippet.Text = $"[{item.AffixName()}{stack}]";
            snippet.CheckForHover = true;
            snippet.DeleteWhole = true;
            return snippet;
        }

        TextSnippet made = orig(self, text, baseColor, options);
        if (made is not null && made.GetType() == _itemSnippetType && _itemSnippetField.GetValue(made) is Item fresh)
        {
            templates.Remember(text, options, fresh);
        }

        return made!;
    }

    // =========================================================================
    // 3. ListLoops
    // =========================================================================

    private static int InstallListLoops(List<IDisposable> created)
    {
        int patched = 0;
        var order = new DetourConfig("app.com.tmlpocket.perf.listloops", priority: 890);

        foreach ((Type owner, string methodName, Type itemType) in ListLoopTargets)
        {
            MethodInfo? method = owner.GetMethod(methodName, AnyFlags);
            if (method is null)
            {
                continue;
            }

            MethodInfo? ofMethod = typeof(PooledEnumerator<>).MakeGenericType(itemType).GetMethod(nameof(PooledEnumerator<object>.Of));
            if (ofMethod is null)
            {
                continue;
            }

            GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                $"PerfFixes.ListLoops.{owner.Name}.{methodName}",
                method,
                il =>
                {
                    var c = new ILCursor(il);
                    int replaced = 0;
                    while (c.TryGotoNext(i =>
                        i.OpCode == CecilOpCodes.Callvirt &&
                        i.Operand is MethodReference mr &&
                        mr.Name == "GetEnumerator" &&
                        mr.DeclaringType is GenericInstanceType git &&
                        git.ElementType?.FullName == "System.Collections.Generic.IEnumerable`1" &&
                        git.GenericArguments.Count == 1 &&
                        git.GenericArguments[0].FullName == itemType.FullName))
                    {
                        c.Next!.OpCode = CecilOpCodes.Call;
                        c.Next.Operand = il.Import(ofMethod);
                        replaced++;
                    }
                    return replaced > 0;
                },
                config: order);

            if (res.Hook is not null)
            {
                created.Add(res.Hook);
                patched++;
            }
        }

        return patched;
    }

    // =========================================================================
    // 4. AssetPaths
    // =========================================================================

    private static int InstallAssetPaths(List<IDisposable> created)
    {
        MethodInfo? clean = typeof(AssetPathHelper).GetMethod(
            nameof(AssetPathHelper.CleanPath),
            BindingFlags.Static | BindingFlags.Public,
            null,
            new[] { typeof(string) },
            null);
        if (clean is null || clean.ReturnType != typeof(string))
        {
            return 0;
        }

        created.Add(new Hook(
            clean,
            (Func<Func<string, string>, string, string>)OnCleanPath,
            new DetourConfig("app.com.tmlpocket.perf.assetpaths", priority: 890)));
        return 1;
    }

    private static string OnCleanPath(Func<string, string> orig, string path)
    {
        if (path is null || !Program.IsMainThread)
        {
            return orig(path!);
        }

        if (CleanPathCache.TryGetValue(path, out string? result))
        {
            return result;
        }

        result = orig(path);
        if (CleanPathCache.Count < AssetPathLimit)
        {
            CleanPathCache[path] = result;
        }

        return result;
    }

    // =========================================================================
    // 5. ChatManager.GetStringSize(DynamicSpriteFont, string, Vector2, float) memo
    // =========================================================================

    private static int InstallChatGetStringSizeMemo(List<IDisposable> created)
    {
        MethodInfo? method = typeof(ChatManager).GetMethod(
            nameof(ChatManager.GetStringSize),
            BindingFlags.Static | BindingFlags.Public,
            null,
            new[] { typeof(DynamicSpriteFont), typeof(string), typeof(Vector2), typeof(float) },
            null);
        if (method is null)
        {
            return 0;
        }

        IlInspectionResult inspection = IlConflictGuard.Inspect(method);
        if (inspection.HasExternalDetours || inspection.HasExternalILHooks)
        {
            return 0;
        }

        created.Add(new Hook(
            method,
            (GetStringSizeHook)OnGetStringSize,
            new DetourConfig("app.com.tmlpocket.perf.chatsize", priority: 890)));
        return 1;
    }

    private static Vector2 OnGetStringSize(GetStringSizeOrig orig, DynamicSpriteFont font, string text, Vector2 baseScale, float maxWidth)
    {
        if (text is null || font is null || !Program.IsMainThread)
        {
            return orig(font!, text!, baseScale, maxWidth);
        }

        if (text.Length == 0)
        {
            return Vector2.Zero;
        }

        // Fast-path plain single-line strings without tags or wrapping directly to font.MeasureString (which is memoized in RenderHotPathPatch).
        if (maxWidth <= 0f && text.IndexOf('[') < 0 && text.IndexOf('\r') < 0)
        {
            return font.MeasureString(text) * baseScale;
        }

        if (!ReferenceEquals(_whiteSnippetCulture, Language.ActiveCulture))
        {
            WhiteSnippetCache.Clear();
            _whiteSnippetCulture = Language.ActiveCulture;
        }
        if (!WhiteSnippetCache.TryGetValue(text, out TextSnippet[]? snippets))
        {
            snippets = ChatManager.ParseMessage(text, Color.White).ToArray();
            if (IsCacheableSnippets(snippets))
            {
                if (WhiteSnippetCache.Count >= ParseSizeLimit)
                {
                    WhiteSnippetCache.Clear();
                }
                WhiteSnippetCache[text] = snippets;
            }
        }

        return ChatManager.GetStringSize(font, snippets, baseScale, maxWidth);
    }

    // =========================================================================
    // 6. MenuLoader.KnownMenus & ModType.FullName cache
    // =========================================================================

    private static int InstallMenuAndModTypeCache(List<IDisposable> created)
    {
        MethodInfo? menuDraw = typeof(MenuLoader).GetMethod("UpdateAndDrawModMenuInner", BindingFlags.Static | BindingFlags.NonPublic);
        FieldInfo? saveString = typeof(MenuLoader).GetField("KnownMenuSaveString", BindingFlags.Static | BindingFlags.NonPublic);
        if (menuDraw is null)
        {
            return 0;
        }

        if (saveString?.FieldType == typeof(string))
        {
            _knownMenuString = Expression.Lambda<Func<string>>(Expression.Field(null, saveString)).Compile();
        }

        MethodInfo? knownMenusHelper = typeof(TextAndUiFastPathPatch).GetMethod(nameof(GetKnownMenus), AnyFlags);
        MethodInfo? fullNameHelper = typeof(TextAndUiFastPathPatch).GetMethod(nameof(GetModTypeFullName), AnyFlags);
        if (knownMenusHelper is null || fullNameHelper is null)
        {
            return 0;
        }

        GuardedHookResult res = IlConflictGuard.TryInstallILHook(
            "PerfFixes.MenuAndModTypeCache",
            menuDraw,
            il =>
            {
                int replaced = 0;
                foreach (Instruction ins in il.Body.Instructions)
                {
                    if (ins.Operand is not MethodReference mr)
                    {
                        continue;
                    }

                    if (mr.Name == "get_KnownMenus" && mr.DeclaringType.FullName == typeof(MenuLoader).FullName && _knownMenuString is not null)
                    {
                        ins.OpCode = CecilOpCodes.Call;
                        ins.Operand = il.Import(knownMenusHelper);
                        replaced++;
                    }
                    else if (mr.Name == "get_FullName" && mr.DeclaringType.FullName == typeof(ModType).FullName && mr.Parameters.Count == 0)
                    {
                        ins.OpCode = CecilOpCodes.Call;
                        ins.Operand = il.Import(fullNameHelper);
                        replaced++;
                    }
                }
                return replaced > 0;
            },
            config: new DetourConfig("app.com.tmlpocket.perf.menucache", priority: 890));

        if (res.Hook is not null)
        {
            created.Add(res.Hook);
            return 1;
        }
        return 0;
    }

    private static string[] GetKnownMenus()
    {
        string current = _knownMenuString!() ?? string.Empty;
        if (!ReferenceEquals(current, _knownFrom) || _knownSplit is null)
        {
            _knownSplit = current.Split(',');
            _knownFrom = current;
        }
        return _knownSplit;
    }

    private static string GetModTypeFullName(ModType type) =>
        ModTypeFullNames.GetValue(type, static t => t.FullName);

    // =========================================================================
    // 7. PaintCacheKeys (zero-boxing IEqualityComparer on TilePaintSystemV2 dicts)
    // =========================================================================

    private static void ApplyPaintCacheKeys()
    {
        try
        {
            FieldInfo? holder = typeof(Main).GetFields(AnyFlags)
                .FirstOrDefault(f => f.FieldType == typeof(TilePaintSystemV2));
            if (holder is null)
            {
                return;
            }

            (string FieldName, object Comparer)[] swaps =
            {
                ("_tilesRenders", new TileVariationKeyComparer()),
                ("_wallsRenders", new WallVariationKeyComparer()),
                ("_treeTopRenders", new TreeFoliageKeyComparer()),
                ("_treeBranchRenders", new TreeFoliageKeyComparer()),
            };

            foreach ((string name, _) in swaps)
            {
                if (typeof(TilePaintSystemV2).GetField(name, AnyFlags) is null)
                {
                    return;
                }
            }

            Main.QueueMainThreadAction(() =>
            {
                try
                {
                    object? system = holder.GetValue(holder.IsStatic ? null : Main.instance);
                    if (system is null)
                    {
                        return;
                    }

                    foreach ((string name, object comparer) in swaps)
                    {
                        FieldInfo? field = typeof(TilePaintSystemV2).GetField(name, AnyFlags);
                        if (field is null)
                        {
                            continue;
                        }

                        Type[] args = field.FieldType.GetGenericArguments();
                        ConstructorInfo? copy = field.FieldType.GetConstructor(new[]
                        {
                            typeof(IDictionary<,>).MakeGenericType(args),
                            typeof(IEqualityComparer<>).MakeGenericType(args[0]),
                        });
                        object? old = field.GetValue(system);
                        if (copy is not null && old is not null)
                        {
                            field.SetValue(system, copy.Invoke(new[] { old, comparer }));
                        }
                    }
                }
                catch
                {
                }
            });
        }
        catch
        {
        }
    }

    // =========================================================================
    // 8. InterfaceListPerTick (ReuseLayerList + inner CachedModifyInterfaceLayers)
    // =========================================================================

    private static int InstallInterfaceListPerTick(List<IDisposable> created)
    {
        int count = 0;

        MethodInfo? drawInterface = typeof(Main).GetMethod("DrawInterface", AnyFlags);
        MethodInfo? layerListHelper = typeof(TextAndUiFastPathPatch).GetMethod(nameof(GetReusedLayerList), AnyFlags);
        if (drawInterface is not null && layerListHelper is not null)
        {
            string listPrefix = typeof(List<GameInterfaceLayer>).FullName!.Split('[')[0] + "<Terraria.UI.GameInterfaceLayer>";
            GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                "PerfFixes.ReuseLayerList",
                drawInterface,
                il =>
                {
                    var c = new ILCursor(il);
                    if (!c.TryGotoNext(i =>
                        i.OpCode == CecilOpCodes.Newobj &&
                        i.Operand is MethodReference mr &&
                        mr.Name == ".ctor" &&
                        mr.DeclaringType.FullName == listPrefix &&
                        mr.Parameters.Count == 1))
                    {
                        return false;
                    }

                    c.Next!.OpCode = CecilOpCodes.Call;
                    c.Next.Operand = il.Import(layerListHelper);
                    return true;
                },
                config: new DetourConfig("app.com.tmlpocket.perf.layerlist", priority: 890));

            if (res.Hook is not null)
            {
                created.Add(res.Hook);
                count++;
            }
        }

        // Priority -500 ensures this runs INNER to MobileControlsSession.ModifyLayers (priority 0),
        // so MobileLauncher.Gameplay touch/HUD/external-UI capture ALWAYS runs every frame while
        // mod SystemLoader.ModifyInterfaceLayers work is still cached per simulation tick at >60 FPS.
        MethodInfo? modifyLayers = typeof(SystemLoader).GetMethod(nameof(SystemLoader.ModifyInterfaceLayers), AnyFlags);
        // InnoVault reads live input in ModifyInterfaceLayers even between simulation ticks.
        if (modifyLayers is not null && !ModLoader.HasMod("InnoVault"))
        {
            created.Add(new Hook(
                modifyLayers,
                (ModifyLayersHook)OnCachedModifyInterfaceLayers,
                new DetourConfig("app.com.tmlpocket.perf.modifylayers", priority: -500)));
            count++;
        }

        return count;
    }

    private static bool _inReusedList;

    public static List<GameInterfaceLayer> GetReusedLayerList(IEnumerable<GameInterfaceLayer> vanilla)
    {
        if (!Program.IsMainThread || _inReusedList)
        {
            return new List<GameInterfaceLayer>(vanilla);
        }

        ReusedLayerList.Clear();
        ReusedLayerList.AddRange(vanilla);
        return ReusedLayerList;
    }

    private static void OnCachedModifyInterfaceLayers(ModifyLayersOrig orig, List<GameInterfaceLayer> layers)
    {
        if (Main.gameMenu || Main.gamePaused || Main.playerInventory || Main.inFancyUI ||
            Main.mapFullscreen || Main.ingameOptionsWindow || Main.editChest || Main.editSign ||
            !string.IsNullOrEmpty(Main.npcChatText) ||
            (Main.player is not null && Main.myPlayer >= 0 && Main.myPlayer < Main.player.Length && Main.player[Main.myPlayer] is { chest: >= 0 }))
        {
            _cachedLayerTick = uint.MaxValue;
            orig(layers);
            return;
        }

        uint tick = Main.GameUpdateCount;
        if (_cachedLayerTick == tick && _cachedLayers is not null && _cachedActive is not null && layers.Count == _cachedBaseCount)
        {
            layers.Clear();
            layers.AddRange(_cachedLayers);
            for (int i = 0; i < _cachedLayers.Length; i++)
            {
                _cachedLayers[i].Active = _cachedActive[i];
            }
            return;
        }

        _cachedBaseCount = layers.Count;
        _inReusedList = true;
        try
        {
            orig(layers);
        }
        finally
        {
            _inReusedList = false;
        }

        if (_cachedLayers is null || _cachedLayers.Length != layers.Count)
        {
            _cachedLayers = new GameInterfaceLayer[layers.Count];
            _cachedActive = new bool[layers.Count];
        }

        layers.CopyTo(_cachedLayers);
        for (int i = 0; i < _cachedLayers.Length; i++)
        {
            _cachedActive![i] = _cachedLayers[i].Active;
        }
        _cachedLayerTick = tick;
    }

    private static void Reset()
    {
        UiTextCache.Clear();
        StaticSnippetTypes.Clear();
        OnWorldUnload();
        _itemSnippetType = null;
        _itemSnippetField = null;
        _makeItemSnippet = null;
        CleanPathCache.Clear();
        WhiteSnippetCache.Clear();
        _whiteSnippetCulture = null;
        ModTypeFullNames.Clear();
        _knownMenuString = null;
        _knownFrom = null;
        _knownSplit = null;
        _cachedLayers = null;
        _cachedActive = null;
        _cachedLayerTick = uint.MaxValue;
        _cachedBaseCount = 0;
        ReusedLayerList.Clear();
    }
}
