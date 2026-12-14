using System;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using ReLogic.Content;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameInput;
using Terraria.ModLoader;

namespace MobileJoystick;

public sealed partial class MobileCalamityUiSystem
{
	private sealed record CodebreakerApi(Func<int> ViewedId, PropertyInfo Center, Func<Vector2> GetCenter, Func<float> GetScale, Func<bool> InDialog,
		FieldInfo Count, FieldInfo Bloody, Func<object, int> GetCountdown, FieldInfo HeldSchematic, MethodInfo CellClick, MethodInfo SchematicClick,
		int VeinType, Asset<Texture2D> Background, Asset<Texture2D> Slot, Asset<Texture2D> SchematicSlot)
	{
		internal Func<Rectangle> Bounds;
		internal Rectangle DrawBounds;
		internal float DrawScale;
		internal Asset<Texture2D> DialogBackground;
		internal Func<float> DialogProgress;
		internal Func<float> GetDialogOffset, GetOptionsOffset;
		internal Action<float> SetDialogOffset, SetOptionsOffset;
	}
	private static CodebreakerApi computerApi;
	private static bool consumedComputerClick;
	private static int cbScrollFinger = int.MinValue;
	private static float cbScrollStartY, cbScrollLastY;
	private static bool cbScrollActive, cbScrollInOptions, cbSuppressClick;

	private static void ResetCodebreakerScroll()
	{
		cbScrollFinger = int.MinValue;
		cbScrollActive = cbScrollInOptions = cbSuppressClick = false;
	}

	private static Rectangle CodebreakerDialogBounds()
	{
		var api = computerApi;
		if (api?.DialogBackground?.Value is not Texture2D monitor) return Rectangle.Empty;
		float progress = api.DialogProgress?.Invoke() ?? 1f;
		if (progress == 0f) progress = 1f;
		Vector2 full = monitor.Size() * (NativeCodebreakerScale() * 1.4f);
		Vector2 size = full * new Vector2(Utils.Remap(progress, 0f, .5f, .085f, 1f), Utils.Remap(progress, .5f, 1f, .085f, 1f));
		Vector2 center = new(PlayerInput.RealScreenWidth * .5f, (PlayerInput.RealScreenHeight + size.Y - full.Y) * .5f);
		return Utils.CenteredRectangle(center, size);
	}

	private static bool ReadCodebreakerScroll(System.Collections.Generic.List<MobileTouchContact> contacts)
	{
		var api = computerApi;
		if (api == null || !TryGetOpenCodebreaker(out _) || !api.InDialog()
			|| (api.GetDialogOffset == null && api.GetOptionsOffset == null)) {
			ResetCodebreakerScroll();
			return false;
		}
		Rectangle monitor = CodebreakerDialogBounds();
		if (monitor.IsEmpty) { ResetCodebreakerScroll(); return false; }

		if (cbScrollFinger != int.MinValue) {
			int idx = contacts.FindIndex(c => c.Id == cbScrollFinger);
			if (idx < 0) { ResetCodebreakerScroll(); return false; }
			var contact = contacts[idx];
			float dy = contact.Position.Y - cbScrollLastY;
			if (!cbScrollActive && MathF.Abs(contact.Position.Y - cbScrollStartY) >= 10f)
				cbScrollActive = true;
			if (cbScrollActive) {
				cbSuppressClick = true;
				if (cbScrollInOptions && api.GetOptionsOffset != null && api.SetOptionsOffset != null)
					api.SetOptionsOffset(api.GetOptionsOffset() + dy);
				else if (!cbScrollInOptions && api.GetDialogOffset != null && api.SetDialogOffset != null)
					api.SetDialogOffset(api.GetDialogOffset() + dy);
				cbScrollLastY = contact.Position.Y;
				contacts.RemoveAt(idx);
				if (contact.IsReleased) { cbScrollFinger = int.MinValue; cbScrollActive = false; }
				return true;
			}
			cbScrollLastY = contact.Position.Y;
			if (contact.IsReleased) ResetCodebreakerScroll();
			return false;
		}

		for (int i = 0; i < contacts.Count; i++) {
			var contact = contacts[i];
			if (contact.Id < 0 || MobileJoystickInput.ButtonOwnsContact(contact.Id)
				|| contact.State != Microsoft.Xna.Framework.Input.Touch.TouchLocationState.Pressed) continue;
			if (!monitor.Contains(contact.Position.ToPoint())) continue;
			cbScrollFinger = contact.Id;
			cbScrollStartY = cbScrollLastY = contact.Position.Y;
			cbScrollActive = false;
			// Topic options sit in the lower ~45% of the communication monitor; dialogue history above.
			cbScrollInOptions = contact.Position.Y >= monitor.Top + monitor.Height * .55f;
			break;
		}
		return false;
	}

