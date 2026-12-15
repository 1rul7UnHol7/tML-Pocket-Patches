using System;
using System.Reflection;
using Microsoft.Xna.Framework;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.GameInput;
using Terraria.ModLoader;
using Terraria.UI;

namespace MobileJoystick;

public sealed partial class MobileExternalUiSystem
{
	private static ILHook burstMenuHook;
	// Only count a menu that actually drew. The mod can keep a hidden UIState attached.
	internal static bool WandMenuVisible => (burstType != null || spaceWandType != null || paintWandType != null)
		&& (drawingRoots.Exists(static panel => IsWandMenu(panel.Root as UIState) && panel.Available)
			|| visibleRoots.Exists(static panel => !finishedLayers.Contains(panel.LayerName) && layerOrder.ContainsKey(panel.LayerName)
				&& IsWandMenu(panel.Root as UIState) && panel.Available));

	private static Type burstType, spaceWandType, paintWandType, roundButtonType, selectionButtonType;
	private static UIElement pressedWandOption;
	private static MobileModPopupTouch.Sample? lastWandEdge;
	internal static bool IsWandMenu(UIState state) => state != null && (state.GetType() == burstType
		|| state.GetType() == spaceWandType || state.GetType() == paintWandType);

	// The mod draws the UIState directly but updates a separate UserInterface.
	// Give each displayed round option exactly one native event at its drawn position.
	private static MobileModPopupTouch.Sample? WandMenuPointer(UIState state, MobileModPopupTouch.Sample? input, float scale)
	{
		if (!IsWandMenu(state) || input is not { } sample || !ReferenceEquals(sample.Target, state)) return input;
		Vector2 point = MobileSpriteLayerLayout.NativeScreenPoint(state, sample.Point) / scale;
		var hit = state.GetElementAt(point);
		bool center = state.GetType() == spaceWandType && hit != null && hit.GetType() == selectionButtonType;
		if (!center && hit?.GetType() != roundButtonType) hit = null;
		if (lastWandEdge != input) {
			lastWandEdge = input;
			if (sample.Phase == MobileModPopupTouch.Phase.Hover) pressedWandOption = null;
			if (sample.Phase == MobileModPopupTouch.Phase.Down) {
				pressedWandOption = hit;
				// SelectionButton chooses a sector from Main.MouseScreen during MouseDown.
				// Scope this edge before the normal UI update receives its hover-only sample.
				using var pointer = new MobileModPopupTouch.PointerScope(center ? input : null, scale, state);
				if (hit != null) hit.LeftMouseDown(new UIMouseEvent(hit, point));
			}
			if (sample.Phase == MobileModPopupTouch.Phase.Up && pressedWandOption is { } pressed) {
				pressedWandOption = null;
				pressed.LeftMouseUp(new UIMouseEvent(pressed, point));
				if (hit == pressed) pressed.LeftClick(new UIMouseEvent(pressed, point));
			}
		}
		return sample with { Phase = MobileModPopupTouch.Phase.Hover };
	}
	private delegate void AdjustMenuCenter(ref int x, ref int y);
	// CreateWand uses a Silky BaseBody, independent of the round Terraria UIState menus.
	private static Func<object, object> wandViewUi;
	private static Func<object> getCreateWand;
	private static Type createWandType;
	private static object pressedMaterialElement;

	private static object CreateWandHit(Vector2 screen, out Vector2 point)
	{
		point = default;
		var body = getCreateWand?.Invoke();
		if (body == null || silkyClick == null || silkyEnabled?.Invoke(body) != true || silkyInteractable?.Invoke(body) != true
			|| wandViewUi(body) is not { } ui) return null;
		float scale = silkyByUi.TryGetValue(ui, out var placement) ? placement.DrawScale : MobileUiScale.ModLayerScale;
		// The UIMouseEvent constructor applies the saved layout transform to its own position.
		point = screen / scale;
		return silkyGetElement?.Invoke(body, SilkyLocalPoint(ui, point));
	}

