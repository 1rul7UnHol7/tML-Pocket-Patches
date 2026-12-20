using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework.Content;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using ReLogic.Content;
using ReLogic.Content.Sources;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;

namespace MobileLauncher.Patches.Performance.PerfFixes;

/// <summary>
/// Mobile-tuned port of PerformanceFixes' <c>TextureAhead</c>:
/// pre-decompresses nearby vanilla <c>.xnb</c> textures in the background (LZX -> raw XNB stream)
/// with a bounded 24 MiB RAM cap, max 2 concurrent background tasks, and header-only validation
/// (no GLES/Vulkan GPU readback stalls).
/// </summary>
internal static class TextureAheadPatch
{
    private const long MobileBudgetBytes = 24L * 1024L * 1024L;
    private const long ConserveBudgetBytes = 8L * 1024L * 1024L;
    private const int MaxConcurrentUnpacks = 2;
    private const int MarginTiles = 48;
    private const float UnderworldMargin = 1920f;
    private const int ColsPerTick = 8;
    private const int EntityEveryTicks = 6;
    private static readonly long ExpiryTicks = Stopwatch.Frequency * 20;
    private static long _budgetBytes = MobileBudgetBytes;

    internal static long ResolveBudgetBytes(string? performanceProfile, string? conserveMemoryEnv)
    {
        if (string.Equals(performanceProfile, "power-saving", StringComparison.OrdinalIgnoreCase))
            return ConserveBudgetBytes;
        if (int.TryParse(conserveMemoryEnv, out int conserve) && conserve >= 7)
            return ConserveBudgetBytes;
        return MobileBudgetBytes;
    }

    private sealed class Unpacked
    {
        public required byte[] Bytes;
        public required int Length;
        public required int AccountedBytes;
        public required bool Pooled;
        public XnaDirectContentSource? Source;
        public Asset<Texture2D>? Asset;
        public long At;
    }

    private delegate Stream OpenOrig(XnaDirectContentSource self, string fullAssetName);
    private delegate Stream OpenHook(OpenOrig orig, XnaDirectContentSource self, string fullAssetName);

    private static readonly ConcurrentDictionary<string, Unpacked> Ready = new();
    private static readonly ConcurrentDictionary<string, byte> Pending = new();
    private static readonly HashSet<string> Skipped = new();

    private static Func<IContentSource[]>? _sources;
    private static Func<int, object>? _createDecoder;
    private static Action<object, Stream, int, Stream, int>? _decompressBlock;
    private static bool[] _tileWanted = Array.Empty<bool>();
    private static bool[] _wallWanted = Array.Empty<bool>();
    private static int _tilesRemaining;
    private static int _wallsRemaining;
    private static long _heldBytes;
    private static int _sessionGeneration;
    private static int _activeWorkers;
    private static int _scanCol;
    private static int _lastLeft = -1;
    private static int _lastRight = -1;
    private static int _lastTop = -1;
    private static int _lastBottom = -1;
    private static bool _windowComplete;
    private static int _ticks;
    private static volatile bool _active;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var created = new List<IDisposable>();
        if (Main.dedServ || !config.BackgroundXnbPreload || Main.Assets is not AssetRepository repository)
        {
            Reset();
            return created;
        }