	private void RegisterCodebreaker(Mod calamity)
	{
		Type ui = calamity.Code.GetType("CalamityMod.UI.DraedonSummoning.CodebreakerUI");
		Type entity = calamity.Code.GetType("CalamityMod.TileEntities.TECodebreaker");
		if (ui == null || entity == null) return;
		var draw = ui.GetMethod("Draw", Flags, null, new[] { typeof(SpriteBatch) }, null);
		var viewedId = ui.GetProperty("ViewedTileEntityID", Flags);
		var center = ui.GetProperty("BackgroundCenter", Flags);
		var scale = ui.GetProperty("GeneralScale", Flags);
		var inDialog = ui.GetProperty("DisplayingCommunicationText", Flags);
		var count = entity.GetField("InputtedCellCount", Flags);
		var bloody = entity.GetField("ContainsBloodyVein", Flags);
		var countdown = entity.GetField("DecryptionCountdown", Flags);
		var heldSchematic = entity.GetField("HeldSchematicID", Flags);
		var cellClick = ui.GetMethod("HandleCellSlotInteractions", Flags, null, new[] { entity, typeof(Item), typeof(Vector2), typeof(Vector2) }, null);
		var schematicClick = ui.GetMethod("HandleSchematicSlotInteractions", Flags, null, new[] { entity, typeof(Vector2), typeof(Vector2) }, null);
		if (draw?.IsStatic != true || draw.ReturnType != typeof(void) || viewedId?.PropertyType != typeof(int)
			|| center?.PropertyType != typeof(Vector2) || center.GetMethod?.IsStatic != true
			|| scale?.PropertyType != typeof(float) || scale.GetMethod?.IsStatic != true
			|| inDialog?.PropertyType != typeof(bool)
			|| count?.FieldType != typeof(int) || bloody?.FieldType != typeof(bool) || countdown?.FieldType != typeof(int)
			|| cellClick?.IsStatic != true || cellClick.ReturnType != typeof(void)) return;
		if (!ModContent.RequestIfExists<Texture2D>("CalamityMod/UI/DraedonSummoning/DraedonDecrypterBackground", out var background)
			|| !ModContent.RequestIfExists<Texture2D>("CalamityMod/UI/DraedonsArsenal/PowerCellSlot_Empty", out var slot)
			|| !calamity.TryFind<ModItem>("BloodyVein", out var vein)) return;
		ModContent.RequestIfExists<Texture2D>("CalamityMod/UI/DraedonSummoning/EncryptedSchematicSlotBackground", out var schematicSlot);
		computerApi = new(viewedId.GetMethod.CreateDelegate<Func<int>>(), center, center.GetMethod.CreateDelegate<Func<Vector2>>(),
			scale.GetMethod.CreateDelegate<Func<float>>(), inDialog.GetMethod.CreateDelegate<Func<bool>>(),
			count, bloody, MemberGetter<int>(entity, "DecryptionCountdown"), heldSchematic, cellClick, schematicClick,
			vein.Type, background, slot, schematicSlot);
		hooks.Add(new Hook(draw, (Action<Action<SpriteBatch>, SpriteBatch>)DrawCodebreaker));
	}

