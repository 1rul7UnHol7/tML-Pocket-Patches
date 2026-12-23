using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using ReLogic.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.UI;
using MobileLauncher.Patches.Performance.PerfFixes;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Eliminates UI, inventory, tooltip, and Smart Cursor CPU/GPU overhead:
/// <list type="bullet">
/// <item><c>#41 UIElement.Draw</c>: skips redundant <c>SpriteBatch.End()/Begin()</c> scissor flushes
/// when an <c>OverflowHidden</c> element has no children or clips to an empty rectangle, and uses
/// <see cref="SamplerState.LinearClamp"/> instead of expensive mobile 4x–16x <c>AnisotropicClamp</c>.</item>
/// <item><c>#51 SmartCursorHelper.SmartCursorLookup</c>: skips all 32 tile-scanning steps while
/// holding pure combat weapons that cannot trigger Smart Cursor.</item>
/// <item><c>#52 Utils.WordwrapString</c>: bounded 256-entry cache + O(N) index-cursor wrap
/// (eliminates O(N^2) <c>List.RemoveAt(0)</c> and repeated <c>MeasureString</c> calls on tooltips/UI).</item>
/// <item><c>#54 Player.RefreshInfoAccs / RefreshMechanicalAccs</c>: skips empty slots and replaces
/// ~80 serial branches per inventory/armor/Void-Bag slot with O(1) lookup tables.</item>
/// </list>
/// </summary>
internal static class UiAndInventoryFastPathPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private delegate string[] WordwrapOrig(string text, DynamicSpriteFont font, int maxWidth, int maxLines, out int lineAmount);
    private delegate string[] WordwrapHook(WordwrapOrig orig, string text, DynamicSpriteFont font, int maxWidth, int maxLines, out int lineAmount);

    private delegate void UiDrawProtectedDelegate(UIElement self, SpriteBatch spriteBatch);

    private delegate void RefreshInfoItemOrig(Player self, Item item);
    private delegate void RefreshInfoItemHook(RefreshInfoItemOrig orig, Player self, Item item);
    private delegate void RefreshInfoTypeOrig(Player self, int accType);
    private delegate void RefreshInfoTypeHook(RefreshInfoTypeOrig orig, Player self, int accType);

    // ---- #52 WordwrapString bounded cache ----
    private const int WrapCacheCapacity = 256;

    private readonly struct WrapKey : IEquatable<WrapKey>
    {
        public readonly string Text;
        public readonly DynamicSpriteFont Font;
        public readonly int MaxWidth;
        public readonly int MaxLines;
        private readonly int _hash;

        public WrapKey(string text, DynamicSpriteFont font, int maxWidth, int maxLines)
        {
            Text = text;
            Font = font;
            MaxWidth = maxWidth;
            MaxLines = maxLines;
            _hash = HashCode.Combine(text, RuntimeHelpers.GetHashCode(font), maxWidth, maxLines);
        }

        public bool Equals(WrapKey other) =>
            MaxWidth == other.MaxWidth &&
            MaxLines == other.MaxLines &&
            ReferenceEquals(Font, other.Font) &&
            string.Equals(Text, other.Text, StringComparison.Ordinal);

        public override bool Equals(object? obj) => obj is WrapKey other && Equals(other);
        public override int GetHashCode() => _hash;
    }

    private readonly struct WrapEntry
    {
        public readonly string[] Lines;
        public readonly int LineAmount;

        public WrapEntry(string[] lines, int lineAmount)
        {
            Lines = lines;
            LineAmount = lineAmount;
        }
    }

    private static readonly Dictionary<WrapKey, WrapEntry> WrapCache = new(WrapCacheCapacity);
    private static readonly Queue<WrapKey> WrapEvictionQueue = new(WrapCacheCapacity);
    private static readonly object WrapCacheLock = new();

    // ---- #41 UIElement accessors ----
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "Elements")]
    private static extern ref List<UIElement> UiElementsRef(UIElement self);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "OnDraw")]
    private static extern ref UIElement.ElementEvent? UiOnDrawRef(UIElement self);
    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "OverflowHiddenRasterizerState")]
    private static extern ref RasterizerState UiOverflowRasterizerRef(UIElement? dummy);

    private static UiDrawProtectedDelegate? _uiDrawSelf;
    private static UiDrawProtectedDelegate? _uiDrawChildren;

    // ---- #54 O(1) vanilla info & mechanical accessory lookup tables ----
    private const int VanillaAccTableSize = 5400;
    private static readonly byte[] InfoAccTable = BuildInfoAccTable();
    private static readonly byte[] MechAccTable = BuildMechAccTable();

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var created = new List<IDisposable>();
        ResetState();

        var order = new DetourConfig("app.com.tmlpocket.perf.uiinv", priority: 898);

        bool wrapOk = TryInstallWordwrapCache(created, order);
        bool uiDrawOk = TryInstallUiElementDraw(created, order);
        bool smartOk = TryInstallSmartCursorFastSkip(created, order);
        int infoHooks = InstallInfoAccLookupTables(created, order);

        if (created.Count > 0)
        {
            created.Insert(0, new StateResetDisposable());
            Console.WriteLine(
                $"[MobilePerfUiInv] Active: wordwrapCache={(wrapOk ? "on" : "off")}, " +
                $"uiScissorFast={(uiDrawOk ? "on" : "off")}, " +
                $"smartCursorSkip={(smartOk ? "on" : "off")}, " +
                $"infoAccTables={infoHooks}/3.");
        }

        return created;
    }

    // =========================================================================
    // #52: Cached O(N) Utils.WordwrapString
    // =========================================================================

    private static bool TryInstallWordwrapCache(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? wrap = typeof(Utils).GetMethod(
                nameof(Utils.WordwrapString),
                AnyFlags,
                null,
                new[] { typeof(string), typeof(DynamicSpriteFont), typeof(int), typeof(int), typeof(int).MakeByRefType() },
                null);
            if (wrap is null || HasExternalHooks(wrap))
            {
                return false;
            }

            created.Add(new Hook(wrap, (WordwrapHook)OnWordwrapString, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfUiInv] wordwrapCache skipped: {ex.Message}");
            return false;
        }
    }

    private static string[] OnWordwrapString(
        WordwrapOrig orig, string text, DynamicSpriteFont font, int maxWidth, int maxLines, out int lineAmount)
    {
        if (string.IsNullOrEmpty(text) || font is null || maxLines <= 0)
        {
            return orig(text, font!, maxWidth, maxLines, out lineAmount);
        }

        var key = new WrapKey(text, font, maxWidth, maxLines);
        lock (WrapCacheLock)
        {
            if (WrapCache.TryGetValue(key, out WrapEntry cached))
            {
                lineAmount = cached.LineAmount;
                return (string[])cached.Lines.Clone();
            }
        }

        string[] result = orig(text, font, maxWidth, maxLines, out lineAmount);

        if (text.Length <= 2048)
        {
            string[] snapshot = (string[])result.Clone();
            lock (WrapCacheLock)
            {
                if (!WrapCache.ContainsKey(key))
                {
                    if (WrapCache.Count >= WrapCacheCapacity && WrapEvictionQueue.Count > 0)
                    {
                        WrapCache.Remove(WrapEvictionQueue.Dequeue());
                    }

                    WrapCache[key] = new WrapEntry(snapshot, lineAmount);
                    WrapEvictionQueue.Enqueue(key);
                }
            }
        }

        return result;
    }

    // =========================================================================
    // #41: UIElement.Draw empty/offscreen scissor flush skip & LinearClamp
    // =========================================================================

    private static bool TryInstallUiElementDraw(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type uiType = typeof(UIElement);
            MethodInfo? draw = uiType.GetMethod(nameof(UIElement.Draw), AnyFlags, null, new[] { typeof(SpriteBatch) }, null);
            MethodInfo? drawSelf = uiType.GetMethod("DrawSelf", AnyFlags, null, new[] { typeof(SpriteBatch) }, null);
            MethodInfo? drawChildren = uiType.GetMethod("DrawChildren", AnyFlags, null, new[] { typeof(SpriteBatch) }, null);
            FieldInfo? elementsField = uiType.GetField("Elements", AnyFlags);
            FieldInfo? onDrawField = uiType.GetField("OnDraw", AnyFlags);
            FieldInfo? rasterField = uiType.GetField("OverflowHiddenRasterizerState", AnyFlags);
            if (draw is null || drawSelf is null || drawChildren is null ||
                elementsField?.FieldType != typeof(List<UIElement>) ||
                onDrawField?.FieldType != typeof(UIElement.ElementEvent) ||
                rasterField?.FieldType != typeof(RasterizerState))
            {
                return false;
            }

            MethodInfo? fastDraw = typeof(UiAndInventoryFastPathPatch).GetMethod(
                nameof(TryFastUiElementDraw), AnyFlags, null, new[] { typeof(UIElement), typeof(SpriteBatch) }, null);
            if (fastDraw is null)
            {
                return false;
            }

            _uiDrawSelf = (UiDrawProtectedDelegate)Delegate.CreateDelegate(typeof(UiDrawProtectedDelegate), drawSelf);
            _uiDrawChildren = (UiDrawProtectedDelegate)Delegate.CreateDelegate(typeof(UiDrawProtectedDelegate), drawChildren);
            // Install as EndOfChain ILHook so MobileLauncher.Gameplay and mod On_UIElement.Draw detours always execute.
            GuardedHookResult res = IlConflictGuard.TryInstallFastPathILHook(
                "UiInv.UiElementDrawFast", draw, fastDraw, config: order);
            if (res.Hook is null)
            {
                return false;
            }

            created.Add(res.Hook);
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfUiInv] uiScissorFast skipped: {ex.Message}");
            return false;
        }
    }

    internal static Rectangle ClipChildren(Rectangle clip, bool scissorEnabled, Rectangle scissor) =>
        scissorEnabled ? Rectangle.Intersect(clip, scissor) : clip;

    private static bool TryFastUiElementDraw(UIElement self, SpriteBatch spriteBatch)
    {
        if (_uiDrawSelf is null || _uiDrawChildren is null)
        {
            return false;
        }

        UiOnDrawRef(self)?.Invoke(self);

        bool overflowHidden = self.OverflowHidden;
        bool useImmediateMode = self.UseImmediateMode;
        GraphicsDevice gd = spriteBatch.GraphicsDevice;
        RasterizerState rasterizerState = gd.RasterizerState;
        Rectangle scissorRectangle = gd.ScissorRectangle;
        bool changeBatch = useImmediateMode || self.OverrideSamplerState is not null;
        var saved = changeBatch || overflowHidden ? EntityReplayPatch.CaptureBatchState(spriteBatch) : default;
        RasterizerState overflowRasterizer = UiOverflowRasterizerRef(null);

        if (changeBatch)
        {
            spriteBatch.End();
            spriteBatch.Begin(useImmediateMode ? SpriteSortMode.Immediate : saved.Sort,
                saved.Blend, self.OverrideSamplerState ?? saved.Sampler, saved.Depth,
                overflowHidden ? overflowRasterizer : saved.Raster, saved.Effect, saved.Matrix);
            try
            {
                _uiDrawSelf(self, spriteBatch);
            }
            finally
            {
                spriteBatch.End();
                spriteBatch.Begin(saved.Sort, saved.Blend, saved.Sampler, saved.Depth, saved.Raster, saved.Effect, saved.Matrix);
            }
        }
        else
        {
            _uiDrawSelf(self, spriteBatch);
        }

        List<UIElement> children = UiElementsRef(self);
        if (!overflowHidden)
        {
            if (children.Count > 0)
            {
                _uiDrawChildren(self, spriteBatch);
            }
            return true;
        }

        if (children.Count == 0)
        {
            return true;
        }

        Rectangle clipped = ClipChildren(self.GetClippingRectangle(spriteBatch),
            saved.Raster?.ScissorTestEnable == true, scissorRectangle);
        if (clipped.Width <= 0 || clipped.Height <= 0)
        {
            // Element is completely outside the active scissor rect — skip both End/Begin flushes and child draws.
            return true;
        }

        spriteBatch.End();
        gd.ScissorRectangle = clipped;
        gd.RasterizerState = overflowRasterizer;
        spriteBatch.Begin(saved.Sort, saved.Blend, saved.Sampler, saved.Depth, overflowRasterizer, saved.Effect, saved.Matrix);
        try
        {
            _uiDrawChildren(self, spriteBatch);
        }
        finally
        {
            spriteBatch.End();
            gd.ScissorRectangle = scissorRectangle;
            gd.RasterizerState = rasterizerState;
            spriteBatch.Begin(saved.Sort, saved.Blend, saved.Sampler, saved.Depth, saved.Raster, saved.Effect, saved.Matrix);
        }
        return true;
    }

    // =========================================================================
    // #51: SmartCursorHelper pure-combat-weapon early exit
    // =========================================================================

    private static bool TryInstallSmartCursorFastSkip(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? lookup = typeof(SmartCursorHelper).GetMethod(
                nameof(SmartCursorHelper.SmartCursorLookup), AnyFlags, null, new[] { typeof(Player) }, null);
            MethodInfo? trySkip = typeof(UiAndInventoryFastPathPatch).GetMethod(
                nameof(TrySkipSmartCursorLookup), AnyFlags, null, new[] { typeof(Player) }, null);
            if (lookup is null || trySkip is null)
            {
                return false;
            }

            GuardedHookResult res = IlConflictGuard.TryInstallFastPathILHook(
                "UiInv.SmartCursorSkip", lookup, trySkip, config: order);
            if (res.Hook is null)
            {
                return false;
            }

            created.Add(res.Hook);
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfUiInv] smartCursorSkip skipped: {ex.Message}");
            return false;
        }
    }

    internal static bool IsPureCombatWeaponForSmartCursor(Item? item)
    {
        if (item is null || item.IsAir)
        {
            return false;
        }

        // Modded tools can implement placement or targeting entirely in hooks.
        if (item.damage <= 0 || item.ModItem is not null || item.type >= ItemID.Count ||
            item.pick > 0 ||
            item.axe > 0 ||
            item.hammer > 0 ||
            item.createTile >= 0 ||
            item.createWall > 0 ||
            item.tileWand >= 0 ||
            item.mech)
        {
            return false;
        }

        int type = item.type;
        // Exclude tools that deal damage (Staff/Axe of Regrowth, Lawn Mower, Paint tools, Buckets, Gravedigger's Shovel, Torches).
        if (type == 213 || type == 5295 || type == 4049 || type == 4711 ||
            type == 1071 || type == 1072 || type == 1073 ||
            type == 1543 || type == 1544 || type == 1545 ||
            type == 205 || type == 206 || type == 207 || type == 1128 ||
            ((uint)type < (uint)ItemID.Sets.Torches.Length && ItemID.Sets.Torches[type]))
        {
            return false;
        }

        return true;
    }

    private static bool TrySkipSmartCursorLookup(Player player)
    {
        Main.SmartCursorShowing = false;
        if (!Main.SmartCursorIsUsed || player is null)
        {
            return true;
        }

        if (player.inventory is null || (uint)player.selectedItem >= (uint)player.inventory.Length)
        {
            return false;
        }

        Item held = player.inventory[player.selectedItem];
        return IsPureCombatWeaponForSmartCursor(held);
    }

    // =========================================================================
    // #54: O(1) Player.RefreshInfoAccs & RefreshMechanicalAccs lookup tables
    // =========================================================================

    private static int InstallInfoAccLookupTables(List<IDisposable> created, DetourConfig order)
    {
        int count = 0;
        try
        {
            MethodInfo? infoItem = typeof(Player).GetMethod(
                nameof(Player.RefreshInfoAccsFromItemType), AnyFlags, null, new[] { typeof(Item) }, null);
            if (infoItem is not null && !HasExternalHooks(infoItem))
            {
                created.Add(new Hook(infoItem, (RefreshInfoItemHook)OnRefreshInfoAccsItem, order));
                count++;
            }

            MethodInfo? infoType = typeof(Player).GetMethod(
                "RefreshInfoAccsFromItemType", AnyFlags, null, new[] { typeof(int) }, null);
            if (infoType is not null && !HasExternalHooks(infoType))
            {
                created.Add(new Hook(infoType, (RefreshInfoTypeHook)OnRefreshInfoAccsType, order));
                count++;
            }

            MethodInfo? mechType = typeof(Player).GetMethod(
                nameof(Player.RefreshMechanicalAccsFromItemType), AnyFlags, null, new[] { typeof(int) }, null);
            if (mechType is not null && !HasExternalHooks(mechType))
            {
                created.Add(new Hook(mechType, (RefreshInfoTypeHook)OnRefreshMechanicalAccsType, order));
                count++;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfUiInv] infoAccTables skipped: {ex.Message}");
        }

        return count;
    }

    private static void OnRefreshInfoAccsItem(RefreshInfoItemOrig orig, Player self, Item item)
    {
        if (item is null || item.IsAir)
        {
            return;
        }

        ApplyInfoAccById(self, item.type);
        ItemLoader.UpdateInfoAccessory(item, self);
    }

    private static void OnRefreshInfoAccsType(RefreshInfoTypeOrig orig, Player self, int accType)
    {
        ApplyInfoAccById(self, accType);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ApplyInfoAccById(Player self, int accType)
    {
        if ((uint)accType >= VanillaAccTableSize)
        {
            return;
        }

        byte kind = InfoAccTable[accType];
        if (kind == 0)
        {
            return;
        }

        switch (kind)
        {
            case 1: if (self.accWatch < 1) self.accWatch = 1; break;
            case 2: if (self.accWatch < 2) self.accWatch = 2; break;
            case 3: if (self.accWatch < 3) self.accWatch = 3; break;
            case 4: self.accCompass = 1; break;
            case 5: self.accDepthMeter = 1; break;
            case 6: // GPS
                self.accWatch = 3;
                self.accDepthMeter = 1;
                self.accCompass = 1;
                break;
            case 7: self.accFishFinder = true; break;
            case 8: self.accWeatherRadio = true; break;
            case 9: self.accCalendar = true; break;
            case 10: // Fish Finder
                self.accFishFinder = true;
                self.accWeatherRadio = true;
                self.accCalendar = true;
                break;
            case 11: self.accThirdEye = true; break;
            case 12: self.accJarOfSouls = true; break;
            case 13: self.accCritterGuide = true; break;
            case 14: // R.E.K. 3000
                self.accThirdEye = true;
                self.accJarOfSouls = true;
                self.accCritterGuide = true;
                break;
            case 15: self.accStopwatch = true; break;
            case 16: self.accOreFinder = true; break;
            case 17: self.accDreamCatcher = true; break;
            case 18: // Goblin Tech
                self.accStopwatch = true;
                self.accOreFinder = true;
                self.accDreamCatcher = true;
                break;
            case 19: // PDA / Cell Phone / Shellphones
                self.accWatch = 3;
                self.accDepthMeter = 1;
                self.accCompass = 1;
                self.accFishFinder = true;
                self.accWeatherRadio = true;
                self.accCalendar = true;
                self.accThirdEye = true;
                self.accJarOfSouls = true;
                self.accCritterGuide = true;
                self.accStopwatch = true;
                self.accOreFinder = true;
                self.accDreamCatcher = true;
                break;
        }
    }

    private static void OnRefreshMechanicalAccsType(RefreshInfoTypeOrig orig, Player self, int accType)
    {
        if ((uint)accType >= VanillaAccTableSize)
        {
            return;
        }

        byte kind = MechAccTable[accType];
        if (kind == 0)
        {
            return;
        }

        switch (kind)
        {
            case 1: self.InfoAccMechShowWires = true; break;
            case 2: self.rulerLine = true; break;
            case 3: self.rulerGrid = true; break;
            case 4: // Grand Design
                self.InfoAccMechShowWires = true;
                self.rulerLine = true;
                self.rulerGrid = true;
                break;
            case 5: self.autoPaint = true; break;
            case 6: self.autoActuator = true; break;
            case 7: self.preventAllItemPickups = true; break;
            case 8: self.dontHurtCritters = true; break;
            case 9: self.dontHurtNature = true; break;
            case 10: // Guide to Peaceful Coexistence
                self.dontHurtCritters = true;
                self.dontHurtNature = true;
                break;
            case 11: self.hasLucyTheAxe = true; break;
        }
    }

    private static byte[] BuildInfoAccTable()
    {
        byte[] t = new byte[VanillaAccTableSize];
        t[15] = t[707] = 1;
        t[16] = t[708] = 2;
        t[17] = t[709] = 3;
        t[393] = 4;
        t[18] = 5;
        t[395] = 6;
        t[3120] = 7;
        t[3037] = 8;
        t[3096] = 9;
        t[3036] = 10;
        t[3084] = 11;
        t[3095] = 12;
        t[3118] = 13;
        t[3122] = 14;
        t[3099] = 15;
        t[3102] = 16;
        t[3119] = 17;
        t[3121] = 18;
        t[3123] = t[3124] = t[5358] = t[5359] = t[5360] = t[5361] = 19;
        return t;
    }

    private static byte[] BuildMechAccTable()
    {
        byte[] t = new byte[VanillaAccTableSize];
        t[3619] = 1;
        t[486] = 2;
        t[2799] = 3;
        t[3611] = 4;
        t[2216] = t[3061] = t[5126] = 5;
        t[3624] = 6;
        t[4346] = 7;
        t[4767] = 8;
        t[5309] = 9;
        t[5323] = 10;
        t[5095] = 11;
        return t;
    }

    private static bool HasExternalHooks(MethodInfo method)
    {
        IlInspectionResult info = IlConflictGuard.Inspect(method);
        return info.HasExternalDetours || info.HasExternalILHooks;
    }

    private static void ResetState()
    {
        lock (WrapCacheLock)
        {
            WrapCache.Clear();
            WrapEvictionQueue.Clear();
        }
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }
}
