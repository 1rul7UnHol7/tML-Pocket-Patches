using MobileLauncher.Patches;
using System;
using System.Linq;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.ModLoader;

namespace MobileJoystick;

public partial class MobileInventorySystem
{
    private Action upperSkill;
    private Texture2D upperIcon;

    internal void LoadFargoInventory()
    {
        if (BuiltinPatchSettings.Flag("touch-fargowiltassouls", "skillButton")) LoadUpperSkill();
        LoadFargoLayout();
    }

    internal void UnloadFargoInventory()
    {
        upperSkill = null;
        upperIcon = null;
        UnloadFargoLayout();
    }

    private void LoadUpperSkill()
    {
        if (Main.dedServ || !ModLoader.TryGetMod("FargowiltasSouls", out var souls)) return;
        ModLoader.TryGetMod("Fargowiltas", out var mutant);
        upperSkill = BindSkillMenu(souls.Code, mutant?.Code);
    }

    internal static Action BindSkillMenu(Assembly souls, Assembly mutant)
    {
        // Returnal opens the combined menu and closes its other tabs through this same hotkey path.
        const string ns = "FargowiltasSouls.Content.UI.";
        var menu = souls?.GetType(ns + "ActiveSkills.ActiveSkillUI");
        bool combined = menu != null;
        menu ??= souls?.GetType(ns + "ActiveSkillMenu");
        if (menu == null || !typeof(Terraria.UI.UIState).IsAssignableFrom(menu)) return null;
        var owner = combined ? mutant?.GetType("Fargowiltas.Content.UI.CombinedUI") : souls.GetType(ns + "FargoUIManager");
        var method = owner?.GetMethods(BindingFlags.Public | BindingFlags.Static).FirstOrDefault(m =>
            m.Name == (combined ? "ToggleUI" : "Toggle") && m.IsGenericMethodDefinition && m.ReturnType == typeof(void)
            && m.GetGenericArguments().Length == 1 && m.GetParameters().Length == 0);
        try { return method?.MakeGenericMethod(menu).CreateDelegate<Action>(); }
        catch (ArgumentException) { return null; } // A changed generic constraint must not disable mobile controls.
    }

    private void DrawUpperSkill()
    {
        if (upperSkill == null) return;
        var rect = CoinAmmoUtilitySlot(layout, 2);
        InventoryButtonSurface(rect, "Tool", Color.White);
        upperIcon ??= Main.Assets.Request<Texture2D>("Images/UI/Settings_Inputs").Value;
        var icon = rect;
        icon.Inflate(-rect.Width / 7, -rect.Height / 7);
        Main.spriteBatch.Draw(upperIcon, icon, upperIcon.Frame(2, 2), Color.White);
        Tooltip(rect, T("FargoSkillMenu"));
        if (Click(rect)) upperSkill();
    }
}

internal sealed class FargoInventoryIntegration : MobileSystem
{
    public override void PostSetupContent() => MobileControlsSession.Get<MobileInventorySystem>().LoadFargoInventory();
    public override void Unload() => MobileControlsSession.Get<MobileInventorySystem>().UnloadFargoInventory();
}