	private void RegisterSummonLayout(Mod calamity)
	{
		var api = computerApi;
		if (api == null) return;
		const string art = "CalamityMod/UI/DraedonSummoning/";
		ModContent.RequestIfExists<Texture2D>(art + "ContactIcon", out var summon);
		ModContent.RequestIfExists<Texture2D>(art + "DecryptCancelIcon", out var exit);
		ModContent.RequestIfExists<Texture2D>(art + "CommunicateIcon", out var talk);
		ModContent.RequestIfExists<Texture2D>(art + "DraedonContactPanel", out api.DialogBackground);
		Type ui = api.Center.DeclaringType;
		api.DialogProgress = ui.GetProperty("CommunicationPanelScale", Flags)?.GetMethod?.CreateDelegate<Func<float>>();
		var dialogOff = ui.GetProperty("DialogVerticalOffset", Flags);
		if (dialogOff?.PropertyType == typeof(float) && dialogOff.GetMethod?.IsStatic == true && dialogOff.SetMethod?.IsStatic == true) {
			api.GetDialogOffset = dialogOff.GetMethod.CreateDelegate<Func<float>>();
			api.SetDialogOffset = dialogOff.SetMethod.CreateDelegate<Action<float>>();
		}
		var optionsOff = ui.GetProperty("OptionsTextVerticalOffset", Flags);
		if (optionsOff?.PropertyType == typeof(float) && optionsOff.GetMethod?.IsStatic == true && optionsOff.SetMethod?.IsStatic == true) {
			api.GetOptionsOffset = optionsOff.GetMethod.CreateDelegate<Func<float>>();
			api.SetOptionsOffset = optionsOff.SetMethod.CreateDelegate<Action<float>>();
		}

		Rectangle Defaults() => Utils.CenteredRectangle(new Vector2(500f, PlayerInput.RealScreenHeight * .5f + 115f),
			api.Background.Value.Size() * NativeCodebreakerScale());
		void Preview(SpriteBatch batch, Rectangle bounds) {
			Texture2D background = api.Background.Value;
			float scale = bounds.Width / (float)background.Width;
			Vector2 topLeft = bounds.Center.ToVector2() - background.Size() * (.5f * scale);
			batch.Draw(background, bounds, Color.White);
			void Icon(Asset<Texture2D> asset, float x, float y) {
				if (asset?.Value is Texture2D texture)
					batch.Draw(texture, topLeft + new Vector2(x, y) * scale, null, Color.White, 0f,
						texture.Size() * .5f, scale, SpriteEffects.None, 0f);
			}
			Icon(api.Slot, 60f, 60f);
			Icon(api.SchematicSlot, 60f, 130f);
			float row = background.Height - 48f;
			Icon(summon, 58f, row);
			Icon(exit, 144f, row);
			Icon(talk, 230f, row);
		}
		api.Bounds = RegisterPanelLayout("CalamityMod.Summon", "CalamitySummon", Defaults, Preview);
		// Patch the native reads at their call sites so an inlined getter cannot leave
		// a button behind. The communication monitor uses its own screen coordinates.
		foreach (string name in new[] { "Draw", "DisplayCostText", "HandleDecryptionStuff", "DisplayNotStrongEnoughErrorText",
			"DrawDecryptCancelConfirmationText", "HandleDraedonSummonButton", "HandleDraedonTalkButton", "DrawExitButton",
			"DrawCostVerificationButton", "DisplayDecryptCancelButton" }) {
			if (ui.GetMethod(name, Flags) is not { IsStatic: true } method) continue;
			hooks.Add(new ILHook(method, il => {
				var cursor = new ILCursor(il);
				while (cursor.TryGotoNext(MoveType.After, i => i.Operand is MethodReference getter && getter.DeclaringType.FullName == ui.FullName
					&& getter.Name is "get_BackgroundCenter" or "get_GeneralScale")) {
					if (((MethodReference)cursor.Prev.Operand).Name == "get_BackgroundCenter")
						cursor.EmitDelegate<Func<Vector2, Vector2>>(native => api.DrawBounds.IsEmpty ? native : api.DrawBounds.Center.ToVector2());
					else cursor.EmitDelegate<Func<float, float>>(native => api.DrawBounds.IsEmpty ? native : api.DrawScale);
				}
				// Five button methods form their click rectangle from the icon size and
				// hover padding alone. Include the pixel scale applied to their artwork.
				if (name is "HandleDraedonSummonButton" or "HandleDraedonTalkButton" or "DrawExitButton" or "DrawCostVerificationButton" or "DisplayDecryptCancelButton") {
					cursor.Index = 0;
					if (cursor.TryGotoNext(i => i.MatchCall(typeof(Utils), nameof(Utils.CenteredRectangle))))
						cursor.EmitDelegate<Func<Vector2, Vector2>>(size => api.DrawBounds.IsEmpty ? size : size * api.DrawScale);
				}
			}));
		}
	}

