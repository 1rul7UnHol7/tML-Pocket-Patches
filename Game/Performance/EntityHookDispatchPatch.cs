using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using Terraria;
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

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_globals")]
    private static extern ref GlobalNPC[] NpcGlobalsRef(NPC npc);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_globals")]
    private static extern ref GlobalProjectile[] ProjGlobalsRef(Projectile projectile);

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

            if (created.Count > 0)
            {
                created.Insert(0, new StateResetDisposable());
                Console.WriteLine(
                    $"[MobilePerfEntityHooks] Active: npc={npcHooks}/9, proj={projHooks}/6, " +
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
        if (entityGlobals is null)
        {
            return;
        }

        for (int i = 0; i < entries.Length; i++)
        {
            ref readonly HookEntry<GlobalNPC> e = ref entries[i];
            GlobalNPC? g = e.PerEntityIndex < 0 ? e.BaseGlobal : entityGlobals[e.PerEntityIndex];
            g?.ResetEffects(npc);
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
            if (entityGlobals is not null)
            {
                for (int i = 0; i < entries.Length; i++)
                {
                    ref readonly HookEntry<GlobalNPC> e = ref entries[i];
                    GlobalNPC? g = e.PerEntityIndex < 0 ? e.BaseGlobal : entityGlobals[e.PerEntityIndex];
                    if (g is not null)
                    {
                        flag &= g.PreAI(npc);
                    }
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
        if (entityGlobals is null)
        {
            return;
        }

        for (int i = 0; i < entries.Length; i++)
        {
            ref readonly HookEntry<GlobalNPC> e = ref entries[i];
            GlobalNPC? g = e.PerEntityIndex < 0 ? e.BaseGlobal : entityGlobals[e.PerEntityIndex];
            g?.AI(npc);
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
        if (entityGlobals is null)
        {
            return;
        }

        for (int i = 0; i < entries.Length; i++)
        {
            ref readonly HookEntry<GlobalNPC> e = ref entries[i];
            GlobalNPC? g = e.PerEntityIndex < 0 ? e.BaseGlobal : entityGlobals[e.PerEntityIndex];
            g?.PostAI(npc);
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
        if (entityGlobals is null)
        {
            return;
        }

        for (int i = 0; i < entries.Length; i++)
        {
            ref readonly HookEntry<GlobalNPC> e = ref entries[i];
            GlobalNPC? g = e.PerEntityIndex < 0 ? e.BaseGlobal : entityGlobals[e.PerEntityIndex];
            g?.UpdateLifeRegen(npc, ref damage);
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
        if (entityGlobals is null)
        {
            return;
        }

        for (int i = 0; i < entries.Length; i++)
        {
            ref readonly HookEntry<GlobalNPC> e = ref entries[i];
            GlobalNPC? g = e.PerEntityIndex < 0 ? e.BaseGlobal : entityGlobals[e.PerEntityIndex];
            g?.FindFrame(npc, frameHeight);
        }
    }

    private static void OnNpcDrawEffects(NpcDrawEffectsOrig orig, NPC npc, ref Color drawColor)
    {
        if (_cullOffscreenDrawEffects &&
            !Main.dedServ &&
            !npc.boss &&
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
        if (entityGlobals is null)
        {
            return;
        }

        for (int i = 0; i < entries.Length; i++)
        {
            ref readonly HookEntry<GlobalNPC> e = ref entries[i];
            GlobalNPC? g = e.PerEntityIndex < 0 ? e.BaseGlobal : entityGlobals[e.PerEntityIndex];
            g?.DrawEffects(npc, ref drawColor);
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
            if (entityGlobals is not null)
            {
                for (int i = 0; i < entries.Length; i++)
                {
                    ref readonly HookEntry<GlobalNPC> e = ref entries[i];
                    GlobalNPC? g = e.PerEntityIndex < 0 ? e.BaseGlobal : entityGlobals[e.PerEntityIndex];
                    if (g is not null)
                    {
                        flag &= g.PreDraw(npc, spriteBatch, screenPos, drawColor);
                    }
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
        if (entityGlobals is null)
        {
            return;
        }

        for (int i = 0; i < entries.Length; i++)
        {
            ref readonly HookEntry<GlobalNPC> e = ref entries[i];
            GlobalNPC? g = e.PerEntityIndex < 0 ? e.BaseGlobal : entityGlobals[e.PerEntityIndex];
            g?.PostDraw(npc, spriteBatch, screenPos, drawColor);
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
            if (entityGlobals is not null)
            {
                for (int i = 0; i < entries.Length; i++)
                {
                    ref readonly HookEntry<GlobalProjectile> e = ref entries[i];
                    GlobalProjectile? g = e.PerEntityIndex < 0 ? e.BaseGlobal : entityGlobals[e.PerEntityIndex];
                    if (g is not null)
                    {
                        flag &= g.PreAI(projectile);
                    }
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
        if (entityGlobals is null)
        {
            return;
        }

        for (int i = 0; i < entries.Length; i++)
        {
            ref readonly HookEntry<GlobalProjectile> e = ref entries[i];
            GlobalProjectile? g = e.PerEntityIndex < 0 ? e.BaseGlobal : entityGlobals[e.PerEntityIndex];
            g?.AI(projectile);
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
        if (entityGlobals is null)
        {
            return;
        }

        for (int i = 0; i < entries.Length; i++)
        {
            ref readonly HookEntry<GlobalProjectile> e = ref entries[i];
            GlobalProjectile? g = e.PerEntityIndex < 0 ? e.BaseGlobal : entityGlobals[e.PerEntityIndex];
            g?.PostAI(projectile);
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
        if (entityGlobals is null)
        {
            return true;
        }

        for (int i = 0; i < entries.Length; i++)
        {
            ref readonly HookEntry<GlobalProjectile> e = ref entries[i];
            GlobalProjectile? g = e.PerEntityIndex < 0 ? e.BaseGlobal : entityGlobals[e.PerEntityIndex];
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
            if (entityGlobals is not null)
            {
                for (int i = 0; i < entries.Length; i++)
                {
                    ref readonly HookEntry<GlobalProjectile> e = ref entries[i];
                    GlobalProjectile? g = e.PerEntityIndex < 0 ? e.BaseGlobal : entityGlobals[e.PerEntityIndex];
                    if (g is not null)
                    {
                        flag &= g.PreDraw(projectile, ref lightColor);
                    }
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
        if (entityGlobals is null)
        {
            return;
        }

        for (int i = 0; i < entries.Length; i++)
        {
            ref readonly HookEntry<GlobalProjectile> e = ref entries[i];
            GlobalProjectile? g = e.PerEntityIndex < 0 ? e.BaseGlobal : entityGlobals[e.PerEntityIndex];
            g?.PostDraw(projectile, lightColor);
        }
    }

    // ---- Helpers ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsOutsideViewport(Vector2 pos, int width, int height, float margin)
    {
        Vector2 screenPos = Main.screenPosition;
        float left = screenPos.X - margin;
        float top = screenPos.Y - margin;
        float right = screenPos.X + Main.screenWidth + margin;
        float bottom = screenPos.Y + Main.screenHeight + margin;
        return pos.X + width < left || pos.X > right || pos.Y + height < top || pos.Y > bottom;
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
