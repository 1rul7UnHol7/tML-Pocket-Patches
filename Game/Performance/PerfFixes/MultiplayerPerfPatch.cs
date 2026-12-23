using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance.PerfFixes;

/// <summary>
/// Ported multiplayer fixes and optimizations from PerformanceFixes (without ModPlayer/ModPacket dependencies):
/// <list type="bullet">
/// <item><c>ClientSpawnGuard</c>: blocks client-side ghost NPC spawns inside <see cref="TileLoader.KillTile"/>.</item>
/// <item><c>TileStreaming</c>: client-side unloaded-section velocity hold (with 30-tick cap per continuous wait) + host/server velocity lookahead section streaming.</item>
/// <item><c>PlayerSmoothing</c>: smooths remote player server-correction snaps via a static per-player state table.</item>
/// <item><c>WeakPcMode</c>: throttles far-offscreen non-boss NPCs, ordinary shots and items to 1/6 tick rate (zoom-aware, statically hooked).</item>
/// <item><c>OtherPlayersAttacks</c>: skips drawing other players' friendly damaging projectiles while keeping updates/lifecycle, healing, enemy attacks, and PvP intact.</item>
/// </list>
/// </summary>
internal static class MultiplayerPerfPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    // ---- Delegates ----
    private delegate void KillTileOrig(int i, int j, int type, ref bool fail, ref bool effectOnly, ref bool noItem);
    private delegate void KillTileHook(KillTileOrig orig, int i, int j, int type, ref bool fail, ref bool effectOnly, ref bool noItem);
    private delegate int NewNpcOrig(IEntitySource source, int x, int y, int type, int start, float ai0, float ai1, float ai2, float ai3, int target);
    private delegate int NewNpcHook(NewNpcOrig orig, IEntitySource source, int x, int y, int type, int start, float ai0, float ai1, float ai2, float ai3, int target);
    private delegate void PlayerVoidOrig(Player player);
    private delegate void PlayerVoidHook(PlayerVoidOrig orig, Player player);
    private delegate void ModifyDrawInfoOrig(ref PlayerDrawSet drawInfo);
    private delegate void ModifyDrawInfoHook(ModifyDrawInfoOrig orig, ref PlayerDrawSet drawInfo);
    private delegate void UpdateNpcOrig(NPC self, int i);
    private delegate void UpdateNpcHook(UpdateNpcOrig orig, NPC self, int i);
    private delegate void UpdateProjOrig(Projectile self, int i);
    private delegate void UpdateProjHook(UpdateProjOrig orig, Projectile self, int i);
    private delegate void UpdateItemOrig(Item self, int i);
    private delegate void UpdateItemHook(UpdateItemOrig orig, Item self, int i);
    private delegate void DrawProjDirectOrig(Main self, Projectile proj);
    private delegate void DrawProjDirectHook(DrawProjDirectOrig orig, Main self, Projectile proj);

    // ---- ClientSpawnGuard ----
    [ThreadStatic]
    private static int _killTileDepth;

    // ---- TileStreaming (Client + Server) ----
    private const int GiveUpTicks = 30;
    private const int LookAheadTicks = 3;
    private const int MarginTiles = 3;
    private const float ResendDistanceSq = 640f * 640f;
    private const float ServerFarJumpSq = 1600f * 1600f;

    private static bool _tileStreamingEnabled;
    private static int _heldTicks;
    private static Vector2 _heldVelocity;
    private static Vector2 _heldPosition;
    private static bool _holding;
    private static Vector2 _lastSentPos;
    private static readonly bool[] ServerArrived = new bool[255];
    private static readonly Vector2[] ServerLastCenter = new Vector2[255];

    // ---- PlayerSmoothing ----
    private struct SmoothState
    {
        public Vector2 EndOfUpdate;
        public Vector2 Offset;
        public bool Tracked;
    }

    private const float MaxSmoothJump = 480f;
    private const float SmoothDecay = 0.75f;
    private static bool _smoothPlayersEnabled;
    private static readonly SmoothState[] SmoothStates = new SmoothState[256];

    // ---- WeakPcMode ----
    private const uint WeakPcEvery = 6u;
    private const int WeakPcMargin = 960;
    private static uint _bossCheckedAt = uint.MaxValue;
    private static bool _bossAlive;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var created = new List<IDisposable>();
        var order = new DetourConfig("app.com.tmlpocket.perf.multiplayer", priority: 845);
        int features = 0;

        if (config.BlockClientTileSpawns && !Main.dedServ)
        {
            if (InstallClientSpawnGuard(created, order))
            {
                features++;
            }
        }

        _tileStreamingEnabled = config.TileStreaming;
        if (config.TileStreaming && !Main.dedServ)
        {
            InstallTileStreamingClient(created, order);
            features++;
        }

        _smoothPlayersEnabled = config.SmoothOtherPlayers && !Main.dedServ;
        if (_smoothPlayersEnabled)
        {
            InstallPlayerSmoothing(created, order);
            features++;
        }

        if (config.WeakPcMode && !Main.dedServ)
        {
            InstallWeakPcMode(created, order);
            features++;
        }

        if (config.HideOtherPlayersAttacks && !Main.dedServ)
        {
            InstallHideOtherPlayersAttacks(created, order);
            features++;
        }

        if (features > 0)
        {
            created.Insert(0, new AssetMemoryPatch.CallbackDisposable(Reset));
            Console.WriteLine($"[MobilePerfMultiplayer] Active ({features} feature(s)).");
        }

        return created;
    }

    internal static void OnWorldUnload()
    {
        _heldTicks = 0;
        _holding = false;
        _heldVelocity = _heldPosition = _lastSentPos = default;
        Array.Clear(ServerArrived);
        Array.Clear(SmoothStates);
        _bossCheckedAt = uint.MaxValue;
    }

    internal static void OnPostUpdateEverything()
    {
        if (!_tileStreamingEnabled || Main.netMode != 2)
        {
            return;
        }

        for (int i = 0; i < 255; i++)
        {
            Player player = Main.player[i];
            RemoteClient client = Netplay.Clients[i];
            if (!player.active || !client.IsActive || client.State < 10)
            {
                ServerArrived[i] = false;
                continue;
            }

            if (!ServerArrived[i] || Vector2.DistanceSquared(player.Center, ServerLastCenter[i]) > ServerFarJumpSq)
            {
                ServerArrived[i] = true;
                RemoteClient.CheckSection(i, player.Center, 2);
            }

            ServerLastCenter[i] = player.Center;
            if (!player.dead && player.velocity.LengthSquared() >= 4f)
            {
                StreamSectionAhead(i, player.Center + player.velocity * 30f);
                StreamSectionAhead(i, player.Center + player.velocity * 60f);
            }
        }
    }

    private static void StreamSectionAhead(int client, Vector2 at)
    {
        at.X = Math.Clamp(at.X, 0f, Main.maxTilesX * 16f - 1f);
        at.Y = Math.Clamp(at.Y, 0f, Main.maxTilesY * 16f - 1f);
        int x = Netplay.GetSectionX((int)(at.X / 16f));
        int y = Netplay.GetSectionY((int)(at.Y / 16f));
        if (x >= 0 && x < Main.maxSectionsX && y >= 0 && y < Main.maxSectionsY && !Netplay.Clients[client].TileSections[x, y])
        {
            RemoteClient.CheckSection(client, at);
        }
    }

    // =========================================================================
    // 1. ClientSpawnGuard
    // =========================================================================

    private static bool InstallClientSpawnGuard(List<IDisposable> created, DetourConfig order)
    {
        Type byRefBool = typeof(bool).MakeByRefType();
        MethodInfo? killTile = typeof(TileLoader).GetMethod(
            nameof(TileLoader.KillTile),
            BindingFlags.Static | BindingFlags.Public,
            null,
            new[] { typeof(int), typeof(int), typeof(int), byRefBool, byRefBool, byRefBool },
            null);
        MethodInfo? newNpc = typeof(NPC).GetMethod(
            nameof(NPC.NewNPC),
            BindingFlags.Static | BindingFlags.Public,
            null,
            new[] { typeof(IEntitySource), typeof(int), typeof(int), typeof(int), typeof(int), typeof(float), typeof(float), typeof(float), typeof(float), typeof(int) },
            null);
        if (killTile is null || newNpc is null)
        {
            return false;
        }

        created.Add(new Hook(killTile, (KillTileHook)OnTrackKillTile, order));
        created.Add(new Hook(newNpc, (NewNpcHook)OnRefuseClientNpcSpawn, order));
        return true;
    }

    private static void OnTrackKillTile(KillTileOrig orig, int i, int j, int type, ref bool fail, ref bool effectOnly, ref bool noItem)
    {
        _killTileDepth++;
        try
        {
            orig(i, j, type, ref fail, ref effectOnly, ref noItem);
        }
        finally
        {
            _killTileDepth--;
        }
    }

    private static int OnRefuseClientNpcSpawn(
        NewNpcOrig orig, IEntitySource source, int x, int y, int type, int start,
        float ai0, float ai1, float ai2, float ai3, int target)
    {
        if (_killTileDepth > 0 && Main.netMode == 1)
        {
            return Main.maxNPCs;
        }
        return orig(source, x, y, type, start, ai0, ai1, ai2, ai3, target);
    }

    // =========================================================================
    // 2. TileStreaming (client hooks on PlayerLoader)
    // =========================================================================

    private static void InstallTileStreamingClient(List<IDisposable> created, DetourConfig order)
    {
        MethodInfo? preMove = typeof(PlayerLoader).GetMethod(nameof(PlayerLoader.PreUpdateMovement), AnyFlags, null, new[] { typeof(Player) }, null);
        MethodInfo? postUpdate = typeof(PlayerLoader).GetMethod(nameof(PlayerLoader.PostUpdate), AnyFlags, null, new[] { typeof(Player) }, null);
        MethodInfo? enterWorld = typeof(PlayerLoader).GetMethod(nameof(PlayerLoader.OnEnterWorld), AnyFlags, null, new[] { typeof(Player) }, null);

        if (preMove is not null)
        {
            created.Add(new Hook(preMove, (PlayerVoidHook)OnTileStreamPreUpdateMovement, order));
        }
        if (postUpdate is not null)
        {
            created.Add(new Hook(postUpdate, (PlayerVoidHook)OnTileStreamPostUpdate, order));
        }
        if (enterWorld is not null)
        {
            created.Add(new Hook(enterWorld, (PlayerVoidHook)OnTileStreamEnterWorld, order));
        }
    }

    private static void OnTileStreamPreUpdateMovement(PlayerVoidOrig orig, Player player)
    {
        orig(player);
        if (Main.netMode != 1 || player.whoAmI != Main.myPlayer)
        {
            return;
        }

        _holding = false;
        if (!TryHoldForTiles(player.active && !player.dead && !player.ghost && NeedsTilesAhead(player), ref _heldTicks))
        {
            return;
        }

        _heldVelocity = player.velocity;
        _heldPosition = player.position;
        player.velocity = Vector2.Zero;
        _holding = true;
    }

    internal static bool TryHoldForTiles(bool missing, ref int ticks)
    {
        // Only the end of a gap rearms the hold. A knockback or teleport can veto
        // velocity restoration without buying another half-second of immobilization.
        if (!missing) ticks = 0;
        if (!missing || ticks >= GiveUpTicks) return false;
        ticks++;
        return true;
    }

    internal static bool ShouldRestoreHeldVelocity(
        bool holding,
        bool dead,
        bool ghost,
        bool active,
        Vector2 currentVelocity,
        Vector2 currentPosition,
        Vector2 heldPosition)
    {
        if (!holding || dead || ghost || !active)
        {
            return false;
        }

        if (currentVelocity != Vector2.Zero)
        {
            return false;
        }

        return Vector2.DistanceSquared(currentPosition, heldPosition) <= 4f;
    }

    private static void OnTileStreamPostUpdate(PlayerVoidOrig orig, Player player)
    {
        orig(player);
        if (player.whoAmI != Main.myPlayer)
        {
            return;
        }

        bool wasHolding = _holding;
        if (_holding)
        {
            _holding = false;
            if (ShouldRestoreHeldVelocity(
                    holding: true,
                    player.dead,
                    player.ghost,
                    player.active,
                    player.velocity,
                    player.position,
                    _heldPosition))
            {
                player.velocity = _heldVelocity;
            }
        }

        if (Main.netMode == 1 &&
            ((wasHolding && _heldTicks % 15 == 1) || Vector2.DistanceSquared(player.position, _lastSentPos) > ResendDistanceSq))
        {
            _lastSentPos = player.position;
            NetMessage.SendData(13, -1, -1, null, player.whoAmI);
        }
    }

    private static void OnTileStreamEnterWorld(PlayerVoidOrig orig, Player player)
    {
        orig(player);
        if (player.whoAmI == Main.myPlayer)
        {
            _lastSentPos = player.position;
            _heldTicks = 0;
            _holding = false;
        }
    }

    private static bool NeedsTilesAhead(Player player)
    {
        if (Main.sectionManager is null)
        {
            return false;
        }

        Rectangle box = player.Hitbox;
        Vector2 ahead = player.velocity * LookAheadTicks;
        float left = Math.Min(box.Left, box.Left + ahead.X);
        float right = Math.Max(box.Right, box.Right + ahead.X);
        float top = Math.Min(box.Top, box.Top + ahead.Y);
        float bottom = Math.Max(box.Bottom, box.Bottom + ahead.Y);

        int x0 = Math.Clamp((int)(left / 16f) - MarginTiles, 0, Main.maxTilesX - 1);
        int x1 = Math.Clamp((int)(right / 16f) + MarginTiles, 0, Main.maxTilesX - 1);
        int y0 = Math.Clamp((int)(top / 16f) - MarginTiles, 0, Main.maxTilesY - 1);
        int y1 = Math.Clamp((int)(bottom / 16f) + MarginTiles, 0, Main.maxTilesY - 1);
        return !Main.sectionManager.TilesLoaded(x0, y0, x1, y1);
    }

    // =========================================================================
    // 3. PlayerSmoothing
    // =========================================================================

    private static void InstallPlayerSmoothing(List<IDisposable> created, DetourConfig order)
    {
        MethodInfo? preUpdate = typeof(PlayerLoader).GetMethod(nameof(PlayerLoader.PreUpdate), AnyFlags, null, new[] { typeof(Player) }, null);
        MethodInfo? postUpdate = typeof(PlayerLoader).GetMethod(nameof(PlayerLoader.PostUpdate), AnyFlags, null, new[] { typeof(Player) }, null);
        MethodInfo? modifyDraw = typeof(PlayerLoader).GetMethod(nameof(PlayerLoader.ModifyDrawInfo), AnyFlags, null, new[] { typeof(PlayerDrawSet).MakeByRefType() }, null);

        if (preUpdate is not null)
        {
            created.Add(new Hook(preUpdate, (PlayerVoidHook)OnSmoothPreUpdate, order));
        }
        if (postUpdate is not null)
        {
            created.Add(new Hook(postUpdate, (PlayerVoidHook)OnSmoothPostUpdate, order));
        }
        if (modifyDraw is not null)
        {
            created.Add(new Hook(modifyDraw, (ModifyDrawInfoHook)OnSmoothModifyDrawInfo, order));
        }
    }

    private static void OnSmoothPreUpdate(PlayerVoidOrig orig, Player player)
    {
        orig(player);
        int who = player.whoAmI;
        if ((uint)who >= (uint)SmoothStates.Length)
        {
            return;
        }

        ref SmoothState state = ref SmoothStates[who];
        if (!_smoothPlayersEnabled || Main.netMode != 1 || who == Main.myPlayer || !player.active)
        {
            state.Tracked = false;
            state.Offset = Vector2.Zero;
            return;
        }

        if (state.Tracked)
        {
            Vector2 jump = state.EndOfUpdate - player.position;
            float length = jump.Length();
            if (length > MaxSmoothJump || player.dead)
            {
                state.Offset = Vector2.Zero;
            }
            else if (length > 1f)
            {
                state.Offset += jump;
                if (state.Offset.Length() > MaxSmoothJump)
                {
                    state.Offset = Vector2.Normalize(state.Offset) * MaxSmoothJump;
                }
            }
        }

        state.Offset *= SmoothDecay;
        if (state.Offset.LengthSquared() < 0.25f)
        {
            state.Offset = Vector2.Zero;
        }
    }

    private static void OnSmoothPostUpdate(PlayerVoidOrig orig, Player player)
    {
        orig(player);
        int who = player.whoAmI;
        if (_smoothPlayersEnabled && Main.netMode == 1 && who != Main.myPlayer && player.active && (uint)who < (uint)SmoothStates.Length)
        {
            SmoothStates[who].EndOfUpdate = player.position;
            SmoothStates[who].Tracked = true;
        }
    }

    private static void OnSmoothModifyDrawInfo(ModifyDrawInfoOrig orig, ref PlayerDrawSet drawInfo)
    {
        orig(ref drawInfo);
        if (!_smoothPlayersEnabled || Main.netMode != 1 || drawInfo.headOnlyRender || drawInfo.drawPlayer is null)
        {
            return;
        }

        int who = drawInfo.drawPlayer.whoAmI;
        if (who != Main.myPlayer && (uint)who < (uint)SmoothStates.Length)
        {
            Vector2 offset = SmoothStates[who].Offset;
            if (offset != Vector2.Zero)
            {
                drawInfo.Position += offset;
            }
        }
    }

    // =========================================================================
    // 4. WeakPcMode (multiplayer client offscreen entity 1/6 throttling)
    // =========================================================================

    private static void InstallWeakPcMode(List<IDisposable> created, DetourConfig order)
    {
        created.Add(new Hook(PerfPatchManager.Method(typeof(NPC), nameof(NPC.UpdateNPC), typeof(int)), (UpdateNpcHook)OnWeakPcNpc, order));
        created.Add(new Hook(PerfPatchManager.Method(typeof(Projectile), nameof(Projectile.Update), typeof(int)), (UpdateProjHook)OnWeakPcProjectile, order));
        created.Add(new Hook(PerfPatchManager.Method(typeof(Item), nameof(Item.UpdateItem), typeof(int)), (UpdateItemHook)OnWeakPcItem, order));
    }

    private static void OnWeakPcNpc(UpdateNpcOrig orig, NPC self, int i)
    {
        if (Main.netMode != 1 || !self.active || i == Main.LocalPlayer.talkNPC ||
            (!self.townNPC && !self.CountsAsACritter &&
             (self.boss || self.realLife >= 0 || NPCID.Sets.ShouldBeCountedAsBoss[self.type] || AnyBossAlive())) ||
            !ShouldSkipOffscreen(i, self.Hitbox))
        {
            orig(self, i);
        }
    }

    private static void OnWeakPcProjectile(UpdateProjOrig orig, Projectile self, int i)
    {
        if (Main.netMode != 1 || !IsOrdinaryRemoteAttack(self, Main.myPlayer, Main.player) ||
            !ShouldSkipOffscreen(i, self.Hitbox))
        {
            orig(self, i);
        }
    }

    // A hitbox only bounds simple ballistic shots. Keep custom AI/draw, tethers,
    // beams, summons, held weapons, traps, NPC attacks and PvP at full fidelity.
    internal static bool IsOrdinaryRemoteAttack(Projectile p, int local, Player[] players)
    {
        int owner = p.owner;
        if (!p.active || !p.friendly || p.hostile || p.damage <= 0 ||
            owner == local || (uint)owner >= 255 || (uint)owner >= (uint)players.Length ||
            p.npcProj || p.trap || p.minion || p.sentry || p.bobber || p.aiStyle != 1 || p.extraUpdates > 1 ||
            p.type <= 0 || p.type >= ProjectileID.Count || p.ModProjectile is not null)
        {
            return false;
        }

        Player? shooter = players[owner];
        return shooter is { active: true } && shooter.heldProj != p.whoAmI &&
            (!shooter.hostile || ((uint)local < (uint)players.Length && players[local] is { hostile: false })) &&
            !ProjectileID.Sets.IsAWhip[p.type] && !ProjectileID.Sets.MinionShot[p.type] &&
            !ProjectileID.Sets.SentryShot[p.type] && ProjectileID.Sets.DrawScreenCheckFluff[p.type] <= WeakPcMargin;
    }

    private static void OnWeakPcItem(UpdateItemOrig orig, Item self, int i)
    {
        if (Main.netMode != 1 || !self.active || !ShouldSkipOffscreen(i, self.Hitbox))
        {
            orig(self, i);
        }
    }

    private static bool AnyBossAlive()
    {
        if (_bossCheckedAt != Main.GameUpdateCount)
        {
            _bossCheckedAt = Main.GameUpdateCount;
            _bossAlive = false;
            foreach (NPC npc in Main.ActiveNPCs)
            {
                if (npc.boss || NPCID.Sets.ShouldBeCountedAsBoss[npc.type])
                {
                    _bossAlive = true;
                    break;
                }
            }
        }
        return _bossAlive;
    }

    private static bool ShouldSkipOffscreen(int index, Rectangle hitbox)
    {
        if ((uint)((int)Main.GameUpdateCount + index) % WeakPcEvery == 0)
        {
            return false;
        }

        Vector2 zoom = Main.GameViewMatrix?.Zoom ?? Vector2.One;
        int padX = WeakPcMargin + (zoom.X > 0.05f && zoom.X < 1f ? (int)(Main.screenWidth * (1f / zoom.X - 1f) * 0.5f) : 0);
        int padY = WeakPcMargin + (zoom.Y > 0.05f && zoom.Y < 1f ? (int)(Main.screenHeight * (1f / zoom.Y - 1f) * 0.5f) : 0);
        var expanded = new Rectangle(
            (int)Main.screenPosition.X - padX,
            (int)Main.screenPosition.Y - padY,
            Main.screenWidth + padX * 2,
            Main.screenHeight + padY * 2);
        return !expanded.Intersects(hitbox);
    }

    // =========================================================================
    // 5. HideOtherPlayersAttacks
    // =========================================================================

    private static void InstallHideOtherPlayersAttacks(List<IDisposable> created, DetourConfig order)
    {
        // Only suppress drawing so Projectile.Update() keeps decrementing timeLeft and updating
        // minions, sentries, yoyos, whips, flails, and held weapons authoritatively.
        created.Add(new Hook(PerfPatchManager.Method(typeof(Main), "DrawProjDirect", typeof(Projectile)), (DrawProjDirectHook)OnHideOtherProjDraw, order));
    }

    private static void OnHideOtherProjDraw(DrawProjDirectOrig orig, Main self, Projectile proj)
    {
        if (Main.netMode != 1 || !IsOrdinaryRemoteAttack(proj, Main.myPlayer, Main.player))
        {
            orig(self, proj);
        }
    }

    private static void Reset()
    {
        _tileStreamingEnabled = false;
        _smoothPlayersEnabled = false;
        _killTileDepth = 0;
        OnWorldUnload();
    }
}