	// CodebreakerUI is an unscaled layer. Use physical screen dimensions even in the
	// mobile inventory's UI-scale input pass, which temporarily changes Main.screenWidth.
	private static float NativeCodebreakerScale() => MathHelper.Lerp(1f, .7f,
		Utils.GetLerpValue(1325f, 750f, PlayerInput.RealScreenWidth, true)) * MobileUiScale.EffectiveModScale;

	private static bool TryGetOpenCodebreaker(out TileEntity entity)
	{
		entity = null;
		var api = computerApi;
		if (api == null || !Main.playerInventory || !Main.hasFocus || Main.gameMenu || Main.hideUI || Main.ingameOptionsWindow
			|| Main.mapFullscreen || Main.LocalPlayer.channel || Main.LocalPlayer.dead || MobileMenuSystem.DrawingEditorScene) return false;
		int id = api.ViewedId();
		return id >= 0 && TileEntity.ByID.TryGetValue(id, out entity) && api.Count.DeclaringType.IsInstanceOfType(entity)
			&& Main.LocalPlayer.WithinRange(entity.Position.ToWorldCoordinates(40f, 64f), 270f);
	}

	internal static bool HitsSummonPanel(Vector2 point)
	{
		var api = computerApi;
		if (MobileJoystickConfig.Instance?.EnableMobileControls != true || api?.Bounds == null || !TryGetOpenCodebreaker(out _)) return false;
		if (!api.InDialog()) return api.Bounds().Contains(point.ToPoint());
		// Communication replaces the decrypter with its own centered monitor. Its top
		// stays fixed while its width and height unfold in two stages.
		return CodebreakerDialogBounds().Contains(point.ToPoint());
	}

	private static bool TryGetCodebreakerSlot(Vector2 pointer, out TileEntity entity, out bool schematic)
	{
		entity = null;
		schematic = false;
		var api = computerApi;
		if (!MobileInventorySystem.Active || !TryGetOpenCodebreaker(out entity) || api.InDialog()
			|| MobileExternalUiSystem.BlocksMachineSlot(pointer)) return false;
		Rectangle bounds = api.Bounds?.Invoke() ?? Rectangle.Empty;
		float scale = bounds.IsEmpty ? api.GetScale() : bounds.Width / (float)api.Background.Value.Width;
		Vector2 center = bounds.IsEmpty ? api.GetCenter() : bounds.Center.ToVector2();
		center += (new Vector2(60f) - api.Background.Value.Size() * .5f) * scale;
		if (Utils.CenteredRectangle(center, api.Slot.Value.Size() * scale).Contains(pointer.ToPoint())) return true;
		if (api.SchematicClick?.IsStatic != true || api.SchematicClick.ReturnType != typeof(void) || api.HeldSchematic?.FieldType != typeof(int)
			|| api.SchematicSlot == null) return false;
		center.Y += 70f * scale;
		schematic = Utils.CenteredRectangle(center, api.SchematicSlot.Value.Size() * scale).Contains(pointer.ToPoint());
		return schematic;
	}

