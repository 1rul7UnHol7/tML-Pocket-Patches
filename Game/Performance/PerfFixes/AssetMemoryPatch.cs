using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using System.Threading;
using Microsoft.Xna.Framework.Content;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using MonoMod.Utils;
using Terraria;
using Terraria.GameContent.Bestiary;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;

namespace MobileLauncher.Patches.Performance.PerfFixes;

/// <summary>
/// Ported and Android/.NET 10-adapted memory and asset loading optimizations from PerformanceFixes:
/// <list type="bullet">
/// <item>Single-buffer exact-size <c>ImageIO.ReadRaw</c> reads (eliminates <c>BinaryReader.ReadBytes</c> LOH doubling).</item>
/// <item>Pooled LOH buffers for FNA XNB LZX decompression (<c>ContentManager.GetContentReaderFromXnb</c>), capped at 16 MiB and trimmed on GC boundaries.</item>
/// <item>Shared <c>ContentSamples.NpcsByNetId</c> instances inside Bestiary <c>NPCKillCounterInfoElement</c>.</item>
/// <item>.NET 10 + .NET 8 compatible <c>ArrayPool&lt;T&gt;.Shared</c> bucket trimming integrated with <c>GcTuningPatch</c>.</item>
/// <item>Dead collectible <c>AssemblyLoadContext</c> pruning from <c>DetourManager.detourStates</c> on mod reloads.</item>
/// <item>Thread-safe MonoMod <c>DynamicMethodDefinition</c> IL clone trimming with guaranteed restore before unload.</item>
/// </list>
/// </summary>
internal static class AssetMemoryPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    // ---- XnbBuffers ----
    private const int XnbLargeObject = 85000;
    private const int XnbSmallest = 131072;
    private const int XnbBiggest = 16777216;
    private const long XnbMobileBudget = 16L * 1024L * 1024L;

    private static readonly object XnbGate = new();
    private static readonly Dictionary<int, Stack<byte[]>> XnbFree = new();
    private static long _xnbPooledBytes;

    // ---- ArrayPool trimming ----
    private static MethodInfo? _maxSizeForBucket;
    private static bool _poolShapeReported;

    // ---- HookMemory ----
    private static readonly object HookMemGate = new();
    private static FieldInfo? _hmSourceField;
    private static FieldInfo? _hmCloneIlField;
    private static FieldInfo? _hmNoConfigField;
    private static FieldInfo? _hmGraphField;
    private static FieldInfo? _hmGraphHeadField;
    private static FieldInfo? _hmRootField;
    private static FieldInfo? _hmRootCloneIlField;
    private static IDictionary? _hmStates;
    private static ILHook? _hmRebuildHook;
    private static int _hmDropped;
    private static int _hookCloneFailureLogged;

    private sealed class PooledXnbStream : MemoryStream
    {
        private byte[]? _array;

        public PooledXnbStream(byte[] buffer, int index, int count, bool writable, bool publiclyVisible)
            : base(buffer, index, count, writable, publiclyVisible)
        {
            _array = buffer;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            byte[]? done = Interlocked.Exchange(ref _array, null);
            if (done is not null)
            {
                ReturnXnbBuffer(done);
            }
        }
    }

    internal static IReadOnlyList<IDisposable> InstallPreLoad(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var created = new List<IDisposable>();

        if (config.CompactMemory)
        {
            ForgetUnloadedMods();
            InstallBestiaryCtorHook(created);
        }

        if (config.PoolAssetBuffers && !Main.dedServ)
        {
            InstallRawImageReadHook(created);
            InstallXnbBufferHook(created);
        }

        return created;
    }

    internal static void ApplyPostLoad(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (config.CompactMemory)
        {
            DeduplicateBestiaryEntries();
            ForgetUnloadedMods();
        }

        if (config.TrimHookMemory)
        {
            TrimHookMemory();
        }
    }

    internal static void BeforeModUnload()
    {
        GiveBackHookMemory();
        DisposeHookMemoryRebuildHook();
    }

    internal static void AfterModUnload(PerfConfig config)
    {
        TrimXnbPool();
        if (config.CompactMemory)
        {
            ForgetUnloadedMods();
        }
    }

    internal static void Shutdown()
    {
        GiveBackHookMemory();
        DisposeHookMemoryRebuildHook();
        TrimXnbPool();
    }

    // =========================================================================
    // 1. RawImageReads: exact-size read in ImageIO.ReadRaw
    // =========================================================================

    private static void InstallRawImageReadHook(List<IDisposable> created)
    {
        MethodInfo? target = typeof(ImageIO).GetMethod("ReadRaw", AnyFlags);
        GuardedHookResult res = IlConflictGuard.TryInstallILHook(
            "PerfFixes.RawImageReads",
            target,
            il =>
            {
                var c = new ILCursor(il);
                if (!c.TryGotoNext(i => i.MatchCallvirt<BinaryReader>(nameof(BinaryReader.ReadBytes))))
                {
                    return false;
                }

                c.Next!.OpCode = CecilOpCodes.Call;
                c.Next.Operand = il.Import(typeof(AssetMemoryPatch).GetMethod(nameof(ReadBytesExact), AnyFlags)!);
                return true;
            },
            config: new DetourConfig("app.com.tmlpocket.perf.rawimage", priority: 910));

        if (res.Hook is not null)
        {
            created.Add(res.Hook);
        }
    }

    public static byte[] ReadBytesExact(BinaryReader reader, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (count == 0)
        {
            return Array.Empty<byte>();
        }

        Stream stream = reader.BaseStream;
        byte[] result = new byte[count];
        int read = 0;
        while (read < count)
        {
            int got = stream.Read(result, read, count - read);
            if (got <= 0)
            {
                break;
            }
            read += got;
        }

        if (read != count)
        {
            result = result.AsSpan(0, read).ToArray();
        }

        return result;
    }

    // =========================================================================
    // 2. XnbBuffers: pooled LOH arrays for ContentManager.GetContentReaderFromXnb
    // =========================================================================

    private static void InstallXnbBufferHook(List<IDisposable> created)
    {
        MethodInfo? target = typeof(ContentManager).GetMethod("GetContentReaderFromXnb", BindingFlags.Instance | BindingFlags.NonPublic);
        GuardedHookResult res = IlConflictGuard.TryInstallILHook(
            "PerfFixes.XnbBuffers",
            target,
            TryPatchXnbBuffers,
            config: new DetourConfig("app.com.tmlpocket.perf.xnbbuffers", priority: 910));

        if (res.Hook is not null)
        {
            created.Add(res.Hook);
            created.Add(new CallbackDisposable(TrimXnbPool));
        }
    }

    private static bool TryPatchXnbBuffers(ILContext il)
    {
        ConstructorInfo? memStreamCtor = typeof(MemoryStream).GetConstructor(
            new[] { typeof(byte[]), typeof(int), typeof(int), typeof(bool), typeof(bool) });
        ConstructorInfo? pooledCtor = typeof(PooledXnbStream).GetConstructor(
            new[] { typeof(byte[]), typeof(int), typeof(int), typeof(bool), typeof(bool) });
        MethodInfo? disposeMethod = typeof(Stream).GetMethod(nameof(Stream.Dispose), Type.EmptyTypes);
        if (memStreamCtor is null || pooledCtor is null || disposeMethod is null)
        {
            return false;
        }

        var c = new ILCursor(il);
        int arrays = 0;
        int streams = 0;
        int packedLocal = -1;
        int unpackedLocal = -1;

        while (c.TryGotoNext(i => i.MatchNewarr<byte>() || i.MatchNewobj(memStreamCtor)))
        {
            if (c.Next!.MatchNewarr<byte>())
            {
                c.Next.OpCode = CecilOpCodes.Call;
                c.Next.Operand = il.Import(typeof(AssetMemoryPatch).GetMethod(
                    arrays == 0 ? nameof(RentXnbBuffer) : nameof(RentClearedXnbBuffer), AnyFlags)!);
                arrays++;
            }
            else
            {
                c.Next.Operand = il.Import(pooledCtor);
                if (c.Next.Next is not null && c.Next.Next.MatchStloc(out int local))
                {
                    if (streams == 0)
                    {
                        unpackedLocal = local;
                    }
                    else
                    {
                        packedLocal = local;
                    }
                }
                streams++;
            }
            c.Index++;
        }

        if (arrays != 2 || streams != 2 || packedLocal < 0 || unpackedLocal < 0)
        {
            return false;
        }

        c.Index = 0;
        bool found = false;
        while (c.TryGotoNext(MoveType.Before, i => i.MatchLdloc(unpackedLocal)))
        {
            Instruction? seek = c.Next?.Next?.Next?.Next;
            Instruction? seek2 = seek?.Next;
            if ((seek is not null && seek.MatchCallvirt<Stream>(nameof(Stream.Seek))) ||
                (seek2 is not null && seek2.MatchCallvirt<Stream>(nameof(Stream.Seek))))
            {
                found = true;
                break;
            }
            c.Index++;
        }

        if (!found)
        {
            return false;
        }

        c.Emit(CecilOpCodes.Ldloc, il.Body.Variables[packedLocal]);
        c.Emit(CecilOpCodes.Callvirt, il.Import(disposeMethod));
        return true;
    }

    private static int BucketOf(int size)
    {
        if (size < XnbLargeObject || size > XnbBiggest)
        {
            return 0;
        }

        int bucket = XnbSmallest;
        while (bucket < size)
        {
            bucket <<= 1;
        }
        return bucket;
    }

    public static byte[] RentXnbBuffer(int size)
    {
        int bucket = BucketOf(size);
        if (bucket == 0)
        {
            return new byte[size];
        }

        lock (XnbGate)
        {
            if (XnbFree.TryGetValue(bucket, out Stack<byte[]>? stack) && stack.Count > 0)
            {
                _xnbPooledBytes -= bucket;
                return stack.Pop();
            }
        }

        return new byte[bucket];
    }

    public static byte[] RentClearedXnbBuffer(int size)
    {
        byte[] array = RentXnbBuffer(size);
        if (BucketOf(array.Length) == array.Length)
        {
            Array.Clear(array, 0, size);
        }
        return array;
    }

    internal static MemoryStream CreatePooledXnbStream(byte[] buffer, int index, int count) =>
        new PooledXnbStream(buffer, index, count, writable: false, publiclyVisible: true);

    internal static void ReturnXnbBuffer(byte[] array)
    {
        int bucket = array.Length;
        if (BucketOf(bucket) != bucket)
        {
            return;
        }

        lock (XnbGate)
        {
            if (_xnbPooledBytes + bucket <= XnbMobileBudget)
            {
                if (!XnbFree.TryGetValue(bucket, out Stack<byte[]>? stack))
                {
                    stack = new Stack<byte[]>();
                    XnbFree[bucket] = stack;
                }
                stack.Push(array);
                _xnbPooledBytes += bucket;
            }
        }
    }

    internal static void TrimXnbPool()
    {
        lock (XnbGate)
        {
            XnbFree.Clear();
            _xnbPooledBytes = 0L;
        }
    }

    // =========================================================================
    // 3. BestiaryMemory: share ContentSamples.NpcsByNetId in NPCKillCounterInfoElement
    // =========================================================================

    private static void InstallBestiaryCtorHook(List<IDisposable> created)
    {
        ConstructorInfo? ctor = typeof(NPCKillCounterInfoElement).GetConstructor(new[] { typeof(int) });
        GuardedHookResult res = IlConflictGuard.TryInstallILHook(
            "PerfFixes.BestiaryMemory",
            ctor,
            il =>
            {
                var c = new ILCursor(il);
                if (!c.TryGotoNext(i => i.MatchNewobj<NPC>()))
                {
                    return false;
                }

                c.Next!.OpCode = CecilOpCodes.Call;
                c.Next.Operand = il.Import(typeof(AssetMemoryPatch).GetMethod(nameof(GetBestiarySampleNpc), AnyFlags)!);
                c.Emit(CecilOpCodes.Ldarg_1);

                MethodInfo? setDefaults = typeof(NPC).GetMethod(nameof(NPC.SetDefaults), new[] { typeof(int), typeof(NPCSpawnParams) });
                if (setDefaults is null || !c.TryGotoNext(i => i.MatchCall(setDefaults) || i.MatchCallvirt(setDefaults)))
                {
                    return false;
                }

                c.Next!.OpCode = CecilOpCodes.Call;
                c.Next.Operand = il.Import(typeof(AssetMemoryPatch).GetMethod(nameof(SetDefaultsUnlessSample), AnyFlags)!);
                return true;
            },
            config: new DetourConfig("app.com.tmlpocket.perf.bestiary", priority: 910));

        if (res.Hook is not null)
        {
            created.Add(res.Hook);
        }
    }

    public static NPC GetBestiarySampleNpc(int netId)
    {
        if (ContentSamples.NpcsByNetId is not null &&
            ContentSamples.NpcsByNetId.TryGetValue(netId, out NPC? sample) &&
            sample is not null &&
            sample.netID == netId)
        {
            return sample;
        }

        return new NPC();
    }

    public static void SetDefaultsUnlessSample(NPC npc, int netId, NPCSpawnParams spawnParams)
    {
        if (ContentSamples.NpcsByNetId is null ||
            !ContentSamples.NpcsByNetId.TryGetValue(netId, out NPC? sample) ||
            !ReferenceEquals(sample, npc))
        {
            npc.SetDefaults(netId, spawnParams);
        }
    }

    private static void DeduplicateBestiaryEntries()
    {
        if (Main.BestiaryDB is null || ContentSamples.NpcsByNetId is null)
        {
            return;
        }

        try
        {
            FieldInfo? counterNpc = typeof(NPCKillCounterInfoElement).GetField("_instance", BindingFlags.Instance | BindingFlags.NonPublic);
            if (counterNpc is null)
            {
                return;
            }

            int replaced = 0;
            foreach (BestiaryEntry entry in Main.BestiaryDB.Entries)
            {
                foreach (IBestiaryInfoElement element in entry.Info)
                {
                    if (element is NPCKillCounterInfoElement &&
                        counterNpc.GetValue(element) is NPC own &&
                        ContentSamples.NpcsByNetId.TryGetValue(own.netID, out NPC? sample) &&
                        sample is not null &&
                        sample.netID == own.netID &&
                        !ReferenceEquals(own, sample))
                    {
                        counterNpc.SetValue(element, sample);
                        replaced++;
                    }
                }
            }

            if (replaced > 0)
            {
                Console.WriteLine($"[MobilePerfMemory] Deduplicated {replaced} Bestiary NPC instances.");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfMemory] Bestiary deduplication skipped: {ex.Message}");
        }
    }

    // =========================================================================
    // 4. Shared ArrayPool + XNB Pool Trimming (.NET 10 3-arg + .NET 8 4-arg)
    // =========================================================================

    internal static void TrimSharedPoolsAndBuffers()
    {
        TrimXnbPool();
        TrimSharedPools();
    }

    internal static long TrimSharedPools()
    {
        long total = 0L;
        total += TrimPool(ArrayPool<byte>.Shared, sizeof(byte));
        total += TrimPool(ArrayPool<char>.Shared, sizeof(char));
        total += TrimPool(ArrayPool<int>.Shared, sizeof(int));
        total += TrimPool(ArrayPool<float>.Shared, sizeof(float));
        return total;
    }

    private static long TrimPool(object pool, int elementSize)
    {
        long trimmedPartitions = 0L;
        try
        {
            Type type = pool.GetType();
            FieldInfo? bucketsField = type.GetField("_buckets", BindingFlags.Instance | BindingFlags.NonPublic);
            if (bucketsField?.GetValue(pool) is Array buckets)
            {
                for (int i = 0; i < buckets.Length; i++)
                {
                    object? partitions = buckets.GetValue(i);
                    if (partitions is null)
                    {
                        continue;
                    }

                    MethodInfo? trim = partitions.GetType().GetMethod("Trim", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (trim is null)
                    {
                        continue;
                    }

                    ParameterInfo[] parameters = trim.GetParameters();
                    if (parameters.Length == 3 && parameters[2].ParameterType.IsEnum)
                    {
                        // .NET 9 / .NET 10 signature: Trim(int currentMilliseconds, int id, Utilities.MemoryPressure pressure)
                        object high = Enum.Parse(parameters[2].ParameterType, "High");
                        trim.Invoke(partitions, new[] { (object)Environment.TickCount, (object)0, high });
                        trimmedPartitions++;
                    }
                    else if (parameters.Length == 4 && parameters[2].ParameterType.IsEnum)
                    {
                        // .NET 8 signature: Trim(int currentMilliseconds, int id, Utilities.MemoryPressure pressure, int bucketSize)
                        _maxSizeForBucket ??= typeof(ArrayPool<>).Assembly
                            .GetType("System.Buffers.Utilities")
                            ?.GetMethod("GetMaxSizeForBucket", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                        if (_maxSizeForBucket is not null)
                        {
                            object high = Enum.Parse(parameters[2].ParameterType, "High");
                            object? bucketSize = _maxSizeForBucket.Invoke(null, new object[] { i });
                            trim.Invoke(partitions, new[] { (object)Environment.TickCount, (object)0, high, bucketSize! });
                            trimmedPartitions++;
                        }
                    }
                }
            }

            // Also run the pool's own Trim() so TLS buckets are scanned cleanly when under pressure.
            MethodInfo? poolTrim = type.GetMethod("Trim", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            poolTrim?.Invoke(pool, null);
        }
        catch (Exception ex)
        {
            if (!_poolShapeReported)
            {
                _poolShapeReported = true;
                Console.WriteLine($"[MobilePerfMemory] SharedArrayPool trim skipped: {ex.Message}");
            }
        }

        return trimmedPartitions;
    }

    // =========================================================================
    // 5. UnloadGuard.ForgetUnloadedMods: prune dead collectible ALC detour keys
    // =========================================================================

    internal static void ForgetUnloadedMods()
    {
        try
        {
            HashSet<AssemblyLoadContext> old = CollectOldContexts();
            if (old.Count == 0)
            {
                return;
            }

            Type? managerType = typeof(Hook).Assembly.GetType("MonoMod.RuntimeDetour.DetourManager");
            Type? stateType = managerType?.GetNestedType("ManagedDetourState", BindingFlags.Public | BindingFlags.NonPublic);
            IDictionary? states = managerType?.GetField("detourStates", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null) as IDictionary;
            FieldInfo? detourGraph = stateType?.GetField("detourGraph", BindingFlags.Instance | BindingFlags.NonPublic);
            FieldInfo? noConfigChain = stateType?.GetField("noConfigChain", BindingFlags.Instance | BindingFlags.NonPublic);
            FieldInfo? ilhookGraph = stateType?.GetField("ilhookGraph", BindingFlags.Instance | BindingFlags.NonPublic);
            FieldInfo? noConfigIlhooks = stateType?.GetField("noConfigIlhooks", BindingFlags.Instance | BindingFlags.NonPublic);
            if (states is null || detourGraph is null || noConfigChain is null || ilhookGraph is null || noConfigIlhooks is null)
            {
                return;
            }

            FieldInfo? head = detourGraph.FieldType.GetField("ListHead", AnyFlags);
            FieldInfo? ilHead = ilhookGraph.FieldType.GetField("ListHead", AnyFlags);
            if (head is null || ilHead is null)
            {
                return;
            }

            var stale = new List<object>();
            foreach (DictionaryEntry pair in states)
            {
                if (pair.Key is not MethodBase method || pair.Value is null)
                {
                    continue;
                }

                Assembly asm = method.Module.Assembly;
                if (!asm.IsCollectible)
                {
                    continue;
                }

                AssemblyLoadContext? ctx = AssemblyLoadContext.GetLoadContext(asm);
                if (ctx is null || !old.Contains(ctx))
                {
                    continue;
                }

                object s = pair.Value;
                if (head.GetValue(detourGraph.GetValue(s)) is null &&
                    noConfigChain.GetValue(s) is null &&
                    ilHead.GetValue(ilhookGraph.GetValue(s)) is null &&
                    noConfigIlhooks.GetValue(s) is ICollection collection &&
                    collection.Count == 0)
                {
                    stale.Add(pair.Key);
                }
            }

            foreach (object key in stale)
            {
                states.Remove(key);
            }

            if (stale.Count > 0)
            {
                Console.WriteLine($"[MobilePerfMemory] Pruned {stale.Count} stale detour entries from unloaded mod ALCs.");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfMemory] Stale detour prune skipped: {ex.Message}");
        }
    }

    private static HashSet<AssemblyLoadContext> CollectOldContexts()
    {
        var set = new HashSet<AssemblyLoadContext>();
        object? listObj = typeof(ModLoader).Assembly
            .GetType("Terraria.ModLoader.Core.AssemblyManager")
            ?.GetField("oldLoadContexts", BindingFlags.Static | BindingFlags.NonPublic)
            ?.GetValue(null);
        if (listObj is List<WeakReference<AssemblyLoadContext>> list)
        {
            foreach (WeakReference<AssemblyLoadContext> item in list)
            {
                if (item.TryGetTarget(out AssemblyLoadContext? alc))
                {
                    set.Add(alc);
                }
            }
        }

        return set;
    }

    // =========================================================================
    // 6. HookMemory: drop MonoMod DynamicMethodDefinition IL clones safely
    // =========================================================================

    private static void TrimHookMemory()
    {
        lock (HookMemGate)
        {
            try
            {
                Type? managerType = typeof(ILHook).Assembly.GetType("MonoMod.RuntimeDetour.DetourManager");
                Type? stateType = managerType?.GetNestedType("ManagedDetourState", AnyFlags);
                Type? rootType = managerType?.GetNestedType("RootManagedChainNode", AnyFlags);
                MethodInfo? update = stateType?.GetMethod("UpdateEndOfChain", AnyFlags);
                _hmStates = managerType?.GetField("detourStates", AnyFlags)?.GetValue(null) as IDictionary;
                _hmSourceField = stateType?.GetField("Source", AnyFlags);
                _hmCloneIlField = stateType?.GetField("SourceCloneIl", AnyFlags);
                _hmNoConfigField = stateType?.GetField("noConfigIlhooks", AnyFlags);
                _hmGraphField = stateType?.GetField("ilhookGraph", AnyFlags);
                _hmGraphHeadField = _hmGraphField?.FieldType.GetField("ListHead", AnyFlags);
                _hmRootField = stateType?.GetField("detourList", AnyFlags);
                _hmRootCloneIlField = rootType?.GetField("sourceCloneIl", AnyFlags);

                if (update is null || _hmStates is null || _hmSourceField is null || _hmCloneIlField is null ||
                    _hmNoConfigField is null || _hmGraphHeadField is null || _hmRootField is null || _hmRootCloneIlField is null)
                {
                    return;
                }

                if (_hmRebuildHook is null)
                {
                    _hmRebuildHook = new ILHook(update, il =>
                    {
                        var cursor = new ILCursor(il);
                        cursor.Emit(CecilOpCodes.Ldarg_0);
                        cursor.Emit(CecilOpCodes.Call, il.Import(typeof(AssetMemoryPatch).GetMethod(nameof(EnsureHookClone), AnyFlags)!));
                    }, new DetourConfig("app.com.tmlpocket.perf.hookmemory", priority: 990));
                }

                int droppedNow = 0;
                foreach (DictionaryEntry entry in _hmStates)
                {
                    object? state = entry.Value;
                    if (state is null)
                    {
                        continue;
                    }

                    if (_hmSourceField.GetValue(state) is not MethodBase source || !CanRebuildFromMetadata(source))
                    {
                        continue;
                    }

                    MethodDetourInfo info = DetourManager.GetDetourInfo(source);
                    using (info.WithLock())
                    {
                        if (_hmCloneIlField.GetValue(state) is not null)
                        {
                            _hmCloneIlField.SetValue(state, null);
                            object? chain = _hmRootField.GetValue(state);
                            if (chain is not null)
                            {
                                _hmRootCloneIlField.SetValue(chain, null);
                            }
                            _hmDropped++;
                            droppedNow++;
                        }
                    }
                }

                if (droppedNow > 0)
                {
                    Console.WriteLine($"[MobilePerfMemory] Trimmed {droppedNow} MonoMod IL clone(s).");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MobilePerfMemory] HookMemory trim skipped: {ex.Message}");
            }
        }
    }

    private static bool CanRebuildFromMetadata(MethodBase source)
    {
        if (source is DynamicMethod)
        {
            return false;
        }

        if (source is not MethodInfo && source is not ConstructorInfo)
        {
            return false;
        }

        try
        {
            return source.GetMethodBody() is not null;
        }
        catch
        {
            return false;
        }
    }

    private static void GiveBackHookMemory()
    {
        lock (HookMemGate)
        {
            if (_hmStates is null || _hmDropped == 0)
            {
                return;
            }

            try
            {
                foreach (DictionaryEntry entry in _hmStates)
                {
                    if (entry.Value is null || _hmSourceField?.GetValue(entry.Value) is not MethodBase source)
                    {
                        continue;
                    }

                    MethodDetourInfo info = DetourManager.GetDetourInfo(source);
                    using (info.WithLock())
                    {
                        EnsureHookClone(entry.Value);
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MobilePerfMemory] HookMemory restore failed: {ex.Message}");
            }
            finally
            {
                _hmDropped = 0;
            }
        }
    }

    private static void DisposeHookMemoryRebuildHook()
    {
        lock (HookMemGate)
        {
            try
            {
                _hmRebuildHook?.Dispose();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MobilePerfMemory] HookMemory rebuild hook disposal failed: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _hookCloneFailureLogged, 0);
                _hmRebuildHook = null;
                _hmStates = null;
                _hmDropped = 0;
            }
        }
    }

    public static void EnsureHookClone(object state)
    {
        try
        {
            if (_hmRootField is null || _hmCloneIlField is null || _hmRootCloneIlField is null ||
                _hmNoConfigField is null || _hmGraphField is null || _hmGraphHeadField is null || _hmSourceField is null)
            {
                return;
            }

            object? chain = _hmRootField.GetValue(state);
            DynamicMethodDefinition? copy = (_hmCloneIlField.GetValue(state) as DynamicMethodDefinition)
                ?? (chain is null ? null : _hmRootCloneIlField.GetValue(chain) as DynamicMethodDefinition);
            if (copy is null)
            {
                bool hasNoConfig = _hmNoConfigField.GetValue(state) is ICollection list && list.Count > 0;
                bool hasGraph = _hmGraphHeadField.GetValue(_hmGraphField.GetValue(state)) is not null;
                if (!hasNoConfig && !hasGraph)
                {
                    return;
                }

                if (_hmSourceField.GetValue(state) is not MethodBase source)
                {
                    return;
                }

                copy = new DynamicMethodDefinition(source);
            }

            _hmCloneIlField.SetValue(state, copy);
            if (chain is not null && _hmRootCloneIlField.GetValue(chain) is null)
            {
                _hmRootCloneIlField.SetValue(chain, copy);
            }
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref _hookCloneFailureLogged, 1) == 0)
                Console.WriteLine($"[MobilePerfMemory] HookMemory IL clone rebuild failed: {ex}");
        }
    }

    internal sealed class CallbackDisposable : IDisposable
    {
        private Action? _action;

        public CallbackDisposable(Action action) => _action = action;

        public void Dispose() => Interlocked.Exchange(ref _action, null)?.Invoke();
    }
}
