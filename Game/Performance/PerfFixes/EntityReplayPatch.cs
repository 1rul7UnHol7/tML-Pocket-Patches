using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.DataStructures;
using Terraria.Graphics;
using Terraria.Graphics.Renderers;
using Terraria.ID;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;

namespace MobileLauncher.Patches.Performance.PerfFixes;

/// <summary>
/// Ported and hardened <c>EntityReplay</c> + <c>PlayerReplay</c> + <c>DustReplay</c> from PerformanceFixes:
/// <list type="bullet">
/// <item>Auto-gates recording on high-FPS frames (<c>framesPerTick &gt; 1.15</c>), incurring zero recording overhead when capped at 60 FPS.</item>
/// <item>Uses a single shared <c>Lighting.AddLight</c> detour instead of stacking two detours.</item>
/// <item>Fixes upstream <c>PlayerReplay</c> <c>DustCache</c>/<c>GoreCache</c> list aliasing by snapshotting empty/owned lists per replayed draw.</item>
/// <item>Coexists cleanly with <see cref="ParallelAndLockPatch"/> <c>Main.DrawDust</c> culling.</item>
/// </list>
/// </summary>
internal static class EntityReplayPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private struct CapturedLight
    {
        public int X, Y;
        public float R, G, B;
    }

    private sealed class EntityShot
    {
        public bool Valid;
        public uint Tick;
        public uint Split;
        public long Frame;
        public int Type;
        public Vector2 Anchor;
        public float Rotation;
        public float OffY;
        public float ProjectileScale;
        public int ProjectileAlpha;
        public int ProjectileFrame;
        public int ProjectileDirection;
        public int ProjectileSpriteDirection;
        public Vector2 ProjectileZoom;
        public float Limit;
        public VertexPositionColorTexture[] Vertices = new VertexPositionColorTexture[16];
        public Texture2D[] Textures = new Texture2D[4];
        public int Sprites;
        public CapturedLight[] Lights = new CapturedLight[2];
        public int LightCount;
        public Vector2[] Trail = Array.Empty<Vector2>();
        public float[] TrailRotation = Array.Empty<float>();
        public BlendState? Blend;
        public SamplerState? Sampler;
        public DepthStencilState? Depth;
        public RasterizerState? Raster;
        public Effect? Effect;
        public Matrix Matrix;
    }

    private struct EntityRecording
    {
        public bool Usable;
        public int Start;
        public long Draws;
        public EntityShot? Outer;
    }

    private readonly record struct ArmLook(bool Enabled, float Rotation, Player.CompositeArmStretchAmount Stretch)
    {
        public ArmLook(Player.CompositeArmData arm) : this(arm.enabled, arm.rotation, arm.stretch) { }
    }

    private readonly record struct PlayerLook(
        int Direction, float GravDir, int Body, int Leg, int Head,
        bool Immune, int ImmuneAlpha, int ItemAnimation, float ItemRotation, float FullRotation,
        int Mount, int MountFrame, int MountExtra, ArmLook Front, ArmLook Back, int HeldProj, int HeldItem, int WingFrame, int HeadArmor, int BodyArmor, int LegArmor,
        int HeadDye, int BodyDye, int LegDye, bool Dead,
        float Stealth, float OffY, float Rotation, Vector2 RotationOrigin,
        float Shadow, float Alpha, float Scale, bool HeadOnly);

    internal readonly record struct BatchState(
        bool Begun, SpriteSortMode Sort, BlendState? Blend, SamplerState? Sampler,
        DepthStencilState? Depth, RasterizerState? Raster, Effect? Effect, Matrix Matrix);

    private sealed class PlayerShot
    {
        public bool Valid;
        public uint Tick;
        public uint Split;
        public long Frame;
        public PlayerLook Look;
        public Vector2 Anchor;
        public Vector2 Position;
        public Vector2 Item;
        public PlayerDrawSet Info;
        public readonly List<int> Dust = new();
        public readonly List<int> Gore = new();
        public readonly List<DrawData> Data = new();
        public CapturedLight[] Lights = new CapturedLight[4];
        public int LightCount;
    }

    private delegate void AddLightOrig(int i, int j, float r, float g, float b);
    private delegate void AddLightHook(AddLightOrig orig, int i, int j, float r, float g, float b);
    private delegate void DoDrawOrig(Main self, GameTime gameTime);
    private delegate void DoDrawHook(DoDrawOrig orig, Main self, GameTime gameTime);
    private delegate void DrawNpcOrig(Main self, int index, bool behindTiles);
    private delegate void DrawNpcHook(DrawNpcOrig orig, Main self, int index, bool behindTiles);
    private delegate void DrawProjOrig(Main self, int i);
    private delegate void DrawProjHook(DrawProjOrig orig, Main self, int i);
    private delegate void DrawPlayerInternalOrig(
        LegacyPlayerRenderer self, Camera camera, Player drawPlayer, Vector2 position,
        float rotation, Vector2 rotationOrigin, float shadow, float alpha, float scale, bool headOnly);
    private delegate void DrawPlayerInternalHook(
        DrawPlayerInternalOrig orig, LegacyPlayerRenderer self, Camera camera, Player drawPlayer, Vector2 position,
        float rotation, Vector2 rotationOrigin, float shadow, float alpha, float scale, bool headOnly);
    private delegate void DrawDustOrig(Main self);
    private delegate void DrawDustHook(DrawDustOrig orig, Main self);
    private delegate int NewDustOrig(Vector2 position, int width, int height, int type, float speedX, float speedY, int alpha, Color color, float scale);
    private delegate int NewDustHook(NewDustOrig orig, Vector2 position, int width, int height, int type, float speedX, float speedY, int alpha, Color color, float scale);

    private const int PlayerSlots = 8;

    private static Func<SpriteBatch, Array>? _vertexInfo;
    private static EntityShot?[]? _npcShots;
    private static EntityShot?[]? _projShots;
    private static long[]? _npcFrames;
    private static long[]? _projFrames;
    private static EntityShot? _capturingEntity;
    private static PlayerShot? _capturingPlayer;
    private static long _frame;
    private static long _appliedDraws;
    private static uint _lastDrawTick = uint.MaxValue;
    private static int _framesInTick;
    private static float _emaFramesPerTick = 1f;
    private static bool _active;

    // PlayerReplay state
    private static PlayerShot?[]? _playerShots;
    private static long[]? _playerCallFrames;
    private static int[]? _playerCalls;
    private static readonly List<DrawData> ReplayedPlayerData = new();
    private static PlayerShot? _pendingPlayer;
    private static PlayerLook _pendingLook;
    private static Vector2 _pendingAnchor;
    private static Vector2 _pendingPosition;
    private static Vector2 _pendingItem;
    private static long _pendingDraws;
    private static int _pendingSprites;
    private static int _playerDepth;
    private static BatchState _pendingState;
    private static bool _playerActive;

    // DustReplay state
    private static readonly List<int> DustIndices = new();
    private static readonly List<int> DustStarts = new();
    private static readonly List<int> DustTypes = new();
    private static readonly List<Vector2> DustPlaces = new();
    private static VertexPositionColorTexture[] _dustVertices = Array.Empty<VertexPositionColorTexture>();
    private static Texture2D[] _dustTextures = Array.Empty<Texture2D>();
    private static NativeRenderKernels.VertexTranslateRange[] _dustTranslateRanges = Array.Empty<NativeRenderKernels.VertexTranslateRange>();
    private static int _dustSprites;
    private static long _dustTick = -1L;
    private static long _dustFrame;
    private static long _dustDrawsAtStart;
    private static uint _dustSplit;
    private static Vector2 _dustScreenPos;
    private static Vector2 _dustZoom;
    private static bool _dustActive;
    private static bool _dustRecording;
    private static bool _dustValid;
    private static bool _dustBorn;

    internal static bool IsDustReplayActive => _dustActive;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "numSprites")]
    private static extern ref int NumSprites(SpriteBatch batch);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "textureInfo")]
    private static extern ref Texture2D[] TextureInfo(SpriteBatch batch);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "beginCalled")]
    private static extern ref bool BeginCalled(SpriteBatch batch);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "sortMode")]
    private static extern ref SpriteSortMode SortMode(SpriteBatch batch);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "blendState")]
    private static extern ref BlendState BlendOf(SpriteBatch batch);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "samplerState")]
    private static extern ref SamplerState SamplerOf(SpriteBatch batch);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "depthStencilState")]
    private static extern ref DepthStencilState DepthOf(SpriteBatch batch);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "rasterizerState")]
    private static extern ref RasterizerState RasterOf(SpriteBatch batch);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "customEffect")]
    private static extern ref Effect EffectOf(SpriteBatch batch);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "transformMatrix")]
    private static extern ref Matrix MatrixOf(SpriteBatch batch);

    private static bool ShouldRecordAndReplay => _emaFramesPerTick > 1.15f;

    internal static bool IsEnabledForCurrentFrameCap(PerfConfig config)
    {
        if (Main.dedServ || !config.ReplayEntityDraws)
        {
            return false;
        }

        string? capEnv = Environment.GetEnvironmentVariable("TML_GAME_FRAME_RATE_CAP");
        return capEnv is "0" or "120" || Terraria.ModLoader.ModLoader.HasMod("HighFPSSupport");
    }

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var created = new List<IDisposable>();
        if (!IsEnabledForCurrentFrameCap(config))
        {
            Reset();
            return created;
        }

        try
        {
            Type batch = typeof(SpriteBatch);
            FieldInfo? vertices = batch.GetField("vertexInfo", AnyFlags);
            Type? element = vertices?.FieldType.GetElementType();
            MethodInfo? samplers = typeof(GraphicsDevice).GetMethod("ApplySamplers", AnyFlags);
            MethodInfo? addLight = typeof(Lighting).GetMethod(
                nameof(Lighting.AddLight),
                new[] { typeof(int), typeof(int), typeof(float), typeof(float), typeof(float) });

            bool batchFieldsOk =
                batch.GetField("numSprites", AnyFlags)?.FieldType == typeof(int) &&
                batch.GetField("textureInfo", AnyFlags)?.FieldType == typeof(Texture2D[]) &&
                batch.GetField("beginCalled", AnyFlags)?.FieldType == typeof(bool) &&
                batch.GetField("sortMode", AnyFlags)?.FieldType == typeof(SpriteSortMode) &&
                batch.GetField("blendState", AnyFlags)?.FieldType == typeof(BlendState) &&
                batch.GetField("samplerState", AnyFlags)?.FieldType == typeof(SamplerState) &&
                batch.GetField("depthStencilState", AnyFlags)?.FieldType == typeof(DepthStencilState) &&
                batch.GetField("rasterizerState", AnyFlags)?.FieldType == typeof(RasterizerState) &&
                batch.GetField("customEffect", AnyFlags)?.FieldType == typeof(Effect) &&
                batch.GetField("transformMatrix", AnyFlags)?.FieldType == typeof(Matrix);

            if (!batchFieldsOk || element is null || samplers is null || addLight is null ||
                Marshal.SizeOf(element) != 96 ||
                Marshal.OffsetOf(element, "Position1").ToInt32() != 24 ||
                Marshal.SizeOf<VertexPositionColorTexture>() != 24)
            {
                return created;
            }

            ParameterExpression p = Expression.Parameter(batch);
            _vertexInfo = Expression.Lambda<Func<SpriteBatch, Array>>(
                Expression.Convert(Expression.Field(p, vertices!), typeof(Array)), p).Compile();

            var order = new DetourConfig("app.com.tmlpocket.perf.entityreplay", priority: 830);
            created.Add(new ILHook(samplers, il =>
            {
                new ILCursor(il).Emit(CecilOpCodes.Call, il.Import(typeof(EntityReplayPatch).GetMethod(nameof(CountDraw), AnyFlags)!));
            }, order));

            created.Add(new Hook(addLight, (AddLightHook)OnCaptureLight, order));
            created.Add(new Hook(PerfPatchManager.Method(typeof(Main), "DoDraw", typeof(GameTime)), (DoDrawHook)OnCountFrame, order));
            created.Add(new Hook(PerfPatchManager.Method(typeof(Main), "DrawNPC", typeof(int), typeof(bool)), (DrawNpcHook)OnDrawNpc, order));
            created.Add(new Hook(PerfPatchManager.Method(typeof(Main), "DrawProj", typeof(int)), (DrawProjHook)OnDrawProjectile, order));

            _npcShots = new EntityShot?[Main.maxNPCs * 2];
            _npcFrames = new long[Main.maxNPCs * 2];
            _projShots = new EntityShot?[Main.maxProjectiles];
            _projFrames = new long[Main.maxProjectiles];
            _active = true;

            InstallPlayerReplay(created, order);
            InstallDustReplay(created, order);

            created.Insert(0, new AssetMemoryPatch.CallbackDisposable(Reset));
            Console.WriteLine($"[MobilePerfReplay] Active (entity=on, player={(_playerActive ? "on" : "off")}, dust={(_dustActive ? "on" : "off")}, nativeRust={(NativeRenderKernels.IsAvailable ? "on" : "off")}).");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfReplay] Failed to install: {ex.Message}");
            for (int i = created.Count - 1; i >= 0; i--)
            {
                created[i].Dispose();
            }
            created.Clear();
            Reset();
        }

        return created;
    }

    internal static void OnWorldUnload()
    {
        if (_npcShots is not null)
        {
            Array.Clear(_npcShots);
        }
        if (_projShots is not null)
        {
            Array.Clear(_projShots);
        }
        if (_playerShots is not null)
        {
            Array.Clear(_playerShots);
        }
        _pendingPlayer = null;
        _capturingPlayer = null;
        _capturingEntity = null;
        _dustValid = false;
    }

    private static void InstallPlayerReplay(List<IDisposable> created, DetourConfig order)
    {
        MethodInfo? inner = typeof(LegacyPlayerRenderer).GetMethod("DrawPlayerInternal", AnyFlags);
        MethodInfo? render = typeof(PlayerDrawLayers).GetMethod(
            nameof(PlayerDrawLayers.DrawPlayer_RenderAllLayers),
            new[] { typeof(PlayerDrawSet).MakeByRefType() });
        if (inner is null || render is null || inner.GetParameters().Length != 9)
        {
            return;
        }

        GuardedHookResult res = IlConflictGuard.TryInstallILHook(
            "PerfFixes.PlayerReplay",
            inner,
            il =>
            {
                var c = new ILCursor(il);
                ILLabel skip = c.DefineLabel();
                for (int arg = 2; arg <= 9; arg++)
                {
                    c.Emit(CecilOpCodes.Ldarg, arg);
                }
                c.Emit(CecilOpCodes.Call, il.Import(typeof(EntityReplayPatch).GetMethod(nameof(TryReplayPlayer), AnyFlags)!));
                c.Emit(CecilOpCodes.Brfalse, skip);
                c.Emit(CecilOpCodes.Ret);
                c.MarkLabel(skip);

                if (c.TryGotoNext(MoveType.Before, i => i.MatchCall(render)) &&
                    c.Prev is not null &&
                    (c.Prev.OpCode == CecilOpCodes.Ldloca_S || c.Prev.OpCode == CecilOpCodes.Ldloca) &&
                    c.Prev.Operand is VariableDefinition localVar)
                {
                    c.Index--;
                    c.Emit(CecilOpCodes.Ldloca, localVar);
                    c.Emit(CecilOpCodes.Call, il.Import(typeof(EntityReplayPatch).GetMethod(nameof(RecordPlayer), AnyFlags)!));
                    return true;
                }
                return false;
            },
            config: order);

        if (res.Hook is null)
        {
            return;
        }

        created.Add(res.Hook);
        created.Add(new Hook(inner, (DrawPlayerInternalHook)OnCountPlayerDepth, order));
        _playerShots = new PlayerShot?[256 * PlayerSlots];
        _playerCallFrames = new long[256];
        _playerCalls = new int[256];
        _playerActive = true;
    }

    private static void InstallDustReplay(List<IDisposable> created, DetourConfig order)
    {
        MethodInfo? drawDust = typeof(Main).GetMethod("DrawDust", AnyFlags, null, Type.EmptyTypes, null);
        MethodInfo? newDust = typeof(Dust).GetMethod(
            nameof(Dust.NewDust),
            new[] { typeof(Vector2), typeof(int), typeof(int), typeof(int), typeof(float), typeof(float), typeof(int), typeof(Color), typeof(float) });
        MethodInfo? end = typeof(SpriteBatch).GetMethod(nameof(SpriteBatch.End), Type.EmptyTypes);
        FieldInfo? dusts = typeof(Main).GetField(nameof(Main.dust));
        if (drawDust is null || newDust is null || end is null || dusts is null)
        {
            return;
        }

        // Priority 800 installs AFTER ParallelAndLockPatch (900) so ParallelAndLockPatch's DrawDust IL match runs first cleanly.
        var dustOrder = new DetourConfig("app.com.tmlpocket.perf.dustreplay", priority: 800);
        GuardedHookResult res = IlConflictGuard.TryInstallILHook(
            "PerfFixes.DustReplay",
            drawDust,
            il =>
            {
                var c = new ILCursor(il);
                int indexLocal = -1;
                if (!c.TryGotoNext(MoveType.After,
                        i => i.MatchLdsfld(dusts),
                        i => i.MatchLdloc(out indexLocal),
                        i => i.MatchLdelemRef()) ||
                    !c.TryGotoNext(MoveType.After, i => i.MatchStloc(out _)))
                {
                    return false;
                }

                c.Emit(CecilOpCodes.Ldloc, indexLocal);
                c.Emit(CecilOpCodes.Call, il.Import(typeof(EntityReplayPatch).GetMethod(nameof(MarkDust), AnyFlags)!));

                int lastEndIdx = -1;
                while (c.TryGotoNext(MoveType.Before, i => i.MatchCallvirt(end)))
                {
                    lastEndIdx = c.Index++;
                }

                if (lastEndIdx < 0)
                {
                    return false;
                }

                c.Index = lastEndIdx;
                while (c.Prev is not null && c.Prev.OpCode != CecilOpCodes.Ldsfld && c.Prev.OpCode != CecilOpCodes.Ldarg_0)
                {
                    c.Index--;
                }
                if (c.Index > 0)
                {
                    c.Index--;
                }
                c.MoveAfterLabels();
                c.Emit(CecilOpCodes.Call, il.Import(typeof(EntityReplayPatch).GetMethod(nameof(FinishDustRecord), AnyFlags)!));
                return true;
            },
            skipIfExternalILHook: true,
            config: dustOrder);

        if (res.Hook is null)
        {
            return;
        }

        created.Add(res.Hook);
        created.Add(new Hook(newDust, (NewDustHook)OnNewDustBirth, dustOrder));
        created.Add(new Hook(drawDust, (DrawDustHook)OnDrawDust, dustOrder));
        _dustActive = true;
    }

    // ---- Shared frame & light hooks ----

    private static void CountDraw() => _appliedDraws++;

    internal static void NotifyDirectDraw() => _appliedDraws++;

    private static void OnCountFrame(DoDrawOrig orig, Main self, GameTime gameTime)
    {
        _frame++;
        uint tick = Main.GameUpdateCount;
        if (tick == _lastDrawTick)
        {
            _framesInTick++;
        }
        else
        {
            if (_lastDrawTick != uint.MaxValue)
            {
                _emaFramesPerTick = _emaFramesPerTick * 0.9f + _framesInTick * 0.1f;
            }
            _lastDrawTick = tick;
            _framesInTick = 1;
        }

        orig(self, gameTime);
    }

    private static void OnCaptureLight(AddLightOrig orig, int i, int j, float r, float g, float b)
    {
        EntityShot? entityShot = _capturingEntity;
        if (entityShot is not null)
        {
            if (entityShot.LightCount == entityShot.Lights.Length)
            {
                Array.Resize(ref entityShot.Lights, entityShot.LightCount * 2);
            }
            entityShot.Lights[entityShot.LightCount++] = new CapturedLight { X = i, Y = j, R = r, G = g, B = b };
        }

        PlayerShot? playerShot = _capturingPlayer;
        if (playerShot is not null)
        {
            if (playerShot.LightCount == playerShot.Lights.Length)
            {
                Array.Resize(ref playerShot.Lights, playerShot.LightCount * 2);
            }
            playerShot.Lights[playerShot.LightCount++] = new CapturedLight { X = i, Y = j, R = r, G = g, B = b };
        }

        orig(i, j, r, g, b);
    }

    // ---- EntityReplay ----

    private static void OnDrawNpc(DrawNpcOrig orig, Main self, int index, bool behindTiles)
    {
        if (!_active || !ShouldRecordAndReplay || _npcShots is null || _npcFrames is null || (uint)index >= (uint)Main.maxNPCs)
        {
            orig(self, index, behindTiles);
            return;
        }

        NPC npc = Main.npc[index];
        int key = index * 2 + (behindTiles ? 1 : 0);
        EntityShot shot = _npcShots[key] ??= new EntityShot();
        if (_npcFrames[key] == _frame)
        {
            shot.Valid = false;
            orig(self, index, behindTiles);
            return;
        }
        _npcFrames[key] = _frame;

        Vector2 anchor = npc.position - Main.screenPosition;
        float rotation = npc.rotation;
        float offY = npc.gfxOffY;
        if (TryReplayEntity(shot, npc.type, anchor, rotation, offY, null))
        {
            return;
        }

        Vector2 center = npc.Center - Main.screenPosition;
        int type = npc.type;
        EntityRecording r = StartEntityRecord(shot);
        try
        {
            orig(self, index, behindTiles);
        }
        finally
        {
            FinishEntityRecord(shot, in r, type, anchor, rotation, offY, center, null);
        }
    }

    internal static bool CanReplaySpriteCount(int count) => count > 0;

    internal static bool HasTrail(Vector2[]? oldPos) => oldPos is { Length: > 0 } && oldPos[0] != Vector2.Zero;

    private static void OnDrawProjectile(DrawProjOrig orig, Main self, int i)
    {
        if (!_active || !ShouldRecordAndReplay || _projShots is null || _projFrames is null || (uint)i >= (uint)Main.maxProjectiles)
        {
            orig(self, i);
            return;
        }

        Projectile proj = Main.projectile[i];
        EntityShot shot = _projShots[i] ??= new EntityShot();
        if (_projFrames[i] == _frame)
        {
            shot.Valid = false;
            orig(self, i);
            return;
        }
        _projFrames[i] = _frame;

        Vector2 anchor = proj.position - Main.screenPosition;
        Projectile? trail = HasTrail(proj.oldPos) ? proj : null;
        float rotation = proj.rotation;
        if (TryReplayEntity(shot, proj.type, anchor, rotation, 0f, trail, proj))
        {
            return;
        }

        shot.ProjectileScale = proj.scale;
        shot.ProjectileAlpha = proj.alpha;
        shot.ProjectileFrame = proj.frame;
        shot.ProjectileDirection = proj.direction;
        shot.ProjectileSpriteDirection = proj.spriteDirection;
        shot.ProjectileZoom = Main.GameViewMatrix?.Zoom ?? Vector2.One;

        Vector2 center = proj.Center - Main.screenPosition;
        int type = proj.type;
        EntityRecording r = StartEntityRecord(shot);
        try
        {
            orig(self, i);
        }
        finally
        {
            FinishEntityRecord(shot, in r, type, anchor, rotation, 0f, center, trail);
        }
    }

    private static bool IsPlainBatch(SpriteBatch? batch) =>
        batch is not null && BeginCalled(batch) && SortMode(batch) == SpriteSortMode.Deferred;

    private static bool IsSameState(SpriteBatch batch, EntityShot shot) =>
        ReferenceEquals(BlendOf(batch), shot.Blend) &&
        ReferenceEquals(SamplerOf(batch), shot.Sampler) &&
        ReferenceEquals(DepthOf(batch), shot.Depth) &&
        ReferenceEquals(RasterOf(batch), shot.Raster) &&
        ReferenceEquals(EffectOf(batch), shot.Effect) &&
        MatrixOf(batch) == shot.Matrix;

    private static Span<VertexPositionColorTexture> VerticesOf(SpriteBatch batch)
    {
        Array array = _vertexInfo!(batch);
        return MemoryMarshal.CreateSpan(
            ref Unsafe.As<byte, VertexPositionColorTexture>(ref MemoryMarshal.GetArrayDataReference(array)),
            array.Length * 4);
    }

    private static bool IsTrailHeld(EntityShot shot, Projectile? trail, float limit)
    {
        if (trail is null) return shot.Trail.Length == 0;
        if (shot.Trail.Length != trail.oldPos.Length || shot.TrailRotation.Length != trail.oldRot.Length)
            return false;

        Vector2[] oldPos = trail.oldPos;
        float[] oldRot = trail.oldRot;
        int count = Math.Min(shot.Trail.Length, oldPos.Length);
        for (int j = 0; j < count; j++)
        {
            if (oldPos[j] != Vector2.Zero && Vector2.DistanceSquared(oldPos[j] - trail.position, shot.Trail[j]) > 0.25f)
            {
                return false;
            }
        }

        count = Math.Min(shot.TrailRotation.Length, oldRot.Length);
        for (int i = 0; i < count; i++)
        {
            if (Math.Abs(MathHelper.WrapAngle(oldRot[i] - shot.TrailRotation[i])) > limit)
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryReplayEntity(EntityShot shot, int type, Vector2 anchor, float rotation, float offY, Projectile? trail, Projectile? key = null)
    {
        if (!shot.Valid || shot.Tick != Main.GameUpdateCount || shot.Split != HighFpsFramePatch.TickSplitCompleted ||
            shot.Type != type || shot.Frame == _frame || Main.gamePaused)
        {
            return false;
        }

        if (key is not null &&
            (key.scale != shot.ProjectileScale || key.alpha != shot.ProjectileAlpha || key.frame != shot.ProjectileFrame ||
             key.direction != shot.ProjectileDirection || key.spriteDirection != shot.ProjectileSpriteDirection ||
             (Main.GameViewMatrix?.Zoom ?? Vector2.One) != shot.ProjectileZoom))
        {
            return false;
        }

        if (Math.Abs(MathHelper.WrapAngle(rotation - shot.Rotation)) > shot.Limit ||
            Math.Abs(offY - shot.OffY) > 0.5f ||
            !IsTrailHeld(shot, trail, shot.Limit))
        {
            return false;
        }

        SpriteBatch batch = Main.spriteBatch;
        if (!IsPlainBatch(batch) || !IsSameState(batch, shot))
        {
            return false;
        }

        int at = NumSprites(batch);
        int k = shot.Sprites;
        Texture2D[] textures = TextureInfo(batch);
        if (at + k > textures.Length)
        {
            return false;
        }

        if (k > 0)
        {
            Span<VertexPositionColorTexture> target = VerticesOf(batch).Slice(at * 4, k * 4);
            float dx = anchor.X - shot.Anchor.X;
            float dy = anchor.Y - shot.Anchor.Y;
            if (k >= 4 && (dx != 0f || dy != 0f) && NativeRenderKernels.IsAvailable)
            {
                unsafe
                {
                    fixed (VertexPositionColorTexture* pSrc = shot.Vertices)
                    fixed (VertexPositionColorTexture* pDst = &MemoryMarshal.GetReference(target))
                    {
                        NativeRenderKernels.CopyTranslateVerticesXy(pSrc, pDst, k * 4, dx, dy);
                    }
                }
            }
            else
            {
                shot.Vertices.AsSpan(0, k * 4).CopyTo(target);
                if (dx != 0f || dy != 0f)
                {
                    for (int j = 0; j < target.Length; j++)
                    {
                        target[j].Position.X += dx;
                        target[j].Position.Y += dy;
                    }
                }
            }
            Array.Copy(shot.Textures, 0, textures, at, k);
            NumSprites(batch) = at + k;
        }

        for (int i = 0; i < shot.LightCount; i++)
        {
            ref CapturedLight light = ref shot.Lights[i];
            Lighting.AddLight(light.X, light.Y, light.R, light.G, light.B);
        }

        return true;
    }

    private static EntityRecording StartEntityRecord(EntityShot shot)
    {
        SpriteBatch batch = Main.spriteBatch;
        var r = new EntityRecording
        {
            Outer = _capturingEntity,
            Draws = _appliedDraws,
            Usable = IsPlainBatch(batch) && !Main.gamePaused,
        };
        if (r.Usable)
        {
            r.Start = NumSprites(batch);
            shot.Blend = BlendOf(batch);
            shot.Sampler = SamplerOf(batch);
            shot.Depth = DepthOf(batch);
            shot.Raster = RasterOf(batch);
            shot.Effect = EffectOf(batch);
            shot.Matrix = MatrixOf(batch);
        }
        shot.LightCount = 0;
        _capturingEntity = shot;
        return r;
    }

    private static void FinishEntityRecord(
        EntityShot shot, in EntityRecording r, int type, Vector2 anchor, float rotation, float offY, Vector2 center, Projectile? trail)
    {
        _capturingEntity = r.Outer;
        SpriteBatch batch = Main.spriteBatch;
        shot.Valid = false;
        if (!r.Usable || _appliedDraws != r.Draws || !IsPlainBatch(batch) || !IsSameState(batch, shot) || NumSprites(batch) < r.Start)
        {
            return;
        }

        int k = NumSprites(batch) - r.Start;
        // A culled or procedural draw has no SpriteBatch vertices. Retry it after
        // camera movement instead of making an empty replay valid.
        if (!CanReplaySpriteCount(k))
        {
            return;
        }
        if (shot.Vertices.Length < k * 4)
        {
            shot.Vertices = new VertexPositionColorTexture[Math.Max(k * 4, shot.Vertices.Length * 2)];
        }
        if (shot.Textures.Length < k)
        {
            shot.Textures = new Texture2D[Math.Max(k, shot.Textures.Length * 2)];
        }

        Span<VertexPositionColorTexture> source = VerticesOf(batch).Slice(r.Start * 4, k * 4);
        Array.Copy(TextureInfo(batch), r.Start, shot.Textures, 0, k);

        float radiusSq = 0f;
        if (k >= 4 && NativeRenderKernels.IsAvailable)
        {
            unsafe
            {
                fixed (VertexPositionColorTexture* pSrc = &MemoryMarshal.GetReference(source))
                fixed (VertexPositionColorTexture* pDst = shot.Vertices)
                {
                    radiusSq = NativeRenderKernels.CopyVerticesMaxDistSq(pSrc, pDst, k * 4, center.X, center.Y);
                }
            }
        }
        else
        {
            source.CopyTo(shot.Vertices);
            for (int j = 0; j < source.Length; j++)
            {
                float distSq = Vector2.DistanceSquared(new Vector2(source[j].Position.X, source[j].Position.Y), center);
                if (distSq > radiusSq)
                {
                    radiusSq = distSq;
                }
            }
        }
        float radius = MathF.Sqrt(radiusSq);
        shot.Limit = radius > 0.5f ? 0.5f / radius : MathF.PI;

        if (trail is not null)
        {
            if (shot.Trail.Length != trail.oldPos.Length)
            {
                shot.Trail = new Vector2[trail.oldPos.Length];
            }
            for (int i = 0; i < shot.Trail.Length; i++)
            {
                shot.Trail[i] = trail.oldPos[i] - trail.position;
            }
            if (shot.TrailRotation.Length != trail.oldRot.Length)
            {
                shot.TrailRotation = new float[trail.oldRot.Length];
            }
            Array.Copy(trail.oldRot, shot.TrailRotation, shot.TrailRotation.Length);
        }
        else
        {
            shot.Trail = Array.Empty<Vector2>();
            shot.TrailRotation = Array.Empty<float>();
        }

        shot.Sprites = k;
        shot.Type = type;
        shot.Anchor = anchor;
        shot.Rotation = rotation;
        shot.OffY = offY;
        shot.Tick = Main.GameUpdateCount;
        shot.Split = HighFpsFramePatch.TickSplitCompleted;
        shot.Frame = _frame;
        shot.Valid = true;
    }

    // ---- PlayerReplay ----

    private static void OnCountPlayerDepth(
        DrawPlayerInternalOrig orig, LegacyPlayerRenderer self, Camera camera, Player drawPlayer, Vector2 position,
        float rotation, Vector2 rotationOrigin, float shadow, float alpha, float scale, bool headOnly)
    {
        _playerDepth++;
        try
        {
            orig(self, camera, drawPlayer, position, rotation, rotationOrigin, shadow, alpha, scale, headOnly);
        }
        finally
        {
            _playerDepth--;
        }
    }

    internal static BatchState CaptureBatchState(SpriteBatch batch) =>
        new(BeginCalled(batch), SortMode(batch), BlendOf(batch), SamplerOf(batch), DepthOf(batch), RasterOf(batch), EffectOf(batch), MatrixOf(batch));

    private static PlayerLook CapturePlayerLook(Player player, float rotation, Vector2 rotationOrigin, float shadow, float alpha, float scale, bool headOnly) =>
        new(player.direction, player.gravDir, player.bodyFrame.Y, player.legFrame.Y, player.headFrame.Y,
            player.immune, player.immuneAlpha, player.itemAnimation, player.itemRotation, player.fullRotation,
            player.mount.Active ? player.mount.Type : -1, player.mount._frame, player.mount._frameExtra,
            new(player.compositeFrontArm), new(player.compositeBackArm), player.heldProj, player.HeldItem?.type ?? 0,
            player.wingFrame, player.armor[0]?.type ?? 0, player.armor[1]?.type ?? 0, player.armor[2]?.type ?? 0,
            player.dye[0]?.type ?? 0, player.dye[1]?.type ?? 0, player.dye[2]?.type ?? 0, player.dead, player.stealth,
            player.gfxOffY, rotation, rotationOrigin, shadow, alpha, scale, headOnly);

    private static bool TryReplayPlayer(Player player, Vector2 position, float rotation, Vector2 rotationOrigin, float shadow, float alpha, float scale, bool headOnly)
    {
        if (_playerDepth != 1)
        {
            return false;
        }

        _pendingPlayer = null;
        _capturingPlayer = null;
        if (!_playerActive || !_active || !ShouldRecordAndReplay || Main.gameMenu || player is null || player.ShouldNotDraw ||
            _playerShots is null || _playerCallFrames is null || _playerCalls is null)
        {
            return false;
        }

        int who = player.whoAmI;
        if ((uint)who >= (uint)_playerCallFrames.Length)
        {
            return false;
        }

        if (_playerCallFrames[who] != _frame)
        {
            _playerCallFrames[who] = _frame;
            _playerCalls[who] = 0;
        }

        int slot = _playerCalls[who]++;
        if (slot >= PlayerSlots)
        {
            return false;
        }

        PlayerShot shot = _playerShots[who * PlayerSlots + slot] ??= new PlayerShot();
        PlayerLook look = CapturePlayerLook(player, rotation, rotationOrigin, shadow, alpha, scale, headOnly);
        Vector2 anchor = position - Main.screenPosition;
        Vector2 item = player.itemLocation - position;

        if (shot.Valid && shot.Tick == Main.GameUpdateCount && shot.Split == HighFpsFramePatch.TickSplitCompleted &&
            shot.Frame != _frame && !Main.gamePaused &&
            (!player.mount.Active || !player.UsingSuperCart) &&
            shot.Look == look && Vector2.DistanceSquared(item, shot.Item) <= 0.25f)
        {
            ReplayPlayerShot(shot, anchor, position);
            return true;
        }

        shot.Valid = false;
        shot.LightCount = 0;
        _pendingPlayer = shot;
        _capturingPlayer = shot;
        _pendingLook = look;
        _pendingAnchor = anchor;
        _pendingPosition = position;
        _pendingItem = item;
        _pendingDraws = _appliedDraws;
        _pendingSprites = NumSprites(Main.spriteBatch);
        _pendingState = CaptureBatchState(Main.spriteBatch);
        return false;
    }

    private static void RecordPlayer(ref PlayerDrawSet info)
    {
        if (_playerDepth != 1)
        {
            return;
        }

        PlayerShot? shot = _pendingPlayer;
        _pendingPlayer = null;
        _capturingPlayer = null;
        if (shot is null)
        {
            return;
        }

        SpriteBatch batch = Main.spriteBatch;
        if (_appliedDraws == _pendingDraws && NumSprites(batch) == _pendingSprites &&
            CaptureBatchState(batch) == _pendingState && !Main.gamePaused && info.DrawDataCache is not null)
        {
            shot.Info = info;
            // Avoid aliasing LegacyPlayerRenderer's mutable shared DustCache/GoreCache across players.
            shot.Info.DustCache = shot.Dust;
            shot.Info.GoreCache = shot.Gore;
            shot.Data.Clear();
            shot.Data.AddRange(info.DrawDataCache);
            shot.Look = _pendingLook;
            shot.Anchor = _pendingAnchor;
            shot.Position = _pendingPosition;
            shot.Item = _pendingItem;
            shot.Tick = Main.GameUpdateCount;
            shot.Split = HighFpsFramePatch.TickSplitCompleted;
            shot.Frame = _frame;
            shot.Valid = true;
        }
    }

    private static void ReplayPlayerShot(PlayerShot shot, Vector2 anchor, Vector2 position)
    {
        float dx = anchor.X - shot.Anchor.X;
        float dy = anchor.Y - shot.Anchor.Y;
        int rx = (int)MathF.Round(dx);
        int ry = (int)MathF.Round(dy);

        ReplayedPlayerData.Clear();
        for (int i = 0; i < shot.Data.Count; i++)
        {
            DrawData moved = shot.Data[i];
            moved.position.X += dx;
            moved.position.Y += dy;
            if (moved.useDestinationRectangle)
            {
                moved.destinationRectangle.X += rx;
                moved.destinationRectangle.Y += ry;
            }
            ReplayedPlayerData.Add(moved);
        }

        PlayerDrawSet info = shot.Info;
        Vector2 world = position - shot.Position;
        info.DrawDataCache = ReplayedPlayerData;
        shot.Dust.Clear();
        shot.Gore.Clear();
        info.Position += world;
        info.ItemLocation += world;

        for (int i = 0; i < shot.LightCount; i++)
        {
            ref CapturedLight light = ref shot.Lights[i];
            Lighting.AddLight(light.X, light.Y, light.R, light.G, light.B);
        }

        PlayerDrawLayers.DrawPlayer_RenderAllLayers(ref info);
    }

    // ---- DustReplay ----

    private static int OnNewDustBirth(
        NewDustOrig orig, Vector2 position, int width, int height, int type,
        float speedX, float speedY, int alpha, Color color, float scale)
    {
        int result = orig(position, width, height, type, speedX, speedY, alpha, color, scale);
        if (result < Main.maxDust)
        {
            _dustBorn = true;
        }
        return result;
    }

    private static void OnDrawDust(DrawDustOrig orig, Main self)
    {
        if (!_dustActive || !_active || !ShouldRecordAndReplay || Main.gamePaused)
        {
            _dustValid = false;
            orig(self);
            return;
        }

        if (TryReplayDust())
        {
            return;
        }

        _dustValid = false;
        _dustRecording = true;
        _dustBorn = false;
        DustIndices.Clear();
        DustStarts.Clear();
        DustTypes.Clear();
        DustPlaces.Clear();
        _dustDrawsAtStart = _appliedDraws;
        _dustScreenPos = Main.screenPosition;
        _dustZoom = Main.GameViewMatrix?.Zoom ?? Vector2.One;
        try
        {
            orig(self);
        }
        finally
        {
            _dustRecording = false;
        }
    }

    private static void MarkDust(int index)
    {
        if (!_dustRecording)
        {
            return;
        }

        Dust dust = Main.dust[index];
        if (dust.active)
        {
            DustIndices.Add(index);
            DustStarts.Add(NumSprites(Main.spriteBatch));
            DustTypes.Add(dust.type);
            DustPlaces.Add(dust.position);
        }
    }

    private static void FinishDustRecord()
    {
        if (!_dustRecording)
        {
            return;
        }

        _dustRecording = false;
        SpriteBatch batch = Main.spriteBatch;
        if (_appliedDraws != _dustDrawsAtStart || !BeginCalled(batch) || SortMode(batch) != SpriteSortMode.Deferred)
        {
            return;
        }

        _dustSprites = NumSprites(batch);
        if (_dustVertices.Length < _dustSprites * 4)
        {
            _dustVertices = new VertexPositionColorTexture[Math.Max(_dustSprites * 8, 64)];
        }
        if (_dustTextures.Length < _dustSprites)
        {
            _dustTextures = new Texture2D[Math.Max(_dustSprites * 2, 16)];
        }

        for (int i = 0; i < DustIndices.Count; i++)
        {
            if (!Main.dust[DustIndices[i]].active)
            {
                DustTypes[i] = -1;
            }
        }

        VerticesOf(batch).Slice(0, _dustSprites * 4).CopyTo(_dustVertices);
        Array.Copy(TextureInfo(batch), _dustTextures, _dustSprites);
        _dustTick = Main.GameUpdateCount;
        _dustSplit = HighFpsFramePatch.TickSplitCompleted;
        _dustFrame = _frame;
        _dustValid = true;
    }

    internal static bool DustViewMatches(Vector2 screen, Vector2 zoom, Vector2 current, Vector2 currentZoom) =>
        screen == current && zoom == currentZoom;

    private static bool TryReplayDust()
    {
        if (!_dustValid || _dustBorn || _dustTick != Main.GameUpdateCount ||
            _dustSplit != HighFpsFramePatch.TickSplitCompleted || _dustFrame == _frame ||
            !DustViewMatches(_dustScreenPos, _dustZoom, Main.screenPosition, Main.GameViewMatrix?.Zoom ?? Vector2.One))
        {
            return false;
        }

        for (int j = 0; j < DustIndices.Count; j++)
        {
            Dust dust = Main.dust[DustIndices[j]];
            if (DustTypes[j] >= 0 && (!dust.active || dust.type != DustTypes[j]))
            {
                return false;
            }
        }

        SpriteBatch batch = Main.spriteBatch;
        batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, Main.DefaultSamplerState, DepthStencilState.None, RasterizerState.CullNone, null, Main.GameViewMatrix.TransformationMatrix);
        if (TextureInfo(batch).Length < _dustSprites || _vertexInfo!(batch).Length < _dustSprites)
        {
            batch.End();
            return false;
        }

        Span<VertexPositionColorTexture> target = VerticesOf(batch);
        int dustVertexCount = _dustSprites * 4;
        if (dustVertexCount > 0 && NativeRenderKernels.IsAvailable)
        {
            int dustCount = DustIndices.Count;
            if (_dustTranslateRanges.Length < dustCount)
            {
                _dustTranslateRanges = new NativeRenderKernels.VertexTranslateRange[Math.Max(dustCount, 64)];
            }

            int rangeCount = 0;
            int translatedVertices = 0;
            for (int i = 0; i < dustCount; i++)
            {
                if (DustTypes[i] < 0)
                {
                    continue;
                }

                Vector2 delta = Main.dust[DustIndices[i]].position - DustPlaces[i];
                if (delta != Vector2.Zero)
                {
                    int from = DustStarts[i] * 4;
                    int to = (i + 1 < DustStarts.Count ? DustStarts[i + 1] : _dustSprites) * 4;
                    if (to > from)
                    {
                        _dustTranslateRanges[rangeCount++] = new NativeRenderKernels.VertexTranslateRange
                        {
                            Start = from,
                            End = to,
                            Dx = delta.X,
                            Dy = delta.Y,
                        };
                        translatedVertices += to - from;
                    }
                }
            }

            if (NativeRenderKernels.IsV2Available && rangeCount > 0)
            {
                unsafe
                {
                    fixed (VertexPositionColorTexture* pSrc = _dustVertices)
                    fixed (VertexPositionColorTexture* pTarget = &MemoryMarshal.GetReference(target))
                    fixed (NativeRenderKernels.VertexTranslateRange* pRanges = _dustTranslateRanges)
                    {
                        NativeRenderKernels.CopyTranslateVertexRangesXy(pSrc, pTarget, dustVertexCount, pRanges, rangeCount);
                    }
                }
            }
            else
            {
                _dustVertices.AsSpan(0, dustVertexCount).CopyTo(target);
                if (translatedVertices >= 16)
                {
                    unsafe
                    {
                        fixed (VertexPositionColorTexture* pTarget = &MemoryMarshal.GetReference(target))
                        fixed (NativeRenderKernels.VertexTranslateRange* pRanges = _dustTranslateRanges)
                        {
                            NativeRenderKernels.TranslateVertexRangesXy(pTarget, dustVertexCount, pRanges, rangeCount);
                        }
                    }
                }
                else if (rangeCount > 0)
                {
                    for (int r = 0; r < rangeCount; r++)
                    {
                        ref NativeRenderKernels.VertexTranslateRange range = ref _dustTranslateRanges[r];
                        for (int v = range.Start; v < range.End; v++)
                        {
                            target[v].Position.X += range.Dx;
                            target[v].Position.Y += range.Dy;
                        }
                    }
                }
            }
        }
        else
        {
            _dustVertices.AsSpan(0, dustVertexCount).CopyTo(target);
            for (int i = 0; i < DustIndices.Count; i++)
            {
                if (DustTypes[i] < 0)
                {
                    continue;
                }

                Vector2 delta = Main.dust[DustIndices[i]].position - DustPlaces[i];
                if (delta != Vector2.Zero)
                {
                    int from = DustStarts[i] * 4;
                    int to = (i + 1 < DustStarts.Count ? DustStarts[i + 1] : _dustSprites) * 4;
                    for (int v = from; v < to; v++)
                    {
                        target[v].Position.X += delta.X;
                        target[v].Position.Y += delta.Y;
                    }
                }
            }
        }

        Array.Copy(_dustTextures, TextureInfo(batch), _dustSprites);
        NumSprites(batch) = _dustSprites;
        batch.End();
        Main.pixelShader.CurrentTechnique.Passes[0].Apply();
        _dustFrame = _frame;
        return true;
    }

    private static void Reset()
    {
        _active = false;
        _playerActive = false;
        _dustActive = false;
        _npcShots = null;
        _projShots = null;
        _npcFrames = null;
        _projFrames = null;
        _playerShots = null;
        _playerCallFrames = null;
        _playerCalls = null;
        _vertexInfo = null;
        _capturingEntity = null;
        _capturingPlayer = null;
        _pendingPlayer = null;
        ReplayedPlayerData.Clear();
        DustIndices.Clear();
        DustStarts.Clear();
        DustTypes.Clear();
        DustPlaces.Clear();
        _dustVertices = Array.Empty<VertexPositionColorTexture>();
        _dustTextures = Array.Empty<Texture2D>();
        _dustTranslateRanges = Array.Empty<NativeRenderKernels.VertexTranslateRange>();
        _dustValid = false;
        _dustRecording = false;
        _dustBorn = false;
        _lastDrawTick = uint.MaxValue;
        _emaFramesPerTick = 1f;
    }
}