	private static bool UseCodebreakerSlot(TileEntity entity, bool schematic, Item source, int amount, bool sourceAllowed)
	{
		consumedComputerClick = true;
		var api = computerApi;
		if (!sourceAllowed || source == null || (api.GetCountdown?.Invoke(entity) ?? 0) > 0) return true;
		Item cursor = Main.mouseItem;
		bool fromBag = !ReferenceEquals(cursor, source);
		Item[] inventory = Main.LocalPlayer.inventory;
		int index = fromBag ? Array.FindIndex(inventory, item => ReferenceEquals(item, source)) : -1;
		if (fromBag && (index < 0 || !cursor.IsAir || source.IsAir)) return true;

		// Calamity swaps the entire cursor item. For a split swap, only offer
		// an explicitly selected single item from the bag, leaving the cursor
		// available for the schematic that comes out of the dock.
		int heldBefore = 0;
		bool splitSwap = false;
		if (schematic && source.stack > 1) {
			heldBefore = (int)api.HeldSchematic.GetValue(entity);
			if (heldBefore != 0) {
				if (!fromBag || amount != 1) return true;
				splitSwap = true;
			}
			amount = 1;
		}
		bool split = amount > 0 && amount < source.stack;
		bool left = Main.mouseLeft, release = Main.mouseLeftRelease;
		Item offered = null;
		try {
			offered = split ? ItemLoader.TransferWithLimit(source, amount) : source;
			Main.mouseItem = offered;
			Main.mouseLeft = Main.mouseLeftRelease = true;
			// The real touch has already hit this slot. Its native handler compares
			// its rectangle with MouseScreenArea; avoid moving the global pointer.
			Vector2 center = Main.MouseScreen, area = new Vector2(2f);
			if (schematic) api.SchematicClick.Invoke(null, new object[] { entity, center, area });
			else {
				int type = (bool)api.Bloody.GetValue(entity) ? api.VeinType : powerCellType;
				var stored = new Item(type) { stack = (int)api.Count.GetValue(entity) };
				api.CellClick.Invoke(null, new object[] { entity, stored, center, area });
			}
		} finally {
			Main.mouseLeft = left;
			Main.mouseLeftRelease = release;
			if (split) {
				if (!Main.mouseItem.IsAir) {
					// An unchanged offer is a rejection. Never merge a displaced
					// schematic into the source stack.
					if (splitSwap && offered != null && (!ReferenceEquals(Main.mouseItem, offered)
						|| (int)api.HeldSchematic.GetValue(entity) != heldBefore)) cursor = Main.mouseItem;
					else source.stack += Main.mouseItem.stack;
				}
			} else if (fromBag) inventory[index] = Main.mouseItem;
			if (split || fromBag) Main.mouseItem = cursor;
		}
		Recipe.FindRecipes();
		return true;
	}

	private static void DrawCodebreaker(Action<SpriteBatch> orig, SpriteBatch batch)
	{
		bool consumed = consumedComputerClick || cbSuppressClick;
		consumedComputerClick = false;
		if (!cbScrollActive) cbSuppressClick = false;
		var api = computerApi;
		bool mobileLayout = api?.Bounds != null && MobileJoystickConfig.Instance?.EnableMobileControls == true;
		if (mobileLayout) {
			MobileSpriteLayerLayout.PreferElementAdapter();
			if (MobileMenuSystem.DrawingEditorScene) return;
		}
		bool left = Main.mouseLeft;
		try {
			if (mobileLayout && Main.playerInventory && api.ViewedId() >= 0 && !api.InDialog()) {
				api.DrawBounds = api.Bounds();
				api.DrawScale = api.DrawBounds.Width / (float)api.Background.Value.Width;
			}
			if (consumed || MobileInventorySystem.HasItemGesture) Main.mouseLeft = false;
			orig(batch);
		} finally {
			if (api != null) api.DrawBounds = Rectangle.Empty;
			Main.mouseLeft = left;
		}
	}
}