	internal static object CreateWandUiAt(Vector2 screen) => CreateWandHit(screen, out _) is { } hit ? wandViewUi(hit) : null;
	internal static bool IsCreateWandUi(object ui) => ui != null && silkyClick != null && silkyRoot?.Invoke(ui)?.GetType() == createWandType;

	internal static void DispatchCreateWandTouch(MobileModPopupTouch.Sample? input)
	{
		if (input is not { } tap || !IsCreateWandUi(tap.SilkyUi)) { pressedMaterialElement = null; return; }
		if (tap.Phase is not (MobileModPopupTouch.Phase.Down or MobileModPopupTouch.Phase.Up)) return;
		var hit = CreateWandHit(tap.Point, out var point);
		using var pointer = new MobileModPopupTouch.PointerScope(input, MobileUiScale.ModLayerScale, null, customPanel: true, silky: true);
		if (tap.Phase == MobileModPopupTouch.Phase.Down) {
			pressedMaterialElement = hit;
			if (hit != null) silkyDown(hit, point);
		} else if (pressedMaterialElement is { } pressed) {
			pressedMaterialElement = null;
			silkyUp(pressed, point);
			if (ReferenceEquals(pressed, hit)) silkyClick(pressed, point);
		}
	}

	private static void BindCreateWand(Type body)
	{
		if (body == null) return;
		var view = body.BaseType.Assembly.GetType("SilkyUIFramework.Elements.UIView");
		if (view == null || body.GetProperty("Instance", Flags)?.GetMethod is not { } getter) return;
		wandViewUi = CompilePropertyGetter<object>(view.GetProperty("SilkyUI"));
		if (wandViewUi == null) return;
		createWandType = body;
		getCreateWand = getter.CreateDelegate<Func<object>>();
	}

	private static Type fisherType;
	private static FieldInfo fisherPanel;
	private static Func<bool> masterHintVisible;
	private static Action<bool> setMasterHintVisible;

