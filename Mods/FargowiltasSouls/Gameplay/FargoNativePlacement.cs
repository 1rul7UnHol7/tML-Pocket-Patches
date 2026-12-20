using System;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameInput;
using Terraria.ModLoader;
using Terraria.UI;

namespace MobileJoystick;

public partial class MobileInventorySystem
{
	// Both the 658-unit legacy toggler and Returnal's 742-unit panel can exceed the screen.
	// Keep the preset strip on screen by shortening the native scrolling list.
	private sealed class FargoVerticalFit
	{
		private UIElement element;
		private StyleDimension original;
		private bool adjustTop;

		public void Fit(UIElement target, float reduction, bool moveTop = false)
		{
			if (element != target) {
				Restore();
				element = target;
				original = moveTop ? target.Top : target.Height;
				adjustTop = moveTop;
			}
			float value = Math.Max(1, original.Pixels - reduction);
			if (adjustTop) element.Top.Set(value, original.Percent);
			else element.Height.Set(value, original.Percent);
		}

		public void Restore()
		{
			if (element == null) return;
			if (adjustTop) element.Top = original;
			else element.Height = original;
			element = null;
		}
	}

	// Store one snapshot per role. Fargo recreates children on activation/open.
	private sealed class FargoPlacement
	{
		public UIElement Element, HitTarget;
		public UserInterface Interface;
		private StyleDimension left, top;

		public void Move(UserInterface ui, UIElement element, Vector2 position, UIElement hit = null)
		{
			if (Element != element) {
				Restore();
				Element = element;
				Interface = ui;
				left = element.Left;
				top = element.Top;
			}
			HitTarget = hit;
			position -= element.Parent.GetInnerDimensions().Position();
			if (element.Left.Percent == 0 && element.Top.Percent == 0 && element.Left.Pixels == position.X && element.Top.Pixels == position.Y) return;
			element.Left.Set(position.X, 0);
			element.Top.Set(position.Y, 0);
			element.Recalculate(); // Includes IconHighlight, the wrench's actual click target.
		}

		public void Restore()
		{
			if (Element == null) return;
			Element.Left = left;
			Element.Top = top;
			if (Element.Parent != null) Element.Recalculate();
			Element = null;
			HitTarget = null;
			Interface = null;
		}

		public bool Hit(Vector2 point) => Element?.Parent is UIState state && Interface.CurrentState == state && (HitTarget ?? Element).ContainsPoint(point);
	}

	private FieldInfo modeField, wrenchField, flashField, modeDragging, difficultyPanel, togglePanel, skillPanel, skillBackPanel, skillHandle, skillDragging, dragableDragging;
	private FieldInfo combinedPanel, statPanel, potionPanel, treePanel;
	private readonly FargoPlacement combinedPlace = new(), statPlace = new(), potionPlace = new(), treePlace = new();
	private readonly FargoPlacement modePlace = new(), wrenchPlace = new(), flashPlace = new(), difficultyPlace = new(), togglePlace = new(), skillPlace = new();
	private readonly FargoVerticalFit[] toggleFit = [new(), new(), new(), new(), new()];
	private FieldInfo[] toggleParts;
	private UIElement fittedPanel;
	private float fittedHeight;
	private bool fargoLayoutHooked;

	private void RestoreToggleSize()
	{
		foreach (var part in toggleFit) part.Restore();
		fittedPanel?.Recalculate();
		fittedPanel = null;
	}

	private void FitToggle(UIState state, UIElement panel, float availableHeight)
	{
		if (fittedPanel == panel && fittedHeight == availableHeight) return;
		RestoreToggleSize();
		float reduction = panel.Height.Pixels - Math.Max(128, availableHeight);
		if (reduction <= 0) return;
		var elements = new UIElement[toggleParts.Length];
		for (int i = 0; i < elements.Length; i++) {
			if (toggleParts[i]?.GetValue(state) is not UIElement part) return;
			elements[i] = part;
		}
		for (int i = 0; i < elements.Length; i++) toggleFit[i].Fit(elements[i], reduction, moveTop: i == elements.Length - 1);
		panel.Recalculate();
		fittedPanel = panel;
		fittedHeight = availableHeight;
	}