        try
        {
            MethodInfo? getSources = typeof(AssetRepository)
                .GetProperty("_sources", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.GetGetMethod(nonPublic: true);
            MethodInfo? open = typeof(XnaDirectContentSource).GetMethod("OpenStream", new[] { typeof(string) });
            Type? decoder = typeof(ContentManager).Assembly.GetType("Microsoft.Xna.Framework.Content.LzxDecoder");
            ConstructorInfo? makeDecoder = decoder?.GetConstructor(new[] { typeof(int) });
            MethodInfo? decompress = decoder?.GetMethod("Decompress", new[] { typeof(Stream), typeof(int), typeof(Stream), typeof(int) });

            if (getSources is null || getSources.ReturnType != typeof(IContentSource[]) ||
                open is null || open.ReturnType != typeof(Stream) ||
                decoder is null || makeDecoder is null || decompress is null)
            {
                Reset();
                return created;
            }

            ParameterExpression pBits = Expression.Parameter(typeof(int), "windowBits");
            _createDecoder = Expression.Lambda<Func<int, object>>(
                Expression.Convert(Expression.New(makeDecoder, pBits), typeof(object)),
                pBits).Compile();

            ParameterExpression pDec = Expression.Parameter(typeof(object), "decoder");
            ParameterExpression pIn = Expression.Parameter(typeof(Stream), "inData");
            ParameterExpression pInLen = Expression.Parameter(typeof(int), "inLen");
            ParameterExpression pOut = Expression.Parameter(typeof(Stream), "outData");
            ParameterExpression pOutLen = Expression.Parameter(typeof(int), "outLen");
            _decompressBlock = Expression.Lambda<Action<object, Stream, int, Stream, int>>(
                Expression.Block(
                    typeof(void),
                    Expression.Call(Expression.Convert(pDec, decoder), decompress, pIn, pInLen, pOut, pOutLen)),
                pDec, pIn, pInLen, pOut, pOutLen).Compile();

            _sources = getSources.CreateDelegate<Func<IContentSource[]>>(repository);
            // Smoke-test LzxDecoder instantiation and header unpack on Tile[0] without any GPU readback.
            _createDecoder(16);
            if (!ValidateDecoder())
            {
                Reset();
                return created;
            }

            created.Add(new Hook(open, (OpenHook)OnOpenStream, new DetourConfig("app.com.tmlpocket.perf.textureahead", priority: 840)));
            created.Add(new AssetMemoryPatch.CallbackDisposable(Reset));
            _budgetBytes = ResolveBudgetBytes(
                Environment.GetEnvironmentVariable("TML_PERFORMANCE_PROFILE"),
                Environment.GetEnvironmentVariable("DOTNET_GCConserveMemory"));
            _active = true;
            Console.WriteLine($"[MobilePerfTextureAhead] Active ({_budgetBytes / (1024 * 1024)} MiB budget, max 2 workers).");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfTextureAhead] Disabled: {ex.Message}");
            for (int i = created.Count - 1; i >= 0; i--)
            {
                created[i].Dispose();
            }
            created.Clear();
            Reset();
        }

