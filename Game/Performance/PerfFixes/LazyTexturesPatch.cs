using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using ReLogic.Content;
using ReLogic.Content.Sources;
using Terraria;
using Terraria.ModLoader;
using Terraria.ModLoader.Core;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;
using EmitOpCode = System.Reflection.Emit.OpCode;
using EmitOpCodes = System.Reflection.Emit.OpCodes;

namespace MobileLauncher.Patches.Performance.PerfFixes;

/// <summary>
/// Android-safe port of PerformanceFixes' <c>LazyTextures</c> + <c>ModCode</c>:
/// <list type="bullet">
/// <item>Uses a dedicated 1x1 sentinel <see cref="Texture2D"/> native handle instead of faking <c>IsDisposed = true</c>, so mods checking <c>IsDisposed</c> never skip drawing deferred textures.</item>
/// <item>Resolves deferred textures in <c>GraphicsDevice.Textures</c> BEFORE <c>ApplySamplers</c>'s bind loop and marks <c>modifiedSamplers[0] = true</c>, preventing OpenGL ES 3 <c>GL_TEXTURE0</c> clobbering during <c>OPENGL_CreateTexture2D</c>.</item>
/// <item>Uploads full images in one <c>SetData</c> call when <c>TML_TEXTURE_MEMORY_SAVING=1</c>, preserving FNA3D ASTC 6x6 compression on large textures.</item>
/// <item>Tracks and disposes every <see cref="Hook"/> and <see cref="ILHook"/> cleanly on <see cref="ModLoader.Unload"/>.</item>
/// </list>
/// </summary>
internal static class LazyTexturesPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const int StripBytes = 1048576;
    private const int TouchRingMask = 511;
    private const int EvictSweepIntervalTicks = 120;
    private const int MaxEvictChecksPerSweep = 24;
    private const int MaxEvictionsPerSweep = 8;
    private const int MinEvictablePixels = 4096; // >= 64x64 (skip tiny hot UI icons)

    private sealed class Entry
    {
        public required Asset<Texture2D> Asset;
        public required Texture2D StandIn;
        public required AssetRepository Repository;
        public int Width;
        public int Height;
        public int EstimatedBytes;
        public int LastUsedFrame;
        public IntPtr LoadedHandle;
        public Texture2D? LoadedTexture;
        public bool Evictable;
        public bool IsLoadedInVram;
        public bool Failed;
    }

    private struct TouchSlot
    {
        public IntPtr Handle;
        public Entry? Entry;
    }

    private delegate void PointerOrig(Texture2D self, int level, Rectangle? rect, IntPtr data, int length);
    private delegate void PointerHook(PointerOrig orig, Texture2D self, int level, Rectangle? rect, IntPtr data, int length);
    private delegate void SaveOrig(Texture2D self, Stream stream, int width, int height);
    private delegate void SaveHook(SaveOrig orig, Texture2D self, Stream stream, int width, int height);
    private delegate void TextureDisposeBoolOrig(Texture self, bool disposing);
    private delegate void TextureDisposeBoolHook(TextureDisposeBoolOrig orig, Texture self, bool disposing);

    private static readonly (Type Type, string Method)[] Registrations =
    {
        (typeof(ModProjectile), "AutoStaticDefaults"),
        (typeof(ModNPC), "AutoStaticDefaults"),
        (typeof(ModItem), "AutoStaticDefaults"),
        (typeof(ModTile), "SetupContent"),
        (typeof(ModWall), "SetupContent"),
        (typeof(ModBuff), "SetupContent"),
        (typeof(BackgroundTextureLoader), "ResizeArrays"),
        (typeof(GoreLoader), "ResizeAndFillArrays"),
        (typeof(EquipLoader), "ResizeAndFillArrays"),
    };

    private static readonly Dictionary<Texture, Entry> StandIns = new(ReferenceEqualityComparer.Instance);
    private static readonly ConditionalWeakTable<Texture, Entry> EvictedAliases = new();
    private static readonly Dictionary<IntPtr, Entry> LoadedByHandle = new();
    private static readonly List<Entry> LoadedEntries = new();
    private static readonly TouchSlot[] TouchRing = new TouchSlot[TouchRingMask + 1];
    private static readonly Dictionary<AssetRepository, Mod> RepositoryOwner = new(ReferenceEqualityComparer.Instance);
    private static readonly object Gate = new();

    private static readonly FieldInfo? HandleField = typeof(Texture).GetField("texture", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? WidthField = typeof(Texture2D).GetField("<Width>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? HeightField = typeof(Texture2D).GetField("<Height>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? FormatField = typeof(Texture).GetField("<Format>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? LevelsField = typeof(Texture).GetField("<LevelCount>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DeviceField = typeof(GraphicsResource).GetField("graphicsDevice", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DisposedField = typeof(GraphicsResource).GetField("<IsDisposed>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? TextureDisposeMethod = typeof(Texture).GetMethod("Dispose", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(bool) }, null);
    private static readonly FieldInfo? ModifiedSamplersField = typeof(GraphicsDevice).GetField("modifiedSamplers", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? SubmitMethod = typeof(Asset<Texture2D>).GetMethod("SubmitLoadedContent", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? SetStateMethod = typeof(Asset<Texture2D>).GetMethod("set_State", AnyFlags);
    private static readonly MethodInfo? SetWaitMethod = typeof(Asset<Texture2D>).GetMethod("set_Wait", AnyFlags);
    private static readonly PropertyInfo? SourcesProperty = typeof(AssetRepository).GetProperty("_sources", BindingFlags.Instance | BindingFlags.NonPublic);

    private static Texture2D? _sentinelTexture;
    private static IntPtr _sentinelHandle;
    private static GraphicsDevice? _device;
    private static byte[]? _strip;
    private static bool _astcEnabled;
    private static bool _lruEvictionEnabled;
    private static long _vramBudgetBytes;
    private static int _evictIdleTicks;
    private static long _loadedEstimatedBytes;
    private static volatile int _loadedCount;
    private static int _frameCounter;
    private static int _evictCursor;
    private static int _totalEvictions;
    private static bool _evictingInternal;

    internal static bool Active { get; private set; }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "texture")]
    private static extern ref IntPtr TextureHandleRef(Texture texture);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "modifiedSamplers")]
    private static extern ref bool[] ModifiedSamplersRef(GraphicsDevice gd);

    internal static void PrefetchModCode(PerfConfig config)
    {
        if (Main.dedServ || !config.LazyTextures || !HasRequiredReflection())
        {
            return;
        }

        try
        {
            Mod[]? mods = ModLoader.Mods;
            if (mods is not null && mods.Length > 0)
            {
                ModCodeScanner.Prefetch(mods);
            }
        }
        catch
        {
        }
    }

    internal static IReadOnlyList<IDisposable> InstallPreLoad(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var created = new List<IDisposable>();
        if (Main.dedServ || !config.LazyTextures || !HasRequiredReflection())
        {
            return created;
        }

        GraphicsDevice? device = Main.instance?.GraphicsDevice;
        if (device is null)
        {
            return created;
        }

        _device = device;
        _astcEnabled = string.Equals(Environment.GetEnvironmentVariable("TML_TEXTURE_MEMORY_SAVING"), "1", StringComparison.Ordinal);
        long totalRam = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        bool lowRam = config.LowEndCullMargins || (totalRam > 0 && totalRam <= 4500L * 1024L * 1024L);
        // Only enable aggressive VRAM LRU eviction on low-RAM devices (or explicit opt-in);
        // high-RAM devices with ASTC suffer mid-draw reload/re-upload stalls and GC churn when evicting live boss textures.
        string? lruEnv = Environment.GetEnvironmentVariable("TML_LAZY_VRAM_LRU");
        _lruEvictionEnabled = string.Equals(lruEnv, "1", StringComparison.Ordinal) ||
            (lowRam && !string.Equals(lruEnv, "0", StringComparison.Ordinal));
        _vramBudgetBytes = lowRam ? 96L * 1024L * 1024L : 192L * 1024L * 1024L;
        _evictIdleTicks = lowRam ? 1800 : 3600;
        _frameCounter = 0;
        _evictCursor = 0;
        _totalEvictions = 0;

        try
        {
            if (_sentinelTexture is null || _sentinelTexture.IsDisposed || !ReferenceEquals(_sentinelTexture.GraphicsDevice, device))
            {
                Texture2D? fallback = Asset<Texture2D>.DefaultValue;
                if (Program.IsMainThread)
                {
                    _sentinelTexture = new Texture2D(device, 1, 1);
                    _sentinelTexture.SetData(new[] { Color.Transparent });
                    _sentinelHandle = TextureHandleRef(_sentinelTexture);
                }
                else if (fallback is not null)
                {
                    _sentinelHandle = TextureHandleRef(fallback);
                }
                else
                {
                    return created;
                }
            }

            if (_sentinelHandle == IntPtr.Zero)
            {
                return created;
            }

            MethodInfo? applySamplers = typeof(GraphicsDevice).GetMethod("ApplySamplers", BindingFlags.Instance | BindingFlags.NonPublic);
            if (applySamplers is null)
            {
                return created;
            }

            int bindSites = 0;
            GuardedHookResult samplerRes = IlConflictGuard.TryInstallILHook(
                "PerfFixes.LazyTextures.ApplySamplers",
                applySamplers,
                il =>
                {
                    var c = new ILCursor(il);
                    // Resolve bound pixel-shader sampler stand-ins BEFORE ApplySamplers binds GL textures
                    // so OPENGL_CreateTexture2D cannot clobber GL_TEXTURE0 mid-loop.
                    c.Emit(CecilOpCodes.Ldarg_0);
                    c.Emit(CecilOpCodes.Call, il.Import(typeof(LazyTexturesPatch).GetMethod(nameof(PreResolveSamplers), AnyFlags)!));

                    MethodInfo bindMethod = typeof(LazyTexturesPatch).GetMethod(nameof(Bind), AnyFlags)!;
                    while (c.TryGotoNext(MoveType.Before, i => i.MatchLdfld<Texture>("texture")))
                    {
                        c.Emit(CecilOpCodes.Call, il.Import(bindMethod));
                        c.Index++;
                        bindSites++;
                    }
                    return bindSites >= 2;
                },
                config: new DetourConfig("app.com.tmlpocket.perf.lazytex.samplers", priority: 920));

            if (samplerRes.Hook is null)
            {
                return created;
            }
            created.Add(samplerRes.Hook);

            MethodInfo deferMethod = typeof(LazyTexturesPatch).GetMethod(nameof(Defer), AnyFlags)!;
            int regSites = 0;
            foreach ((Type type, string methodName) in Registrations)
            {
                MethodInfo? target = type.GetMethod(methodName, AnyFlags);
                if (target is null)
                {
                    continue;
                }

                GuardedHookResult regRes = IlConflictGuard.TryInstallILHook(
                    $"PerfFixes.LazyTextures.{type.Name}.{methodName}",
                    target,
                    il =>
                    {
                        var c = new ILCursor(il);
                        int localSites = 0;
                        while (c.TryGotoNext(MoveType.Before, IsModContentTextureRequest))
                        {
                            c.Next!.Operand = il.Import(deferMethod);
                            localSites++;
                        }
                        regSites += localSites;
                        return localSites > 0;
                    },
                    config: new DetourConfig("app.com.tmlpocket.perf.lazytex.reg", priority: 920));

                if (regRes.Hook is not null)
                {
                    created.Add(regRes.Hook);
                }
            }

            if (regSites == 0)
            {
                DisposeAll(created);
                return created;
            }

            HookPixelAccessBase(created);
            Active = true;
            created.Insert(0, new AssetMemoryPatch.CallbackDisposable(Reset));
            Console.WriteLine($"[MobilePerfLazyTex] Pre-load hooks active ({regSites} registration sites, astcFullUpload={_astcEnabled}).");
            return created;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfLazyTex] Pre-load install failed: {ex.Message}");
            DisposeAll(created);
            Reset();
            return created;
        }
    }

    internal static void HookLoadedModPixelAccess(List<IDisposable> targetHooks)
    {
        if (!Active || Main.dedServ)
        {
            return;
        }

        try
        {
            Mod[] mods = ModLoader.Mods;
            ModCodeScanner.Prefetch(mods);
            int pixelHooks = 0;
            int reqHooks = 0;

            foreach (Mod mod in mods)
            {
                if (mod.Code is null)
                {
                    continue;
                }

                if (mod.Assets is not null)
                {
                    lock (Gate)
                    {
                        RepositoryOwner[mod.Assets] = mod;
                    }
                }

                foreach (MethodBase target in ModCodeScanner.Find(mod, _ => true, IsPixelCall))
                {
                    if (!ShouldJitMethod(mod.PreJITFilter, target))
                    {
                        continue;
                    }

                    try
                    {
                        targetHooks.Add(new ILHook(target, RewritePixelCalls));
                        pixelHooks++;
                    }
                    catch
                    {
                    }
                }

                foreach (MethodBase target in ModCodeScanner.Find(mod, IsLoadTimeName, IsTextureRequestName))
                {
                    if (!ShouldJitMethod(mod.PreJITFilter, target))
                    {
                        continue;
                    }

                    try
                    {
                        targetHooks.Add(new ILHook(target, RewriteOwnRequests));
                        reqHooks++;
                    }
                    catch
                    {
                    }
                }
            }

            ModCodeScanner.Clear();
            if (pixelHooks > 0 || reqHooks > 0)
            {
                Console.WriteLine($"[MobilePerfLazyTex] Hooked {pixelHooks} pixel-access and {reqHooks} mod-request method(s).");
            }
        }
        catch (Exception ex)
        {
            ModCodeScanner.Clear();
            Console.WriteLine($"[MobilePerfLazyTex] Mod pixel-access scan skipped: {ex.Message}");
        }
    }

    private static void HookPixelAccessBase(List<IDisposable> created)
    {
        MethodInfo? pointer = typeof(Texture2D).GetMethod("SetDataPointerEXT", BindingFlags.Instance | BindingFlags.Public);
        if (pointer is not null)
        {
            created.Add(new Hook(pointer, (PointerHook)((orig, self, level, rect, data, length) =>
                orig(RealForMutation(self), level, rect, data, length))));
        }

        foreach (string name in new[] { "SaveAsPng", "SaveAsJpeg" })
        {
            MethodInfo? save = typeof(Texture2D).GetMethod(
                name,
                BindingFlags.Instance | BindingFlags.Public,
                null,
                new[] { typeof(Stream), typeof(int), typeof(int) },
                null);
            if (save is not null)
            {
                created.Add(new Hook(save, (SaveHook)((orig, self, stream, width, height) =>
                    orig(Real(self), stream, width, height))));
            }
        }

        // Hook Texture.Dispose(bool) (NOT GraphicsResource.Dispose(bool)!): Texture overrides
        // Dispose(bool) and calls FNA3D_AddDisposeTexture(GLDevice, this.texture) BEFORE base.Dispose.
        // Asset<Texture2D>.SubmitLoadedContent calls oldValue.Dispose() when replacing a StandIn with
        // the real texture; intercepting here prevents double-freeing the shared sentinel native handle.
        created.Add(new Hook(
            TextureDisposeMethod!,
            (TextureDisposeBoolHook)OnTextureDispose,
            new DetourConfig("app.com.tmlpocket.perf.lazytex.dispose", priority: 925)));
    }

    private static void OnTextureDispose(TextureDisposeBoolOrig orig, Texture self, bool disposing)
    {
        if (self is not null)
        {
            IntPtr handle = TextureHandleRef(self);
            if (_sentinelHandle != IntPtr.Zero &&
                !ReferenceEquals(self, _sentinelTexture) &&
                handle == _sentinelHandle)
            {
                bool isStandIn;
                lock (Gate)
                {
                    isStandIn = StandIns.ContainsKey(self);
                }

                if (isStandIn || EvictedAliases.TryGetValue(self, out _))
                {
                    return;
                }
            }
            else if (!_evictingInternal && handle != IntPtr.Zero && _loadedCount > 0)
            {
                UntrackDisposedHandle(handle, self);
            }
        }

        orig(self!, disposing);
    }

    private static bool ShouldJitMethod(PreJITFilter? filter, MethodBase method)
    {
        if (filter is null)
        {
            return true;
        }

        try
        {
            Type? t = method.DeclaringType;
            while (t is not null)
            {
                if (!filter.ShouldJIT(t))
                {
                    return false;
                }
                t = t.DeclaringType;
            }

            return filter.ShouldJIT(method);
        }
        catch
        {
            return false;
        }
    }

    public static void PreResolveSamplers(GraphicsDevice gd)
    {
        if (!Active || gd is null)
        {
            return;
        }

        bool resolvedAny = false;
        TextureCollection textures = gd.Textures;
        bool[]? modified = ModifiedSamplersField is not null ? ModifiedSamplersRef(gd) : null;
        int limit = modified is not null ? modified.Length : 16;

        for (int i = 0; i < limit; i++)
        {
            if (modified is not null && !modified[i])
            {
                continue;
            }

            Texture? tex = textures[i];
            if (tex is null)
            {
                continue;
            }

            IntPtr handle = TextureHandleRef(tex);
            if (handle != _sentinelHandle)
            {
                if (_lruEvictionEnabled && _loadedCount > 0 && handle != IntPtr.Zero)
                {
                    TouchLoadedHandle(handle);
                }
                continue;
            }

            Texture resolved = Bind(tex);
            if (!ReferenceEquals(resolved, tex))
            {
                textures[i] = resolved;
                resolvedAny = true;
            }
        }

        if (resolvedAny && modified is not null && modified.Length > 0)
        {
            // OPENGL_CreateTexture2D binds newly created textures to GL_TEXTURE0; ensure slot 0 is re-bound.
            modified[0] = true;
        }
    }

    public static Texture Bind(Texture texture)
    {
        if (texture is null || _sentinelHandle == IntPtr.Zero || TextureHandleRef(texture) != _sentinelHandle)
        {
            return texture!;
        }

        Entry? entry;
        lock (Gate)
        {
            StandIns.TryGetValue(texture, out entry);
        }

        if (entry is null && !EvictedAliases.TryGetValue(texture, out entry))
        {
            return texture;
        }

        if (entry.Failed)
        {
            return texture;
        }

        Texture2D? current = entry.Asset.Value;
        if (current is not null && !ReferenceEquals(current, entry.StandIn) && !current.IsDisposed)
        {
            entry.LastUsedFrame = _frameCounter;
            return current;
        }

        return Resolve(entry) ?? texture;
    }

    public static Asset<Texture2D> Defer(string name, AssetRequestMode mode)
    {
        if (!Active || mode == AssetRequestMode.DoNotLoad)
        {
            return ModContent.Request<Texture2D>(name, mode);
        }

        try
        {
            return TryDefer(name) ?? ModContent.Request<Texture2D>(name, mode);
        }
        catch
        {
            return ModContent.Request<Texture2D>(name, mode);
        }
    }

    public static Asset<Texture2D> OwnRequest(string name, AssetRequestMode mode)
    {
        if (mode != AssetRequestMode.AsyncLoad || !Active)
        {
            return ModContent.Request<Texture2D>(name, mode);
        }
        return Defer(name, mode);
    }

    public static Asset<Texture2D> OwnRepositoryRequest(AssetRepository repository, string name, AssetRequestMode mode)
    {
        if (mode == AssetRequestMode.AsyncLoad && Active)
        {
            Mod? mod;
            lock (Gate)
            {
                if (!RepositoryOwner.TryGetValue(repository, out mod))
                {
                    Mod[]? mods = ModLoader.Mods;
                    if (mods is not null)
                    {
                        for (int i = 0; i < mods.Length; i++)
                        {
                            Mod? candidate = mods[i];
                            if (candidate?.Assets is not null)
                            {
                                RepositoryOwner[candidate.Assets] = candidate;
                            }
                        }
                        RepositoryOwner.TryGetValue(repository, out mod);
                    }
                }
            }

            if (mod is not null)
            {
                try
                {
                    Asset<Texture2D>? asset = TryDefer(mod, name);
                    if (asset is not null)
                    {
                        return asset;
                    }
                }
                catch
                {
                }
            }
        }

        return repository.Request<Texture2D>(name, mode);
    }

    internal static Texture2D Real(Texture2D texture)
    {
        if (texture is null)
        {
            return texture!;
        }

        return Bind(texture) as Texture2D ?? texture;
    }

    internal static Texture2D RealForMutation(Texture2D texture)
    {
        if (texture is null)
        {
            return texture!;
        }

        Texture2D resolved = Bind(texture) as Texture2D ?? texture;
        IntPtr handle = TextureHandleRef(resolved);
        if (handle != IntPtr.Zero && _loadedCount > 0)
        {
            lock (Gate)
            {
                if (LoadedByHandle.TryGetValue(handle, out Entry? entry))
                {
                    entry.Evictable = false;
                }
            }
        }
        return resolved;
    }

    public static void GetData1<T>(Texture2D t, T[] data) where T : struct => Real(t).GetData(data);
    public static void GetData3<T>(Texture2D t, T[] data, int start, int count) where T : struct => Real(t).GetData(data, start, count);
    public static void GetData5<T>(Texture2D t, int level, Rectangle? rect, T[] data, int start, int count) where T : struct => Real(t).GetData(level, rect, data, start, count);
    public static void SetData1<T>(Texture2D t, T[] data) where T : struct => RealForMutation(t).SetData(data);
    public static void SetData3<T>(Texture2D t, T[] data, int start, int count) where T : struct => RealForMutation(t).SetData(data, start, count);
    public static void SetData5<T>(Texture2D t, int level, Rectangle? rect, T[] data, int start, int count) where T : struct => RealForMutation(t).SetData(level, rect, data, start, count);

    private static Asset<Texture2D>? TryDefer(string name)
    {
        ModContent.SplitName(name, out string modName, out string subName);
        if (modName == "Terraria" || !ModLoader.TryGetMod(modName, out Mod mod) || mod.Assets is null)
        {
            return null;
        }
        return TryDefer(mod, subName);
    }

    private static Asset<Texture2D>? TryDefer(Mod mod, string subName)
    {
        Asset<Texture2D> asset = mod.Assets.Request<Texture2D>(subName, AssetRequestMode.DoNotLoad);
        if (asset.State != AssetState.NotLoaded)
        {
            return asset;
        }

        if (!TryReadSize(mod.RootContentSource, asset.Name, out int width, out int height))
        {
            return null;
        }

        Texture2D standIn = MakeStandIn(width, height, asset.Name);
        var entry = new Entry
        {
            Asset = asset,
            StandIn = standIn,
            Repository = mod.Assets,
            Width = width,
            Height = height,
            EstimatedBytes = EstimateVramBytes(width, height),
            Evictable = (long)width * height >= MinEvictablePixels,
        };

        SubmitMethod!.Invoke(asset, new object[] { standIn, mod.RootContentSource });
        SetWaitMethod!.Invoke(asset, new object[] { (Action)(() => Resolve(entry)) });

        lock (Gate)
        {
            StandIns[standIn] = entry;
        }

        return asset;
    }

    private static bool TryReadSize(IContentSource? source, string assetName, out int width, out int height)
    {
        width = 0;
        height = 0;
        try
        {
            string? extension = source?.GetExtension(assetName);
            if (extension is null)
            {
                return false;
            }

            using Stream stream = source!.OpenStream(assetName + extension);
            Span<byte> header = stackalloc byte[24];
            if (stream.ReadAtLeast(header, 24, throwOnEndOfStream: false) < 24)
            {
                return false;
            }

            if (extension == ".rawimg")
            {
                if (BitConverter.ToInt32(header[..4]) != 1)
                {
                    return false;
                }
                width = BitConverter.ToInt32(header[4..8]);
                height = BitConverter.ToInt32(header[8..12]);
            }
            else if (extension == ".png")
            {
                width = (header[16] << 24) | (header[17] << 16) | (header[18] << 8) | header[19];
                height = (header[20] << 24) | (header[21] << 16) | (header[22] << 8) | header[23];
            }
            else
            {
                return false;
            }

            return width > 0 && height > 0 && width <= 16384 && height <= 16384;
        }
        catch
        {
            return false;
        }
    }

    private static Texture2D MakeStandIn(int width, int height, string name)
    {
        var t = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        GC.SuppressFinalize(t);
        WidthField!.SetValue(t, width);
        HeightField!.SetValue(t, height);
        FormatField!.SetValue(t, SurfaceFormat.Color);
        LevelsField!.SetValue(t, 1);
        DeviceField!.SetValue(t, _device);
        HandleField!.SetValue(t, _sentinelHandle);
        t.Name = name;
        return t;
    }

    private static Texture2D? Resolve(Entry entry)
    {
        lock (entry)
        {
            Texture2D? current = entry.Asset.Value;
            if (current is not null && !ReferenceEquals(current, entry.StandIn) && !current.IsDisposed)
            {
                return current;
            }

            if (entry.Failed)
            {
                return null;
            }

            return Load(entry);
        }
    }

    private static Texture2D? Load(Entry entry)
    {
        try
        {
            if (FastLoad(entry) is null)
            {
                SetStateMethod!.Invoke(entry.Asset, new object[] { AssetState.NotLoaded });
                entry.Repository.Request<Texture2D>(entry.Asset.Name, AssetRequestMode.ImmediateLoad);
            }

            Texture2D? real = entry.Asset.Value;
            if (entry.Asset.IsLoaded && real is not null && !ReferenceEquals(real, entry.StandIn) && !real.IsDisposed)
            {
                MarkLoaded(entry, real);
                return real;
            }
        }
        catch
        {
        }

        try
        {
            SubmitMethod!.Invoke(entry.Asset, new object[] { entry.StandIn, entry.Asset.Source });
        }
        catch
        {
        }

        entry.Failed = true;
        return null;
    }

    private static Texture2D? FastLoad(Entry entry)
    {
        if (!Program.IsMainThread || _device is null || SourcesProperty?.GetValue(entry.Repository) is not IContentSource[] sources)
        {
            return null;
        }

        string name = entry.Asset.Name;
        try
        {
            foreach (IContentSource source in sources)
            {
                if (source.Rejections.IsRejected(name))
                {
                    continue;
                }

                string? extension = source.GetExtension(name);
                if (extension is null)
                {
                    continue;
                }

                if (extension != ".rawimg")
                {
                    return null;
                }

                Texture2D texture;
                using (Stream stream = source.OpenStream(name + extension))
                {
                    _strip ??= new byte[StripBytes];
                    ReadFully(stream, _strip, 12);
                    int width = BitConverter.ToInt32(_strip, 4);
                    int height = BitConverter.ToInt32(_strip, 8);
                    if (BitConverter.ToInt32(_strip, 0) != 1 || width <= 0 || height <= 0 || width > 262144)
                    {
                        return null;
                    }

                    long totalBytes = (long)width * height * 4;
                    if (totalBytes <= 0 || totalBytes > 64L * 1024L * 1024L)
                    {
                        return null;
                    }

                    texture = new Texture2D(_device, width, height);
                    try
                    {
                        // Upload full image in a single SetData when ASTC memory saving is enabled
                        // so fna3d-astc.patch sees fullImage == true and compresses it 6:1.
                        if (_astcEnabled || totalBytes <= StripBytes)
                        {
                            byte[] buf = totalBytes <= StripBytes ? _strip : new byte[totalBytes];
                            ReadFully(stream, buf, (int)totalBytes);
                            texture.SetData(0, null, buf, 0, (int)totalBytes);
                        }
                        else
                        {
                            int rowBytes = width * 4;
                            int rowsPerStrip = Math.Max(1, StripBytes / rowBytes);
                            for (int y = 0; y < height; y += rowsPerStrip)
                            {
                                int rows = Math.Min(rowsPerStrip, height - y);
                                int bytes = rows * rowBytes;
                                ReadFully(stream, _strip, bytes);
                                texture.SetData(0, new Rectangle(0, y, width, rows), _strip, 0, bytes);
                            }
                        }
                    }
                    catch
                    {
                        texture.Dispose();
                        throw;
                    }
                }

                if (source.ContentValidator is not null && !source.ContentValidator.AssetIsValid(texture, name, out _))
                {
                    texture.Dispose();
                    return null;
                }

                SubmitMethod!.Invoke(entry.Asset, new object[] { texture, source });
                return texture;
            }
        }
        catch
        {
        }

        return null;
    }

    private static void ReadFully(Stream stream, byte[] buffer, int count)
    {
        int read = 0;
        while (read < count)
        {
            int got = stream.Read(buffer, read, count - read);
            if (got <= 0)
            {
                throw new EndOfStreamException($"Raw image ended {count - read} bytes early.");
            }
            read += got;
        }
    }

    private static bool HasRequiredReflection() =>
        HandleField is not null && WidthField is not null && HeightField is not null &&
        FormatField is not null && LevelsField is not null && DeviceField is not null &&
        TextureDisposeMethod is not null &&
        SubmitMethod is not null && SetStateMethod is not null && SetWaitMethod is not null;

    private static bool IsModContentTextureRequest(Instruction i) =>
        i.MatchCall(out MethodReference? m) &&
        m.Name == "Request" &&
        m.DeclaringType.FullName == "Terraria.ModLoader.ModContent" &&
        m is GenericInstanceMethod g &&
        g.GenericArguments.Count == 1 &&
        g.GenericArguments[0].FullName == "Microsoft.Xna.Framework.Graphics.Texture2D" &&
        m.Parameters.Count == 2;

    private static bool IsPixelCall(string target) =>
        target == "Microsoft.Xna.Framework.Graphics.Texture2D::GetData" ||
        target == "Microsoft.Xna.Framework.Graphics.Texture2D::SetData";

    private static bool IsTextureRequestName(string target) =>
        target == "Terraria.ModLoader.ModContent::Request" ||
        target == "ReLogic.Content.AssetRepository::Request";

    private static bool IsLoadTimeName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Contains("Unload", StringComparison.Ordinal))
        {
            return false;
        }

        return name is ".ctor" or ".cctor" or "SetupContent" or "ResizeArrays" or "SetStaticDefaults" or "PostSetupContent" or "OnModLoad" ||
               name.Contains("Load", StringComparison.Ordinal) ||
               name.Contains("Init", StringComparison.Ordinal) ||
               name.Contains("Register", StringComparison.Ordinal) ||
               name.Contains("Setup", StringComparison.Ordinal) ||
               name.Contains("Prepare", StringComparison.Ordinal);
    }

    private static void RewritePixelCalls(ILContext il)
    {
        var c = new ILCursor(il);
        while (c.TryGotoNext(i =>
            (i.OpCode == CecilOpCodes.Call || i.OpCode == CecilOpCodes.Callvirt) &&
            i.Operand is GenericInstanceMethod gim &&
            (gim.Name == "GetData" || gim.Name == "SetData") &&
            gim.DeclaringType.FullName == "Microsoft.Xna.Framework.Graphics.Texture2D"))
        {
            var original = (GenericInstanceMethod)c.Next!.Operand;
            MethodInfo? helper = typeof(LazyTexturesPatch).GetMethod(original.Name + original.Parameters.Count, AnyFlags);
            if (helper is null)
            {
                c.Index++;
                continue;
            }

            var call = new GenericInstanceMethod(il.Import(helper));
            call.GenericArguments.Add(original.GenericArguments[0]);
            c.Next.OpCode = CecilOpCodes.Call;
            c.Next.Operand = call;
            c.Index++;
        }
    }

    private static void RewriteOwnRequests(ILContext il)
    {
        var c = new ILCursor(il);
        while (c.TryGotoNext(i =>
            (i.OpCode == CecilOpCodes.Call || i.OpCode == CecilOpCodes.Callvirt) &&
            i.Operand is GenericInstanceMethod gim &&
            gim.Name == "Request" &&
            gim.Parameters.Count == 2 &&
            gim.GenericArguments.Count == 1 &&
            gim.GenericArguments[0].FullName == "Microsoft.Xna.Framework.Graphics.Texture2D" &&
            (gim.DeclaringType.FullName == "Terraria.ModLoader.ModContent" ||
             gim.DeclaringType.FullName == "ReLogic.Content.AssetRepository")))
        {
            var gim = (GenericInstanceMethod)c.Next!.Operand;
            string helperName = gim.DeclaringType.FullName == "Terraria.ModLoader.ModContent"
                ? nameof(OwnRequest)
                : nameof(OwnRepositoryRequest);
            c.Next.OpCode = CecilOpCodes.Call;
            c.Next.Operand = il.Import(typeof(LazyTexturesPatch).GetMethod(helperName, AnyFlags)!);
            c.Index++;
        }
    }

    private static void DisposeAll(List<IDisposable> list)
    {
        for (int i = list.Count - 1; i >= 0; i--)
        {
            list[i].Dispose();
        }
        list.Clear();
    }

    internal static void OnPostUpdateEverything()
    {
        if (!Active || !_lruEvictionEnabled)
        {
            return;
        }

        int frame = ++_frameCounter;
        if ((frame % EvictSweepIntervalTicks) != 0 || _loadedCount == 0 || Main.gameMenu)
        {
            return;
        }

        if (Volatile.Read(ref _loadedEstimatedBytes) <= _vramBudgetBytes)
        {
            return;
        }

        SweepColdTextures(_evictIdleTicks, MaxEvictChecksPerSweep, MaxEvictionsPerSweep);
    }

    internal static void OnWorldUnload()
    {
        if (!Active || !_lruEvictionEnabled || _loadedCount == 0)
        {
            return;
        }

        if (Program.IsMainThread)
        {
            int evicted = SweepColdTextures(idleThresholdTicks: 180, maxChecks: LoadedEntries.Count, maxEvictions: 256);
            if (evicted > 0)
            {
                Console.WriteLine($"[MobilePerfLazyTex] World unload LRU evicted {evicted} cold texture(s) (live={_loadedEstimatedBytes / (1024L * 1024L)} MiB).");
            }
        }
    }

    internal static void OnMemoryTrim(bool critical)
    {
        if (!Active || !_lruEvictionEnabled || _loadedCount == 0 || !Program.IsMainThread)
        {
            return;
        }

        int idleThreshold = critical ? 300 : 900;
        int maxEvictions = critical ? 96 : 32;
        int evicted = SweepColdTextures(idleThreshold, maxChecks: Math.Min(LoadedEntries.Count, 256), maxEvictions: maxEvictions);
        if (evicted > 0)
        {
            Console.WriteLine($"[MobilePerfLazyTex] Memory trim LRU evicted {evicted} cold texture(s) (live={_loadedEstimatedBytes / (1024L * 1024L)} MiB).");
        }
    }

    private static int EstimateVramBytes(int width, int height)
    {
        long pixels = (long)width * height;
        if (pixels <= 0)
        {
            return 1024;
        }

        long bytes;
        if (!_astcEnabled)
        {
            bytes = pixels * 4L;
        }
        else
        {
            int maxDim = Math.Max(width, height);
            if (pixels <= 16384L || maxDim <= 128)
            {
                bytes = pixels; // ASTC 4x4: 8 bpp = 1 B/px
            }
            else if (pixels >= 524288L && maxDim >= 1024)
            {
                bytes = (pixels + 3L) / 4L; // ASTC 8x8: 2 bpp = 0.25 B/px
            }
            else
            {
                bytes = (pixels * 4L + 8L) / 9L; // ASTC 6x6: 3.56 bpp
            }
        }

        return (int)Math.Clamp(bytes, 1024L, int.MaxValue);
    }

    private static void MarkLoaded(Entry entry, Texture2D real)
    {
        IntPtr handle = TextureHandleRef(real);
        if (handle == IntPtr.Zero || handle == _sentinelHandle)
        {
            return;
        }

        entry.LastUsedFrame = _frameCounter;
        if (entry.IsLoadedInVram && entry.LoadedHandle == handle)
        {
            return;
        }

        lock (Gate)
        {
            if (entry.IsLoadedInVram)
            {
                if (entry.LoadedHandle != IntPtr.Zero)
                {
                    LoadedByHandle.Remove(entry.LoadedHandle);
                }
            }
            else
            {
                LoadedEntries.Add(entry);
                _loadedEstimatedBytes += entry.EstimatedBytes;
            }

            entry.IsLoadedInVram = true;
            entry.LoadedHandle = handle;
            entry.LoadedTexture = real;
            LoadedByHandle[handle] = entry;
            _loadedCount = LoadedEntries.Count;
        }

        int ringSlot = HashHandle(handle);
        TouchRing[ringSlot].Handle = handle;
        TouchRing[ringSlot].Entry = entry;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int HashHandle(IntPtr handle)
    {
        ulong h = (ulong)handle.ToInt64();
        return (int)(((h >> 4) ^ (h >> 11)) & TouchRingMask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TouchLoadedHandle(IntPtr handle)
    {
        int slot = HashHandle(handle);
        ref TouchSlot cached = ref TouchRing[slot];
        if (cached.Handle == handle)
        {
            if (cached.Entry is Entry hit)
            {
                hit.LastUsedFrame = _frameCounter;
            }
            return;
        }

        Entry? found;
        lock (Gate)
        {
            LoadedByHandle.TryGetValue(handle, out found);
        }

        if (found is not null)
        {
            found.LastUsedFrame = _frameCounter;
        }
        // Cache negative hits (vanilla textures, RTs, fonts) too so they do not lock Gate on every draw.
        cached.Handle = handle;
        cached.Entry = found;
    }

    private static void UntrackDisposedHandle(IntPtr handle, Texture self)
    {
        lock (Gate)
        {
            if (!LoadedByHandle.TryGetValue(handle, out Entry? entry) || !ReferenceEquals(entry.LoadedTexture, self))
            {
                return;
            }

            LoadedByHandle.Remove(handle);
            LoadedEntries.Remove(entry);
            _loadedEstimatedBytes = Math.Max(0, _loadedEstimatedBytes - entry.EstimatedBytes);
            entry.IsLoadedInVram = false;
            entry.LoadedHandle = IntPtr.Zero;
            entry.LoadedTexture = null;
            _loadedCount = LoadedEntries.Count;
        }

        int slot = HashHandle(handle);
        if (TouchRing[slot].Handle == handle)
        {
            TouchRing[slot].Handle = IntPtr.Zero;
            TouchRing[slot].Entry = null;
        }
    }

    private static int SweepColdTextures(int idleThresholdTicks, int maxChecks, int maxEvictions)
    {
        GraphicsDevice? gd = _device;
        if (gd is null || !Program.IsMainThread || _sentinelHandle == IntPtr.Zero || maxChecks <= 0 || maxEvictions <= 0)
        {
            return 0;
        }

        Span<IntPtr> boundHandles = stackalloc IntPtr[20];
        int boundCount = CollectBoundHandles(gd, boundHandles);

        int evicted = 0;
        int now = _frameCounter;
        for (int check = 0; check < maxChecks && evicted < maxEvictions; check++)
        {
            Entry? candidate = null;
            lock (Gate)
            {
                int count = LoadedEntries.Count;
                if (count == 0)
                {
                    break;
                }

                if (_evictCursor >= count)
                {
                    _evictCursor = 0;
                }

                candidate = LoadedEntries[_evictCursor++];
            }

            if (candidate is null || !candidate.Evictable || !candidate.IsLoadedInVram)
            {
                continue;
            }

            if (now - candidate.LastUsedFrame < idleThresholdTicks)
            {
                continue;
            }

            IntPtr handle = candidate.LoadedHandle;
            if (handle == IntPtr.Zero || IsHandleBound(handle, boundHandles.Slice(0, boundCount)))
            {
                continue;
            }

            if (TryEvictEntry(candidate))
            {
                evicted++;
            }
        }

        _totalEvictions += evicted;
        return evicted;
    }

    private static int CollectBoundHandles(GraphicsDevice gd, Span<IntPtr> dest)
    {
        int n = 0;
        try
        {
            TextureCollection ps = gd.Textures;
            for (int i = 0; i < 16 && n < dest.Length; i++)
            {
                Texture? t = ps[i];
                if (t is not null)
                {
                    IntPtr h = TextureHandleRef(t);
                    if (h != IntPtr.Zero && h != _sentinelHandle)
                    {
                        dest[n++] = h;
                    }
                }
            }

            TextureCollection vs = gd.VertexTextures;
            for (int i = 0; i < 4 && n < dest.Length; i++)
            {
                Texture? t = vs[i];
                if (t is not null)
                {
                    IntPtr h = TextureHandleRef(t);
                    if (h != IntPtr.Zero && h != _sentinelHandle)
                    {
                        dest[n++] = h;
                    }
                }
            }
        }
        catch
        {
        }

        return n;
    }

    private static bool IsHandleBound(IntPtr handle, ReadOnlySpan<IntPtr> bound)
    {
        for (int i = 0; i < bound.Length; i++)
        {
            if (bound[i] == handle)
            {
                return true;
            }
        }
        return false;
    }

    private static bool TryEvictEntry(Entry entry)
    {
        lock (entry)
        {
            Texture2D? real = entry.LoadedTexture;
            if (!entry.IsLoadedInVram || !entry.Evictable || real is null || real.IsDisposed ||
                !ReferenceEquals(entry.Asset.Value, real))
            {
                return false;
            }

            IntPtr oldHandle = entry.LoadedHandle;
            lock (Gate)
            {
                if (oldHandle != IntPtr.Zero)
                {
                    LoadedByHandle.Remove(oldHandle);
                }

                LoadedEntries.Remove(entry);
                _loadedEstimatedBytes = Math.Max(0, _loadedEstimatedBytes - entry.EstimatedBytes);
                entry.IsLoadedInVram = false;
                entry.LoadedHandle = IntPtr.Zero;
                entry.LoadedTexture = null;
                _loadedCount = LoadedEntries.Count;
            }

            if (oldHandle != IntPtr.Zero)
            {
                int slot = HashHandle(oldHandle);
                if (TouchRing[slot].Handle == oldHandle)
                {
                    TouchRing[slot].Handle = IntPtr.Zero;
                    TouchRing[slot].Entry = null;
                }
            }

            try
            {
                _evictingInternal = true;
                // SubmitLoadedContent calls real.Dispose() (freeing VRAM & native ASTC original)
                // and swaps entry.Asset.Value back to entry.StandIn preserving Width/Height.
                SubmitMethod!.Invoke(entry.Asset, new object[] { entry.StandIn, entry.Asset.Source });
                SetWaitMethod!.Invoke(entry.Asset, new object[] { (Action)(() => Resolve(entry)) });

                // Protect any mod that cached `real` directly: re-arm it as a weak sentinel alias
                // so drawing or reading it seamlessly reloads from .ta4/.ta6/.ta8 disk cache.
                TextureHandleRef(real) = _sentinelHandle;
                DisposedField?.SetValue(real, false);
                GC.SuppressFinalize(real);
                EvictedAliases.AddOrUpdate(real, entry);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                _evictingInternal = false;
            }
        }
    }

    private static void Reset()
    {
        Active = false;
        lock (Gate)
        {
            foreach (Texture standIn in StandIns.Keys)
            {
                try
                {
                    TextureHandleRef(standIn) = IntPtr.Zero;
                    DisposedField?.SetValue(standIn, true);
                }
                catch
                {
                }
            }
            StandIns.Clear();
            EvictedAliases.Clear();
            LoadedByHandle.Clear();
            LoadedEntries.Clear();
            Array.Clear(TouchRing, 0, TouchRing.Length);
            RepositoryOwner.Clear();
            _loadedEstimatedBytes = 0;
            _loadedCount = 0;
            _evictCursor = 0;
        }
        _device = null;
        _strip = null;
        ModCodeScanner.Clear();
    }

    /// <summary>Lightweight PE/IL metadata scanner for mod assemblies (bounded concurrency to protect mobile RAM).</summary>
    private static class ModCodeScanner
    {
        private sealed class ScannedMethod
        {
            public int Token;
            public string Name = string.Empty;
            public int[] Calls = Array.Empty<int>();
        }

        private sealed class ScannedCode
        {
            public readonly List<ScannedMethod> Methods = new();
            public readonly Dictionary<int, string> Targets = new();
        }

        private static readonly Dictionary<Mod, ScannedCode?> Parsed = new();
        private static readonly EmitOpCode[] OneByte = new EmitOpCode[256];
        private static readonly EmitOpCode[] TwoByte = new EmitOpCode[256];
        private static readonly PropertyInfo? FileProperty = typeof(Mod).GetProperty("File", AnyFlags);
        private static readonly MethodInfo? GetAssembly = typeof(Mod).Assembly
            .GetType("Terraria.ModLoader.Core.AssemblyManager")
            ?.GetMethod("GetModAssembly", BindingFlags.Static | BindingFlags.Public);

        static ModCodeScanner()
        {
            foreach (FieldInfo field in typeof(EmitOpCodes).GetFields(BindingFlags.Static | BindingFlags.Public))
            {
                if (field.GetValue(null) is EmitOpCode op)
                {
                    if (op.Size == 1)
                    {
                        OneByte[(byte)op.Value] = op;
                    }
                    else
                    {
                        TwoByte[(byte)(op.Value & 0xFF)] = op;
                    }
                }
            }
        }

        public static void Clear()
        {
            lock (Parsed)
            {
                Parsed.Clear();
            }
        }

        public static void Prefetch(IEnumerable<Mod> mods)
        {
            var todo = new List<Mod>();
            lock (Parsed)
            {
                foreach (Mod mod in mods)
                {
                    if (mod.Code is not null && !Parsed.ContainsKey(mod))
                    {
                        todo.Add(mod);
                    }
                }
            }

            int scanWorkers = Math.Clamp(Environment.ProcessorCount - 2, 2, 4);
            Parallel.ForEach(todo, new ParallelOptions { MaxDegreeOfParallelism = scanWorkers }, mod => Parse(mod));
        }

        public static List<MethodBase> Find(Mod mod, Func<string, bool> nameFilter, Func<string, bool>? callFilter)
        {
            var found = new List<MethodBase>();
            ScannedCode? code = Parse(mod);
            if (code is null || mod.Code is null)
            {
                return found;
            }

            foreach (ScannedMethod m in code.Methods)
            {
                if (!nameFilter(m.Name))
                {
                    continue;
                }

                if (callFilter is not null)
                {
                    bool matched = false;
                    foreach (int token in m.Calls)
                    {
                        if (code.Targets.TryGetValue(token, out string? target) && callFilter(target))
                        {
                            matched = true;
                            break;
                        }
                    }

                    if (!matched)
                    {
                        continue;
                    }
                }

                try
                {
                    MethodBase? method = mod.Code.ManifestModule.ResolveMethod(m.Token);
                    if (method is not null && !method.ContainsGenericParameters)
                    {
                        found.Add(method);
                    }
                }
                catch
                {
                }
            }

            return found;
        }

        private static ScannedCode? Parse(Mod mod)
        {
            lock (Parsed)
            {
                if (Parsed.TryGetValue(mod, out ScannedCode? existing))
                {
                    return existing;
                }
            }

            ScannedCode? code = null;
            try
            {
                if (mod.Code is not null && FileProperty?.GetValue(mod) is TmodFile file && GetAssembly is not null)
                {
                    byte[]? image;
                    lock (file)
                    {
                        using (file.Open())
                        {
                            image = GetAssembly.Invoke(null, new object[] { file }) as byte[];
                        }
                    }

                    if (image is not null)
                    {
                        code = Read(image);
                    }
                }
            }
            catch
            {
            }

            lock (Parsed)
            {
                if (Parsed.TryGetValue(mod, out ScannedCode? existing))
                {
                    return existing;
                }

                Parsed[mod] = code;
                return code;
            }
        }

        private static ScannedCode Read(byte[] image)
        {
            var code = new ScannedCode();
            using var stream = new MemoryStream(image, writable: false);
            using var pe = new PEReader(stream);
            MetadataReader md = pe.GetMetadataReader();
            var calls = new List<int>();

            foreach (TypeDefinitionHandle th in md.TypeDefinitions)
            {
                if (IsGeneric(md, th))
                {
                    continue;
                }

                foreach (MethodDefinitionHandle mh in md.GetTypeDefinition(th).GetMethods())
                {
                    System.Reflection.Metadata.MethodDefinition def = md.GetMethodDefinition(mh);
                    if (def.RelativeVirtualAddress == 0 || def.GetGenericParameters().Count > 0)
                    {
                        continue;
                    }

                    calls.Clear();
                    byte[]? il = pe.GetMethodBody(def.RelativeVirtualAddress).GetILBytes();
                    if (il is null)
                    {
                        continue;
                    }

                    int pos = 0;
                    while (pos < il.Length)
                    {
                        EmitOpCode op = (il[pos] == 0xFE && pos + 1 < il.Length) ? TwoByte[il[pos + 1]] : OneByte[il[pos]];
                        pos += op.Size == 0 ? 1 : op.Size;
                        if (op.OperandType == System.Reflection.Emit.OperandType.InlineMethod && pos + 4 <= il.Length)
                        {
                            calls.Add(BitConverter.ToInt32(il, pos));
                        }
                        pos += OperandSize(op.OperandType, il, pos);
                    }

                    if (calls.Count == 0)
                    {
                        continue;
                    }

                    code.Methods.Add(new ScannedMethod
                    {
                        Token = MetadataTokens.GetToken(mh),
                        Name = md.GetString(def.Name),
                        Calls = calls.ToArray(),
                    });

                    foreach (int token in calls)
                    {
                        if (!code.Targets.ContainsKey(token))
                        {
                            code.Targets[token] = TargetName(md, token);
                        }
                    }
                }
            }

            return code;
        }

        private static bool IsGeneric(MetadataReader md, TypeDefinitionHandle th)
        {
            TypeDefinitionHandle t = th;
            while (!t.IsNil)
            {
                System.Reflection.Metadata.TypeDefinition td = md.GetTypeDefinition(t);
                if (td.GetGenericParameters().Count > 0)
                {
                    return true;
                }
                t = td.GetDeclaringType();
            }
            return false;
        }

        private static string TargetName(MetadataReader md, int token)
        {
            try
            {
                EntityHandle h = MetadataTokens.EntityHandle(token);
                if (h.Kind == HandleKind.MethodSpecification)
                {
                    h = md.GetMethodSpecification((MethodSpecificationHandle)h).Method;
                }

                switch (h.Kind)
                {
                    case HandleKind.MethodDefinition:
                        System.Reflection.Metadata.MethodDefinition m = md.GetMethodDefinition((MethodDefinitionHandle)h);
                        return TypeName(md, m.GetDeclaringType()) + "::" + md.GetString(m.Name);
                    case HandleKind.MemberReference:
                        System.Reflection.Metadata.MemberReference r = md.GetMemberReference((MemberReferenceHandle)h);
                        string owner = r.Parent.Kind switch
                        {
                            HandleKind.TypeReference => TypeName(md, (TypeReferenceHandle)r.Parent),
                            HandleKind.TypeDefinition => TypeName(md, (TypeDefinitionHandle)r.Parent),
                            _ => "?",
                        };
                        return owner + "::" + md.GetString(r.Name);
                }
            }
            catch (BadImageFormatException)
            {
            }

            return "?";
        }

        private static string TypeName(MetadataReader md, TypeDefinitionHandle h)
        {
            System.Reflection.Metadata.TypeDefinition t = md.GetTypeDefinition(h);
            TypeDefinitionHandle outer = t.GetDeclaringType();
            if (!outer.IsNil)
            {
                return TypeName(md, outer) + "+" + md.GetString(t.Name);
            }
            string ns = md.GetString(t.Namespace);
            string name = md.GetString(t.Name);
            return ns.Length > 0 ? ns + "." + name : name;
        }

        private static string TypeName(MetadataReader md, TypeReferenceHandle h)
        {
            System.Reflection.Metadata.TypeReference t = md.GetTypeReference(h);
            if (t.ResolutionScope.Kind == HandleKind.TypeReference)
            {
                return TypeName(md, (TypeReferenceHandle)t.ResolutionScope) + "+" + md.GetString(t.Name);
            }
            string ns = md.GetString(t.Namespace);
            string name = md.GetString(t.Name);
            return ns.Length > 0 ? ns + "." + name : name;
        }

        private static int OperandSize(System.Reflection.Emit.OperandType type, byte[] il, int pos) => type switch
        {
            System.Reflection.Emit.OperandType.InlineNone => 0,
            System.Reflection.Emit.OperandType.ShortInlineBrTarget or System.Reflection.Emit.OperandType.ShortInlineI or System.Reflection.Emit.OperandType.ShortInlineVar => 1,
            System.Reflection.Emit.OperandType.InlineVar => 2,
            System.Reflection.Emit.OperandType.InlineI8 or System.Reflection.Emit.OperandType.InlineR => 8,
            System.Reflection.Emit.OperandType.InlineSwitch => pos + 4 > il.Length ? 4 : 4 + 4 * BitConverter.ToInt32(il, pos),
            _ => 4,
        };
    }
}
