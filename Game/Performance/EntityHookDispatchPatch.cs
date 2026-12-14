using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.Core;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Phase 3 global entity hook dispatch optimization for heavy modpacks and multi-segment worm bosses:
/// 1. Replaces per-entity <see cref="GlobalHookList{TGlobal}.Enumerate(IEntityWithGlobals{TGlobal})"/>
///    interface dispatch and <see cref="EntityGlobalsEnumerator{TGlobal}"/> indirection in the hottest
///    <see cref="NPCLoader"/> and <see cref="ProjectileLoader"/> methods with pre-flattened per-type
///    struct tables (<c>null</c> for empty types -> single branch) and direct <c>_globals</c> access.
/// 2. Guards purely visual <see cref="NPCLoader.DrawEffects"/> for ordinary non-boss NPCs well outside
///    the padded viewport (never skipping AI, hitboxes, life regen, or boss/multi-segment entities).
/// </summary>
internal static class EntityHookDispatchPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const float OffscreenDrawEffectsMargin = 520f;
    private const float LowEndDrawEffectsMargin = 320f;

    private readonly struct HookEntry<TGlobal> where TGlobal : class
    {
        public readonly TGlobal BaseGlobal;
        public readonly short PerEntityIndex;

        public HookEntry(TGlobal baseGlobal, short perEntityIndex)
        {
            BaseGlobal = baseGlobal;
            PerEntityIndex = perEntityIndex;
        }
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetTables();
    }

    private delegate void NpcResetEffectsOrig(NPC npc);
    private delegate void NpcResetEffectsHook(NpcResetEffectsOrig orig, NPC npc);
    private delegate bool NpcPreAiOrig(NPC npc);
    private delegate bool NpcPreAiHook(NpcPreAiOrig orig, NPC npc);
    private delegate void NpcAiOrig(NPC npc);
    private delegate void NpcAiHook(NpcAiOrig orig, NPC npc);
    private delegate void NpcPostAiOrig(NPC npc);
    private delegate void NpcPostAiHook(NpcPostAiOrig orig, NPC npc);
    private delegate void NpcUpdateLifeRegenOrig(NPC npc, ref int damage);
    private delegate void NpcUpdateLifeRegenHook(NpcUpdateLifeRegenOrig orig, NPC npc, ref int damage);
    private delegate void NpcFindFrameOrig(NPC npc, int frameHeight);
    private delegate void NpcFindFrameHook(NpcFindFrameOrig orig, NPC npc, int frameHeight);
    private delegate void NpcDrawEffectsOrig(NPC npc, ref Color drawColor);
    private delegate void NpcDrawEffectsHook(NpcDrawEffectsOrig orig, NPC npc, ref Color drawColor);
    private delegate bool NpcPreDrawOrig(NPC npc, SpriteBatch spriteBatch, Vector2 screenPos, Color drawColor);
    private delegate bool NpcPreDrawHook(NpcPreDrawOrig orig, NPC npc, SpriteBatch spriteBatch, Vector2 screenPos, Color drawColor);
    private delegate void NpcPostDrawOrig(NPC npc, SpriteBatch spriteBatch, Vector2 screenPos, Color drawColor);
    private delegate void NpcPostDrawHook(NpcPostDrawOrig orig, NPC npc, SpriteBatch spriteBatch, Vector2 screenPos, Color drawColor);

    private delegate bool ProjPreAiOrig(Projectile projectile);
    private delegate bool ProjPreAiHook(ProjPreAiOrig orig, Projectile projectile);
    private delegate void ProjAiOrig(Projectile projectile);
    private delegate void ProjAiHook(ProjAiOrig orig, Projectile projectile);
    private delegate void ProjPostAiOrig(Projectile projectile);
    private delegate void ProjPostAiHook(ProjPostAiOrig orig, Projectile projectile);
    private delegate bool ProjShouldUpdatePosOrig(Projectile projectile);
    private delegate bool ProjShouldUpdatePosHook(ProjShouldUpdatePosOrig orig, Projectile projectile);
    private delegate bool ProjPreDrawOrig(Projectile projectile, ref Color lightColor);
    private delegate bool ProjPreDrawHook(ProjPreDrawOrig orig, Projectile projectile, ref Color lightColor);
    private delegate void ProjPostDrawOrig(Projectile projectile, Color lightColor);
    private delegate void ProjPostDrawHook(ProjPostDrawOrig orig, Projectile projectile, Color lightColor);

    private delegate void PlayerVoidOrig(Player player);
    private delegate void PlayerVoidHook(PlayerVoidOrig orig, Player player);
    private delegate void PlayerHideDrawLayersOrig(PlayerDrawSet drawInfo);
    private delegate void PlayerHideDrawLayersHook(PlayerHideDrawLayersOrig orig, PlayerDrawSet drawInfo);

    private delegate void ItemPlayerOrig(Item item, Player player);
    private delegate void ItemPlayerHook(ItemPlayerOrig orig, Item item, Player player);
    private delegate void ItemPlayerBoolOrig(Item item, Player player, bool hideVisual);
    private delegate void ItemPlayerBoolHook(ItemPlayerBoolOrig orig, Item item, Player player, bool hideVisual);

    private delegate void TileDrawEffectsOrig(int i, int j, int type, SpriteBatch spriteBatch, ref TileDrawInfo drawData);
    private delegate void TileDrawEffectsHook(TileDrawEffectsOrig orig, int i, int j, int type, SpriteBatch spriteBatch, ref TileDrawInfo drawData);
    private delegate void TileModifyLightOrig(int i, int j, int type, ref float r, ref float g, ref float b);
    private delegate void TileModifyLightHook(TileModifyLightOrig orig, int i, int j, int type, ref float r, ref float g, ref float b);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_globals")]
    private static extern ref GlobalNPC[] NpcGlobalsRef(NPC npc);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_globals")]
    private static extern ref GlobalProjectile[] ProjGlobalsRef(Projectile projectile);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_globals")]
    private static extern ref GlobalItem[] ItemGlobalsRef(Item item);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "modPlayers")]
    private static extern ref ModPlayer[] PlayerModPlayersRef(Player player);

    private static HookEntry<GlobalNPC>[]?[]? _npcResetEffects;
    private static HookEntry<GlobalNPC>[]?[]? _npcPreAi;
    private static HookEntry<GlobalNPC>[]?[]? _npcAi;
    private static HookEntry<GlobalNPC>[]?[]? _npcPostAi;
    private static HookEntry<GlobalNPC>[]?[]? _npcUpdateLifeRegen;
    private static HookEntry<GlobalNPC>[]?[]? _npcFindFrame;
    private static HookEntry<GlobalNPC>[]?[]? _npcDrawEffects;
    private static HookEntry<GlobalNPC>[]?[]? _npcPreDraw;
    private static HookEntry<GlobalNPC>[]?[]? _npcPostDraw;

    private static HookEntry<GlobalProjectile>[]?[]? _projPreAi;
    private static HookEntry<GlobalProjectile>[]?[]? _projAi;
    private static HookEntry<GlobalProjectile>[]?[]? _projPostAi;
    private static HookEntry<GlobalProjectile>[]?[]? _projShouldUpdatePos;
    private static HookEntry<GlobalProjectile>[]?[]? _projPreDraw;
    private static HookEntry<GlobalProjectile>[]?[]? _projPostDraw;

    // Wave 8 #12: Pre-flattened PlayerLoader, ItemLoader, & TileLoader dispatch tables
    private static int[]? _playerResetEffects;
    private static int[]? _playerPreUpdate;
    private static int[]? _playerPreUpdateBuffs;
    private static int[]? _playerPostUpdateBuffs;
    private static int[]? _playerUpdateEquips;
    private static int[]? _playerPostUpdateEquips;
    private static int[]? _playerPostUpdateMisc;
    private static int[]? _playerPostUpdateRunSpeeds;
    private static int[]? _playerPreUpdateMovement;
    private static int[]? _playerPostUpdate;
    private static int[]? _playerHideDrawLayers;

    private static HookEntry<GlobalItem>[]?[]? _itemUpdateInventory;
    private static HookEntry<GlobalItem>[]?[]? _itemUpdateAccessory;
    private static HookEntry<GlobalItem>[]?[]? _itemUpdateEquip;
    private static HookEntry<GlobalItem>[]?[]? _itemUpdateVanity;
    private static HookEntry<GlobalItem>[]?[]? _itemUpdateVisibleAccessory;
    private static HookEntry<GlobalItem>[]?[]? _itemHoldItem;

    private static ModTile?[]? _modTileDrawEffects;
    private static GlobalTile[]? _globalTileDrawEffects;
    private static ModTile?[]? _modTileModifyLight;
    private static GlobalTile[]? _globalTileModifyLight;

    private static bool _cullOffscreenDrawEffects;
    private static float _drawEffectsMargin = OffscreenDrawEffectsMargin;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var created = new List<IDisposable>();
        if (!config.HotLoopPooling && !config.TileBatching && !config.OffscreenVisualDrawCulling)
        {
            return created;
        }

        if (!GlobalTypeLookups<GlobalNPC>.Initialized || !GlobalTypeLookups<GlobalProjectile>.Initialized)
        {
            return created;
        }

        ResetTables();
        _cullOffscreenDrawEffects = config.OffscreenVisualDrawCulling;
        _drawEffectsMargin = config.LowEndCullMargins ? LowEndDrawEffectsMargin : OffscreenDrawEffectsMargin;

        var order = new DetourConfig("app.com.tmlpocket.perf.entityhooks", priority: 903);
        int npcHooks = 0;
        int projHooks = 0;
        int playerHooks = 0;
        int itemHooks = 0;
        int tileHooks = 0;

        try
        {
            _npcResetEffects = BuildTable<GlobalNPC>(typeof(NPCLoader), "HookResetEffects");
            if (_npcResetEffects is not null && TryHook(created, typeof(NPCLoader), nameof(NPCLoader.ResetEffects), new[] { typeof(NPC) }, (NpcResetEffectsHook)OnNpcResetEffects, order))
                npcHooks++;

            _npcPreAi = BuildTable<GlobalNPC>(typeof(NPCLoader), "HookPreAI");
            if (_npcPreAi is not null && TryHook(created, typeof(NPCLoader), nameof(NPCLoader.PreAI), new[] { typeof(NPC) }, (NpcPreAiHook)OnNpcPreAi, order))
                npcHooks++;

            _npcAi = BuildTable<GlobalNPC>(typeof(NPCLoader), "HookAI");
            if (_npcAi is not null && TryHook(created, typeof(NPCLoader), nameof(NPCLoader.AI), new[] { typeof(NPC) }, (NpcAiHook)OnNpcAi, order))
                npcHooks++;

            _npcPostAi = BuildTable<GlobalNPC>(typeof(NPCLoader), "HookPostAI");
            if (_npcPostAi is not null && TryHook(created, typeof(NPCLoader), nameof(NPCLoader.PostAI), new[] { typeof(NPC) }, (NpcPostAiHook)OnNpcPostAi, order))
                npcHooks++;

            _npcUpdateLifeRegen = BuildTable<GlobalNPC>(typeof(NPCLoader), "HookUpdateLifeRegen");
            if (_npcUpdateLifeRegen is not null && TryHook(created, typeof(NPCLoader), nameof(NPCLoader.UpdateLifeRegen), new[] { typeof(NPC), typeof(int).MakeByRefType() }, (NpcUpdateLifeRegenHook)OnNpcUpdateLifeRegen, order))
                npcHooks++;

            _npcFindFrame = BuildTable<GlobalNPC>(typeof(NPCLoader), "HookFindFrame");
            if (_npcFindFrame is not null && TryHook(created, typeof(NPCLoader), nameof(NPCLoader.FindFrame), new[] { typeof(NPC), typeof(int) }, (NpcFindFrameHook)OnNpcFindFrame, order))
                npcHooks++;

            _npcDrawEffects = BuildTable<GlobalNPC>(typeof(NPCLoader), "HookDrawEffects");
            if (_npcDrawEffects is not null && TryHook(created, typeof(NPCLoader), nameof(NPCLoader.DrawEffects), new[] { typeof(NPC), typeof(Color).MakeByRefType() }, (NpcDrawEffectsHook)OnNpcDrawEffects, order))
                npcHooks++;

            _npcPreDraw = BuildTable<GlobalNPC>(typeof(NPCLoader), "HookPreDraw");
            if (_npcPreDraw is not null && TryHook(created, typeof(NPCLoader), nameof(NPCLoader.PreDraw), new[] { typeof(NPC), typeof(SpriteBatch), typeof(Vector2), typeof(Color) }, (NpcPreDrawHook)OnNpcPreDraw, order))
                npcHooks++;

            _npcPostDraw = BuildTable<GlobalNPC>(typeof(NPCLoader), "HookPostDraw");
            if (_npcPostDraw is not null && TryHook(created, typeof(NPCLoader), nameof(NPCLoader.PostDraw), new[] { typeof(NPC), typeof(SpriteBatch), typeof(Vector2), typeof(Color) }, (NpcPostDrawHook)OnNpcPostDraw, order))
                npcHooks++;

            _projPreAi = BuildTable<GlobalProjectile>(typeof(ProjectileLoader), "HookPreAI");
            if (_projPreAi is not null && TryHook(created, typeof(ProjectileLoader), nameof(ProjectileLoader.PreAI), new[] { typeof(Projectile) }, (ProjPreAiHook)OnProjPreAi, order))
                projHooks++;

            _projAi = BuildTable<GlobalProjectile>(typeof(ProjectileLoader), "HookAI");
            if (_projAi is not null && TryHook(created, typeof(ProjectileLoader), nameof(ProjectileLoader.AI), new[] { typeof(Projectile) }, (ProjAiHook)OnProjAi, order))
                projHooks++;

            _projPostAi = BuildTable<GlobalProjectile>(typeof(ProjectileLoader), "HookPostAI");
            if (_projPostAi is not null && TryHook(created, typeof(ProjectileLoader), nameof(ProjectileLoader.PostAI), new[] { typeof(Projectile) }, (ProjPostAiHook)OnProjPostAi, order))
                projHooks++;

            _projShouldUpdatePos = BuildTable<GlobalProjectile>(typeof(ProjectileLoader), "HookShouldUpdatePosition");
            if (_projShouldUpdatePos is not null && TryHook(created, typeof(ProjectileLoader), nameof(ProjectileLoader.ShouldUpdatePosition), new[] { typeof(Projectile) }, (ProjShouldUpdatePosHook)OnProjShouldUpdatePosition, order))
                projHooks++;

            _projPreDraw = BuildTable<GlobalProjectile>(typeof(ProjectileLoader), "HookPreDraw");
            if (_projPreDraw is not null && TryHook(created, typeof(ProjectileLoader), nameof(ProjectileLoader.PreDraw), new[] { typeof(Projectile), typeof(Color).MakeByRefType() }, (ProjPreDrawHook)OnProjPreDraw, order))
                projHooks++;

            _projPostDraw = BuildTable<GlobalProjectile>(typeof(ProjectileLoader), "HookPostDraw");
            if (_projPostDraw is not null && TryHook(created, typeof(ProjectileLoader), nameof(ProjectileLoader.PostDraw), new[] { typeof(Projectile), typeof(Color) }, (ProjPostDrawHook)OnProjPostDraw, order))
                projHooks++;

            // ---- Wave 8 #12: PlayerLoader pre-flattened ModPlayer index dispatch (opt-in; vanilla HookList<ModPlayer> is already flat) ----
            if (string.Equals(Environment.GetEnvironmentVariable("TML_ENTITY_HOOKS_PLAYER"), "1", StringComparison.Ordinal))
            {
                _playerResetEffects = ExtractPlayerHookIndices("HookResetEffects");
                if (_playerResetEffects is not null && TryHook(created, typeof(PlayerLoader), nameof(PlayerLoader.ResetEffects), new[] { typeof(Player) }, (PlayerVoidHook)OnPlayerResetEffects, order))
                    playerHooks++;

                _playerPreUpdate = ExtractPlayerHookIndices("HookPreUpdate");
                if (_playerPreUpdate is not null && TryHook(created, typeof(PlayerLoader), nameof(PlayerLoader.PreUpdate), new[] { typeof(Player) }, (PlayerVoidHook)OnPlayerPreUpdate, order))
                    playerHooks++;

                _playerPreUpdateBuffs = ExtractPlayerHookIndices("HookPreUpdateBuffs");
                if (_playerPreUpdateBuffs is not null && TryHook(created, typeof(PlayerLoader), nameof(PlayerLoader.PreUpdateBuffs), new[] { typeof(Player) }, (PlayerVoidHook)OnPlayerPreUpdateBuffs, order))
                    playerHooks++;

                _playerPostUpdateBuffs = ExtractPlayerHookIndices("HookPostUpdateBuffs");
                if (_playerPostUpdateBuffs is not null && TryHook(created, typeof(PlayerLoader), nameof(PlayerLoader.PostUpdateBuffs), new[] { typeof(Player) }, (PlayerVoidHook)OnPlayerPostUpdateBuffs, order))
                    playerHooks++;

                _playerUpdateEquips = ExtractPlayerHookIndices("HookUpdateEquips");
                if (_playerUpdateEquips is not null && TryHook(created, typeof(PlayerLoader), nameof(PlayerLoader.UpdateEquips), new[] { typeof(Player) }, (PlayerVoidHook)OnPlayerUpdateEquips, order))
                    playerHooks++;

                _playerPostUpdateEquips = ExtractPlayerHookIndices("HookPostUpdateEquips");
                if (_playerPostUpdateEquips is not null && TryHook(created, typeof(PlayerLoader), nameof(PlayerLoader.PostUpdateEquips), new[] { typeof(Player) }, (PlayerVoidHook)OnPlayerPostUpdateEquips, order))
                    playerHooks++;

                _playerPostUpdateMisc = ExtractPlayerHookIndices("HookPostUpdateMiscEffects");
                if (_playerPostUpdateMisc is not null && TryHook(created, typeof(PlayerLoader), nameof(PlayerLoader.PostUpdateMiscEffects), new[] { typeof(Player) }, (PlayerVoidHook)OnPlayerPostUpdateMisc, order))
                    playerHooks++;

                _playerPostUpdateRunSpeeds = ExtractPlayerHookIndices("HookPostUpdateRunSpeeds");
                if (_playerPostUpdateRunSpeeds is not null && TryHook(created, typeof(PlayerLoader), nameof(PlayerLoader.PostUpdateRunSpeeds), new[] { typeof(Player) }, (PlayerVoidHook)OnPlayerPostUpdateRunSpeeds, order))
                    playerHooks++;

                _playerPreUpdateMovement = ExtractPlayerHookIndices("HookPreUpdateMovement");
                if (_playerPreUpdateMovement is not null && TryHook(created, typeof(PlayerLoader), nameof(PlayerLoader.PreUpdateMovement), new[] { typeof(Player) }, (PlayerVoidHook)OnPlayerPreUpdateMovement, order))
                    playerHooks++;

                _playerPostUpdate = ExtractPlayerHookIndices("HookPostUpdate");
                if (_playerPostUpdate is not null && TryHook(created, typeof(PlayerLoader), nameof(PlayerLoader.PostUpdate), new[] { typeof(Player) }, (PlayerVoidHook)OnPlayerPostUpdate, order))
                    playerHooks++;

                _playerHideDrawLayers = ExtractPlayerHookIndices("HookModifyDrawLayers");
                if (_playerHideDrawLayers is not null && TryHook(created, typeof(PlayerLoader), nameof(PlayerLoader.HideDrawLayers), new[] { typeof(PlayerDrawSet) }, (PlayerHideDrawLayersHook)OnPlayerHideDrawLayers, order))
                    playerHooks++;
            }

            // ---- Wave 8 #12: ItemLoader pre-flattened GlobalItem dispatch ----
            if (GlobalTypeLookups<GlobalItem>.Initialized)
            {
                _itemUpdateInventory = BuildTable<GlobalItem>(typeof(ItemLoader), "HookUpdateInventory");
                if (_itemUpdateInventory is not null && TryHook(created, typeof(ItemLoader), nameof(ItemLoader.UpdateInventory), new[] { typeof(Item), typeof(Player) }, (ItemPlayerHook)OnItemUpdateInventory, order))
                    itemHooks++;

                _itemUpdateAccessory = BuildTable<GlobalItem>(typeof(ItemLoader), "HookUpdateAccessory");
                if (_itemUpdateAccessory is not null && TryHook(created, typeof(ItemLoader), nameof(ItemLoader.UpdateAccessory), new[] { typeof(Item), typeof(Player), typeof(bool) }, (ItemPlayerBoolHook)OnItemUpdateAccessory, order))
                    itemHooks++;

                _itemUpdateEquip = BuildTable<GlobalItem>(typeof(ItemLoader), "HookUpdateEquip");
                if (_itemUpdateEquip is not null && TryHook(created, typeof(ItemLoader), nameof(ItemLoader.UpdateEquip), new[] { typeof(Item), typeof(Player) }, (ItemPlayerHook)OnItemUpdateEquip, order))
                    itemHooks++;

                _itemUpdateVanity = BuildTable<GlobalItem>(typeof(ItemLoader), "HookUpdateVanity");
                if (_itemUpdateVanity is not null && TryHook(created, typeof(ItemLoader), nameof(ItemLoader.UpdateVanity), new[] { typeof(Item), typeof(Player) }, (ItemPlayerHook)OnItemUpdateVanity, order))
                    itemHooks++;

                _itemUpdateVisibleAccessory = BuildTable<GlobalItem>(typeof(ItemLoader), "HookUpdateVisibleAccessory");
                if (_itemUpdateVisibleAccessory is not null && TryHook(created, typeof(ItemLoader), nameof(ItemLoader.UpdateVisibleAccessory), new[] { typeof(Item), typeof(Player), typeof(bool) }, (ItemPlayerBoolHook)OnItemUpdateVisibleAccessory, order))
                    itemHooks++;

                _itemHoldItem = BuildTable<GlobalItem>(typeof(ItemLoader), "HookHoldItem");
                if (_itemHoldItem is not null && TryHook(created, typeof(ItemLoader), nameof(ItemLoader.HoldItem), new[] { typeof(Item), typeof(Player) }, (ItemPlayerHook)OnItemHoldItem, order))
                    itemHooks++;
            }

            // ---- Wave 8 #12: TileLoader pre-filtered ModTile & GlobalTile dispatch ----
            if (BuildTileTables())
            {
                if (TryHook(created, typeof(TileLoader), nameof(TileLoader.DrawEffects),
                    new[] { typeof(int), typeof(int), typeof(int), typeof(SpriteBatch), typeof(TileDrawInfo).MakeByRefType() },
                    (TileDrawEffectsHook)OnTileDrawEffects, order))
                {
                    tileHooks++;
                }

                if (TryHook(created, typeof(TileLoader), nameof(TileLoader.ModifyLight),
                    new[] { typeof(int), typeof(int), typeof(int), typeof(float).MakeByRefType(), typeof(float).MakeByRefType(), typeof(float).MakeByRefType() },
                    (TileModifyLightHook)OnTileModifyLight, order))
                {
                    tileHooks++;
                }
            }

            if (created.Count > 0)
            {
                created.Insert(0, new StateResetDisposable());
                Console.WriteLine(
                    $"[MobilePerfEntityHooks] Active: npc={npcHooks}/9, proj={projHooks}/6, " +
                    $"player={playerHooks}/11, item={itemHooks}/6, tile={tileHooks}/2, " +
                    $"offscreenDrawEffects={(_cullOffscreenDrawEffects ? $"on({_drawEffectsMargin:F0}px)" : "off")}.");
            }
            else
            {
                ResetTables();
            }
        }
        catch (Exception ex)
        {
            for (int i = created.Count - 1; i >= 0; i--)
            {
                created[i].Dispose();
            }

            created.Clear();
            ResetTables();
            Console.WriteLine($"[MobilePerfEntityHooks] Skipped: {ex.Message}");
        }

        return created;
    }

    internal static void ResetTables()
    {
        _npcResetEffects = null;
        _npcPreAi = null;
        _npcAi = null;
        _npcPostAi = null;
        _npcUpdateLifeRegen = null;
        _npcFindFrame = null;
        _npcDrawEffects = null;
        _npcPreDraw = null;
        _npcPostDraw = null;

        _projPreAi = null;
        _projAi = null;
        _projPostAi = null;
        _projShouldUpdatePos = null;
        _projPreDraw = null;
        _projPostDraw = null;

        _playerResetEffects = null;
        _playerPreUpdate = null;
        _playerPreUpdateBuffs = null;
        _playerPostUpdateBuffs = null;
        _playerUpdateEquips = null;
        _playerPostUpdateEquips = null;
        _playerPostUpdateMisc = null;
        _playerPostUpdateRunSpeeds = null;
        _playerPreUpdateMovement = null;
        _playerPostUpdate = null;
        _playerHideDrawLayers = null;

        _itemUpdateInventory = null;
        _itemUpdateAccessory = null;
        _itemUpdateEquip = null;
        _itemUpdateVanity = null;
        _itemUpdateVisibleAccessory = null;
        _itemHoldItem = null;

        _modTileDrawEffects = null;
        _globalTileDrawEffects = null;
        _modTileModifyLight = null;
        _globalTileModifyLight = null;

        _cullOffscreenDrawEffects = false;
    }

    internal static void SetOffscreenDrawEffectsMargin(float margin)
    {
        _drawEffectsMargin = Math.Clamp(margin, 240f, 640f);
    }

    // ---- NPC fast dispatchers ----

    private static void OnNpcResetEffects(NpcResetEffectsOrig orig, NPC npc)
    {
        HookEntry<GlobalNPC>[]?[]? table = _npcResetEffects;
        if (table is null || (uint)npc.type >= (uint)table.Length)
        {
            orig(npc);
            return;
        }

        npc.ModNPC?.ResetEffects();
        HookEntry<GlobalNPC>[]? entries = table[npc.type];
        if (entries is null)
        {
            return;
        }

        GlobalNPC[]? entityGlobals = NpcGlobalsRef(npc);
        for (int i = 0; i < entries.Length; i++)
        {
            ResolveGlobal(in entries[i], entityGlobals)?.ResetEffects(npc);
        }
    }

    private static bool OnNpcPreAi(NpcPreAiOrig orig, NPC npc)
    {
        HookEntry<GlobalNPC>[]?[]? table = _npcPreAi;
        if (table is null || (uint)npc.type >= (uint)table.Length)
        {
            return orig(npc);
        }

        bool flag = true;
        HookEntry<GlobalNPC>[]? entries = table[npc.type];
        if (entries is not null)
        {
            GlobalNPC[]? entityGlobals = NpcGlobalsRef(npc);
            for (int i = 0; i < entries.Length; i++)
            {
                GlobalNPC? g = ResolveGlobal(in entries[i], entityGlobals);
                if (g is not null)
                {
                    flag &= g.PreAI(npc);
                }
            }
        }

        if (flag && npc.ModNPC is not null)
        {
            return npc.ModNPC.PreAI();
        }

        return flag;
    }

    private static void OnNpcAi(NpcAiOrig orig, NPC npc)
    {
        HookEntry<GlobalNPC>[]?[]? table = _npcAi;
        if (table is null || (uint)npc.type >= (uint)table.Length)
        {
            orig(npc);
            return;
        }

        npc.ModNPC?.AI();
        HookEntry<GlobalNPC>[]? entries = table[npc.type];
        if (entries is null)
        {
            return;
        }

        GlobalNPC[]? entityGlobals = NpcGlobalsRef(npc);
        for (int i = 0; i < entries.Length; i++)
        {
            ResolveGlobal(in entries[i], entityGlobals)?.AI(npc);
        }
    }

    private static void OnNpcPostAi(NpcPostAiOrig orig, NPC npc)
    {
        HookEntry<GlobalNPC>[]?[]? table = _npcPostAi;
        if (table is null || (uint)npc.type >= (uint)table.Length)
        {
            orig(npc);
            return;
        }

        npc.ModNPC?.PostAI();
        HookEntry<GlobalNPC>[]? entries = table[npc.type];
        if (entries is null)
        {
            return;
        }

        GlobalNPC[]? entityGlobals = NpcGlobalsRef(npc);
        for (int i = 0; i < entries.Length; i++)
        {
            ResolveGlobal(in entries[i], entityGlobals)?.PostAI(npc);
        }
    }

    private static void OnNpcUpdateLifeRegen(NpcUpdateLifeRegenOrig orig, NPC npc, ref int damage)
    {
        HookEntry<GlobalNPC>[]?[]? table = _npcUpdateLifeRegen;
        if (table is null || (uint)npc.type >= (uint)table.Length)
        {
            orig(npc, ref damage);
            return;
        }

        npc.ModNPC?.UpdateLifeRegen(ref damage);
        HookEntry<GlobalNPC>[]? entries = table[npc.type];
        if (entries is null)
        {
            return;
        }

        GlobalNPC[]? entityGlobals = NpcGlobalsRef(npc);
        for (int i = 0; i < entries.Length; i++)
        {
            ResolveGlobal(in entries[i], entityGlobals)?.UpdateLifeRegen(npc, ref damage);
        }
    }

    private static void OnNpcFindFrame(NpcFindFrameOrig orig, NPC npc, int frameHeight)
    {
        HookEntry<GlobalNPC>[]?[]? table = _npcFindFrame;
        if (table is null || (uint)npc.type >= (uint)table.Length)
        {
            orig(npc, frameHeight);
            return;
        }

        bool isTown = npc.isLikeATownNPC;
        ModNPC? modNpc = npc.ModNPC;
        int animType = modNpc is not null && modNpc.AnimationType > 0 ? modNpc.AnimationType : npc.type;
        npc.VanillaFindFrame(frameHeight, isTown, animType);
        modNpc?.FindFrame(frameHeight);

        HookEntry<GlobalNPC>[]? entries = table[npc.type];
        if (entries is null)
        {
            return;
        }

        GlobalNPC[]? entityGlobals = NpcGlobalsRef(npc);
        for (int i = 0; i < entries.Length; i++)
        {
            ResolveGlobal(in entries[i], entityGlobals)?.FindFrame(npc, frameHeight);
        }
    }

    private static void OnNpcDrawEffects(NpcDrawEffectsOrig orig, NPC npc, ref Color drawColor)
    {
        if (_cullOffscreenDrawEffects &&
            !Main.dedServ &&
            !npc.boss &&
            !((uint)npc.type < (uint)Terraria.ID.NPCID.Sets.ShouldBeCountedAsBoss.Length &&
              Terraria.ID.NPCID.Sets.ShouldBeCountedAsBoss[npc.type]) &&
            npc.realLife < 0 &&
            !npc.townNPC &&
            IsOutsideViewport(npc.position, npc.width, npc.height, _drawEffectsMargin))
        {
            return;
        }

        HookEntry<GlobalNPC>[]?[]? table = _npcDrawEffects;
        if (table is null || (uint)npc.type >= (uint)table.Length)
        {
            orig(npc, ref drawColor);
            return;
        }

        npc.ModNPC?.DrawEffects(ref drawColor);
        HookEntry<GlobalNPC>[]? entries = table[npc.type];
        if (entries is null)
        {
            return;
        }

        GlobalNPC[]? entityGlobals = NpcGlobalsRef(npc);
        for (int i = 0; i < entries.Length; i++)
        {
            ResolveGlobal(in entries[i], entityGlobals)?.DrawEffects(npc, ref drawColor);
        }
    }

    private static bool OnNpcPreDraw(NpcPreDrawOrig orig, NPC npc, SpriteBatch spriteBatch, Vector2 screenPos, Color drawColor)
    {
        HookEntry<GlobalNPC>[]?[]? table = _npcPreDraw;
        if (table is null || (uint)npc.type >= (uint)table.Length)
        {
            return orig(npc, spriteBatch, screenPos, drawColor);
        }

        bool flag = true;
        HookEntry<GlobalNPC>[]? entries = table[npc.type];
        if (entries is not null)
        {
            GlobalNPC[]? entityGlobals = NpcGlobalsRef(npc);
            for (int i = 0; i < entries.Length; i++)
            {
                GlobalNPC? g = ResolveGlobal(in entries[i], entityGlobals);
                if (g is not null)
                {
                    flag &= g.PreDraw(npc, spriteBatch, screenPos, drawColor);
                }
            }
        }

        if (flag && npc.ModNPC is not null)
        {
            return npc.ModNPC.PreDraw(spriteBatch, screenPos, drawColor);
        }

        return flag;
    }

    private static void OnNpcPostDraw(NpcPostDrawOrig orig, NPC npc, SpriteBatch spriteBatch, Vector2 screenPos, Color drawColor)
    {
        HookEntry<GlobalNPC>[]?[]? table = _npcPostDraw;
        if (table is null || (uint)npc.type >= (uint)table.Length)
        {
            orig(npc, spriteBatch, screenPos, drawColor);
            return;
        }

        npc.ModNPC?.PostDraw(spriteBatch, screenPos, drawColor);
        HookEntry<GlobalNPC>[]? entries = table[npc.type];
        if (entries is null)
        {
            return;
        }

        GlobalNPC[]? entityGlobals = NpcGlobalsRef(npc);
        for (int i = 0; i < entries.Length; i++)
        {
            ResolveGlobal(in entries[i], entityGlobals)?.PostDraw(npc, spriteBatch, screenPos, drawColor);
        }
    }

    // ---- Projectile fast dispatchers ----

    private static bool OnProjPreAi(ProjPreAiOrig orig, Projectile projectile)
    {
        HookEntry<GlobalProjectile>[]?[]? table = _projPreAi;
        if (table is null || (uint)projectile.type >= (uint)table.Length)
        {
            return orig(projectile);
        }

        bool flag = true;
        HookEntry<GlobalProjectile>[]? entries = table[projectile.type];
        if (entries is not null)
        {
            GlobalProjectile[]? entityGlobals = ProjGlobalsRef(projectile);
            for (int i = 0; i < entries.Length; i++)
            {
                GlobalProjectile? g = ResolveGlobal(in entries[i], entityGlobals);
                if (g is not null)
                {
                    flag &= g.PreAI(projectile);
                }
            }
        }

        if (flag && projectile.ModProjectile is not null)
        {
            return projectile.ModProjectile.PreAI();
        }

        return flag;
    }

    private static void OnProjAi(ProjAiOrig orig, Projectile projectile)
    {
        HookEntry<GlobalProjectile>[]?[]? table = _projAi;
        if (table is null || (uint)projectile.type >= (uint)table.Length)
        {
            orig(projectile);
            return;
        }

        projectile.ModProjectile?.AI();
        HookEntry<GlobalProjectile>[]? entries = table[projectile.type];
        if (entries is null)
        {
            return;
        }

        GlobalProjectile[]? entityGlobals = ProjGlobalsRef(projectile);
        for (int i = 0; i < entries.Length; i++)
        {
            ResolveGlobal(in entries[i], entityGlobals)?.AI(projectile);
        }
    }

    private static void OnProjPostAi(ProjPostAiOrig orig, Projectile projectile)
    {
        HookEntry<GlobalProjectile>[]?[]? table = _projPostAi;
        if (table is null || (uint)projectile.type >= (uint)table.Length)
        {
            orig(projectile);
            return;
        }

        projectile.ModProjectile?.PostAI();
        HookEntry<GlobalProjectile>[]? entries = table[projectile.type];
        if (entries is null)
        {
            return;
        }

        GlobalProjectile[]? entityGlobals = ProjGlobalsRef(projectile);
        for (int i = 0; i < entries.Length; i++)
        {
            ResolveGlobal(in entries[i], entityGlobals)?.PostAI(projectile);
        }
    }

    private static bool OnProjShouldUpdatePosition(ProjShouldUpdatePosOrig orig, Projectile projectile)
    {
        HookEntry<GlobalProjectile>[]?[]? table = _projShouldUpdatePos;
        if (table is null || (uint)projectile.type >= (uint)table.Length)
        {
            return orig(projectile);
        }

        if (projectile.type >= ProjectileID.Count &&
            projectile.ModProjectile is not null &&
            !projectile.ModProjectile.ShouldUpdatePosition())
        {
            return false;
        }

        HookEntry<GlobalProjectile>[]? entries = table[projectile.type];
        if (entries is null)
        {
            return true;
        }

        GlobalProjectile[]? entityGlobals = ProjGlobalsRef(projectile);
        for (int i = 0; i < entries.Length; i++)
        {
            GlobalProjectile? g = ResolveGlobal(in entries[i], entityGlobals);
            if (g is not null && !g.ShouldUpdatePosition(projectile))
            {
                return false;
            }
        }

        return true;
    }

    private static bool OnProjPreDraw(ProjPreDrawOrig orig, Projectile projectile, ref Color lightColor)
    {
        HookEntry<GlobalProjectile>[]?[]? table = _projPreDraw;
        if (table is null || (uint)projectile.type >= (uint)table.Length)
        {
            return orig(projectile, ref lightColor);
        }

        bool flag = true;
        HookEntry<GlobalProjectile>[]? entries = table[projectile.type];
        if (entries is not null)
        {
            GlobalProjectile[]? entityGlobals = ProjGlobalsRef(projectile);
            for (int i = 0; i < entries.Length; i++)
            {
                GlobalProjectile? g = ResolveGlobal(in entries[i], entityGlobals);
                if (g is not null)
                {
                    flag &= g.PreDraw(projectile, ref lightColor);
                }
            }
        }

        if (flag && projectile.ModProjectile is not null)
        {
            return projectile.ModProjectile.PreDraw(ref lightColor);
        }

        return flag;
    }

    private static void OnProjPostDraw(ProjPostDrawOrig orig, Projectile projectile, Color lightColor)
    {
        HookEntry<GlobalProjectile>[]?[]? table = _projPostDraw;
        if (table is null || (uint)projectile.type >= (uint)table.Length)
        {
            orig(projectile, lightColor);
            return;
        }

        projectile.ModProjectile?.PostDraw(lightColor);
        HookEntry<GlobalProjectile>[]? entries = table[projectile.type];
        if (entries is null)
        {
            return;
        }

        GlobalProjectile[]? entityGlobals = ProjGlobalsRef(projectile);
        for (int i = 0; i < entries.Length; i++)
        {
            ResolveGlobal(in entries[i], entityGlobals)?.PostDraw(projectile, lightColor);
        }
    }

    // ---- PlayerLoader fast dispatchers (Wave 8 #12) ----

    internal static bool HasHideDrawLayerHooks => _playerHideDrawLayers is { Length: > 0 };

    private static int[]? ExtractPlayerHookIndices(string hookListFieldName)
    {
        FieldInfo? field = typeof(PlayerLoader).GetField(hookListFieldName, AnyFlags);
        if (field?.GetValue(null) is not HookList<ModPlayer> hookList)
        {
            return null;
        }

        FieldInfo? indicesField = typeof(HookList<ModPlayer>).GetField("indices", AnyFlags);
        return indicesField?.GetValue(hookList) as int[];
    }

    private static void OnPlayerResetEffects(PlayerVoidOrig orig, Player player)
    {
        int[]? indices = _playerResetEffects;
        if (indices is null || player is null) { orig(player!); return; }
        if (indices.Length == 0) return;
        ModPlayer[]? modPlayers = PlayerModPlayersRef(player);
        if (modPlayers is null) { orig(player); return; }
        for (int i = 0; i < indices.Length; i++)
        {
            int idx = indices[i];
            if ((uint)idx < (uint)modPlayers.Length)
            {
                try { modPlayers[idx].ResetEffects(); } catch { }
            }
        }
    }

    private static void OnPlayerPreUpdate(PlayerVoidOrig orig, Player player)
    {
        int[]? indices = _playerPreUpdate;
        if (indices is null || player is null) { orig(player!); return; }
        if (indices.Length == 0) return;
        ModPlayer[]? modPlayers = PlayerModPlayersRef(player);
        if (modPlayers is null) { orig(player); return; }
        for (int i = 0; i < indices.Length; i++)
        {
            int idx = indices[i];
            if ((uint)idx < (uint)modPlayers.Length)
            {
                try { modPlayers[idx].PreUpdate(); } catch { }
            }
        }
    }

    private static void OnPlayerPreUpdateBuffs(PlayerVoidOrig orig, Player player)
    {
        int[]? indices = _playerPreUpdateBuffs;
        if (indices is null || player is null) { orig(player!); return; }
        if (indices.Length == 0) return;
        ModPlayer[]? modPlayers = PlayerModPlayersRef(player);
        if (modPlayers is null) { orig(player); return; }
        for (int i = 0; i < indices.Length; i++)
        {
            int idx = indices[i];
            if ((uint)idx < (uint)modPlayers.Length)
            {
                try { modPlayers[idx].PreUpdateBuffs(); } catch { }
            }
        }
    }

    private static void OnPlayerPostUpdateBuffs(PlayerVoidOrig orig, Player player)
    {
        int[]? indices = _playerPostUpdateBuffs;
        if (indices is null || player is null) { orig(player!); return; }
        if (indices.Length == 0) return;
        ModPlayer[]? modPlayers = PlayerModPlayersRef(player);
        if (modPlayers is null) { orig(player); return; }
        for (int i = 0; i < indices.Length; i++)
        {
            int idx = indices[i];
            if ((uint)idx < (uint)modPlayers.Length)
            {
                try { modPlayers[idx].PostUpdateBuffs(); } catch { }
            }
        }
    }

    private static void OnPlayerUpdateEquips(PlayerVoidOrig orig, Player player)
    {
        int[]? indices = _playerUpdateEquips;
        if (indices is null || player is null) { orig(player!); return; }
        if (indices.Length == 0) return;
        ModPlayer[]? modPlayers = PlayerModPlayersRef(player);
        if (modPlayers is null) { orig(player); return; }
        for (int i = 0; i < indices.Length; i++)
        {
            int idx = indices[i];
            if ((uint)idx < (uint)modPlayers.Length)
            {
                try { modPlayers[idx].UpdateEquips(); } catch { }
            }
        }
    }

    private static void OnPlayerPostUpdateEquips(PlayerVoidOrig orig, Player player)
    {
        int[]? indices = _playerPostUpdateEquips;
        if (indices is null || player is null) { orig(player!); return; }
        if (indices.Length == 0) return;
        ModPlayer[]? modPlayers = PlayerModPlayersRef(player);
        if (modPlayers is null) { orig(player); return; }
        for (int i = 0; i < indices.Length; i++)
        {
            int idx = indices[i];
            if ((uint)idx < (uint)modPlayers.Length)
            {
                try { modPlayers[idx].PostUpdateEquips(); } catch { }
            }
        }
    }

    private static void OnPlayerPostUpdateMisc(PlayerVoidOrig orig, Player player)
    {
        int[]? indices = _playerPostUpdateMisc;
        if (indices is null || player is null) { orig(player!); return; }
        if (indices.Length == 0) return;
        ModPlayer[]? modPlayers = PlayerModPlayersRef(player);
        if (modPlayers is null) { orig(player); return; }
        for (int i = 0; i < indices.Length; i++)
        {
            int idx = indices[i];
            if ((uint)idx < (uint)modPlayers.Length)
            {
                try { modPlayers[idx].PostUpdateMiscEffects(); } catch { }
            }
        }
    }

    private static void OnPlayerPostUpdateRunSpeeds(PlayerVoidOrig orig, Player player)
    {
        int[]? indices = _playerPostUpdateRunSpeeds;
        if (indices is null || player is null) { orig(player!); return; }
        if (indices.Length == 0) return;
        ModPlayer[]? modPlayers = PlayerModPlayersRef(player);
        if (modPlayers is null) { orig(player); return; }
        for (int i = 0; i < indices.Length; i++)
        {
            int idx = indices[i];
            if ((uint)idx < (uint)modPlayers.Length)
            {
                try { modPlayers[idx].PostUpdateRunSpeeds(); } catch { }
            }
        }
    }

    private static void OnPlayerPreUpdateMovement(PlayerVoidOrig orig, Player player)
    {
        int[]? indices = _playerPreUpdateMovement;
        if (indices is null || player is null) { orig(player!); return; }
        if (indices.Length == 0) return;
        ModPlayer[]? modPlayers = PlayerModPlayersRef(player);
        if (modPlayers is null) { orig(player); return; }
        for (int i = 0; i < indices.Length; i++)
        {
            int idx = indices[i];
            if ((uint)idx < (uint)modPlayers.Length)
            {
                try { modPlayers[idx].PreUpdateMovement(); } catch { }
            }
        }
    }

    private static void OnPlayerPostUpdate(PlayerVoidOrig orig, Player player)
    {
        int[]? indices = _playerPostUpdate;
        if (indices is null || player is null) { orig(player!); return; }
        if (indices.Length == 0) return;
        ModPlayer[]? modPlayers = PlayerModPlayersRef(player);
        if (modPlayers is null) { orig(player); return; }
        for (int i = 0; i < indices.Length; i++)
        {
            int idx = indices[i];
            if ((uint)idx < (uint)modPlayers.Length)
            {
                try { modPlayers[idx].PostUpdate(); } catch { }
            }
        }
    }

    private static void OnPlayerHideDrawLayers(PlayerHideDrawLayersOrig orig, PlayerDrawSet drawInfo)
    {
        int[]? indices = _playerHideDrawLayers;
        if (indices is null || drawInfo.drawPlayer is null) { orig(drawInfo); return; }
        if (indices.Length == 0) return;
        ModPlayer[]? modPlayers = PlayerModPlayersRef(drawInfo.drawPlayer);
        if (modPlayers is null) { orig(drawInfo); return; }
        for (int i = 0; i < indices.Length; i++)
        {
            int idx = indices[i];
            if ((uint)idx < (uint)modPlayers.Length)
            {
                try { modPlayers[idx].HideDrawLayers(drawInfo); } catch { }
            }
        }
    }

    // ---- ItemLoader fast dispatchers (Wave 8 #12) ----

    private static void OnItemUpdateInventory(ItemPlayerOrig orig, Item item, Player player)
    {
        if (item.IsAir) return;
        HookEntry<GlobalItem>[]?[]? table = _itemUpdateInventory;
        if (table is null || (uint)item.type >= (uint)table.Length)
        {
            orig(item, player);
            return;
        }

        item.ModItem?.UpdateInventory(player);
        HookEntry<GlobalItem>[]? entries = table[item.type];
        if (entries is null) return;

        GlobalItem[]? entityGlobals = ItemGlobalsRef(item);
        for (int i = 0; i < entries.Length; i++)
        {
            ResolveGlobal(in entries[i], entityGlobals)?.UpdateInventory(item, player);
        }
    }

    private static void OnItemUpdateAccessory(ItemPlayerBoolOrig orig, Item item, Player player, bool hideVisual)
    {
        if (item.IsAir) return;
        HookEntry<GlobalItem>[]?[]? table = _itemUpdateAccessory;
        if (table is null || (uint)item.type >= (uint)table.Length)
        {
            orig(item, player, hideVisual);
            return;
        }

        item.ModItem?.UpdateAccessory(player, hideVisual);
        HookEntry<GlobalItem>[]? entries = table[item.type];
        if (entries is null) return;

        GlobalItem[]? entityGlobals = ItemGlobalsRef(item);
        for (int i = 0; i < entries.Length; i++)
        {
            ResolveGlobal(in entries[i], entityGlobals)?.UpdateAccessory(item, player, hideVisual);
        }
    }

    private static void OnItemUpdateEquip(ItemPlayerOrig orig, Item item, Player player)
    {
        if (item.IsAir) return;
        HookEntry<GlobalItem>[]?[]? table = _itemUpdateEquip;
        if (table is null || (uint)item.type >= (uint)table.Length)
        {
            orig(item, player);
            return;
        }

        item.ModItem?.UpdateEquip(player);
        HookEntry<GlobalItem>[]? entries = table[item.type];
        if (entries is null) return;

        GlobalItem[]? entityGlobals = ItemGlobalsRef(item);
        for (int i = 0; i < entries.Length; i++)
        {
            ResolveGlobal(in entries[i], entityGlobals)?.UpdateEquip(item, player);
        }
    }

    private static void OnItemUpdateVanity(ItemPlayerOrig orig, Item item, Player player)
    {
        if (item.IsAir) return;
        HookEntry<GlobalItem>[]?[]? table = _itemUpdateVanity;
        if (table is null || (uint)item.type >= (uint)table.Length)
        {
            orig(item, player);
            return;
        }

        item.ModItem?.UpdateVanity(player);
        HookEntry<GlobalItem>[]? entries = table[item.type];
        if (entries is null) return;

        GlobalItem[]? entityGlobals = ItemGlobalsRef(item);
        for (int i = 0; i < entries.Length; i++)
        {
            ResolveGlobal(in entries[i], entityGlobals)?.UpdateVanity(item, player);
        }
    }

    private static void OnItemUpdateVisibleAccessory(ItemPlayerBoolOrig orig, Item item, Player player, bool hideVisual)
    {
        if (item.IsAir) return;
        HookEntry<GlobalItem>[]?[]? table = _itemUpdateVisibleAccessory;
        if (table is null || (uint)item.type >= (uint)table.Length)
        {
            orig(item, player, hideVisual);
            return;
        }

        item.ModItem?.UpdateVisibleAccessory(player, hideVisual);
        HookEntry<GlobalItem>[]? entries = table[item.type];
        if (entries is null) return;

        GlobalItem[]? entityGlobals = ItemGlobalsRef(item);
        for (int i = 0; i < entries.Length; i++)
        {
            ResolveGlobal(in entries[i], entityGlobals)?.UpdateVisibleAccessory(item, player, hideVisual);
        }
    }

    private static void OnItemHoldItem(ItemPlayerOrig orig, Item item, Player player)
    {
        if (item.IsAir) return;
        HookEntry<GlobalItem>[]?[]? table = _itemHoldItem;
        if (table is null || (uint)item.type >= (uint)table.Length)
        {
            orig(item, player);
            return;
        }

        item.ModItem?.HoldItem(player);
        HookEntry<GlobalItem>[]? entries = table[item.type];
        if (entries is null) return;

        GlobalItem[]? entityGlobals = ItemGlobalsRef(item);
        for (int i = 0; i < entries.Length; i++)
        {
            ResolveGlobal(in entries[i], entityGlobals)?.HoldItem(item, player);
        }
    }

    // ---- TileLoader fast dispatchers (Wave 8 #12) ----

    private static bool BuildTileTables()
    {
        int tileCount = TileLoader.TileCount;
        if (tileCount <= 0)
        {
            return false;
        }

        var drawTable = new ModTile?[tileCount];
        var lightTable = new ModTile?[tileCount];

        Type[] drawSig = { typeof(int), typeof(int), typeof(SpriteBatch), typeof(TileDrawInfo).MakeByRefType() };
        Type[] lightSig = { typeof(int), typeof(int), typeof(float).MakeByRefType(), typeof(float).MakeByRefType(), typeof(float).MakeByRefType() };

        for (int t = TileID.Count; t < tileCount; t++)
        {
            ModTile? mt = TileLoader.GetTile(t);
            if (mt is null) continue;
            Type mtType = mt.GetType();
            MethodInfo? dm = mtType.GetMethod(nameof(ModTile.DrawEffects), AnyFlags, null, drawSig, null);
            if (dm is not null && dm.DeclaringType != typeof(ModTile))
            {
                drawTable[t] = mt;
            }
            MethodInfo? lm = mtType.GetMethod(nameof(ModBlockType.ModifyLight), AnyFlags, null, lightSig, null);
            if (lm is not null && lm.DeclaringType != typeof(ModBlockType))
            {
                lightTable[t] = mt;
            }
        }

        List<GlobalTile> gDraw = new();
        List<GlobalTile> gLight = new();
        Type[] gDrawSig = { typeof(int), typeof(int), typeof(int), typeof(SpriteBatch), typeof(TileDrawInfo).MakeByRefType() };
        Type[] gLightSig = { typeof(int), typeof(int), typeof(int), typeof(float).MakeByRefType(), typeof(float).MakeByRefType(), typeof(float).MakeByRefType() };

        FieldInfo? globalTilesField = typeof(TileLoader).GetField("globalTiles", AnyFlags);
        if (globalTilesField?.GetValue(null) is not IList<GlobalTile> globalTiles)
        {
            return false;
        }

        for (int i = 0; i < globalTiles.Count; i++)
        {
            GlobalTile gt = globalTiles[i];
            Type gtType = gt.GetType();
            MethodInfo? gdm = gtType.GetMethod(nameof(GlobalTile.DrawEffects), AnyFlags, null, gDrawSig, null);
            if (gdm is not null && gdm.DeclaringType != typeof(GlobalTile))
            {
                gDraw.Add(gt);
            }
            MethodInfo? glm = gtType.GetMethod(nameof(GlobalTile.ModifyLight), AnyFlags, null, gLightSig, null);
            if (glm is not null && glm.DeclaringType != typeof(GlobalTile))
            {
                gLight.Add(gt);
            }
        }

        _modTileDrawEffects = drawTable;
        _modTileModifyLight = lightTable;
        _globalTileDrawEffects = gDraw.Count > 0 ? gDraw.ToArray() : null;
        _globalTileModifyLight = gLight.Count > 0 ? gLight.ToArray() : null;
        return true;
    }

    private static void OnTileDrawEffects(TileDrawEffectsOrig orig, int i, int j, int type, SpriteBatch spriteBatch, ref TileDrawInfo drawData)
    {
        ModTile?[]? modTable = _modTileDrawEffects;
        if (modTable is null)
        {
            orig(i, j, type, spriteBatch, ref drawData);
            return;
        }

        if ((uint)type < (uint)modTable.Length)
        {
            modTable[type]?.DrawEffects(i, j, spriteBatch, ref drawData);
        }

        GlobalTile[]? globals = _globalTileDrawEffects;
        if (globals is null)
        {
            return;
        }

        for (int k = 0; k < globals.Length; k++)
        {
            globals[k].DrawEffects(i, j, type, spriteBatch, ref drawData);
        }
    }

    private static void OnTileModifyLight(TileModifyLightOrig orig, int i, int j, int type, ref float r, ref float g, ref float b)
    {
        if ((uint)type >= (uint)Main.tileLighted.Length || !Main.tileLighted[type])
        {
            return;
        }

        ModTile?[]? modTable = _modTileModifyLight;
        if (modTable is null)
        {
            orig(i, j, type, ref r, ref g, ref b);
            return;
        }

        if ((uint)type < (uint)modTable.Length)
        {
            modTable[type]?.ModifyLight(i, j, ref r, ref g, ref b);
        }

        GlobalTile[]? globals = _globalTileModifyLight;
        if (globals is null)
        {
            return;
        }

        for (int k = 0; k < globals.Length; k++)
        {
            globals[k].ModifyLight(i, j, type, ref r, ref g, ref b);
        }
    }

    // ---- Helpers ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static TGlobal? ResolveGlobal<TGlobal>(in HookEntry<TGlobal> entry, TGlobal[]? entityGlobals)
        where TGlobal : GlobalType<TGlobal>
    {
        int idx = entry.PerEntityIndex;
        if (idx < 0)
        {
            return entry.BaseGlobal;
        }

        return entityGlobals is not null && (uint)idx < (uint)entityGlobals.Length
            ? entityGlobals[idx]
            : null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsOutsideViewport(Vector2 pos, int width, int height, float margin)
    {
        Vector2 screenPos = Main.screenPosition;
        float left = screenPos.X;
        float top = screenPos.Y;
        float right = left + Main.screenWidth;
        float bottom = top + Main.screenHeight;
        if (Main.Camera is not null)
        {
            Vector2 sp = Main.Camera.ScaledPosition;
            Vector2 ss = Main.Camera.ScaledSize;
            if (ss.X > 0f && ss.Y > 0f)
            {
                if (sp.X < left) left = sp.X;
                if (sp.Y < top) top = sp.Y;
                if (sp.X + ss.X > right) right = sp.X + ss.X;
                if (sp.Y + ss.Y > bottom) bottom = sp.Y + ss.Y;
            }
        }

        return pos.X + width < left - margin || pos.X > right + margin ||
            pos.Y + height < top - margin || pos.Y > bottom + margin;
    }

    private static HookEntry<TGlobal>[]?[]? BuildTable<TGlobal>(Type loaderType, string hookListFieldName)
        where TGlobal : GlobalType<TGlobal>
    {
        FieldInfo? field = loaderType.GetField(hookListFieldName, AnyFlags);
        if (field?.GetValue(null) is not GlobalHookList<TGlobal> hookList)
        {
            return null;
        }

        FieldInfo? globalsField = typeof(GlobalHookList<TGlobal>).GetField("hookGlobals", AnyFlags);
        FieldInfo? byTypeField = typeof(GlobalHookList<TGlobal>).GetField("hookGlobalsByType", AnyFlags);
        if (globalsField?.GetValue(hookList) is not TGlobal[] hookGlobals)
        {
            return null;
        }

        int entityTypeCount = GlobalList<TGlobal>.EntityTypeCount;
        if (entityTypeCount <= 0)
        {
            return null;
        }

        var result = new HookEntry<TGlobal>[]?[entityTypeCount];
        if (hookGlobals.Length == 0)
        {
            return result; // All entries stay null -> O(1) null-check skip for every type.
        }

        if (byTypeField?.GetValue(hookList) is not TGlobal[][] byType || byType.Length == 0)
        {
            return null;
        }

        if (byType.Length != entityTypeCount)
        {
            result = new HookEntry<TGlobal>[]?[byType.Length];
        }

        for (int t = 0; t < byType.Length; t++)
        {
            TGlobal[]? list = byType[t];
            if (list is null || list.Length == 0)
            {
                continue;
            }

            var flat = new HookEntry<TGlobal>[list.Length];
            for (int i = 0; i < list.Length; i++)
            {
                TGlobal g = list[i];
                flat[i] = new HookEntry<TGlobal>(g, g.PerEntityIndex);
            }

            result[t] = flat;
        }

        return result;
    }

    private static bool TryHook(
        List<IDisposable> created,
        Type owner,
        string methodName,
        Type[] args,
        Delegate hookDelegate,
        DetourConfig order)
    {
        MethodInfo? method = owner.GetMethod(methodName, AnyFlags, null, args, null);
        if (method is null || HasExternalHooks(method))
        {
            return false;
        }

        created.Add(new Hook(method, hookDelegate, order));
        return true;
    }

    private static bool HasExternalHooks(MethodInfo method)
    {
        IlInspectionResult info = IlConflictGuard.Inspect(method);
        return info.HasExternalDetours || info.HasExternalILHooks;
    }
}