        return created;
    }

    internal static void OnPostUpdateEverything()
    {
        if (!_active || Main.gameMenu || Main.dedServ)
        {
            return;
        }

        _ticks++;
        if (_ticks % 60 == 0)
        {
            Expire();
        }

        if (Interlocked.Read(ref _heldBytes) >= _budgetBytes || Volatile.Read(ref _activeWorkers) >= MaxConcurrentUnpacks)
        {
            return;
        }

        ScanUnderworld();
        ScanTiles();
        if (_ticks % EntityEveryTicks == 0)
        {
            ScanEntities();
        }
    }

    internal static void OnWorldUnload() => Forget();

    internal static void Trim() => Forget();

    private static Stream OnOpenStream(OpenOrig orig, XnaDirectContentSource self, string fullAssetName)
    {
        if (_active && fullAssetName is not null && Ready.TryRemove(fullAssetName, out Unpacked? unpacked))
        {
            Interlocked.Add(ref _heldBytes, -unpacked.AccountedBytes);
            if (ReferenceEquals(unpacked.Source, self))
            {
                return unpacked.Pooled
                    ? AssetMemoryPatch.CreatePooledXnbStream(unpacked.Bytes, 0, unpacked.Length)
                    : new MemoryStream(unpacked.Bytes, 0, unpacked.Length, writable: false, publiclyVisible: true);
            }

            if (unpacked.Pooled)
            {
                AssetMemoryPatch.ReturnXnbBuffer(unpacked.Bytes);
            }
        }

        return orig(self, fullAssetName);
    }

    private static void ScanUnderworld()
    {
        if (Main.screenPosition.Y + Main.screenHeight + UnderworldMargin < (Main.maxTilesY - 220) * 16f)
        {
            return;
        }

        foreach (int index in Main.underworldBG)
        {
            if ((uint)index < (uint)TextureAssets.Underworld.Length)
            {
                Want(TextureAssets.Underworld[index]);
            }
        }
    }

    private static void ScanTiles()
    {
        if (_tileWanted.Length != TileID.Count)
        {
            _tileWanted = new bool[TileID.Count];
            _tilesRemaining = TileID.Count;
        }
        if (_wallWanted.Length != WallID.Count)
        {
            _wallWanted = new bool[WallID.Count];
            _wallsRemaining = Math.Max(0, WallID.Count - 1);
        }

        if (_tilesRemaining <= 0 && _wallsRemaining <= 0)
        {
            return;
        }

        int left = Math.Max((int)(Main.screenPosition.X / 16f) - MarginTiles, 0);
        int right = Math.Min((int)((Main.screenPosition.X + Main.screenWidth) / 16f) + MarginTiles, Main.maxTilesX - 1);
        int top = Math.Max((int)(Main.screenPosition.Y / 16f) - MarginTiles, 0);
        int bottom = Math.Min((int)((Main.screenPosition.Y + Main.screenHeight) / 16f) + MarginTiles, Main.maxTilesY - 1);

        if (left != _lastLeft || right != _lastRight || top != _lastTop || bottom != _lastBottom)
        {
            _lastLeft = left;
            _lastRight = right;
            _lastTop = top;
            _lastBottom = bottom;
            _scanCol = 0;
            _windowComplete = false;
        }
        else if (_windowComplete)
        {
            return;
        }

        // Column-major traversal matches Main.tile[x, y] backing storage.
        for (int c = 0; c < ColsPerTick; c++)
        {
            int x = left + _scanCol++;
            if (x > right)
            {
                _scanCol = 0;
                _windowComplete = true;
                break;
            }

            for (int y = top; y <= bottom; y++)
            {
                Tile tile = Main.tile[x, y];
                if (tile.HasTile)
                {
                    ushort type = tile.TileType;
                    if (type < TileID.Count && !_tileWanted[type])
                    {
                        _tileWanted[type] = true;
                        _tilesRemaining--;
                        Want(TextureAssets.Tile[type]);
                    }
                }

                ushort wall = tile.WallType;
                if (wall > 0 && wall < WallID.Count && !_wallWanted[wall])
                {
                    _wallWanted[wall] = true;
                    _wallsRemaining--;
                    Want(TextureAssets.Wall[wall]);
                }
            }
        }
    }

    private static void ScanEntities()
    {
        foreach (NPC npc in Main.ActiveNPCs)
        {
            if (npc.type > 0 && npc.type < NPCID.Count)
            {
                Want(TextureAssets.Npc[npc.type]);
            }
        }

        foreach (Projectile proj in Main.ActiveProjectiles)
        {
            if (proj.type > 0 && proj.type < ProjectileID.Count)
            {
                Want(TextureAssets.Projectile[proj.type]);
            }
        }

        foreach (Item item in Main.ActiveItems)
        {
            if (item.type > 0 && item.type < ItemID.Count)
            {
                Want(TextureAssets.Item[item.type]);
            }
        }
    }

    private static void Want(Asset<Texture2D>? asset)
    {
        if (asset is null || asset.State != AssetState.NotLoaded)
        {
            return;
        }

        if (Interlocked.Read(ref _heldBytes) >= _budgetBytes || Volatile.Read(ref _activeWorkers) >= MaxConcurrentUnpacks)
        {
            return;
        }

        string name = asset.Name;
        if (Skipped.Contains(name) || Pending.ContainsKey(name))
        {
            return;
        }

        XnaDirectContentSource? source = SourceOf(name, out string? extension);
        if (source is null || extension != ".xnb")
        {
            Skipped.Add(name);
            return;
        }

        string file = name + extension;
        if (Ready.ContainsKey(file) || !Pending.TryAdd(name, 0))
        {
            return;
        }

        if (Interlocked.Increment(ref _activeWorkers) > MaxConcurrentUnpacks)
        {
            Interlocked.Decrement(ref _activeWorkers);
            Pending.TryRemove(name, out _);
            return;
        }

        int generation = Volatile.Read(ref _sessionGeneration);
        Task.Run(() => UnpackWorker(source, name, file, asset, generation));
    }

    private static XnaDirectContentSource? SourceOf(string name, out string? extension)
    {
        extension = null;
        Func<IContentSource[]>? getter = _sources;
        if (getter is null)
        {
            return null;
        }

        foreach (IContentSource source in getter())
        {
            if (source.Rejections.IsRejected(name))
            {
                continue;
            }

            string? found = source.GetExtension(name);
            if (found is not null)
            {
                extension = found;
                return source as XnaDirectContentSource;
            }
        }

        return null;
    }

    private static void UnpackWorker(XnaDirectContentSource source, string name, string file, Asset<Texture2D> asset, int generation)
    {
        byte[]? rawBuffer = null;
        bool rawRented = false;
        try
        {
            if (!_active || Volatile.Read(ref _sessionGeneration) != generation || asset.State != AssetState.NotLoaded)
            {
                return;
            }

            int rawLength;
            using (Stream stream = source.OpenStream(file))
            {
                rawBuffer = ReadAll(stream, out rawLength, out rawRented);
            }

            if (!_active || Volatile.Read(ref _sessionGeneration) != generation || asset.State != AssetState.NotLoaded)
            {
                return;
            }

            byte[]? bytes = Unpack(rawBuffer, rawLength, out int unpackedLength, out bool pooled);
            if (bytes is null)
            {
                return;
            }

            if (!_active || asset.State != AssetState.NotLoaded)
            {
                if (pooled)
                {
                    AssetMemoryPatch.ReturnXnbBuffer(bytes);
                }
                return;
            }

            var entry = new Unpacked
            {
                Bytes = bytes,
                Length = unpackedLength,
                AccountedBytes = bytes.Length,
                Pooled = pooled,
                Source = source,
                Asset = asset,
                At = Stopwatch.GetTimestamp(),
            };
            TryStoreReady(file, entry, generation);
        }
        catch
        {
        }
        finally
        {
            if (rawRented && rawBuffer is not null)
            {
                ArrayPool<byte>.Shared.Return(rawBuffer);
            }
            Pending.TryRemove(name, out _);
            Interlocked.Decrement(ref _activeWorkers);
        }
    }

    private static bool TryReserveBudget(int bytes)
    {
        long current = Volatile.Read(ref _heldBytes);
        while (true)
        {
            long next = current + bytes;
            if (next > _budgetBytes)
            {
                return false;
            }

            long prev = Interlocked.CompareExchange(ref _heldBytes, next, current);
            if (prev == current)
            {
                return true;
            }

            current = prev;
        }
    }

    private static bool TryStoreReady(string file, Unpacked entry, int generation)
    {
        if (Volatile.Read(ref _sessionGeneration) != generation || !TryReserveBudget(entry.AccountedBytes))
        {
            if (entry.Pooled)
            {
                AssetMemoryPatch.ReturnXnbBuffer(entry.Bytes);
            }
            return false;
        }

        if (Volatile.Read(ref _sessionGeneration) != generation || !Ready.TryAdd(file, entry))
        {
            Interlocked.Add(ref _heldBytes, -entry.AccountedBytes);
            if (entry.Pooled)
            {
                AssetMemoryPatch.ReturnXnbBuffer(entry.Bytes);
            }
            return false;
        }

        // Re-check generation after publish so an entry inserted concurrently with Forget()
        // is immediately removed and subtracted exactly once.
        if (Volatile.Read(ref _sessionGeneration) != generation && Ready.TryRemove(file, out Unpacked? stale))
        {
            ReleaseUnpacked(stale);
            return false;
        }

        return true;
    }

    private static void ReleaseUnpacked(Unpacked gone)
    {
        Interlocked.Add(ref _heldBytes, -gone.AccountedBytes);
        if (gone.Pooled)
        {
            AssetMemoryPatch.ReturnXnbBuffer(gone.Bytes);
        }
    }

    private static byte[] ReadAll(Stream stream, out int length, out bool rented)
    {
        if (stream.CanSeek)
        {
            long remaining = stream.Length - stream.Position;
            if (remaining is > 0 and <= 16L * 1024L * 1024L)
            {
                int expected = (int)remaining;
                byte[] buffer = ArrayPool<byte>.Shared.Rent(expected);
                int offset = 0;
                try
                {
                    while (offset < expected)
                    {
                        int read = stream.Read(buffer, offset, expected - offset);
                        if (read <= 0)
                        {
                            break;
                        }
                        offset += read;
                    }

                    length = offset;
                    rented = true;
                    return buffer;
                }
                catch
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                    throw;
                }
            }
        }

        using var copy = new MemoryStream(stream.CanSeek ? (int)Math.Max(stream.Length, 0L) : 0);
        stream.CopyTo(copy);
        byte[] exact = copy.ToArray();
        length = exact.Length;
        rented = false;
        return exact;
    }

    private static byte[]? Unpack(byte[] file, int fileLength, out int unpackedLength, out bool pooled)
    {
        unpackedLength = 0;
        pooled = false;
        if (fileLength < 10 || file[0] != (byte)'X' || file[1] != (byte)'N' || file[2] != (byte)'B')
        {
            return null;
        }

        byte flags = file[5];
        if ((flags & 0x80) == 0)
        {
            byte[] rawCopy = AssetMemoryPatch.RentXnbBuffer(fileLength);
            Buffer.BlockCopy(file, 0, rawCopy, 0, fileLength);
            unpackedLength = fileLength;
            pooled = true;
            return rawCopy;
        }

        Func<int, object>? createDecoder = _createDecoder;
        Action<object, Stream, int, Stream, int>? decompressBlock = _decompressBlock;
        if (fileLength < 14 || createDecoder is null || decompressBlock is null)
        {
            return null;
        }

        int packed = BitConverter.ToInt32(file, 6) - 14;
        int unpackedSize = BitConverter.ToInt32(file, 10);
        if (packed <= 0 || unpackedSize <= 0 || unpackedSize > 16 * 1024 * 1024 || 14 + packed > fileLength)
        {
            return null;
        }

        int totalSize = 10 + unpackedSize;
        byte[] result = AssetMemoryPatch.RentXnbBuffer(totalSize);
        bool keepResult = false;
        try
        {
            Array.Copy(file, result, 5);
            result[5] = (byte)(flags & ~0x80);
            BitConverter.GetBytes(totalSize).CopyTo(result, 6);

            using var input = new MemoryStream(file, 14, packed, writable: false, publiclyVisible: true);
            using var output = new MemoryStream(result, 10, unpackedSize, writable: true, publiclyVisible: true);
            object? decoder = createDecoder(16);
            if (decoder is null)
            {
                return null;
            }

            long position = 0L;
            while (position < packed)
            {
                int high = input.ReadByte();
                int low = input.ReadByte();
                if (high < 0 || low < 0)
                {
                    return null;
                }

                int block = (high << 8) | low;
                int frame = 32768;
                if (high == 255)
                {
                    int b2 = input.ReadByte();
                    int b3 = input.ReadByte();
                    int b4 = input.ReadByte();
                    if (b2 < 0 || b3 < 0 || b4 < 0)
                    {
                        return null;
                    }

                    frame = (low << 8) | b2;
                    block = (b3 << 8) | b4;
                    position += 5;
                }
                else
                {
                    position += 2;
                }

                if (block == 0 || frame == 0)
                {
                    break;
                }

                decompressBlock(decoder, input, block, output, frame);
                position += block;
                input.Seek(position, SeekOrigin.Begin);
            }

            if (output.Position != unpackedSize)
            {
                return null;
            }

            unpackedLength = totalSize;
            pooled = true;
            keepResult = true;
            return result;
        }
        finally
        {
            if (!keepResult)
            {
                AssetMemoryPatch.ReturnXnbBuffer(result);
            }
        }
    }

    private static bool ValidateDecoder()
    {
        byte[]? file = null;
        bool rented = false;
        byte[]? unpacked = null;
        bool unpackedPooled = false;
        try
        {
            Asset<Texture2D>? sample = TextureAssets.Tile.Length > 0 ? TextureAssets.Tile[0] : null;
            if (sample is null)
            {
                return true;
            }

            XnaDirectContentSource? source = SourceOf(sample.Name, out string? extension);
            if (source is null || extension != ".xnb")
            {
                return true;
            }

            int fileLength;
            using (Stream stream = source.OpenStream(sample.Name + extension))
            {
                file = ReadAll(stream, out fileLength, out rented);
            }

            unpacked = Unpack(file, fileLength, out int unpackedLength, out unpackedPooled);
            return unpacked is not null && unpackedLength >= 10 &&
                   unpacked[0] == (byte)'X' && unpacked[1] == (byte)'N' && unpacked[2] == (byte)'B' &&
                   (unpacked[5] & 0x80) == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (unpackedPooled && unpacked is not null)
            {
                AssetMemoryPatch.ReturnXnbBuffer(unpacked);
            }
            if (rented && file is not null)
            {
                ArrayPool<byte>.Shared.Return(file);
            }
        }
    }

    private static void Expire()
    {
        long now = Stopwatch.GetTimestamp();
        foreach (KeyValuePair<string, Unpacked> pair in Ready)
        {
            if (((pair.Value.Asset is not null && pair.Value.Asset.State != AssetState.NotLoaded) ||
                 now - pair.Value.At >= ExpiryTicks) &&
                Ready.TryRemove(pair.Key, out Unpacked? gone))
            {
                ReleaseUnpacked(gone);
            }
        }
    }

    private static void DrainReady()
    {
        foreach (string key in Ready.Keys)
        {
            if (Ready.TryRemove(key, out Unpacked? gone))
            {
                ReleaseUnpacked(gone);
            }
        }
    }

    private static void Forget()
    {
        Interlocked.Increment(ref _sessionGeneration);
        DrainReady();
        Skipped.Clear();
        _tileWanted = Array.Empty<bool>();
        _wallWanted = Array.Empty<bool>();
        _tilesRemaining = 0;
        _wallsRemaining = 0;
        _scanCol = 0;
        _lastLeft = -1;
        _lastRight = -1;
        _lastTop = -1;
        _lastBottom = -1;
        _windowComplete = false;
    }

    internal static int CurrentGenerationForTest => Volatile.Read(ref _sessionGeneration);
    internal static long HeldBytesForTest => Volatile.Read(ref _heldBytes);
    internal static int ReadyCountForTest => Ready.Count;

    internal static bool TryStoreReadyForTest(string key, int size, int generation) =>
        TryStoreReady(
            key,
            new Unpacked
            {
                Bytes = new byte[size],
                Length = size,
                AccountedBytes = size,
                Pooled = false,
                At = Stopwatch.GetTimestamp(),
            },
            generation);

    internal static bool TryConsumeForTest(string key)
    {
        if (!Ready.TryRemove(key, out Unpacked? gone))
        {
            return false;
        }

        ReleaseUnpacked(gone);
        return true;
    }

    internal static void ForgetForTest() => Forget();

    private static void Reset()
    {
        _active = false;
        Forget();
        _sources = null;
        _createDecoder = null;
        _decompressBlock = null;
    }
}
