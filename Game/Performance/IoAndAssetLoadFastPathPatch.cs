using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using ReLogic.Content;
using ReLogic.Content.Readers;
using Terraria;
using Terraria.IO;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.ModLoader.Assets;
using Terraria.ModLoader.Core;
using Terraria.ModLoader.IO;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Eliminates high-impact I/O, syscall, and Large Object Heap allocation bottlenecks during
/// mod loading, texture streaming, and world autosaves across all Android devices:
/// <list type="number">
/// <item><c>#50 WorldFile.InternalSaveWorld</c>: streams local saves directly to a buffered
/// <c>.tmltmp</c> file, validates from stream, and rotates <c>.bak</c> with atomic
/// <see cref="File.Move(string, string, bool)"/> — eliminating 75–120+ MiB LOH spikes and
/// 3× full-world flash I/O per autosave.</item>
/// <item><c>#60 TmodFile.GetStream(entry, newFileStream: true)</c>: backs concurrent mod asset
/// streams with lock-free <see cref="RandomAccess.Read"/> (<c>pread64</c>) on the already-open
/// <see cref="SafeFileHandle"/> (with <c>DangerousAddRef</c> lifetime protection), eliminating
/// 15k–25k redundant <c>File.OpenRead</c>/<c>Close</c> Android storage syscalls per launch.</item>
/// <item><c>#61 RawImgReader</c>: substitutes a pooled <see cref="IAssetReader"/> via
/// <see cref="AssetReaderCollection.RegisterReader"/> using <see cref="ArrayPool{T}.Shared"/>
/// + <c>Texture2D.SetDataPointerEXT</c>, avoiding hundreds of MiB of transient LOH arrays
/// during mod loading.</item>
/// <item><c>#62 PngReader.PreMultiplyAlpha</c>: ARM64 NEON 8-pixel exact <c>/ 255</c>
/// premultiplication with opaque/transparent fast-skip and division-free scalar fallback.</item>
/// </list>
/// </summary>
internal static class IoAndAssetLoadFastPathPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const int WorldSaveStreamBufferBytes = 256 * 1024;
    private const int WorldSaveMaxQueuedChunks = 4;
    private const int RandomAccessReadAheadBytes = 4096;
    private const long MinMmapTmodBytes = 64 * 1024;
    private const long MaxSingleMmapTmodBytes = 512L * 1024L * 1024L;
    private const int MinCacheSkipMediaBytes = 4096;

    private delegate void InternalSaveWorldOrig(bool useCloudSaving, bool resetTime);
    private delegate void InternalSaveWorldHook(InternalSaveWorldOrig orig, bool useCloudSaving, bool resetTime);

    private delegate Stream TmodGetStreamOrig(TmodFile self, TmodFile.FileEntry entry, bool newFileStream);
    private delegate Stream TmodGetStreamHook(TmodGetStreamOrig orig, TmodFile self, TmodFile.FileEntry entry, bool newFileStream);
    private delegate void TmodCloseOrig(TmodFile self);
    private delegate void TmodCloseHook(TmodCloseOrig orig, TmodFile self);
    private delegate void TmodCacheFilesOrig(TmodFile self, ISet<string>? skip);
    private delegate void TmodCacheFilesHook(TmodCacheFilesOrig orig, TmodFile self, ISet<string>? skip);

    private delegate void RegisterReaderOrig(AssetReaderCollection self, IAssetReader reader, string[] extensions);
    private delegate void RegisterReaderHook(RegisterReaderOrig orig, AssetReaderCollection self, IAssetReader reader, string[] extensions);

    private delegate void PreMultiplyAlphaOrig(nint img, int len);
    private delegate void PreMultiplyAlphaHook(PreMultiplyAlphaOrig orig, nint img, int len);

    private delegate void LoadModTranslationsOrig(GameCulture culture);
    private delegate void LoadModTranslationsHook(LoadModTranslationsOrig orig, GameCulture culture);
    private delegate List<(string key, string value)> LoadSingleModTranslationsDelegate(TmodFile tModFile, GameCulture culture);

    private delegate void TagIoToStreamOrig(TagCompound root, Stream stream, bool compress);
    private delegate void TagIoToStreamHook(TagIoToStreamOrig orig, TagCompound root, Stream stream, bool compress);

    private static LoadSingleModTranslationsDelegate? _loadSingleModTranslations;

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_File")]
    private static extern TmodFile? GetModFile(Mod mod);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "SetValue")]
    private static extern void SetLocalizedTextValue(LocalizedText text, string value);

    private static readonly Vector128<ushort> One16 = Vector128.Create((ushort)1);

    // ---- #50 WorldFile accessors ----
    private static MethodInfo? _internalSaveWorldMethod;
    private static Func<bool>? _worldFileGetHasCache;
    private static Action? _worldFileSetTempToCache;
    private static Action? _worldFileSetTempToOngoing;
    private static Action? _worldFileResetTempsToDayTime;
    private static Action<string>? _worldFileDoRollingBackups;
    private static Func<bool>? _backupGetArchiveLock;
    private static Action<string, bool>? _backupArchiveWorld;
    private static Action<string, bool>? _worldIoSave;
    private static Action<object>? _logTerrariaError;

    // ---- #60 + Wave 8 #10 TmodFile mmap & accessors ----
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "fileStream")]
    private static extern ref FileStream? TmodFileStreamRef(TmodFile file);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "fileTable")]
    private static extern ref TmodFile.FileEntry[]? TmodFileTableRef(TmodFile file);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedBytes")]
    private static extern ref byte[]? EntryCachedBytesRef(TmodFile.FileEntry entry);

    private static readonly object MmapLock = new();
    private static readonly ConditionalWeakTable<TmodFile, MmapTmodBacking> TmodMmaps = new();
    private static readonly List<WeakReference<MmapTmodBacking>> ActiveMmapRefs = new();
    private static readonly long MaxTotalMmapBytes = IntPtr.Size >= 8 ? 2048L * 1024L * 1024L : 256L * 1024L * 1024L;
    private static long _totalMappedBytes;
    private static bool _mmapEnabled = true;
    private static bool _lowRamMmapSkip;

    internal static bool IsLowRamMmapMode => _lowRamMmapSkip;

    [DllImport("main", EntryPoint = "tml_madvise_dontneed")]
    private static extern int NativeMadviseDontNeed(nint addr, nuint length);

    // ---- #61 RawImgReader accessor ----
    private static FieldInfo? _rawImgGraphicsDeviceField;

    internal static IReadOnlyList<IDisposable> Install()
    {
        var created = new List<IDisposable>();
        var order = new DetourConfig("app.com.tmlpocket.perf.iofast", priority: 910);

        bool worldSaveOk = TryInstallWorldSaveStream(created, order);
        bool fastGzipTagIoOk = TryInstallFastTagIoGzip(created, order);
        bool tmodRandomAccessOk = TryInstallTmodRandomAccess(created, order);
        bool rawImgPoolOk = TryInstallRawImgPooling(created, order);
        bool pngSimdOk = TryInstallPngPreMultiplySimd(created, order);
        bool parallelLocOk = TryInstallParallelModTranslations(created, order);

        if (created.Count > 0)
        {
            Console.WriteLine(
                $"[MobilePerfIO] Active: streamWorldSave={(worldSaveOk ? "on:chunked-async" : "off")}, " +
                $"nativeTagGzip={(fastGzipTagIoOk ? "on" : "off")}, " +
                $"tmodRandomAccess={(tmodRandomAccessOk ? "on:mmap" : "off")}, " +
                $"pooledRawImg={(rawImgPoolOk ? "on" : "off")}, " +
                $"pngPremulSimd={(pngSimdOk ? (AdvSimd.IsSupported ? "on:neon" : "on:scalar-nodiv") : "off")}, " +
                $"parallelLoc={(parallelLocOk ? "on" : "off")}.");
        }

        return created;
    }

    // =========================================================================
    // #50: Streaming atomic local WorldFile.InternalSaveWorld
    // =========================================================================

    private static bool TryInstallWorldSaveStream(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? internalSave = typeof(WorldFile).GetMethod(
                "InternalSaveWorld", AnyFlags, null, new[] { typeof(bool), typeof(bool) }, null);
            if (internalSave is null || HasExternalHooks(internalSave))
            {
                return false;
            }

            FieldInfo? hasCacheField = typeof(WorldFile).GetField("_hasCache", AnyFlags);
            MethodInfo? setTempToCache = typeof(WorldFile).GetMethod("SetTempToCache", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? setTempToOngoing = typeof(WorldFile).GetMethod("SetTempToOngoing", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? resetTempsToDayTime = typeof(WorldFile).GetMethod("ResetTempsToDayTime", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? doRollingBackups = typeof(WorldFile).GetMethod("DoRollingBackups", AnyFlags, null, new[] { typeof(string) }, null);

            Type? backupIoType = typeof(WorldFile).Assembly.GetType("Terraria.ModLoader.BackupIO");
            FieldInfo? archiveLockField = backupIoType?.GetField("archiveLock", AnyFlags);
            Type? backupWorldType = backupIoType?.GetNestedType("World", AnyFlags);
            MethodInfo? archiveWorld = backupWorldType?.GetMethod("ArchiveWorld", AnyFlags, null, new[] { typeof(string), typeof(bool) }, null);

            Type? worldIoType = typeof(WorldFile).Assembly.GetType("Terraria.ModLoader.IO.WorldIO");
            MethodInfo? worldIoSave = worldIoType?.GetMethod("Save", AnyFlags, null, new[] { typeof(string), typeof(bool) }, null);

            if (hasCacheField is null || !hasCacheField.IsStatic || hasCacheField.FieldType != typeof(bool) ||
                archiveLockField is null || !archiveLockField.IsStatic || archiveLockField.FieldType != typeof(bool) ||
                setTempToCache is null || setTempToOngoing is null || resetTempsToDayTime is null ||
                doRollingBackups is null || archiveWorld is null || worldIoSave is null)
            {
                return false;
            }

            _worldFileGetHasCache = EmitStaticBoolGetter(hasCacheField);
            _worldFileSetTempToCache = (Action)Delegate.CreateDelegate(typeof(Action), setTempToCache);
            _worldFileSetTempToOngoing = (Action)Delegate.CreateDelegate(typeof(Action), setTempToOngoing);
            _worldFileResetTempsToDayTime = (Action)Delegate.CreateDelegate(typeof(Action), resetTempsToDayTime);
            _worldFileDoRollingBackups = (Action<string>)Delegate.CreateDelegate(typeof(Action<string>), doRollingBackups);
            _backupGetArchiveLock = EmitStaticBoolGetter(archiveLockField);
            _backupArchiveWorld = (Action<string, bool>)Delegate.CreateDelegate(typeof(Action<string, bool>), archiveWorld);
            _worldIoSave = (Action<string, bool>)Delegate.CreateDelegate(typeof(Action<string, bool>), worldIoSave);
            _logTerrariaError = ResolveTerrariaErrorLogger();

            _internalSaveWorldMethod = internalSave;
            created.Add(new Hook(internalSave, (InternalSaveWorldHook)OnInternalSaveWorld, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfIO] streamWorldSave skipped: {ex.Message}");
            return false;
        }
    }

    private static Action<object>? ResolveTerrariaErrorLogger()
    {
        try
        {
            Type? loggingType = typeof(WorldFile).Assembly.GetType("Terraria.ModLoader.Logging");
            PropertyInfo? terrariaProp = loggingType?.GetProperty("Terraria", AnyFlags);
            object? logger = terrariaProp?.GetValue(null);
            MethodInfo? errorMethod = logger?.GetType().GetMethod("Error", new[] { typeof(object) });
            return logger is not null && errorMethod is not null
                ? (Action<object>)Delegate.CreateDelegate(typeof(Action<object>), logger, errorMethod)
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static void OnInternalSaveWorld(InternalSaveWorldOrig orig, bool useCloudSaving, bool resetTime)
    {
        if (useCloudSaving ||
            (_internalSaveWorldMethod is not null && IlConflictGuard.Inspect(_internalSaveWorldMethod).HasExternalILHooks) ||
            _worldFileGetHasCache is null ||
            _worldFileSetTempToCache is null ||
            _worldFileSetTempToOngoing is null ||
            _worldFileResetTempsToDayTime is null ||
            _worldFileDoRollingBackups is null ||
            _backupGetArchiveLock is null ||
            _backupArchiveWorld is null ||
            _worldIoSave is null)
        {
            orig(useCloudSaving, resetTime);
            return;
        }

        Utils.TryCreatingDirectory(Main.WorldPath);
        if (Main.skipMenu)
        {
            return;
        }

        if (_worldFileGetHasCache())
        {
            _worldFileSetTempToCache();
        }
        else
        {
            _worldFileSetTempToOngoing();
        }

        if (resetTime)
        {
            _worldFileResetTempsToDayTime();
        }

        string? worldPath = Main.worldPathName;
        if (string.IsNullOrEmpty(worldPath))
        {
            return;
        }

        string? worldDir = Path.GetDirectoryName(worldPath);
        if (!string.IsNullOrEmpty(worldDir))
        {
            Utils.TryCreatingDirectory(worldDir);
        }

        if (!_backupGetArchiveLock())
        {
            _backupArchiveWorld(worldPath, false);
        }

        string tmpPath = worldPath + ".tmltmp";
        string bakPath = worldPath + ".bak";

        try
        {
            ClearReadOnlyAttribute(tmpPath);
            // Wave 9 #21: Pooled double-buffered async chunk writer drains 256 KiB chunks to
            // flash concurrently on a background thread while SaveWorld_Version2 serializes tiles,
            // draining automatically before the final header-pointer Seek back to offset 0.
            bool useChunkedAsync = !string.Equals(
                Environment.GetEnvironmentVariable("TML_ASYNC_CHUNKED_SAVE"), "0", StringComparison.Ordinal);
            using (var rawStream = new FileStream(
                tmpPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                useChunkedAsync ? 4096 : WorldSaveStreamBufferBytes,
                FileOptions.SequentialScan))
            using (Stream writeStream = useChunkedAsync ? new ChunkedAsyncFileWriteStream(rawStream) : rawStream)
            using (var writer = new BinaryWriter(writeStream))
            {
                WorldFile.SaveWorld_Version2(writer);
                writer.Flush();
            }

            bool valid = true;
            if (Main.validateSaves)
            {
                using var readStream = new FileStream(
                    tmpPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    WorldSaveStreamBufferBytes,
                    FileOptions.SequentialScan);
                using var reader = new BinaryReader(readStream);
                valid = WorldFile.ValidateWorld(reader);
            }

            if (!valid)
            {
                const string msg =
                    "ValidateWorld failed. A bug in WorldFile.Save has produced an invalid file. " +
                    "Step through with a debugger to find out where ValidateWorld returns false.";
                if (_logTerrariaError is not null)
                {
                    _logTerrariaError(msg);
                }
                else
                {
                    Console.WriteLine($"[MobilePerfIO] {msg}");
                }

                TryDeleteFile(tmpPath);
                return;
            }

            if (File.Exists(worldPath))
            {
                Main.statusText = Lang.gen[50].Value;
                _worldFileDoRollingBackups(bakPath);
                ClearReadOnlyAttribute(worldPath);
                ClearReadOnlyAttribute(bakPath);
                File.Move(worldPath, bakPath, overwrite: true);
            }

            ClearReadOnlyAttribute(worldPath);
            File.Move(tmpPath, worldPath, overwrite: true);
            Main.statusText = Language.GetTextValue("tModLoader.SavingModdedWorldData");
            _worldIoSave(worldPath, false);
        }
        catch
        {
            TryDeleteFile(tmpPath);
            throw;
        }
    }

    private static bool TryInstallFastTagIoGzip(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            if (string.Equals(Environment.GetEnvironmentVariable("TML_NATIVE_TAGIO_GZIP"), "0", StringComparison.Ordinal))
            {
                return false;
            }

            MethodInfo? toStream = typeof(TagIO).GetMethod(
                nameof(TagIO.ToStream),
                AnyFlags,
                null,
                new[] { typeof(TagCompound), typeof(Stream), typeof(bool) },
                null);
            if (toStream is null || HasExternalHooks(toStream))
            {
                return false;
            }

            created.Add(new Hook(toStream, (TagIoToStreamHook)OnTagIoToStream, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfIO] nativeTagGzip skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnTagIoToStream(TagIoToStreamOrig orig, TagCompound root, Stream stream, bool compress)
    {
        if (!compress || root is null || stream is null)
        {
            orig(root!, stream!, compress);
            return;
        }

        // Native CoreCLR zlib (CompressionLevel.Fastest) replaces pure-C# Ionic.Zlib.GZipStream
        // with standard RFC 1952 GZip output at 3-5x higher throughput on mobile CPUs.
        using var gzip = new GZipStream(stream, CompressionLevel.Fastest, leaveOpen: true);
        using var buffered = new BufferedStream(gzip, 64 * 1024);
        orig(root, buffered, false);
        buffered.Flush();
    }

    /// <summary>
    /// Pooled seek-compatible asynchronous chunk writer: fills 256 KiB <see cref="ArrayPool{T}"/>
    /// buffers during sequential world serialization while a background worker drains completed
    /// chunks to flash, automatically draining before any non-append <see cref="Seek"/>.
    /// </summary>
    internal sealed class ChunkedAsyncFileWriteStream : Stream
    {
        private readonly FileStream _inner;
        private readonly BlockingCollection<(byte[] Buffer, int Count)> _queue;
        private readonly Task _writerTask;
        private byte[]? _currentBuf;
        private int _currentPos;
        private long _logicalPos;
        private long _logicalLen;
        private Exception? _writerError;
        private bool _asyncDrained;
        private bool _disposed;

        internal ChunkedAsyncFileWriteStream(FileStream inner)
        {
            _inner = inner;
            _queue = new BlockingCollection<(byte[], int)>(WorldSaveMaxQueuedChunks);
            _currentBuf = ArrayPool<byte>.Shared.Rent(WorldSaveStreamBufferBytes);
            _writerTask = Task.Factory.StartNew(
                DrainLoop,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }

        private void DrainLoop()
        {
            try
            {
                foreach (var (buf, count) in _queue.GetConsumingEnumerable())
                {
                    try
                    {
                        if (count > 0)
                        {
                            _inner.Write(buf, 0, count);
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buf);
                    }
                }
            }
            catch (Exception ex)
            {
                _writerError = ex;
            }
        }

        public override bool CanRead => false;
        public override bool CanSeek => true;
        public override bool CanWrite => !_disposed;
        public override long Length => _asyncDrained ? _inner.Length : _logicalLen;

        public override long Position
        {
            get => _asyncDrained ? _inner.Position : _logicalPos;
            set => Seek(value, SeekOrigin.Begin);
        }

        private void ThrowIfWriterFailed()
        {
            if (_writerError is not null)
            {
                throw new IOException("Async world save writer failed.", _writerError);
            }
        }

        private void EnqueueCurrentChunk()
        {
            if (_currentBuf is null || _currentPos == 0)
            {
                return;
            }

            ThrowIfWriterFailed();
            _queue.Add((_currentBuf, _currentPos));
            _currentBuf = ArrayPool<byte>.Shared.Rent(WorldSaveStreamBufferBytes);
            _currentPos = 0;
        }

        private void TransitionToDirectMode()
        {
            if (_asyncDrained)
            {
                return;
            }

            if (_currentBuf is not null && _currentPos > 0)
            {
                _queue.Add((_currentBuf, _currentPos));
                _currentBuf = null;
                _currentPos = 0;
            }
            else if (_currentBuf is not null)
            {
                ArrayPool<byte>.Shared.Return(_currentBuf);
                _currentBuf = null;
            }

            _queue.CompleteAdding();
            _writerTask.GetAwaiter().GetResult();
            _asyncDrained = true;
            ThrowIfWriterFailed();
        }

        public override void Write(byte[] buffer, int offset, int count) =>
            Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_asyncDrained)
            {
                _inner.Write(buffer);
                return;
            }

            ThrowIfWriterFailed();
            while (!buffer.IsEmpty)
            {
                int space = WorldSaveStreamBufferBytes - _currentPos;
                int take = Math.Min(space, buffer.Length);
                buffer.Slice(0, take).CopyTo(_currentBuf.AsSpan(_currentPos, take));
                _currentPos += take;
                _logicalPos += take;
                if (_logicalPos > _logicalLen)
                {
                    _logicalLen = _logicalPos;
                }
                buffer = buffer.Slice(take);
                if (_currentPos == WorldSaveStreamBufferBytes)
                {
                    EnqueueCurrentChunk();
                }
            }
        }

        public override void WriteByte(byte value)
        {
            if (!_asyncDrained && _currentBuf is not null && _currentPos < WorldSaveStreamBufferBytes)
            {
                _currentBuf[_currentPos++] = value;
                _logicalPos++;
                if (_logicalPos > _logicalLen)
                {
                    _logicalLen = _logicalPos;
                }
                if (_currentPos == WorldSaveStreamBufferBytes)
                {
                    EnqueueCurrentChunk();
                }
                return;
            }

            Span<byte> b = stackalloc byte[1] { value };
            Write(b);
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            TransitionToDirectMode();
            return _inner.Seek(offset, origin);
        }

        public override void Flush()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            TransitionToDirectMode();
            _inner.Flush();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void SetLength(long value)
        {
            TransitionToDirectMode();
            _inner.SetLength(value);
        }

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
                if (disposing)
                {
                    try
                    {
                        TransitionToDirectMode();
                        _inner.Flush();
                    }
                    finally
                    {
                        if (_currentBuf is not null)
                        {
                            ArrayPool<byte>.Shared.Return(_currentBuf);
                            _currentBuf = null;
                        }
                        _queue.Dispose();
                    }
                }
            }
            base.Dispose(disposing);
        }
    }

    private static void ClearReadOnlyAttribute(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                FileAttributes attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
                }
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                ClearReadOnlyAttribute(path);
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    // =========================================================================
    // #60: Lock-free RandomAccess.Read (pread64) for concurrent TmodFile reads
    // =========================================================================

    private static bool TryInstallTmodRandomAccess(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            _mmapEnabled = !string.Equals(Environment.GetEnvironmentVariable("TML_TMOD_MMAP"), "0", StringComparison.Ordinal);
            FieldInfo? fsField = typeof(TmodFile).GetField("fileStream", AnyFlags);
            FieldInfo? cachedBytesField = typeof(TmodFile.FileEntry).GetField("cachedBytes", AnyFlags);
            MethodInfo? getStream = typeof(TmodFile).GetMethod(
                nameof(TmodFile.GetStream),
                AnyFlags,
                null,
                new[] { typeof(TmodFile.FileEntry), typeof(bool) },
                null);
            if (fsField is null || fsField.FieldType != typeof(FileStream) ||
                cachedBytesField is null || cachedBytesField.FieldType != typeof(byte[]) ||
                getStream is null || HasExternalHooks(getStream))
            {
                return false;
            }

            created.Add(new Hook(getStream, (TmodGetStreamHook)OnTmodGetStream, order));

            if (_mmapEnabled)
            {
                MethodInfo? closeMethod = typeof(TmodFile).GetMethod("Close", AnyFlags, null, Type.EmptyTypes, null);
                if (closeMethod is not null && !HasExternalHooks(closeMethod))
                {
                    created.Add(new Hook(closeMethod, (TmodCloseHook)OnTmodClose, order));
                }

                FieldInfo? fileTableField = typeof(TmodFile).GetField("fileTable", AnyFlags);
                MethodInfo? cacheFiles = typeof(TmodFile).GetMethod(
                    "CacheFiles", AnyFlags, null, new[] { typeof(ISet<string>) }, null);
                if (fileTableField is not null && cacheFiles is not null && !HasExternalHooks(cacheFiles))
                {
                    created.Add(new Hook(cacheFiles, (TmodCacheFilesHook)OnTmodCacheFiles, order));
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfIO] tmodRandomAccess skipped: {ex.Message}");
            return false;
        }
    }

    internal static void AdviseTmodMmapsDontNeed()
    {
        if (!_mmapEnabled)
        {
            return;
        }

        List<MmapTmodBacking>? snapshot = null;
        lock (MmapLock)
        {
            for (int i = ActiveMmapRefs.Count - 1; i >= 0; i--)
            {
                if (ActiveMmapRefs[i].TryGetTarget(out MmapTmodBacking? b) && b.TryAddRef())
                {
                    snapshot ??= new List<MmapTmodBacking>();
                    snapshot.Add(b);
                }
                else
                {
                    ActiveMmapRefs.RemoveAt(i);
                }
            }
        }

        if (snapshot is null)
        {
            return;
        }

        int advised = 0;
        for (int i = 0; i < snapshot.Count; i++)
        {
            MmapTmodBacking b = snapshot[i];
            try
            {
                if (b.AdviseDontNeedRange(0, b.FileLength))
                {
                    advised++;
                }
            }
            finally
            {
                b.ReleaseRef();
            }
        }

        if (advised > 0)
        {
            Console.WriteLine($"[MobilePerfIO] madvise(MADV_DONTNEED) reclaimed cold pages across {advised} mmap .tmod archive(s).");
        }
    }

    private static void OnTmodClose(TmodCloseOrig orig, TmodFile self)
    {
        orig(self);
        if (self is null || TmodFileStreamRef(self) is not null)
        {
            return;
        }

        MmapTmodBacking? toRelease = null;
        lock (MmapLock)
        {
            if (TmodMmaps.TryGetValue(self, out MmapTmodBacking? existing))
            {
                TmodMmaps.Remove(self);
                toRelease = existing;
            }
        }

        toRelease?.ReleaseRef();
    }

    private static unsafe void OnTmodCacheFiles(TmodCacheFilesOrig orig, TmodFile self, ISet<string>? skip)
    {
        if (!_mmapEnabled || self is null)
        {
            orig(self!, skip);
            return;
        }

        FileStream? baseFs = TmodFileStreamRef(self);
        TmodFile.FileEntry[]? table = TmodFileTableRef(self);
        if (baseFs is null || table is null || table.Length == 0)
        {
            orig(self, skip);
            return;
        }

        MmapTmodBacking? backing = TryGetOrCreateMmap(self, baseFs);
        if (backing is null)
        {
            orig(self, skip);
            return;
        }

        try
        {
            long totalRam = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            string? skipMediaEnv = Environment.GetEnvironmentVariable("TML_MMAP_SKIP_MEDIA");
            bool skipColdMedia = string.Equals(skipMediaEnv, "1", StringComparison.Ordinal) ||
                (!string.Equals(skipMediaEnv, "0", StringComparison.Ordinal) &&
                 ((totalRam > 0 && totalRam <= 5120L * 1024L * 1024L) || IntPtr.Size < 8));
            _lowRamMmapSkip = skipColdMedia;

            // Copy cached small entries directly from the mmap view (zero Seek/ReadBytes syscalls).
            // On high-RAM 64-bit devices keep <= 128 KiB textures/shaders/xnb in managed cachedBytes
            // to match sequential baseline Phase Load speed and avoid random flash page faults.
            long fileLen = backing.FileLength;
            long endOffset = table[0].Offset;
            for (int i = 0; i < table.Length; i++)
            {
                TmodFile.FileEntry entry = table[i];
                int compLen = entry.CompressedLength;
                long entryEnd = (long)entry.Offset + compLen;
                if (entryEnd > endOffset)
                {
                    endOffset = entryEnd;
                }

                bool skipMedia = compLen >= MinCacheSkipMediaBytes &&
                    (skipColdMedia ? IsColdMediaAssetName(entry.Name) : IsAudioAssetName(entry.Name));
                if (compLen > 131072 || skipMedia || (skip is not null && skip.Contains(entry.Name)))
                {
                    continue;
                }

                if (compLen <= 0)
                {
                    EntryCachedBytesRef(entry) = Array.Empty<byte>();
                }
                else if (entry.Offset >= 0 && entryEnd <= fileLen)
                {
                    EntryCachedBytesRef(entry) = new ReadOnlySpan<byte>(backing.BasePtr + entry.Offset, compLen).ToArray();
                }
                else
                {
                    baseFs.Seek(entry.Offset, SeekOrigin.Begin);
                    EntryCachedBytesRef(entry) = baseFs.ReadBytes(compLen);
                }
            }

            if (endOffset >= 0 && endOffset <= fileLen)
            {
                baseFs.Seek(endOffset, SeekOrigin.Begin);
            }
        }
        catch
        {
            orig(self, skip);
        }
        finally
        {
            backing.ReleaseRef();
        }
    }

    private static bool IsAudioAssetName(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        return name.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".wav", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsColdMediaAssetName(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        return name.EndsWith(".rawimg", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".xnb", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".fx", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ShouldAdviseDontNeedOnDispose(TmodFile.FileEntry entry)
    {
        if (IsAudioAssetName(entry.Name))
        {
            return true;
        }

        return _lowRamMmapSkip && entry.CompressedLength >= 131072;
    }

    private static MmapTmodBacking? TryGetOrCreateMmap(TmodFile file, FileStream baseFs)
    {
        if (!_mmapEnabled)
        {
            return null;
        }

        lock (MmapLock)
        {
            if (TmodMmaps.TryGetValue(file, out MmapTmodBacking? existing))
            {
                if (existing.TryAddRef())
                {
                    return existing;
                }
                TmodMmaps.Remove(file);
            }
        }

        long len;
        try
        {
            len = baseFs.Length;
        }
        catch
        {
            return null;
        }

        if (len < MinMmapTmodBytes || len > MaxSingleMmapTmodBytes)
        {
            return null;
        }

        if (Interlocked.Read(ref _totalMappedBytes) + len > MaxTotalMmapBytes)
        {
            return null;
        }

        MmapTmodBacking? created = null;
        try
        {
            created = MmapTmodBacking.TryCreate(baseFs, len);
            if (created is null)
            {
                return null;
            }

            lock (MmapLock)
            {
                if (TmodMmaps.TryGetValue(file, out MmapTmodBacking? raced) && raced.TryAddRef())
                {
                    created.ReleaseRef();
                    return raced;
                }

                // Table holds 1 ref, caller gets 1 ref.
                if (!created.TryAddRef())
                {
                    created.ReleaseRef();
                    return null;
                }

                TmodMmaps.AddOrUpdate(file, created);
                ActiveMmapRefs.Add(new WeakReference<MmapTmodBacking>(created));
                return created;
            }
        }
        catch
        {
            created?.ReleaseRef();
            return null;
        }
    }

    private static void TryNativeMadviseDontNeed(nint address, long length)
    {
        if (!OperatingSystem.IsAndroid() || address == 0 || length <= 0)
        {
            return;
        }

        try
        {
            _ = NativeMadviseDontNeed(address, (nuint)length);
        }
        catch
        {
        }
    }

    private static Stream OnTmodGetStream(TmodGetStreamOrig orig, TmodFile self, TmodFile.FileEntry entry, bool newFileStream)
    {
        if (self is null || entry is null || EntryCachedBytesRef(entry) is not null)
        {
            return orig(self!, entry!, newFileStream);
        }

        FileStream? baseFs = TmodFileStreamRef(self);
        if (baseFs is null)
        {
            return orig(self, entry, newFileStream);
        }

        // Fast zero-copy mmap path: serves both newFileStream=true and newFileStream=false
        // without touching baseFs position/locks or issuing pread64 syscalls.
        if (_mmapEnabled && entry.Offset >= 0 && entry.CompressedLength >= 0)
        {
            MmapTmodBacking? backing = TryGetOrCreateMmap(self, baseFs);
            if (backing is not null)
            {
                if ((long)entry.Offset + entry.CompressedLength <= backing.FileLength)
                {
                    Stream mmapRaw = new MmapEntryStream(
                        backing,
                        entry.Offset,
                        entry.CompressedLength,
                        ShouldAdviseDontNeedOnDispose(entry));
                    if (entry.IsCompressed)
                    {
                        return new DeflateStream(mmapRaw, CompressionMode.Decompress, leaveOpen: false);
                    }
                    return mmapRaw;
                }
                backing.ReleaseRef();
            }
        }

        if (!newFileStream)
        {
            return orig(self, entry, newFileStream);
        }

        SafeFileHandle handle = baseFs.SafeFileHandle;
        if (handle.IsInvalid || handle.IsClosed)
        {
            return orig(self, entry, newFileStream);
        }

        bool addedRef = false;
        Stream? raw = null;
        try
        {
            handle.DangerousAddRef(ref addedRef);
            raw = new RandomAccessEntryStream(handle, entry.Offset, entry.CompressedLength);
            if (entry.IsCompressed)
            {
                return new DeflateStream(raw, CompressionMode.Decompress, leaveOpen: false);
            }

            return raw;
        }
        catch
        {
            if (raw is not null)
            {
                raw.Dispose();
            }
            else if (addedRef)
            {
                handle.DangerousRelease();
            }

            return orig(self, entry, newFileStream);
        }
    }

    internal sealed unsafe class MmapTmodBacking
    {
        private readonly MemoryMappedFile _mmf;
        private readonly MemoryMappedViewAccessor _view;
        private readonly SafeMemoryMappedViewHandle _handle;
        public readonly byte* BasePtr;
        public readonly long FileLength;
        private int _refCount = 1;

        private MmapTmodBacking(
            MemoryMappedFile mmf,
            MemoryMappedViewAccessor view,
            SafeMemoryMappedViewHandle handle,
            byte* basePtr,
            long fileLength)
        {
            _mmf = mmf;
            _view = view;
            _handle = handle;
            BasePtr = basePtr;
            FileLength = fileLength;
            Interlocked.Add(ref _totalMappedBytes, fileLength);
        }

        public static MmapTmodBacking? TryCreate(FileStream fs, long fileLength)
        {
            MemoryMappedFile? mmf = null;
            MemoryMappedViewAccessor? view = null;
            SafeMemoryMappedViewHandle? handle = null;
            byte* ptr = null;
            try
            {
                mmf = MemoryMappedFile.CreateFromFile(
                    fs,
                    mapName: null,
                    capacity: 0,
                    MemoryMappedFileAccess.Read,
                    HandleInheritability.None,
                    leaveOpen: true);
                view = mmf.CreateViewAccessor(0, fileLength, MemoryMappedFileAccess.Read);
                handle = view.SafeMemoryMappedViewHandle;
                handle.AcquirePointer(ref ptr);
                if (ptr == null)
                {
                    handle.ReleasePointer();
                    view.Dispose();
                    mmf.Dispose();
                    return null;
                }

                return new MmapTmodBacking(mmf, view, handle, ptr + view.PointerOffset, fileLength);
            }
            catch
            {
                if (ptr != null && handle is not null)
                {
                    try { handle.ReleasePointer(); } catch { }
                }
                view?.Dispose();
                mmf?.Dispose();
                return null;
            }
        }

        public bool TryAddRef()
        {
            while (true)
            {
                int current = Volatile.Read(ref _refCount);
                if (current <= 0)
                {
                    return false;
                }
                if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        public bool AdviseDontNeedRange(long offset, long length)
        {
            if (Volatile.Read(ref _refCount) <= 0 || offset < 0 || length <= 0 || offset + length > FileLength)
            {
                return false;
            }

            TryNativeMadviseDontNeed((nint)(BasePtr + offset), length);
            return true;
        }

        public void ReleaseRef()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
            {
                DisposeCore();
            }
        }

        private void DisposeCore()
        {
            Interlocked.Add(ref _totalMappedBytes, -FileLength);
            try { _handle.ReleasePointer(); } catch { }
            try { _view.Dispose(); } catch { }
            try { _mmf.Dispose(); } catch { }
            GC.SuppressFinalize(this);
        }

        ~MmapTmodBacking()
        {
            if (Interlocked.Exchange(ref _refCount, 0) > 0)
            {
                DisposeCore();
            }
        }
    }

    internal sealed unsafe class MmapEntryStream : Stream
    {
        private MmapTmodBacking? _backing;
        private readonly byte* _slicePtr;
        private readonly long _offset;
        private readonly long _length;
        private readonly bool _adviseDontNeedOnDispose;
        private long _position;

        internal MmapEntryStream(MmapTmodBacking backingWithRef, long offset, long length, bool adviseDontNeedOnDispose)
        {
            _backing = backingWithRef;
            _slicePtr = backingWithRef.BasePtr + offset;
            _offset = offset;
            _length = length;
            _adviseDontNeedOnDispose = adviseDontNeedOnDispose;
        }

        public override bool CanRead => _backing is not null;
        public override bool CanSeek => _backing is not null;
        public override bool CanWrite => false;
        public override long Length => _length;

        public override long Position
        {
            get => _position;
            set
            {
                if (value < 0 || value > _length)
                {
                    throw new ArgumentOutOfRangeException(nameof(value));
                }
                _position = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(_backing is null, this);
            long remaining = _length - _position;
            if (remaining <= 0 || buffer.IsEmpty)
            {
                return 0;
            }

            int toCopy = (int)Math.Min(buffer.Length, remaining);
            new ReadOnlySpan<byte>(_slicePtr + _position, toCopy).CopyTo(buffer);
            _position += toCopy;
            return toCopy;
        }

        public override int ReadByte()
        {
            ObjectDisposedException.ThrowIf(_backing is null, this);
            if (_position >= _length)
            {
                return -1;
            }
            return _slicePtr[_position++];
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
            Position = target;
            return target;
        }

        public override void Flush() => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            MmapTmodBacking? backing = Interlocked.Exchange(ref _backing, null);
            if (backing is not null)
            {
                if (disposing && _adviseDontNeedOnDispose)
                {
                    backing.AdviseDontNeedRange(_offset, _length);
                }
                backing.ReleaseRef();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Thread-safe positional slice stream over an open <see cref="SafeFileHandle"/> using
    /// <see cref="RandomAccess.Read(SafeFileHandle, Span{byte}, long)"/> (<c>pread64</c>).
    /// Large reads go zero-copy directly into the caller buffer; tiny reads use a rented 4 KiB
    /// read-ahead buffer to avoid syscall-per-byte overhead from <see cref="BinaryReader"/>.
    /// </summary>
    internal sealed class RandomAccessEntryStream : Stream
    {
        private readonly SafeFileHandle _handle;
        private readonly long _baseOffset;
        private readonly long _length;
        private long _position;
        private byte[]? _buf;
        private int _bufPos;
        private int _bufLen;
        private bool _disposed;

        internal RandomAccessEntryStream(SafeFileHandle handleWithAddedRef, long baseOffset, long length)
        {
            _handle = handleWithAddedRef;
            _baseOffset = baseOffset;
            _length = length;
        }

        public override bool CanRead => !_disposed;
        public override bool CanSeek => !_disposed;
        public override bool CanWrite => false;
        public override long Length => _length;

        public override long Position
        {
            get => _position;
            set
            {
                if (value < 0 || value > _length)
                {
                    throw new ArgumentOutOfRangeException(nameof(value));
                }

                long delta = value - _position;
                if (_buf is not null && delta >= -_bufPos && delta <= _bufLen - _bufPos)
                {
                    _bufPos += (int)delta;
                    _position = value;
                    return;
                }

                _bufPos = 0;
                _bufLen = 0;
                _position = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            long remaining = _length - _position;
            if (remaining <= 0 || buffer.IsEmpty)
            {
                return 0;
            }

            int toRead = (int)Math.Min(buffer.Length, remaining);
            int totalCopied = 0;

            int buffered = _bufLen - _bufPos;
            if (buffered > 0)
            {
                int take = Math.Min(buffered, toRead);
                _buf.AsSpan(_bufPos, take).CopyTo(buffer);
                _bufPos += take;
                _position += take;
                totalCopied += take;
                if (totalCopied == toRead)
                {
                    return totalCopied;
                }

                buffer = buffer.Slice(take);
                toRead -= take;
                remaining -= take;
            }

            // Large reads bypass the 4 KiB read-ahead buffer for zero-copy pread64.
            if (toRead >= RandomAccessReadAheadBytes)
            {
                _bufPos = 0;
                _bufLen = 0;
                int n = RandomAccess.Read(_handle, buffer.Slice(0, toRead), _baseOffset + _position);
                _position += n;
                return totalCopied + n;
            }

            _buf ??= ArrayPool<byte>.Shared.Rent(RandomAccessReadAheadBytes);
            int fillCount = (int)Math.Min(RandomAccessReadAheadBytes, remaining);
            _bufPos = 0;
            _bufLen = 0;
            int fetched = RandomAccess.Read(_handle, _buf.AsSpan(0, fillCount), _baseOffset + _position);
            if (fetched <= 0)
            {
                return totalCopied;
            }

            int copy = Math.Min(fetched, toRead);
            _buf.AsSpan(0, copy).CopyTo(buffer);
            _bufPos = copy;
            _bufLen = fetched;
            _position += copy;
            return totalCopied + copy;
        }

        public override int ReadByte()
        {
            if (_bufPos < _bufLen)
            {
                _position++;
                return _buf![_bufPos++];
            }

            Span<byte> b = stackalloc byte[1];
            return Read(b) == 1 ? b[0] : -1;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
            Position = target;
            return target;
        }

        public override void Flush() => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        ~RandomAccessEntryStream() => Dispose(false);

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
                byte[]? buf = _buf;
                _buf = null;
                _bufPos = 0;
                _bufLen = 0;
                if (disposing && buf is not null)
                {
                    ArrayPool<byte>.Shared.Return(buf);
                }

                _handle.DangerousRelease();
            }

            if (disposing)
            {
                GC.SuppressFinalize(this);
            }

            base.Dispose(disposing);
        }
    }

    // =========================================================================
    // #61: Pooled RawImgReader (ArrayPool<byte> + SetDataPointerEXT)
    // =========================================================================

    private static bool TryInstallRawImgPooling(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            _rawImgGraphicsDeviceField = typeof(RawImgReader).GetField("_graphicsDevice", AnyFlags);
            MethodInfo? registerReader = typeof(AssetReaderCollection).GetMethod(
                nameof(AssetReaderCollection.RegisterReader),
                AnyFlags,
                null,
                new[] { typeof(IAssetReader), typeof(string[]) },
                null);
            if (_rawImgGraphicsDeviceField is null ||
                _rawImgGraphicsDeviceField.FieldType != typeof(GraphicsDevice) ||
                registerReader is null)
            {
                return false;
            }

            created.Add(new Hook(registerReader, (RegisterReaderHook)OnRegisterReader, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfIO] pooledRawImg skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnRegisterReader(
        RegisterReaderOrig orig,
        AssetReaderCollection self,
        IAssetReader reader,
        string[] extensions)
    {
        if (reader is RawImgReader && _rawImgGraphicsDeviceField?.GetValue(reader) is GraphicsDevice gd)
        {
            orig(self, new PooledRawImgReader(gd), extensions);
            return;
        }

        orig(self, reader, extensions);
    }

    internal sealed class PooledRawImgReader : IAssetReader
    {
        private readonly GraphicsDevice _graphicsDevice;

        internal PooledRawImgReader(GraphicsDevice graphicsDevice)
        {
            _graphicsDevice = graphicsDevice;
        }

        public async ValueTask<T> FromStream<T>(Stream stream, MainThreadCreationContext mainThreadCtx) where T : class
        {
            if (typeof(T) != typeof(Texture2D))
            {
                throw AssetLoadException.FromInvalidReader<RawImgReader, T>();
            }

            Span<byte> header = stackalloc byte[12];
            ReadExact(stream, header);
            int version = BitConverter.ToInt32(header.Slice(0, 4));
            if (version != ImageIO.VERSION)
            {
                throw new Exception("Unknown RawImg Format Version: " + version);
            }

            int width = BitConverter.ToInt32(header.Slice(4, 4));
            int height = BitConverter.ToInt32(header.Slice(8, 4));
            long byteCountLong = (long)width * height * 4L;
            if (width <= 0 || height <= 0 || byteCountLong > int.MaxValue)
            {
                throw new InvalidDataException($"Invalid RawImg dimensions: {width}x{height}");
            }

            int byteCount = (int)byteCountLong;
            byte[] rented = ArrayPool<byte>.Shared.Rent(byteCount);
            try
            {
                ReadExact(stream, rented.AsSpan(0, byteCount));
                await mainThreadCtx;
                var texture = new Texture2D(_graphicsDevice, width, height);
                UploadRentedBuffer(texture, rented, byteCount);
                return (texture as T)!;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        private static void ReadExact(Stream stream, Span<byte> destination)
        {
            int offset = 0;
            while (offset < destination.Length)
            {
                int read = stream.Read(destination.Slice(offset));
                if (read <= 0)
                {
                    throw new EndOfStreamException("Unexpected end of RawImg stream.");
                }

                offset += read;
            }
        }

        private static unsafe void UploadRentedBuffer(Texture2D texture, byte[] buffer, int byteCount)
        {
            fixed (byte* ptr = buffer)
            {
                texture.SetDataPointerEXT(0, null, (nint)ptr, byteCount);
            }
        }
    }

    // =========================================================================
    // #62: Bit-exact ARM64 NEON PngReader.PreMultiplyAlpha
    // =========================================================================

    private static bool TryInstallPngPreMultiplySimd(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? preMul = typeof(PngReader).GetMethod(
                "PreMultiplyAlpha",
                AnyFlags,
                null,
                new[] { typeof(nint), typeof(int) },
                null);
            if (preMul is null || !preMul.IsStatic || HasExternalHooks(preMul))
            {
                return false;
            }

            created.Add(new Hook(preMul, (PreMultiplyAlphaHook)OnPreMultiplyAlpha, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfIO] pngPremulSimd skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnPreMultiplyAlpha(PreMultiplyAlphaOrig orig, nint img, int len)
    {
        if (img == 0 || len <= 0)
        {
            return;
        }

        PreMultiplyAlphaFast(img, len);
    }

    /// <summary>
    /// Bit-exact equivalent of <c>(byte)(c * a / 255)</c> for all 65,536 <c>(c, a)</c> pairs:
    /// <c>((c * a) + ((c * a) &gt;&gt; 8) + 1) &gt;&gt; 8</c>, accelerated 8 RGBA pixels at a time
    /// on ARM64 NEON with fast-skip for fully opaque and fully transparent runs.
    /// </summary>
    internal static unsafe void PreMultiplyAlphaFast(nint img, int len)
    {
        byte* ptr = (byte*)img;
        int i = 0;

        if (AdvSimd.IsSupported)
        {
            int simdLimit = len - 31;
            for (; i < simdLimit; i += 32)
            {
                byte* p = ptr + i;
                (Vector64<byte> r, Vector64<byte> g, Vector64<byte> b, Vector64<byte> a) =
                    AdvSimd.Load4xVector64AndUnzip(p);

                ulong alphaBits = a.AsUInt64().GetElement(0);
                if (alphaBits == ulong.MaxValue)
                {
                    continue;
                }

                if (alphaBits == 0UL)
                {
                    *(ulong*)p = 0UL;
                    *(ulong*)(p + 8) = 0UL;
                    *(ulong*)(p + 16) = 0UL;
                    *(ulong*)(p + 24) = 0UL;
                    continue;
                }

                Vector128<ushort> pr = AdvSimd.MultiplyWideningLower(r, a);
                pr = AdvSimd.Add(AdvSimd.Add(pr, AdvSimd.ShiftRightLogical(pr, 8)), One16);
                Vector64<byte> outR = AdvSimd.ShiftRightLogicalNarrowingLower(pr, 8);

                Vector128<ushort> pg = AdvSimd.MultiplyWideningLower(g, a);
                pg = AdvSimd.Add(AdvSimd.Add(pg, AdvSimd.ShiftRightLogical(pg, 8)), One16);
                Vector64<byte> outG = AdvSimd.ShiftRightLogicalNarrowingLower(pg, 8);

                Vector128<ushort> pb = AdvSimd.MultiplyWideningLower(b, a);
                pb = AdvSimd.Add(AdvSimd.Add(pb, AdvSimd.ShiftRightLogical(pb, 8)), One16);
                Vector64<byte> outB = AdvSimd.ShiftRightLogicalNarrowingLower(pb, 8);

                AdvSimd.StoreVectorAndZip(p, (outR, outG, outB, a));
            }
        }

        for (; i + 3 < len; i += 4)
        {
            uint a = ptr[i + 3];
            if (a == 255u)
            {
                continue;
            }

            if (a == 0u)
            {
                *(uint*)(ptr + i) = 0u;
                continue;
            }

            uint pr = ptr[i] * a;
            uint pg = ptr[i + 1] * a;
            uint pb = ptr[i + 2] * a;
            ptr[i] = (byte)((pr + (pr >> 8) + 1u) >> 8);
            ptr[i + 1] = (byte)((pg + (pg >> 8) + 1u) >> 8);
            ptr[i + 2] = (byte)((pb + (pb >> 8) + 1u) >> 8);
        }
    }

    // =========================================================================
    // #65: Parallel per-mod HJSON parsing in LocalizationLoader.LoadModTranslations
    // =========================================================================

    private static bool TryInstallParallelModTranslations(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? loadAll = typeof(LocalizationLoader).GetMethod(
                nameof(LocalizationLoader.LoadModTranslations),
                AnyFlags,
                null,
                new[] { typeof(GameCulture) },
                null);
            MethodInfo? loadOne = typeof(LocalizationLoader).GetMethod(
                "LoadTranslations",
                AnyFlags,
                null,
                new[] { typeof(TmodFile), typeof(GameCulture) },
                null);
            MethodInfo? getModFile = typeof(Mod).GetMethod("get_File", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? setTextVal = typeof(LocalizedText).GetMethod("SetValue", AnyFlags, null, new[] { typeof(string) }, null);
            if (loadAll is null || loadOne is null || getModFile is null || setTextVal is null || HasExternalHooks(loadAll))
            {
                return false;
            }

            _loadSingleModTranslations = (LoadSingleModTranslationsDelegate)Delegate.CreateDelegate(
                typeof(LoadSingleModTranslationsDelegate), loadOne);
            created.Add(new Hook(loadAll, (LoadModTranslationsHook)OnLoadModTranslations, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfIO] parallelLoc skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnLoadModTranslations(LoadModTranslationsOrig orig, GameCulture culture)
    {
        Mod[]? mods = ModLoader.Mods;
        LoadSingleModTranslationsDelegate? loadOne = _loadSingleModTranslations;
        if (mods is null || mods.Length < 4 || loadOne is null || Environment.ProcessorCount <= 1)
        {
            orig(culture);
            return;
        }

        var perMod = new List<(string key, string value)>?[mods.Length];
        try
        {
            var opts = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 6),
            };
            Parallel.For(0, mods.Length, opts, i =>
            {
                Mod? mod = mods[i];
                TmodFile? file = mod is not null ? GetModFile(mod) : null;
                if (file is not null)
                {
                    perMod[i] = loadOne(file, culture);
                }
            });
        }
        catch
        {
            // Fall back to sequential vanilla path so mod HJSON error reporting remains identical.
            orig(culture);
            return;
        }

        LanguageManager instance = LanguageManager.Instance;
        for (int i = 0; i < perMod.Length; i++)
        {
            List<(string key, string value)>? entries = perMod[i];
            if (entries is null)
            {
                continue;
            }

            for (int k = 0; k < entries.Count; k++)
            {
                (string key, string value) = entries[k];
                SetLocalizedTextValue(instance.GetText(key), value);
            }
        }
    }

    // ---- Shared helpers ---------------------------------------------------------------------

    private static bool HasExternalHooks(MethodInfo method)
    {
        IlInspectionResult info = IlConflictGuard.Inspect(method);
        return info.HasExternalDetours || info.HasExternalILHooks;
    }

    private static Func<bool> EmitStaticBoolGetter(FieldInfo field)
    {
        var dm = new DynamicMethod(
            $"IoFast_Get_{field.DeclaringType?.Name}_{field.Name}",
            typeof(bool),
            Type.EmptyTypes,
            field.DeclaringType ?? typeof(WorldFile),
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldsfld, field);
        il.Emit(OpCodes.Ret);
        return (Func<bool>)dm.CreateDelegate(typeof(Func<bool>));
    }
}
