using System;
using System.Collections.Generic;
using System.Reflection;
using MonoMod.RuntimeDetour;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance.PerfFixes;

/// <summary>
/// Coordinates all mod-specific performance fixes ported from PerformanceFixes
/// (Calamity, Luminance, CalamityEntropy, CalamityOverhaul, InnoVault, Fargo's mods,
/// MagicStorage, RecipeBrowser, RealisticSky, StarsAbove, OmniSwing, ThrowerUnification,
/// MasomodeEX, HighFPSSupport, and tML EquipLoader), guaranteeing complete hook disposal
/// and static ALC reference cleanup on <see cref="ModLoader.Unload"/>.
/// </summary>
internal static class ModPackFixesCoordinator
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var created = new List<IDisposable>();
        if (!config.ModPackFixes)
        {
            return created;
        }

        var order = new DetourConfig("app.com.tmlpocket.perf.packfixes", priority: 840);
        int applied = 0;
        applied += ModPackFixesCalamity.Install(created, order);
        applied += ModPackFixesInnoVault.Install(created, order);
        applied += ModPackFixesOtherMods.Install(created, order);

        if (applied > 0 || created.Count > 0)
        {
            created.Insert(0, new AssetMemoryPatch.CallbackDisposable(ClearAll));
            Console.WriteLine($"[MobilePerfPackFixes] Active ({applied} mod optimization(s), {created.Count - 1} hook(s)).");
        }

        return created;
    }

    internal static void OnWorldLoad()
    {
        ModPackFixesCalamity.InvalidateWorld();
    }

    internal static void OnWorldUnload()
    {
        ModPackFixesCalamity.InvalidateWorld();
        ModPackFixesOtherMods.OnWorldUnload();
    }

    internal static void ClearAll()
    {
        ModPackFixesCalamity.Clear();
        ModPackFixesInnoVault.Clear();
        ModPackFixesOtherMods.Clear();
    }

    internal static int Try(string name, Func<bool> apply)
    {
        try
        {
            return apply() ? 1 : 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfPackFixes] {name} skipped: {ex.Message}");
            return 0;
        }
    }

    internal static Type? FindType(string modName, string fullTypeName) =>
        ModLoader.TryGetMod(modName, out Mod mod) && mod.Code is not null
            ? mod.Code.GetType(fullTypeName)
            : null;

    internal static MethodInfo? FindMethod(string modName, string fullTypeName, string methodName, Type[] args) =>
        FindType(modName, fullTypeName)?.GetMethod(methodName, AnyFlags, null, args, null);
}