	private void LoadFargoLayout()
	{
		if (Main.dedServ || fargoLayoutHooked) return;
		ModLoader.TryGetMod("FargowiltasSouls", out var souls);
		ModLoader.TryGetMod("Fargowiltas", out var mutant);
		if (!BindFargoLayout(souls?.Code, mutant?.Code)) return;
		On_UserInterface.Update += UpdateFargoPlacement;
		On_UserInterface.Draw += DrawFargoPlacement;
		fargoLayoutHooked = true;
	}

	internal bool BindFargoLayout(Assembly souls, Assembly mutant)
	{
		const string ns = "FargowiltasSouls.Content.UI.", shared = "Fargowiltas.Content.UI.";
		static FieldInfo Find(Type type, string field) {
			if (type == null || !typeof(UIState).IsAssignableFrom(type)) return null;
			var member = type.GetField(field, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			return member != null && typeof(UIElement).IsAssignableFrom(member.FieldType) ? member : null;
		}
		FieldInfo Element(string type, string field) => Find(souls?.GetType(ns + type), field);
		// Mutant 3.4 hosts the wrench and tabs. Returnal keeps the mode badge in its own state.
		var button = mutant?.GetType(shared + "CombinedUIButton");
		combinedPanel = Find(mutant?.GetType(shared + "CombinedUI"), "BackPanel");
		statPanel = Find(mutant?.GetType(shared + "StatSheet.StatSheetUI"), "BackPanel");
		potionPanel = Find(mutant?.GetType(shared + "PotionBag.PotionBagUI"), "BackPanel");
		// CraftingTreeMenu shares the "Active Skill Menu" layer name, but has its own pannable body.
		treePanel = Element("CraftingTreeMenu", "BackPanel");
		modeField = Element("OncomingMutantManager", "OncomingMutant") ?? Element("SoulTogglerButton", "OncomingMutant");
		static FieldInfo DragLatch(FieldInfo owner) {
			var field = owner?.FieldType.GetField("dragging", BindingFlags.Instance | BindingFlags.Public);
			return field?.FieldType == typeof(bool) && !field.IsInitOnly ? field : null;
		}
		modeDragging = DragLatch(modeField);
		skillHandle = Element("ActiveSkillMenu", "DragPanel");
		skillDragging = DragLatch(skillHandle);
		wrenchField = Find(button, "Icon") ?? Element("SoulTogglerButton", "Icon");
		flashField = Find(wrenchField?.DeclaringType, "IconFlash");
		difficultyPanel = Element("DifficultySelectionMenu", "BackPanel");
		const string toggler = "SoulToggler.SoulTogglerUI";
		togglePanel = Element(toggler, "BackPanel") ?? Element("SoulToggler", "BackPanel");
		// Returnal's HeaderList and Scrollbar already use 100% of InnerPanel minus a fixed offset.
		toggleParts = togglePanel != null && togglePanel.DeclaringType == souls.GetType(ns + toggler)
			? [togglePanel, Element(toggler, "InnerPanel"), Element(toggler, "PresetPanel")]
			: [togglePanel, Element("SoulToggler", "InnerPanel"), Element("SoulToggler", "Scrollbar"),
				Element("SoulToggler", "ToggleList"), Element("SoulToggler", "PresetPanel")];
		// The actual BackPanel is centered inside this root, with a drag margin on all sides.
		skillPanel = Element("ActiveSkills.ActiveSkillUI", "DragArea") ?? Element("ActiveSkillMenu", "BackPanel");
		skillBackPanel = Element("ActiveSkills.ActiveSkillUI", "BackPanel");
		var dragField = mutant?.GetType(shared + "UIDragablePanel")?.GetField("dragging", BindingFlags.Instance | BindingFlags.Public);
		dragableDragging = dragField?.FieldType == typeof(bool) && !dragField.IsInitOnly ? dragField : null;
		return modeField != null || wrenchField != null || togglePanel != null || skillPanel != null || difficultyPanel != null;
	}

	private void UnloadFargoLayout()
	{
		if (!fargoLayoutHooked) return;
		On_UserInterface.Update -= UpdateFargoPlacement;
		On_UserInterface.Draw -= DrawFargoPlacement;
		RestoreToggleSize(); toggleParts = null;
		modePlace.Restore(); wrenchPlace.Restore(); flashPlace.Restore();
		difficultyPlace.Restore(); togglePlace.Restore(); skillPlace.Restore();
		combinedPlace.Restore(); statPlace.Restore(); potionPlace.Restore(); treePlace.Restore();
		combinedPanel = statPanel = potionPanel = treePanel = null;
		modeField = wrenchField = flashField = modeDragging = difficultyPanel = togglePanel = skillPanel = skillBackPanel = skillHandle = skillDragging = dragableDragging = null;
		fargoLayoutHooked = false;
	}

	internal static bool FargoNativeHit(Vector2 screenPoint)
	{
		var system = Instance;
		if (system?.fargoLayoutHooked != true || !Active) return false;
		var point = screenPoint / Math.Max(.01f, MobileUiScale.EffectiveModScale);
		return system.modePlace.Hit(point) || system.wrenchPlace.Hit(point) || system.difficultyPlace.Hit(point)
			|| system.togglePlace.Hit(point) || system.skillPlace.Hit(point) || system.combinedPlace.Hit(point)
			|| system.statPlace.Hit(point) || system.potionPlace.Hit(point) || system.treePlace.Hit(point);
	}

	internal static bool TryUpdateFargoMode(On_UserInterface.orig_Update orig, UserInterface ui, GameTime time)
	{
		// Only the mode badge polls right-click. Keep its own cooldown, difficulty checks
		// and multiplayer policy, without starting the left-drag that writes its config.
		if (MobileModPopupTouch.Current is not { Phase: MobileModPopupTouch.Phase.Down, Target: { } state }
			|| state != ui.CurrentState || Instance?.modePlace.Element is not { } badge
			|| badge.Parent != state || !Active || !badge.ContainsPoint(Main.MouseScreen)) return false;
		bool left = Main.mouseLeft, right = Main.mouseRight;
		try {
			Main.mouseLeft = false;
			Main.mouseRight = true;
			MobileSpriteLayerLayout.UpdateInterface(orig, ui, time);
		}
		finally {
			Main.mouseLeft = left;
			Main.mouseRight = right;
		}
		return true;
	}

	private void UpdateFargoPlacement(On_UserInterface.orig_Update orig, UserInterface ui, GameTime time)
	{
		bool placed = PlaceFargo(ui); // UserInterface dispatches clicks before calling UIState.Update.
		orig(ui, time);
		if (placed) PlaceFargo(ui); // The mode widget reapplies its config coordinates during Update.
	}

	private void DrawFargoPlacement(On_UserInterface.orig_Draw orig, UserInterface ui, SpriteBatch batch, GameTime time)
	{
		PlaceFargo(ui); // Covers opening between update and draw, or a changed resolution/UI scale.
		orig(ui, batch, time);
	}

	// CombinedUI's 50-unit strip stays accessible when switching pages. On narrow screens
	// the 650-unit stat sheet and the expanded skill panel can both exceed either side of
	// the utility row. Shift the strip just enough for the wider page, keeping it stable.
	internal static Vector2 CombinedMenuPosition(Rectangle safe, Rectangle row, float width, float height, float scale, bool strip)
	{
		float gap = 6 * scale, tabs = 50 * scale;
		// The crafting tree uses 4/5 of the screen height as its width.
		float pageRoom = Math.Max(659 * scale, safe.Height * .8f) + gap;
		float center = row.Center.X - tabs / 2;
		bool left = row.Center.X >= safe.Center.X;
		float tabX = left ? Math.Max(center, safe.Left + pageRoom) : Math.Min(center, safe.Right - pageRoom - tabs);
		tabX = Math.Clamp(tabX, safe.Left, Math.Max(safe.Left, safe.Right - tabs));
		if (strip) {
			float y = row.Bottom + gap;
			if (y + height > safe.Bottom && row.Top - gap - height >= safe.Top) y = row.Top - gap - height;
			return new Vector2(tabX, y);
		}
		var position = InventoryPanelPosition(safe, row, width, height, scale);
		if (position.X < tabX + tabs + gap && position.X + width > tabX - gap)
			position.X = left ? tabX - gap - width : tabX + tabs + gap;
		return position;
	}

	private bool PlaceFargo(UserInterface ui)
	{
		var state = ui.CurrentState;
		if (state == null) return false;
		var type = state.GetType();
		bool buttons = type == modeField?.DeclaringType || type == wrenchField?.DeclaringType;
		FieldInfo panelField = type == difficultyPanel?.DeclaringType ? difficultyPanel : type == togglePanel?.DeclaringType ? togglePanel
			: type == skillPanel?.DeclaringType ? skillPanel : type == combinedPanel?.DeclaringType ? combinedPanel
			: type == statPanel?.DeclaringType ? statPanel : type == potionPanel?.DeclaringType ? potionPanel
			: type == treePanel?.DeclaringType ? treePanel : null;
		if (!buttons && panelField == null) return false;
		var panelPlace = panelField == difficultyPanel ? difficultyPlace : panelField == togglePanel ? togglePlace
			: panelField == combinedPanel ? combinedPlace : panelField == statPanel ? statPlace
			: panelField == potionPanel ? potionPlace : panelField == treePanel ? treePlace : skillPlace;
		if (!Active) {
			if (buttons) { modePlace.Restore(); wrenchPlace.Restore(); flashPlace.Restore(); }
			else {
				if (panelField == togglePanel) RestoreToggleSize();
				panelPlace.Restore();
			}
			return false;
		}
		var inventory = new MobileInventoryLayout(PlayerInput.RealScreenWidth, PlayerInput.RealScreenHeight);
		float scale = Math.Max(.01f, Main.UIScale);
		if (buttons) {
			void Center(FieldInfo member, FargoPlacement place, int slot) {
				if (member?.DeclaringType != type || member.GetValue(state) is not UIElement element || element.Parent != state) return;
				var cell = CoinAmmoUtilitySlot(inventory, slot);
				place.Move(ui, element, cell.Center.ToVector2() / scale - new Vector2(element.Width.Pixels, element.Height.Pixels) / 2f);
				// Fargo starts a config-saving drag on left-down. Its right-click difficulty handler is independent.
				if (member == modeField && modeDragging?.GetValue(element) is true) modeDragging.SetValue(element, false);
			}
			Center(modeField, modePlace, 0);
			Center(wrenchField, wrenchPlace, 1);
			Center(flashField, flashPlace, 1);
		} else if (panelField.GetValue(state) is UIElement panel && panel.Parent == state) {
			if (panelField == togglePanel) FitToggle(state, panel, inventory.SafeViewport.Height / scale);
			var row = Rectangle.Union(CoinAmmoUtilitySlot(inventory, 0), CoinAmmoUtilitySlot(inventory, 2));
			var safe = inventory.SafeViewport;
			float width = panel.Width.Pixels * scale, height = panel.Height.Pixels * scale;
			var position = combinedPanel != null && panelField != difficultyPanel
				? CombinedMenuPosition(safe, row, width, height, scale, panelField == combinedPanel)
				: InventoryPanelPosition(safe, row, width, height, scale);
			position = Vector2.Clamp(position, safe.Location.ToVector2(),
				new Vector2(Math.Max(safe.Left, safe.Right - width), Math.Max(safe.Top, safe.Bottom - height)));
			UIElement skillBack = panelField == skillPanel && skillBackPanel?.DeclaringType == type
				? skillBackPanel.GetValue(state) as UIElement : null;
			panelPlace.Move(ui, panel, position / scale, skillBack);
			ClearPanelDrag(panel);
			if (skillBack != null) {
				// Returnal's BackPanel is a UIDragablePanel centered inside DragArea.
				ClearPanelDrag(skillBack);
				if (skillBack.Left.Pixels != 0 || skillBack.Left.Percent != 0 || skillBack.Top.Pixels != 0 || skillBack.Top.Percent != 0) {
					skillBack.Left.Set(0, 0);
					skillBack.Top.Set(0, 0);
					skillBack.Recalculate();
				}
			}
			if (panelField == skillPanel && skillHandle?.GetValue(state) is UIElement handle && skillDragging?.GetValue(handle) is true)
				skillDragging.SetValue(handle, false);
		}
		return true;
	}

	internal void ClearPanelDrag(UIElement element)
	{
		if (element != null && dragableDragging?.DeclaringType?.IsInstanceOfType(element) == true
			&& dragableDragging.GetValue(element) is true)
			dragableDragging.SetValue(element, false);
	}
}
