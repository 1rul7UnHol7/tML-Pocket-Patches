using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameContent.Drawing;
using Terraria.Graphics;
using Terraria.Graphics.Light;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Wave 11 #30: Cross-session persistent hot-method JIT warmup.
/// Because <c>tModLoader.dll</c>, <c>FNA.dll</c>, and user mods are imported IL assemblies that
/// cannot be ReadyToRun-compiled at APK build time, this worker pre-JITs curated core render/update
/// methods plus previously observed mod hot methods (<c>jit_warmup_v1.txt</c>) on a low-priority
/// background thread right after Stage 6 mod load finishes — eliminating cold-JIT hitches on frame 1.
/// </summary>
internal static class PersistentJitWarmupPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private const string ManifestFileName = "jit_warmup_v1.txt";
    private const int MaxPreparedMethods = 384;
    private const int MaxPersistedModEntries = 256;
    private const int WarmupBudgetMs = 1500;

    private static readonly string[] HotModMethodNames =
    {
        "AI", "PreAI", "PostAI",
        "PreDraw", "PostDraw", "PreDrawExtras", "PreDrawInWorld", "DrawEffects",
        "Update", "PreUpdate", "PostUpdate", "PostUpdateEverything",
        "ModifyLightingBrightness", "ModifyLight", "SpecialDraw",
    };

    private static readonly object ManifestIoLock = new();
    private static int _runEpoch;
    private static volatile bool _startedThisSession;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var created = new List<IDisposable>();

        if (string.Equals(Environment.GetEnvironmentVariable("TML_JIT_WARMUP"), "0", StringComparison.Ordinal))
        {
            return created;
        }

        int epoch = Interlocked.Increment(ref _runEpoch);
        _startedThisSession = true;
        StartBackgroundWarmup(epoch);
        created.Add(new ShutdownDisposable(epoch));
        return created;
    }

    internal static void OnWorldUnload()
    {
        if (!_startedThisSession ||
            string.Equals(Environment.GetEnvironmentVariable("TML_JIT_WARMUP"), "0", StringComparison.Ordinal))
        {
            return;
        }

        string? path = ResolveManifestPath();
        if (string.IsNullOrEmpty(path)) return;

        // Snapshot loaded mod metadata synchronously on the game thread so background I/O
        // never races with ModLoader.Unload().
        List<string> entries = CollectModManifestEntries();
        if (entries.Count == 0) return;

        ThreadPool.UnsafeQueueUserWorkItem(
            static state =>
            {
                var (manifestPath, lines) = ((string, List<string>))state!;
                WriteModManifest(manifestPath, lines);
            },
            (path, entries));
    }

    private static void StartBackgroundWarmup(int epoch)
    {
        var thread = new Thread(() => RunWarmupWorker(epoch))
        {
            Name = "tml-jit-warmup",
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
        };
        try
        {
            thread.Start();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfJitWarmup] Worker start skipped: {ex.Message}");
        }
    }

    private static void RunWarmupWorker(int epoch)
    {
        var sw = Stopwatch.StartNew();
        int prepared = 0;
        int persistedHits = 0;

        try
        {
            // Phase 1: Core engine + FNA hot paths (eliminates first-world-entry JIT stall).
            Type[] coreTypes =
            {
                typeof(Main),
                typeof(TileDrawing),
                typeof(WallDrawing),
                typeof(Lighting),
                typeof(LightingEngine),
                typeof(LightMap),
                typeof(Dust),
                typeof(Projectile),
                typeof(NPC),
                typeof(Player),
                typeof(Liquid),
                typeof(Collision),
                typeof(SpriteBatch),
                typeof(TileBatch),
                typeof(GraphicsDevice),
                typeof(EffectPass),
                typeof(VertexStrip),
            };

            string[] coreMethods =
            {
                "DoDraw", "DoUpdate", "DoUpdateInWorld", "DrawTiles", "DrawWalls", "RenderTiles", "RenderTiles2", "RenderWalls",
                "DrawSingleTile", "DrawLiquidBehindTiles", "PostDrawTiles", "PreDrawTiles",
                "ProcessArea", "ProcessScan", "ProcessBlur", "GetColor", "GetCornerColors", "Blur", "BlurPass", "BlurLine",
                "UpdateDust", "Update", "AI", "UpdateNPC", "UpdateProjectile", "UpdateLiquid", "AddWater", "DelWater",
                "PushSprite", "FlushBatch", "PrepRenderState", "DrawPrimitives", "DrawIndexedPrimitives", "DrawInstancedPrimitives",
                "ApplyState", "ApplySamplers", "PrepareVertexBindingArray", "InternalDraw", "DrawBatch", "Apply",
                "PrepareStrip", "PrepareStripWithProceduralPadding", "DrawTrail",
            };

            var hotNameSet = new HashSet<string>(coreMethods, StringComparer.Ordinal);
            for (int t = 0; t < coreTypes.Length; t++)
            {
                if (ShouldStop(epoch, sw, prepared)) break;
                MethodInfo[] methods;
                try { methods = coreTypes[t].GetMethods(AnyFlags); }
                catch { continue; }

                for (int m = 0; m < methods.Length; m++)
                {
                    if (ShouldStop(epoch, sw, prepared)) break;
                    MethodInfo mi = methods[m];
                    if (!hotNameSet.Contains(mi.Name)) continue;
                    if (TryPrepare(mi)) prepared++;
                }
            }

            // Phase 2: Cross-session persisted mod hot methods from previous runs.
            string? manifestPath = ResolveManifestPath();
            if (!string.IsNullOrEmpty(manifestPath) && File.Exists(manifestPath) && !ShouldStop(epoch, sw, prepared))
            {
                Dictionary<string, Assembly> loadedByName = BuildLoadedModAssemblyMap();
                string[] lines;
                try
                {
                    lock (ManifestIoLock)
                    {
                        lines = File.Exists(manifestPath) ? File.ReadAllLines(manifestPath) : Array.Empty<string>();
                    }
                }
                catch { lines = Array.Empty<string>(); }

                for (int i = 0; i < lines.Length; i++)
                {
                    if (ShouldStop(epoch, sw, prepared)) break;
                    string line = lines[i];
                    if (string.IsNullOrWhiteSpace(line) || line[0] == '#') continue;

                    string[] parts = line.Split('|');
                    if (parts.Length != 4) continue;
                    if (!loadedByName.TryGetValue(parts[0], out Assembly? asm)) continue;
                    if (!int.TryParse(parts[3], out int paramCount)) continue;

                    Type? type;
                    try { type = asm.GetType(parts[1], throwOnError: false); }
                    catch { continue; }
                    if (type is null) continue;

                    MethodInfo[] methods;
                    try { methods = type.GetMethods(AnyFlags); }
                    catch { continue; }

                    for (int m = 0; m < methods.Length; m++)
                    {
                        MethodInfo mi = methods[m];
                        if (mi.Name != parts[2]) continue;
                        if (mi.GetParameters().Length != paramCount) continue;
                        if (TryPrepare(mi))
                        {
                            prepared++;
                            persistedHits++;
                            break;
                        }
                    }
                }
            }

            if (prepared > 0)
            {
                Console.WriteLine(
                    $"[MobilePerfJitWarmup] Pre-JITed {prepared} hot methods " +
                    $"(modCacheHits={persistedHits}) in {sw.ElapsedMilliseconds}ms.");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfJitWarmup] Background warmup stopped cleanly: {ex.Message}");
        }
    }

    private static bool ShouldStop(int epoch, Stopwatch sw, int prepared)
    {
        if (Volatile.Read(ref _runEpoch) != epoch) return true;
        if (prepared >= MaxPreparedMethods || sw.ElapsedMilliseconds >= WarmupBudgetMs) return true;
        // Stop immediately if the player already entered a live world so we never compete with frame CPU.
        if (!Main.gameMenu && Main.LocalPlayer is { active: true }) return true;
        return false;
    }

    private static bool TryPrepare(MethodInfo method)
    {
        if (method.IsAbstract ||
            method.IsGenericMethod ||
            method.ContainsGenericParameters ||
            method.DeclaringType is null ||
            method.DeclaringType.ContainsGenericParameters ||
            (method.MethodImplementationFlags & MethodImplAttributes.InternalCall) != 0 ||
            (method.Attributes & MethodAttributes.PinvokeImpl) != 0)
        {
            return false;
        }

        try
        {
            RuntimeHelpers.PrepareMethod(method.MethodHandle);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static Dictionary<string, Assembly> BuildLoadedModAssemblyMap()
    {
        var map = new Dictionary<string, Assembly>(StringComparer.Ordinal);
        try
        {
            Mod[]? mods = ModLoader.Mods;
            if (mods is null) return map;
            for (int i = 0; i < mods.Length; i++)
            {
                Assembly? asm = mods[i]?.Code;
                string? name = asm?.GetName().Name;
                if (asm is not null && !string.IsNullOrEmpty(name))
                {
                    map[name] = asm;
                }
            }
        }
        catch
        {
        }
        return map;
    }

    private static List<string> CollectModManifestEntries()
    {
        var entries = new List<string>(MaxPersistedModEntries);
        try
        {
            Mod[]? mods = ModLoader.Mods;
            if (mods is null || mods.Length == 0) return entries;

            var hotNames = new HashSet<string>(HotModMethodNames, StringComparer.Ordinal);

            for (int i = 0; i < mods.Length && entries.Count < MaxPersistedModEntries; i++)
            {
                Mod? mod = mods[i];
                Assembly? asm = mod?.Code;
                string? asmName = asm?.GetName().Name;
                if (asm is null || string.IsNullOrEmpty(asmName) || asmName == "tModLoader") continue;

                Type[] types;
                try { types = asm.GetTypes(); }
                catch { continue; }

                for (int t = 0; t < types.Length && entries.Count < MaxPersistedModEntries; t++)
                {
                    Type type = types[t];
                    if (type.IsAbstract || type.IsInterface || type.ContainsGenericParameters || string.IsNullOrEmpty(type.FullName))
                    {
                        continue;
                    }

                    if (!IsHotModContentType(type)) continue;

                    MethodInfo[] methods;
                    try { methods = type.GetMethods(AnyFlags); }
                    catch { continue; }

                    for (int m = 0; m < methods.Length && entries.Count < MaxPersistedModEntries; m++)
                    {
                        MethodInfo mi = methods[m];
                        if (!hotNames.Contains(mi.Name)) continue;
                        if (mi.IsAbstract || mi.IsGenericMethod || mi.ContainsGenericParameters) continue;

                        int pCount = mi.GetParameters().Length;
                        entries.Add($"{asmName}|{type.FullName}|{mi.Name}|{pCount}");
                    }
                }
            }
        }
        catch
        {
        }

        return entries;
    }

    private static void WriteModManifest(string path, List<string> entries)
    {
        try
        {
            lock (ManifestIoLock)
            {
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string tmp = path + ".tmp";
                File.WriteAllLines(tmp, entries);
                File.Move(tmp, path, overwrite: true);
            }
        }
        catch
        {
        }
    }

    private static bool IsHotModContentType(Type type)
    {
        return typeof(ModNPC).IsAssignableFrom(type) ||
            typeof(ModProjectile).IsAssignableFrom(type) ||
            typeof(ModSystem).IsAssignableFrom(type) ||
            typeof(ModPlayer).IsAssignableFrom(type) ||
            typeof(ModTile).IsAssignableFrom(type);
    }

    private static string? ResolveManifestPath()
    {
        string? cacheDir = Environment.GetEnvironmentVariable("TML_ANDROID_CACHE");
        if (string.IsNullOrWhiteSpace(cacheDir))
        {
            cacheDir = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
        }
        if (string.IsNullOrWhiteSpace(cacheDir))
        {
            return null;
        }
        return Path.Combine(cacheDir, ManifestFileName);
    }

    private sealed class ShutdownDisposable : IDisposable
    {
        private readonly int _epoch;
        public ShutdownDisposable(int epoch) => _epoch = epoch;
        public void Dispose() => Interlocked.CompareExchange(ref _runEpoch, _epoch + 1, _epoch);
    }
}
