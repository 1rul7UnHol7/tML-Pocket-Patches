using System;
using System.Buffers;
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

    private sealed class Entry
    {
        public required Asset<Texture2D> Asset;
        public required Texture2D StandIn;
        public required AssetRepository Repository;
        public bool Failed;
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
    private static readonly ConditionalWeakTable<Texture, Texture2D> ResolvedStandIns = new();
    private static readonly HashSet<Mod> EagerPixelOwners = new(ReferenceEqualityComparer.Instance);
    private static readonly Dictionary<AssetRepository, Mod> RepositoryOwner = new(ReferenceEqualityComparer.Instance);
    private static readonly object Gate = new();
    [ThreadStatic]
    private static HashSet<object>? _disposingTextures;
    private static int _unresolvedStandInCount;

    private static readonly FieldInfo? HandleField = typeof(Texture).GetField("texture", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? WidthField = typeof(Texture2D).GetField("<Width>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? HeightField = typeof(Texture2D).GetField("<Height>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? FormatField = typeof(Texture).GetField("<Format>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? LevelsField = typeof(Texture).GetField("<LevelCount>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DeviceField = typeof(GraphicsResource).GetField("graphicsDevice", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? TextureDisposeMethod = typeof(Texture).GetMethod("Dispose", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(bool) }, null);
    private static readonly bool HasModifiedSamplersField =
        typeof(GraphicsDevice).GetField("modifiedSamplers", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType == typeof(bool[]);
    private static readonly bool HasModifiedVertexSamplersField =
        typeof(GraphicsDevice).GetField("modifiedVertexSamplers", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType == typeof(bool[]);
    private static readonly MethodInfo? SubmitMethod = typeof(Asset<Texture2D>).GetMethod("SubmitLoadedContent", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? SetStateMethod = typeof(Asset<Texture2D>).GetMethod("set_State", AnyFlags);
    private static readonly MethodInfo? SetWaitMethod = typeof(Asset<Texture2D>).GetMethod("set_Wait", AnyFlags);
    private static readonly Action<Asset<Texture2D>, Texture2D, IContentSource>? SubmitDelegate = TryCreateDelegate<Action<Asset<Texture2D>, Texture2D, IContentSource>>(SubmitMethod);
    private static readonly Action<Asset<Texture2D>, AssetState>? SetStateDelegate = TryCreateDelegate<Action<Asset<Texture2D>, AssetState>>(SetStateMethod);
    private static readonly Action<Asset<Texture2D>, Action>? SetWaitDelegate = TryCreateDelegate<Action<Asset<Texture2D>, Action>>(SetWaitMethod);
    private static readonly PropertyInfo? SourcesProperty = typeof(AssetRepository).GetProperty("_sources", BindingFlags.Instance | BindingFlags.NonPublic);

    private static Texture2D? _sentinelTexture;
    private static IntPtr _sentinelHandle;
    private static GraphicsDevice? _device;
    private static byte[]? _strip;
    private static bool _astcEnabled;

    internal static bool Active { get; private set; }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "texture")]
    private static extern ref IntPtr TextureHandleRef(Texture texture);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Width>k__BackingField")]
    private static extern ref int TextureWidthRef(Texture2D texture);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Height>k__BackingField")]
    private static extern ref int TextureHeightRef(Texture2D texture);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Format>k__BackingField")]
    private static extern ref SurfaceFormat TextureFormatRef(Texture texture);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<LevelCount>k__BackingField")]
    private static extern ref int TextureLevelsRef(Texture texture);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "graphicsDevice")]
    private static extern ref GraphicsDevice? GraphicsResourceDeviceRef(GraphicsResource resource);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<IsDisposed>k__BackingField")]
    private static extern ref bool GraphicsResourceDisposedRef(GraphicsResource resource);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "modifiedSamplers")]
    private static extern ref bool[]? ModifiedSamplersRef(GraphicsDevice gd);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "modifiedVertexSamplers")]
    private static extern ref bool[]? ModifiedVertexSamplersRef(GraphicsDevice gd);

    private static TDelegate? TryCreateDelegate<TDelegate>(MethodInfo? method) where TDelegate : Delegate
    {
        if (method is null)
        {
            return null;
        }

        try
        {
            return (TDelegate)Delegate.CreateDelegate(typeof(TDelegate), method);
        }
        catch
        {
            return null;
        }
    }

    private static void SubmitLoadedContentFast(Asset<Texture2D> asset, Texture2D value, IContentSource source)
    {
        if (SubmitDelegate is not null)
        {
            SubmitDelegate(asset, value, source);
        }
        else
        {
            SubmitMethod!.Invoke(asset, new object[] { value, source });
        }
    }

    private static void SetAssetWaitFast(Asset<Texture2D> asset, Action wait)
    {
        if (SetWaitDelegate is not null)
        {
            SetWaitDelegate(asset, wait);
        }
        else
        {
            SetWaitMethod!.Invoke(asset, new object[] { wait });
        }
    }

    private static void SetAssetStateFast(Asset<Texture2D> asset, AssetState state)
    {
        if (SetStateDelegate is not null)
        {
            SetStateDelegate(asset, state);
        }
        else
        {
            SetStateMethod!.Invoke(asset, new object[] { state });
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

                // An open generic has no single JIT body, and ldftn/reflection have
                // no call instruction to rewrite. Keep this owner's textures real.
                var pixelMethods = ModCodeScanner.FindPixelAccessMethods(mod);
                bool eager = ModCodeScanner.RequiresRealPixels(mod, pixelMethods.Count);
                foreach (MethodBase target in pixelMethods)
                {
                    if (target.ContainsGenericParameters || !ShouldJitMethod(mod.PreJITFilter, target))
                    {
                        eager = true;
                        continue;
                    }

                    try
                    {
                        targetHooks.Add(new ILHook(target, RewritePixelCalls));
                        pixelHooks++;
                    }
                    catch
                    {
                        eager = true;
                    }
                }
                if (eager)
                {
                    lock (Gate) EagerPixelOwners.Add(mod);
                }

                foreach (MethodBase target in ModCodeScanner.FindLoadTimeTextureRequestMethods(mod))
                {
                    if (!CanHookLoadTimeRequestMethod(mod.PreJITFilter, target))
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
                orig(Real(self), level, rect, data, length))));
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

    internal static bool TryEnterTextureDispose(object target)
    {
        HashSet<object> active = _disposingTextures ??= new HashSet<object>(ReferenceEqualityComparer.Instance);
        return active.Add(target);
    }

    internal static void ExitTextureDispose(object target)
    {
        _disposingTextures?.Remove(target);
    }

    private static void OnTextureDispose(TextureDisposeBoolOrig orig, Texture self, bool disposing)
    {
        if (self is null)
        {
            orig(self!, disposing);
            return;
        }

        // Only our deferred stand-ins share _sentinelHandle; never let Dispose free it.
        if (_sentinelHandle != IntPtr.Zero &&
            !ReferenceEquals(self, _sentinelTexture) &&
            TextureHandleRef(self) == _sentinelHandle)
        {
            return;
        }

        // Guard re-entrant Texture.Dispose(bool) from Disposing handlers (e.g. NoxusBoss)
        // that would otherwise double-free the native handle in FNA3D_AddDisposeTexture.
        if (!TryEnterTextureDispose(self))
        {
            return;
        }

        try
        {
            orig(self, disposing);
        }
        finally
        {
            ExitTextureDispose(self);
        }
    }

    internal static bool CanHookLoadTimeRequestMethod(PreJITFilter? filter, MethodBase target) =>
        !target.ContainsGenericParameters && ShouldJitMethod(filter, target);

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
        if (!Active || gd is null || Volatile.Read(ref _unresolvedStandInCount) <= 0)
        {
            return;
        }

        bool resolvedAny = false;
        TextureCollection textures = gd.Textures;
        bool[]? modified = HasModifiedSamplersField ? ModifiedSamplersRef(gd) : null;
        TextureCollection vertexTextures = gd.VertexTextures;
        bool[]? modifiedVertex = HasModifiedVertexSamplersField ? ModifiedVertexSamplersRef(gd) : null;
        int pixelSlots = ShaderWarmupPatch.TextureSlotCount(textures, ShaderWarmupPatch.PixelSlots);
        int limit = modified is not null ? Math.Min(modified.Length, pixelSlots) : pixelSlots;

        for (int i = 0; i < limit; i++)
        {
            if (modified is not null && !modified[i])
            {
                continue;
            }

            Texture? tex = textures[i];
            if (tex is null || TextureHandleRef(tex) != _sentinelHandle)
            {
                continue;
            }

            Texture resolved = Bind(tex);
            if (!ReferenceEquals(resolved, tex))
            {
                textures[i] = resolved;
                resolvedAny = true;
            }
        }

        int vertexSlots = ShaderWarmupPatch.TextureSlotCount(vertexTextures, ShaderWarmupPatch.VertexSlots);
        int vertexLimit = modifiedVertex is not null ? Math.Min(modifiedVertex.Length, vertexSlots) : vertexSlots;
        for (int i = 0; i < vertexLimit; i++)
        {
            if (modifiedVertex is not null && !modifiedVertex[i]) continue;
            Texture? tex = vertexTextures[i];
            if (tex is null || TextureHandleRef(tex) != _sentinelHandle) continue;
            Texture resolved = Bind(tex);
            if (!ReferenceEquals(resolved, tex))
            {
                vertexTextures[i] = resolved;
                resolvedAny = true;
            }
        }

        if (resolvedAny && modified is { Length: > 0 })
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

        if (ResolvedStandIns.TryGetValue(texture, out Texture2D? resolved) && !resolved.IsDisposed)
        {
            return resolved;
        }

        Entry? entry;
        lock (Gate)
        {
            if (!StandIns.TryGetValue(texture, out entry))
            {
                return texture;
            }
        }

        if (entry.Failed)
        {
            return texture;
        }

        Texture2D? current = entry.Asset.Value;
        if (current is not null && !ReferenceEquals(current, entry.StandIn) && !current.IsDisposed)
        {
            MarkSettled(entry, current);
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

    internal static Asset<Texture2D> RequestDeferredOrAsync(Mod mod, string subName, out bool deferred)
    {
        if (Active)
        {
            try
            {
                Asset<Texture2D>? lazy = TryDefer(mod, subName);
                if (lazy is not null)
                {
                    deferred = true;
                    return lazy;
                }
            }
            catch
            {
            }
        }

        deferred = false;
        return mod.Assets.Request<Texture2D>(subName, AssetRequestMode.AsyncLoad);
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

    public static void GetData1<T>(Texture2D t, T[] data) where T : struct => Real(t).GetData(data);
    public static void GetData3<T>(Texture2D t, T[] data, int start, int count) where T : struct => Real(t).GetData(data, start, count);
    public static void GetData5<T>(Texture2D t, int level, Rectangle? rect, T[] data, int start, int count) where T : struct => Real(t).GetData(level, rect, data, start, count);
    public static void SetData1<T>(Texture2D t, T[] data) where T : struct => Real(t).SetData(data);
    public static void SetData3<T>(Texture2D t, T[] data, int start, int count) where T : struct => Real(t).SetData(data, start, count);
    public static void SetData5<T>(Texture2D t, int level, Rectangle? rect, T[] data, int start, int count) where T : struct => Real(t).SetData(level, rect, data, start, count);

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
        lock (Gate)
        {
            if (EagerPixelOwners.Contains(mod)) return null;
        }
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
        };

        lock (Gate)
        {
            if (asset.State != AssetState.NotLoaded) return asset;
            StandIns[standIn] = entry;
            Volatile.Write(ref _unresolvedStandInCount, StandIns.Count);
            SetAssetWaitFast(asset, () => Resolve(entry));
            SubmitLoadedContentFast(asset, standIn, mod.RootContentSource);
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

            int headerBytes;
            if (extension == ".rawimg")
            {
                headerBytes = 12;
            }
            else if (extension == ".png")
            {
                headerBytes = 24;
            }
            else
            {
                return false;
            }

            using Stream stream = source!.OpenStream(assetName + extension);
            Span<byte> header = stackalloc byte[24];
            if (stream.ReadAtLeast(header[..headerBytes], headerBytes, throwOnEndOfStream: false) < headerBytes)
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
            else
            {
                width = (header[16] << 24) | (header[17] << 16) | (header[18] << 8) | header[19];
                height = (header[20] << 24) | (header[21] << 16) | (header[22] << 8) | header[23];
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
        TextureWidthRef(t) = width;
        TextureHeightRef(t) = height;
        TextureFormatRef(t) = SurfaceFormat.Color;
        TextureLevelsRef(t) = 1;
        GraphicsResourceDeviceRef(t) = _device;
        TextureHandleRef(t) = _sentinelHandle;
        t.Name = name;
        return t;
    }

    private static void MarkSettled(Entry entry, Texture2D? resolved)
    {
        if (resolved is not null)
        {
            ResolvedStandIns.AddOrUpdate(entry.StandIn, resolved);
        }

        lock (Gate)
        {
            if (StandIns.Remove(entry.StandIn))
            {
                Volatile.Write(ref _unresolvedStandInCount, StandIns.Count);
            }
        }
    }

    private static Texture2D? Resolve(Entry entry)
    {
        lock (entry)
        {
            Texture2D? current = entry.Asset.Value;
            if (current is not null && !ReferenceEquals(current, entry.StandIn) && !current.IsDisposed)
            {
                MarkSettled(entry, current);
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
                SetAssetStateFast(entry.Asset, AssetState.NotLoaded);
                entry.Repository.Request<Texture2D>(entry.Asset.Name, AssetRequestMode.ImmediateLoad);
            }

            Texture2D? real = entry.Asset.Value;
            if (entry.Asset.IsLoaded && real is not null && !ReferenceEquals(real, entry.StandIn) && !real.IsDisposed)
            {
                MarkSettled(entry, real);
                return real;
            }
        }
        catch
        {
        }

        try
        {
            SubmitLoadedContentFast(entry.Asset, entry.StandIn, entry.Asset.Source);
        }
        catch
        {
        }

        entry.Failed = true;
        MarkSettled(entry, null);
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
                        // so fna3d-astc.patch sees fullImage == true and compresses (or hits .ta6 cache) 6:1.
                        if (_astcEnabled || totalBytes <= StripBytes)
                        {
                            byte[]? rented = totalBytes <= StripBytes ? null : ArrayPool<byte>.Shared.Rent((int)totalBytes);
                            byte[] buf = rented ?? _strip;
                            try
                            {
                                ReadFully(stream, buf, (int)totalBytes);
                                texture.SetData(0, null, buf, 0, (int)totalBytes);
                            }
                            finally
                            {
                                if (rented is not null)
                                {
                                    ArrayPool<byte>.Shared.Return(rented);
                                }
                            }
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

                SubmitLoadedContentFast(entry.Asset, texture, source);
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
                    GraphicsResourceDisposedRef(standIn) = true;
                }
                catch
                {
                }
            }
            StandIns.Clear();
            ResolvedStandIns.Clear();
            Volatile.Write(ref _unresolvedStandInCount, 0);
            RepositoryOwner.Clear();
            EagerPixelOwners.Clear();
        }
        _device = null;
        _strip = null;
        ModCodeScanner.Clear();
    }

    internal static (List<int> PixelMethodTokens, List<int> RequestMethodTokens) ScanAssemblyBytesForTest(byte[] image)
    {
        ModCodeScanner.ScannedCode scanned = ModCodeScanner.ReadForTest(image);
        return (scanned.PixelMethodTokens, scanned.RequestMethodTokens);
    }

    /// <summary>Lightweight PE/IL metadata scanner for mod assemblies (token pre-filter + zero-copy BlobReader).</summary>
    internal static bool RequiresRealPixelsForTest(byte[] image) => ModCodeScanner.ReadForTest(image).IndirectPixels;

    private static class ModCodeScanner
    {
        internal sealed class ScannedCode
        {
            public bool IndirectPixels;
            public readonly List<int> PixelMethodTokens = new();
            public readonly List<int> RequestMethodTokens = new();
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

            if (todo.Count == 0)
            {
                return;
            }

            int workers = Math.Clamp(Environment.ProcessorCount - 2, 2, 4);
            Parallel.ForEach(todo, new ParallelOptions { MaxDegreeOfParallelism = workers }, mod => Parse(mod));
        }

        public static bool RequiresRealPixels(Mod mod, int resolved)
        {
            var code = Parse(mod);
            return code is null || code.IndirectPixels || code.PixelMethodTokens.Count != resolved;
        }

        public static List<MethodBase> FindPixelAccessMethods(Mod mod) =>
            ResolveTokens(mod, Parse(mod)?.PixelMethodTokens);

        public static List<MethodBase> FindLoadTimeTextureRequestMethods(Mod mod) =>
            ResolveTokens(mod, Parse(mod)?.RequestMethodTokens);

        private static List<MethodBase> ResolveTokens(Mod mod, List<int>? tokens)
        {
            var found = new List<MethodBase>(tokens?.Count ?? 0);
            if (tokens is null || tokens.Count == 0 || mod.Code is null)
            {
                return found;
            }

            Module module = mod.Code.ManifestModule;
            for (int i = 0; i < tokens.Count; i++)
            {
                try
                {
                    MethodBase? method = module.ResolveMethod(tokens[i]);
                    if (method is not null)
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

        public static ScannedCode ReadForTest(byte[] image) => Read(image);

        private static ScannedCode Read(byte[] image)
        {
            var code = new ScannedCode();
            using var stream = new MemoryStream(image, writable: false);
            using var pe = new PEReader(stream);
            MetadataReader md = pe.GetMetadataReader();

            // Reflection uses string literals, not Texture2D member tokens.
            for (var handle = md.GetNextHandle(default(UserStringHandle)); !handle.IsNil; handle = md.GetNextHandle(handle))
            {
                if (md.GetUserString(handle) is "GetData" or "SetData")
                {
                    code.IndirectPixels = true;
                    break;
                }
            }

            // Pre-collect exact metadata tokens for Texture2D pixel access and Texture2D Request calls
            // so we avoid decoding IL/strings for the ~99.5% of methods that cannot match.
            var pixelMemberRefs = new HashSet<int>();
            var reqMemberRefs = new HashSet<int>();
            var pixelTokens = new HashSet<int>();
            var reqTokens = new HashSet<int>();

            foreach (MemberReferenceHandle mrh in md.MemberReferences)
            {
                System.Reflection.Metadata.MemberReference mr = md.GetMemberReference(mrh);
                string memberName = md.GetString(mr.Name);
                if (memberName is not ("GetData" or "SetData" or "Request"))
                {
                    continue;
                }

                string owner = mr.Parent.Kind switch
                {
                    HandleKind.TypeReference => TypeName(md, (TypeReferenceHandle)mr.Parent),
                    HandleKind.TypeDefinition => TypeName(md, (TypeDefinitionHandle)mr.Parent),
                    _ => string.Empty,
                };
                if (owner.Length == 0)
                {
                    continue;
                }

                string target = owner + "::" + memberName;
                int token = MetadataTokens.GetToken(mrh);
                if (IsPixelCall(target))
                {
                    pixelMemberRefs.Add(token);
                    pixelTokens.Add(token);
                }
                else if (IsTextureRequestName(target))
                {
                    reqMemberRefs.Add(token);
                    reqTokens.Add(token);
                }
            }

            if (pixelMemberRefs.Count > 0 || reqMemberRefs.Count > 0)
            {
                int specCount = md.GetTableRowCount(TableIndex.MethodSpec);
                for (int row = 1; row <= specCount; row++)
                {
                    MethodSpecificationHandle msh = MetadataTokens.MethodSpecificationHandle(row);
                    System.Reflection.Metadata.MethodSpecification spec = md.GetMethodSpecification(msh);
                    if (spec.Method.Kind != HandleKind.MemberReference)
                    {
                        continue;
                    }

                    int parentToken = MetadataTokens.GetToken(spec.Method);
                    if (pixelMemberRefs.Contains(parentToken))
                    {
                        pixelTokens.Add(MetadataTokens.GetToken(msh));
                    }
                    else if (reqMemberRefs.Contains(parentToken) && MightBeTexture2DMethodSpec(md, spec.Signature))
                    {
                        reqTokens.Add(MetadataTokens.GetToken(msh));
                    }
                }
            }

            if (pixelTokens.Count == 0 && reqTokens.Count == 0)
            {
                return code;
            }

            foreach (TypeDefinitionHandle th in md.TypeDefinitions)
            {
                foreach (MethodDefinitionHandle mh in md.GetTypeDefinition(th).GetMethods())
                {
                    System.Reflection.Metadata.MethodDefinition def = md.GetMethodDefinition(mh);
                    if (def.RelativeVirtualAddress == 0)
                    {
                        continue;
                    }

                    bool checkReq = reqTokens.Count > 0 && IsLoadTimeName(md.GetString(def.Name));
                    bool checkPixel = pixelTokens.Count > 0;
                    if (!checkPixel && !checkReq)
                    {
                        continue;
                    }

                    BlobReader il = pe.GetMethodBody(def.RelativeVirtualAddress).GetILReader();
                    bool hitPixel = false;
                    bool hitReq = false;

                    while (il.RemainingBytes > 0)
                    {
                        byte b = il.ReadByte();
                        EmitOpCode op = (b == 0xFE && il.RemainingBytes > 0) ? TwoByte[il.ReadByte()] : OneByte[b];
                        if (op.OperandType == System.Reflection.Emit.OperandType.InlineMethod)
                        {
                            if (il.RemainingBytes < 4)
                            {
                                break;
                            }

                            int callToken = il.ReadInt32();
                            if (checkPixel && pixelTokens.Contains(callToken))
                            {
                                if (op == EmitOpCodes.Ldftn || op == EmitOpCodes.Ldvirtftn ||
                                    def.GetGenericParameters().Count != 0 || md.GetTypeDefinition(th).GetGenericParameters().Count != 0)
                                    code.IndirectPixels = true;
                                hitPixel = true;
                            }

                            if (checkReq && !hitReq && reqTokens.Contains(callToken))
                            {
                                hitReq = true;
                            }

                            if ((!checkPixel || (hitPixel && code.IndirectPixels)) && (!checkReq || hitReq))
                            {
                                break;
                            }

                            continue;
                        }

                        if (!SkipOperand(op.OperandType, ref il))
                        {
                            break;
                        }
                    }

                    if (hitPixel || hitReq)
                    {
                        int methodToken = MetadataTokens.GetToken(mh);
                        if (hitPixel)
                        {
                            code.PixelMethodTokens.Add(methodToken);
                        }

                        if (hitReq)
                        {
                            code.RequestMethodTokens.Add(methodToken);
                        }
                    }
                }
            }

            return code;
        }

        // Fail-safe ECMA-335 MethodSpec check: returns false ONLY when the single generic argument
        // is definitively a TypeRef whose name is not "Texture2D" (e.g. Effect, SoundEffect, Font).
        private static bool MightBeTexture2DMethodSpec(MetadataReader md, BlobHandle signature)
        {
            try
            {
                BlobReader reader = md.GetBlobReader(signature);
                if (reader.RemainingBytes < 4 || reader.ReadByte() != 0x0A)
                {
                    return true;
                }

                if (!reader.TryReadCompressedInteger(out int arity) || arity != 1)
                {
                    return false;
                }

                byte elemType = reader.ReadByte();
                if (elemType != 0x12) // ELEMENT_TYPE_CLASS
                {
                    return true;
                }

                if (!reader.TryReadCompressedInteger(out int coded))
                {
                    return true;
                }

                if ((coded & 3) == 1) // TypeRef
                {
                    TypeReferenceHandle trh = MetadataTokens.TypeReferenceHandle(coded >> 2);
                    System.Reflection.Metadata.TypeReference tr = md.GetTypeReference(trh);
                    return string.Equals(md.GetString(tr.Name), "Texture2D", StringComparison.Ordinal);
                }
            }
            catch
            {
            }

            return true;
        }

        private static bool SkipOperand(System.Reflection.Emit.OperandType type, ref BlobReader il)
        {
            int skip;
            switch (type)
            {
                case System.Reflection.Emit.OperandType.InlineNone:
                    return true;
                case System.Reflection.Emit.OperandType.ShortInlineBrTarget:
                case System.Reflection.Emit.OperandType.ShortInlineI:
                case System.Reflection.Emit.OperandType.ShortInlineVar:
                    skip = 1;
                    break;
                case System.Reflection.Emit.OperandType.InlineVar:
                    skip = 2;
                    break;
                case System.Reflection.Emit.OperandType.InlineI8:
                case System.Reflection.Emit.OperandType.InlineR:
                    skip = 8;
                    break;
                case System.Reflection.Emit.OperandType.InlineSwitch:
                    if (il.RemainingBytes < 4)
                    {
                        return false;
                    }
                    int count = il.ReadInt32();
                    if (count < 0)
                    {
                        return false;
                    }
                    skip = count * 4;
                    break;
                default:
                    skip = 4;
                    break;
            }

            if (il.RemainingBytes < skip)
            {
                return false;
            }

            il.Offset += skip;
            return true;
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
    }
}
