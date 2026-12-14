using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using ReLogic.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.GameContent.UI.BigProgressBar;
using Terraria.GameContent.UI.ResourceSets;
using Terraria.Localization;
using Terraria.UI;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Wave 8 #14: Zero-alloc HUD, boss-health-bar, buff-countdown, and item-stack string formatting.
/// <list type="bullet">
/// <item>Shared lazy integer string table (<c>"0"</c>..<c>"9999"</c>) + in-place <see cref="ItemSlot.Draw"/>
/// stack-count IL replacement.</item>
/// <item>Whole-second localized duration cache on <see cref="Lang.LocalizedDuration"/> (eliminates
/// 150+ string allocations/frame from active buff countdowns in Calamity/modpacks).</item>
/// <item>Change-cached <see cref="BigProgressBarHelper.DrawHealthText"/> and HP/Mana resource-bar
/// text renderers (eliminates 8–13 per-frame string/array allocations &amp; redundant
/// <see cref="DynamicSpriteFont.MeasureString"/> scans).</item>
/// </list>
/// </summary>
internal static class HudStringCachePatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const int IntTableSize = 10000; // "0".."9999"
    private const int DurationCacheSeconds = 7200; // 0..120 minutes

    private delegate string LocalizedDurationOrig(TimeSpan time, bool abbreviated, bool showAllAvailableUnits);
    private delegate string LocalizedDurationHook(LocalizedDurationOrig orig, TimeSpan time, bool abbreviated, bool showAllAvailableUnits);
    private delegate void BossHealthTextOrig(SpriteBatch sb, Rectangle area, Vector2 textOffset, float current, float max);
    private delegate void BossHealthTextHook(BossHealthTextOrig orig, SpriteBatch sb, Rectangle area, Vector2 textOffset, float current, float max);
    private delegate void DrawLifeBarTextOrig(SpriteBatch sb, Vector2 topLeftAnchor);
    private delegate void DrawLifeBarTextHook(DrawLifeBarTextOrig orig, SpriteBatch sb, Vector2 topLeftAnchor);
    private delegate void DrawManaTextOrig(SpriteBatch sb);
    private delegate void DrawManaTextHook(DrawManaTextOrig orig, SpriteBatch sb);

    private static readonly string?[] IntTable = new string?[IntTableSize];
    private static string?[] _abbrevDurationCache = new string?[DurationCacheSeconds + 1];
    private static string?[] _fullDurationCache = new string?[DurationCacheSeconds + 1];
    private static int _cachedCultureId = int.MinValue;

    // Boss HP bar text cache
    private static DynamicSpriteFont? _bossFont;
    private static Vector2 _bossSlashSize;
    private static int _bossLastCur = int.MinValue;
    private static string _bossLastCurStr = string.Empty;
    private static Vector2 _bossLastCurSize;
    private static int _bossLastMax = int.MinValue;
    private static string _bossLastMaxStr = string.Empty;
    private static Vector2 _bossLastMaxSize;

    // Player Life bar text cache (shared between HorizontalBars & FancyClassic)
    private static DynamicSpriteFont? _lifeFont;
    private static string? _lifeLabel;
    private static int _lifeCachedCur = int.MinValue;
    private static int _lifeCachedMax = int.MinValue;
    private static Vector2 _lifeMaxHeaderSize;
    private static string _lifeCurMaxStr = string.Empty;
    private static Vector2 _lifeCurMaxSize;

    // Player Mana bar text cache (HorizontalBars & FancyClassic)
    private static DynamicSpriteFont? _manaFont;
    private static string? _manaRawLabel;
    private static string _manaColonLabel = string.Empty;
    private static Vector2 _manaRawLabelSize;
    private static int _manaCachedCur = int.MinValue;
    private static int _manaCachedMax = int.MinValue;
    private static string _manaCurMaxStr = string.Empty;
    private static Vector2 _manaCurMaxSize;
    private static Vector2 _manaFullHeaderSize;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        ResetCaches();

        var created = new List<IDisposable>();
        if (Main.dedServ || !config.HotLoopPooling ||
            string.Equals(Environment.GetEnvironmentVariable("TML_HUD_STRING_CACHE"), "0", StringComparison.Ordinal))
        {
            return created;
        }

        var order = new DetourConfig("app.com.tmlpocket.perf.hudstrings", priority: 900);
        bool durationOk = false;
        bool bossBarOk = false;
        int resourceBars = 0;
        int itemSlotSites = 0;

        try
        {
            // 1. Buff countdown duration cache
            MethodInfo? localizedDuration = typeof(Lang).GetMethod(
                nameof(Lang.LocalizedDuration), AnyFlags, null,
                new[] { typeof(TimeSpan), typeof(bool), typeof(bool) }, null);
            if (localizedDuration is not null && !HasExternalHooks(localizedDuration))
            {
                created.Add(new Hook(localizedDuration, (LocalizedDurationHook)OnLocalizedDuration, order));
                durationOk = true;
            }

            // 2. Boss health bar text cache
            MethodInfo? bossHealthText = typeof(BigProgressBarHelper).GetMethod(
                nameof(BigProgressBarHelper.DrawHealthText), AnyFlags, null,
                new[] { typeof(SpriteBatch), typeof(Rectangle), typeof(Vector2), typeof(float), typeof(float) }, null);
            if (bossHealthText is not null && !HasExternalHooks(bossHealthText))
            {
                created.Add(new Hook(bossHealthText, (BossHealthTextHook)OnDrawBossHealthText, order));
                bossBarOk = true;
            }

            // 3. Player HUD Life/Mana bar text caches
            MethodInfo? horizLife = typeof(HorizontalBarsPlayerResourcesDisplaySet).GetMethod(
                "DrawLifeBarText", AnyFlags, null, new[] { typeof(SpriteBatch), typeof(Vector2) }, null);
            if (horizLife is not null && !HasExternalHooks(horizLife))
            {
                created.Add(new Hook(horizLife, (DrawLifeBarTextHook)OnHorizDrawLifeBarText, order));
                resourceBars++;
            }

            MethodInfo? fancyLife = typeof(FancyClassicPlayerResourcesDisplaySet).GetMethod(
                "DrawLifeBarText", AnyFlags, null, new[] { typeof(SpriteBatch), typeof(Vector2) }, null);
            if (fancyLife is not null && !HasExternalHooks(fancyLife))
            {
                created.Add(new Hook(fancyLife, (DrawLifeBarTextHook)OnFancyDrawLifeBarText, order));
                resourceBars++;
            }

            MethodInfo? horizMana = typeof(HorizontalBarsPlayerResourcesDisplaySet).GetMethod(
                "DrawManaText", AnyFlags, null, new[] { typeof(SpriteBatch) }, null);
            if (horizMana is not null && !HasExternalHooks(horizMana))
            {
                created.Add(new Hook(horizMana, (DrawManaTextHook)OnHorizDrawManaText, order));
                resourceBars++;
            }

            MethodInfo? fancyMana = typeof(FancyClassicPlayerResourcesDisplaySet).GetMethod(
                "DrawManaText", AnyFlags, null, new[] { typeof(SpriteBatch) }, null);
            if (fancyMana is not null && !HasExternalHooks(fancyMana))
            {
                created.Add(new Hook(fancyMana, (DrawManaTextHook)OnFancyDrawManaText, order));
                resourceBars++;
            }

            // 4. ItemSlot.Draw stack/ammo Int32.ToString() -> IntRefToString(ref int)
            MethodInfo? itemSlotDraw = typeof(ItemSlot).GetMethod(
                nameof(ItemSlot.Draw), AnyFlags, null,
                new[] { typeof(SpriteBatch), typeof(Item[]), typeof(int), typeof(int), typeof(Vector2), typeof(Color) },
                null);
            MethodInfo? intRefHelper = typeof(HudStringCachePatch).GetMethod(nameof(IntRefToString), AnyFlags);
            if (itemSlotDraw is not null && intRefHelper is not null)
            {
                GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                    "HudStrings.ItemSlotDrawStack",
                    itemSlotDraw,
                    il =>
                    {
                        MethodReference helperRef = il.Import(intRefHelper);
                        int replaced = 0;
                        foreach (Instruction ins in il.Body.Instructions)
                        {
                            if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt) &&
                                ins.Operand is MethodReference mr &&
                                mr.Name == "ToString" &&
                                mr.Parameters.Count == 0 &&
                                mr.DeclaringType.FullName == "System.Int32")
                            {
                                ins.OpCode = OpCodes.Call;
                                ins.Operand = helperRef;
                                replaced++;
                            }
                        }
                        itemSlotSites = replaced;
                        return replaced > 0;
                    },
                    config: order,
                    skipIfExternalILHook: false);

                if (res.Hook is not null)
                {
                    created.Add(res.Hook);
                }
            }

            if (created.Count > 0)
            {
                created.Insert(0, new StateResetDisposable());
                Console.WriteLine(
                    $"[MobilePerfHudStrings] Active: durationCache={(durationOk ? "on" : "off")}, " +
                    $"bossBar={(bossBarOk ? "on" : "off")}, resourceBars={resourceBars}/4, itemStackSites={itemSlotSites}.");
            }
        }
        catch (Exception ex)
        {
            for (int i = created.Count - 1; i >= 0; i--)
            {
                created[i].Dispose();
            }
            created.Clear();
            ResetCaches();
            Console.WriteLine($"[MobilePerfHudStrings] Skipped: {ex.Message}");
        }

        return created;
    }

    internal static void OnWorldUnload() => ResetCaches();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string IntToString(int value)
    {
        if ((uint)value < IntTableSize)
        {
            string? cached = IntTable[value];
            if (cached is not null)
            {
                return cached;
            }
            string created = FormatPositiveInt(value);
            IntTable[value] = created;
            return created;
        }
        return value.ToString();
    }

    // Drop-in replacement for `call System.Int32::ToString()` which consumes `int&` from the stack.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string IntRefToString(ref int value) => IntToString(value);

    private static string FormatPositiveInt(int value)
    {
        Span<char> buf = stackalloc char[12];
        return value.TryFormat(buf, out int written) ? new string(buf.Slice(0, written)) : value.ToString();
    }

    private static string FormatPairSlash(int a, int b)
    {
        Span<char> buf = stackalloc char[28];
        if (a.TryFormat(buf, out int lenA))
        {
            buf[lenA] = '/';
            if (b.TryFormat(buf.Slice(lenA + 1), out int lenB))
            {
                return new string(buf.Slice(0, lenA + 1 + lenB));
            }
        }
        return $"{a}/{b}";
    }

    private static string OnLocalizedDuration(LocalizedDurationOrig orig, TimeSpan time, bool abbreviated, bool showAllAvailableUnits)
    {
        if (!showAllAvailableUnits)
        {
            long ticks = time.Ticks;
            if (ticks >= 0 && (ticks % TimeSpan.TicksPerSecond) == 0)
            {
                long totalSeconds = ticks / TimeSpan.TicksPerSecond;
                if ((ulong)totalSeconds <= DurationCacheSeconds)
                {
                    int cultureId = Language.ActiveCulture?.LegacyId ?? 1;
                    if (cultureId != _cachedCultureId)
                    {
                        Array.Clear(_abbrevDurationCache);
                        Array.Clear(_fullDurationCache);
                        _cachedCultureId = cultureId;
                    }

                    bool effectiveAbbrev = abbreviated || cultureId != (int)GameCulture.CultureName.English;
                    string?[] table = effectiveAbbrev ? _abbrevDurationCache : _fullDurationCache;
                    int sec = (int)totalSeconds;
                    string? cached = table[sec];
                    if (cached is not null)
                    {
                        return cached;
                    }

                    string computed = orig(time, abbreviated, false);
                    table[sec] = computed;
                    return computed;
                }
            }
        }

        return orig(time, abbreviated, showAllAvailableUnits);
    }

    private static void OnDrawBossHealthText(BossHealthTextOrig orig, SpriteBatch spriteBatch, Rectangle area, Vector2 textOffset, float current, float max)
    {
        DynamicSpriteFont font = FontAssets.ItemStack.Value;
        Vector2 center = area.Center.ToVector2() + textOffset;
        center.Y += 1f;

        if (!ReferenceEquals(_bossFont, font))
        {
            _bossFont = font;
            _bossSlashSize = font.MeasureString("/");
            _bossLastCur = int.MinValue;
            _bossLastMax = int.MinValue;
        }

        Utils.DrawBorderStringFourWay(spriteBatch, font, "/", center.X, center.Y, Color.White, Color.Black, _bossSlashSize * 0.5f);

        int curInt = (int)current;
        if (curInt != _bossLastCur)
        {
            _bossLastCur = curInt;
            _bossLastCurStr = IntToString(curInt);
            _bossLastCurSize = font.MeasureString(_bossLastCurStr);
        }
        Utils.DrawBorderStringFourWay(spriteBatch, font, _bossLastCurStr, center.X - 5f, center.Y, Color.White, Color.Black, _bossLastCurSize * new Vector2(1f, 0.5f));

        int maxInt = (int)max;
        if (maxInt != _bossLastMax)
        {
            _bossLastMax = maxInt;
            _bossLastMaxStr = IntToString(maxInt);
            _bossLastMaxSize = font.MeasureString(_bossLastMaxStr);
        }
        Utils.DrawBorderStringFourWay(spriteBatch, font, _bossLastMaxStr, center.X + 5f, center.Y, Color.White, Color.Black, _bossLastMaxSize * new Vector2(0f, 0.5f));
    }

    private static void OnHorizDrawLifeBarText(DrawLifeBarTextOrig orig, SpriteBatch spriteBatch, Vector2 topLeftAnchor) =>
        DrawLifeBarTextCached(spriteBatch, topLeftAnchor + new Vector2(130f, -20f));

    private static void OnFancyDrawLifeBarText(DrawLifeBarTextOrig orig, SpriteBatch spriteBatch, Vector2 topLeftAnchor) =>
        DrawLifeBarTextCached(spriteBatch, topLeftAnchor + new Vector2(130f, -24f));

    private static void DrawLifeBarTextCached(SpriteBatch spriteBatch, Vector2 pos)
    {
        Player player = Main.LocalPlayer;
        Color color = new Color(Main.mouseTextColor, Main.mouseTextColor, Main.mouseTextColor, Main.mouseTextColor);
        DynamicSpriteFont font = FontAssets.MouseText.Value;
        string label = Lang.inter[0].Value;
        int cur = player.statLife;
        int max = player.statLifeMax2;

        bool fontOrLabelChanged = !ReferenceEquals(_lifeFont, font) || !ReferenceEquals(_lifeLabel, label);
        if (fontOrLabelChanged || max != _lifeCachedMax)
        {
            _lifeFont = font;
            _lifeLabel = label;
            _lifeCachedMax = max;
            string maxStr = IntToString(max);
            _lifeMaxHeaderSize = font.MeasureString($"{label} {maxStr}/{maxStr}");
            _lifeCachedCur = int.MinValue;
        }

        if (cur != _lifeCachedCur)
        {
            _lifeCachedCur = cur;
            _lifeCurMaxStr = FormatPairSlash(cur, max);
            _lifeCurMaxSize = font.MeasureString(_lifeCurMaxStr);
        }

        spriteBatch.DrawString(font, label, pos + new Vector2(-_lifeMaxHeaderSize.X * 0.5f, 0f), color, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
        spriteBatch.DrawString(font, _lifeCurMaxStr, pos + new Vector2(_lifeMaxHeaderSize.X * 0.5f, 0f), color, 0f, new Vector2(_lifeCurMaxSize.X, 0f), 1f, SpriteEffects.None, 0f);
    }

    private static void OnHorizDrawManaText(DrawManaTextOrig orig, SpriteBatch spriteBatch)
    {
        Color color = new Color(Main.mouseTextColor, Main.mouseTextColor, Main.mouseTextColor, Main.mouseTextColor);
        Player player = Main.LocalPlayer;
        DynamicSpriteFont font = FontAssets.MouseText.Value;
        string rawLabel = Lang.inter[2].Value;
        int cur = player.statMana;
        int max = player.statManaMax2;

        bool fontOrLabelChanged = !ReferenceEquals(_manaFont, font) || !ReferenceEquals(_manaRawLabel, rawLabel);
        if (fontOrLabelChanged)
        {
            _manaFont = font;
            _manaRawLabel = rawLabel;
            _manaColonLabel = rawLabel + ":";
            _manaRawLabelSize = font.MeasureString(rawLabel);
            _manaCachedCur = int.MinValue;
            _manaCachedMax = int.MinValue;
        }

        if (cur != _manaCachedCur || max != _manaCachedMax)
        {
            _manaCachedCur = cur;
            _manaCachedMax = max;
            _manaCurMaxStr = FormatPairSlash(cur, max);
            _manaCurMaxSize = font.MeasureString(_manaCurMaxStr);
            _manaFullHeaderSize = font.MeasureString(_manaColonLabel + " " + _manaCurMaxStr);
        }

        Vector2 pos = new Vector2(Main.screenWidth - 180, 65f);
        spriteBatch.DrawString(font, _manaColonLabel, pos + new Vector2(-_manaFullHeaderSize.X * 0.5f, 0f), color, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
        spriteBatch.DrawString(font, _manaCurMaxStr, pos + new Vector2(_manaFullHeaderSize.X * 0.5f, 0f), color, 0f, new Vector2(_manaCurMaxSize.X, 0f), 1f, SpriteEffects.None, 0f);
    }

    private static void OnFancyDrawManaText(DrawManaTextOrig orig, SpriteBatch spriteBatch)
    {
        DynamicSpriteFont font = FontAssets.MouseText.Value;
        string rawLabel = Lang.inter[2].Value;
        if (!ReferenceEquals(_manaFont, font) || !ReferenceEquals(_manaRawLabel, rawLabel))
        {
            _manaFont = font;
            _manaRawLabel = rawLabel;
            _manaColonLabel = rawLabel + ":";
            _manaRawLabelSize = font.MeasureString(rawLabel);
            _manaCachedCur = int.MinValue;
            _manaCachedMax = int.MinValue;
        }

        Color color = new Color(Main.mouseTextColor, Main.mouseTextColor, Main.mouseTextColor, Main.mouseTextColor);
        int offset = 50;
        if (_manaRawLabelSize.X >= 45f)
        {
            offset = (int)_manaRawLabelSize.X + 5;
        }

        spriteBatch.DrawString(font, rawLabel, new Vector2(Main.screenWidth - offset, 6f), color, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
    }

    private static void ResetCaches()
    {
        Array.Clear(_abbrevDurationCache);
        Array.Clear(_fullDurationCache);
        _cachedCultureId = int.MinValue;
        _bossFont = null;
        _bossLastCur = int.MinValue;
        _bossLastMax = int.MinValue;
        _lifeFont = null;
        _lifeLabel = null;
        _lifeCachedCur = int.MinValue;
        _lifeCachedMax = int.MinValue;
        _manaFont = null;
        _manaRawLabel = null;
        _manaCachedCur = int.MinValue;
        _manaCachedMax = int.MinValue;
    }

    private static bool HasExternalHooks(MethodInfo method)
    {
        IlInspectionResult info = IlConflictGuard.Inspect(method);
        return info.HasExternalDetours || info.HasExternalILHooks;
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetCaches();
    }
}