	private static void FindImproveGameLayout()
	{
		if (!ModLoader.TryGetMod("ImproveGame", out var mod)) return;
		MobileModKeybinds.HoldableRadialKeys.Add(ImproveGameKeybinds.MasterControl);
		var assembly = mod.Code;
		BindCreateWand(assembly.GetType("ImproveGame.UserInterfaces.CreateWand.CreateWandController"));
		burstType = assembly.GetType("ImproveGame.UI.BurstGUI");
		spaceWandType = assembly.GetType("ImproveGame.UI.SpaceWand.SpaceWandGUI");
		selectionButtonType = assembly.GetType("ImproveGame.UI.SpaceWand.SelectionButton");
		paintWandType = assembly.GetType("ImproveGame.UI.PaintWandGUI");
		roundButtonType = assembly.GetType("ImproveGame.UIFramework.UIElements.RoundButton");
		var open = burstType?.GetMethod("Open", Flags, Type.EmptyTypes);
		if (open != null) {
			try { burstMenuHook = new ILHook(open, PatchBurstMenuCenter); }
			catch (Exception error) { MobileControlsSession.Logger.Warn("Could not center the ImproveGame wand menu on the touch cursor.", error); }
		}
		fisherType = assembly.GetType("ImproveGame.UI.Autofisher.AutofisherGUI");
		fisherPanel = fisherType?.GetField("basePanel", Flags);
		RegisterBagStorage(fisherType, assembly.GetType("ImproveGame.UIFramework.UIElements.ModItemSlot"), wholeBagStack: true, returnOverflow: false);
		RegisterBagStorage(assembly.GetType("ImproveGame.UI.BigBagGUI"), assembly.GetType("ImproveGame.UIFramework.SUIElements.BigBagItemSlot"), wholeBagStack: false, returnOverflow: true);
		RegisterItemSearch(assembly);
		var hint = assembly.GetType("ImproveGame.UI.MasterControl.PopupPanel")?.GetProperty("Visible", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
		if (hint?.PropertyType == typeof(bool) && hint.GetMethod != null && hint.SetMethod != null) {
			masterHintVisible = hint.GetMethod.CreateDelegate<Func<bool>>();
			setMasterHintVisible = hint.SetMethod.CreateDelegate<Action<bool>>();
		}
	}

	private static void PatchBurstMenuCenter(ILContext il)
	{
		var cursor = new ILCursor(il);
		int x = -1, y = -1;
		if (!cursor.TryGotoNext(MoveType.After, i => i.MatchLdloca(out x), i => i.MatchLdloca(out y),
			i => i.OpCode == OpCodes.Call && i.Operand is MethodReference { Name: "TransformToUIPosition" } method
				&& method.Parameters.Count == 2 && method.Parameters[0].ParameterType.FullName == "System.Int32&"
				&& method.Parameters[1].ParameterType.FullName == "System.Int32&")) {
			MobileControlsSession.Logger.Warn("Could not locate the ImproveGame wand menu center.");
			return;
		}
		cursor.Emit(OpCodes.Ldloca, il.Body.Variables[x]);
		cursor.Emit(OpCodes.Ldloca, il.Body.Variables[y]);
		cursor.EmitDelegate<AdjustMenuCenter>(CenterBurstMenu);
	}

	private static void CenterBurstMenu(ref int x, ref int y)
	{
		if (!MobileJoystickInput.EnabledThisFrame || !MobileTouchInput.UsingTouch || PlayerInput.UsingGamepad) return;
		// Use the same sample as the right press. Keep the mod's own coordinates for other opens.
		if (MobileWorldInteraction.RightPointer is not { } center) return;
		// The HUD cursor is already in screen pixels. Only the mod layer scale applies here.
		float scale = MobileUiScale.ModLayerScale;
		x = (int)MathF.Round(center.X / scale);
		y = (int)MathF.Round(center.Y / scale);
	}

	private static void DismissBoundMasterControlHint()
	{
		if (masterHintVisible == null || Main.gameMenu || !masterHintVisible()) return;
		if (ImproveGameKeybinds.HasTouchMasterControl(MobileJoystickLayout.GetCustomPreset(MobileJoystickConfig.Instance)))
			setMasterHintVisible(false);
	}

	private static void PlaceFisherBelowBag(UIElement root)
	{
		if (root.GetType() != fisherType || fisherPanel?.GetValue(root) is not UIElement panel) return;
		float offset = 0;
		if (MobileInventorySystem.Active) {
			var layout = new MobileInventoryLayout(PlayerInput.RealScreenWidth, PlayerInput.RealScreenHeight);
			float gap = 4 * layout.Scale;
			float bagBottom = layout.PlacedBounds(MobileInterfaceRegion.InventoryItems).Bottom;
			float top = panel.Top.Pixels;
			float maxTop = (layout.SafeViewport.Bottom - gap) / Main.UIScale - panel.Height.Pixels;
			offset = Math.Max(0, Math.Min((bagBottom + gap) / Main.UIScale, maxTop) - top);
		}
		if (root.Top.Pixels == offset) return;
		root.Top.Pixels = offset;
		root.Recalculate();
	}

	private static void UnloadImproveGame()
	{
		getCreateWand = null;
		createWandType = null;
		wandViewUi = null;
		pressedMaterialElement = null;
		burstMenuHook?.Dispose();
		burstMenuHook = null;
		burstType = spaceWandType = paintWandType = roundButtonType = selectionButtonType = null;
		pressedWandOption = null;
		lastWandEdge = null;
		MobileModKeybinds.HoldableRadialKeys.Remove(ImproveGameKeybinds.MasterControl);
		masterHintVisible = null;
		setMasterHintVisible = null;
		fisherPanel = null;
		fisherType = null;
	}
}
