using MobileLauncher.Patches;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input.Touch;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.GameInput;
using Terraria.ModLoader;
using Terraria.UI;

namespace MobileJoystick;

// Optional adapter: Calamity owns appearance and saved positions; touch owns its
// pointer capture so a second joystick finger cannot steal a meter drag.
public sealed partial class MobileCalamityUiSystem : MobileSystem
{
	internal const string DifficultyAdapterId = "CalamityMod.Difficulty";
	private const MobileInterfaceRegion DifficultyRegion = MobileInterfaceRegion.CalamityDifficulty;
	private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
	private sealed record Meter(Type Ui, string Prefix, string Texture, int Frames, Func<bool> Visible, int TouchPadding,
		Func<Texture2D> GetTexture, Func<float> GetPosX, Func<float> GetPosY, Action<float> SetPosX, Action<float> SetPosY,
		Func<float> GetScale, Action<float> SetScale);
	private static readonly List<Meter> meters = new();
	private readonly List<IDisposable> hooks = new();
	private static object config;
	private static Type configType;
	// Resolved once in PostSetupContent so the per-frame HUD checks avoid reflection lookups.
	private static Type calamityPlayerType, calamityGlobalItemType;
	private static int calamityPlayerIndex = -1, calamityGlobalItemIndex = -1;
	private static Func<bool> getMeterPosLock, getConfigStealthMeter, getConfigChargeMeter, getConfigFlightBar;
	private static Action<bool> setMeterPosLock;
	private static Func<object, bool> getRageEnabled, getAdrenalineEnabled, getWearingRogueArmor, getUsesCharge, getZoneSulphur, getZoneAbyssLayer1;
	private static Func<object, float> getRogueStealthMax, getSulphWaterOpacity, getStealthAlpha;
	private static Action<object, float> setStealthAlpha;
	private static int visGauntletType;
	private static MethodInfo save;
	private static Func<Item, bool> isCalamityEnchanted;
	private static bool drewDifficulty;
	private static Rectangle difficultyHitPixels;
	private static readonly HashSet<Type> drawnMeters = new();
	private Action<SpriteBatch, Player> drawStealth;
	private static Meter captured;
	private static int finger = -1, contactThisFrame = -1;
	private static bool layoutEditing, moved;
	private static Vector2 offset, lastPosition;
	internal static bool Available => config != null;
	// Both Blessing name effects restart SpriteBatch without the tooltip's scissor and
	// place their particles using desktop text metrics, even when the line is wrapped.
	internal static bool UseStaticTooltipName(Item item) =>
		item.ModItem is { Mod.Name: "CalamityMod", Name: "XyksBlessingOrange" or "XyksBlessingBlue" }
		|| isCalamityEnchanted?.Invoke(item) == true;
	internal static bool DifficultyAvailable { get; private set; }
	private static bool UseMobileDifficulty => MobileJoystickConfig.Instance?.EnableMobileControls == true;
	private static MobileInterfaceLayoutProfile DifficultyProfile => MobileMenuSystem.InterfaceLayoutDraft ?? MobileJoystickConfig.Instance?.InterfaceLayout;
	internal static Rectangle DifficultyBounds => MobileCalamityLayout.DifficultyBounds(PlayerInput.RealScreenWidth,
		PlayerInput.RealScreenHeight, MobileUiScale.EffectiveModScale, DifficultyProfile?.Get(DifficultyRegion));
	internal static bool HitsDifficulty(Vector2 point) => Main.playerInventory && UseMobileDifficulty && !Main.ingameOptionsWindow
		&& !Main.gameMenu && !Main.mapFullscreen && !Main.hideUI && difficultyHitPixels.Contains(point.ToPoint());
	internal static bool OwnsContact(int id) => id >= 0 && (id == finger || id == contactThisFrame);
	internal static bool Dragging => finger >= 0;
	internal static bool Locked {
		get => !Available || getMeterPosLock == null || getMeterPosLock();
		set { if (Available) { setMeterPosLock?.Invoke(value); Save(); } }
	}
	private static object Member(object instance, string name) => instance?.GetType().GetProperty(name, Flags)?.GetValue(instance)
		?? instance?.GetType().GetField(name, Flags)?.GetValue(instance);
	private static object CalamityPlayer { get {
		if (calamityPlayerType == null) return null;
		var players = Main.LocalPlayer.ModPlayers;
		int index = calamityPlayerIndex;
		if ((uint)index < (uint)players.Length && players[index].GetType() == calamityPlayerType) return players[index];
		for (int i = 0; i < players.Length; i++) {
			if (players[i].GetType() != calamityPlayerType) continue;
			calamityPlayerIndex = i;
			return players[i];
		}
		return null;
	} }
	private static bool PlayerFlag(Func<object, bool> getter) => getter != null && CalamityPlayer is object player && getter(player);
	private static bool ConfigFlag(Func<bool> getter) => getter?.Invoke() == true;
	private static float StealthMax() => getRogueStealthMax != null && CalamityPlayer is object player ? getRogueStealthMax(player) : 0f;
	private static bool ChargedItem() {
		if (calamityGlobalItemType == null || getUsesCharge == null) return false;
		Item held = Main.LocalPlayer.HeldItem;
		if (held == null || held.IsAir) return false;
		ReadOnlySpan<GlobalItem> globals = held.EntityGlobals;
		int idx = calamityGlobalItemIndex;
		if ((uint)idx < (uint)globals.Length && globals[idx]?.GetType() == calamityGlobalItemType)
			return getUsesCharge(globals[idx]);
		for (int i = 0; i < globals.Length; i++) {
			if (globals[i]?.GetType() != calamityGlobalItemType) continue;
			calamityGlobalItemIndex = i;
			return getUsesCharge(globals[i]);
		}
		return false;
	}
	private static Action<object, T> FieldSetter<T>(Type owner, string name) {
		FieldInfo field = owner?.GetField(name, Flags);
		if (field == null || field.IsStatic || field.FieldType != typeof(T)) return null;
		var method = new DynamicMethod("MobileJoystick_Set_" + name, typeof(void), new[] { typeof(object), typeof(T) }, owner, true);
		ILGenerator il = method.GetILGenerator();
		il.Emit(OpCodes.Ldarg_0);
		il.Emit(OpCodes.Castclass, owner);
		il.Emit(OpCodes.Ldarg_1);
		il.Emit(OpCodes.Stfld, field);
		il.Emit(OpCodes.Ret);
		return (Action<object, T>)method.CreateDelegate(typeof(Action<object, T>));
	}
	private static Func<object, T> MemberGetter<T>(Type owner, string name) {
		if (owner == null) return null;
		PropertyInfo property = owner.GetProperty(name, Flags);
		FieldInfo field = property == null ? owner.GetField(name, Flags) : null;
		Type memberType = property?.PropertyType ?? field?.FieldType;
		if (memberType == null || property != null && (property.GetMethod == null || property.GetMethod.IsStatic) || field != null && field.IsStatic) return null;
		bool widen = typeof(T) == typeof(float) && memberType == typeof(double);
		if (memberType != typeof(T) && !widen) return null;
		var method = new DynamicMethod("MobileJoystick_" + name, typeof(T), new[] { typeof(object) }, owner, true);
		ILGenerator il = method.GetILGenerator();
		il.Emit(OpCodes.Ldarg_0);
		il.Emit(OpCodes.Castclass, owner);
		if (property != null) il.Emit(OpCodes.Callvirt, property.GetMethod); else il.Emit(OpCodes.Ldfld, field);
		if (widen) il.Emit(OpCodes.Conv_R4);
		il.Emit(OpCodes.Ret);
		return (Func<object, T>)method.CreateDelegate(typeof(Func<object, T>));
	}
	private static Func<Texture2D> StaticTextureGetter(FieldInfo field) {
		if (!field.IsStatic || !typeof(Texture2D).IsAssignableFrom(field.FieldType))
			return () => field.GetValue(null) as Texture2D;
		var method = new DynamicMethod($"Get_{field.DeclaringType?.Name}_{field.Name}", typeof(Texture2D), Type.EmptyTypes, field.DeclaringType, skipVisibility: true);
		ILGenerator il = method.GetILGenerator();
		il.Emit(OpCodes.Ldsfld, field);
		il.Emit(OpCodes.Ret);
		return (Func<Texture2D>)method.CreateDelegate(typeof(Func<Texture2D>));
	}
	private static Func<bool> ConfigBool(string name) {
		PropertyInfo property = configType.GetProperty(name, Flags);
		return property?.CanRead == true && property.PropertyType == typeof(bool)
			? (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), config, property.GetMethod) : null;
	}
	private static Action<bool> ConfigBoolSetter(string name) {
		PropertyInfo property = configType.GetProperty(name, Flags);
		return property?.CanWrite == true && property.PropertyType == typeof(bool)
			? (Action<bool>)Delegate.CreateDelegate(typeof(Action<bool>), config, property.SetMethod) : null;
	}
	private static Func<float> ConfigFloat(PropertyInfo property) {
		if (property?.CanRead != true) return null;
		if (property.PropertyType == typeof(float)) return (Func<float>)Delegate.CreateDelegate(typeof(Func<float>), config, property.GetMethod);
		return () => Convert.ToSingle(property.GetValue(config));
	}
	private static Action<float> ConfigFloatSetter(PropertyInfo property) {
		if (property?.CanWrite != true) return null;
		if (property.PropertyType == typeof(float)) return (Action<float>)Delegate.CreateDelegate(typeof(Action<float>), config, property.SetMethod);
		return value => property.SetValue(config, Convert.ChangeType(value, property.PropertyType));
	}
	public override void PostSetupContent()
	{
		if (Main.dedServ || !ModLoader.TryGetMod("CalamityMod", out Mod calamity)) return;
		calamityPlayerType = calamity.Code.GetType("CalamityMod.CalPlayer.CalamityPlayer");
		calamityGlobalItemType = calamity.Code.GetType("CalamityMod.Items.CalamityGlobalItem");
		calamityPlayerIndex = -1;
		calamityGlobalItemIndex = -1;
		if (calamity.Code.GetType("CalamityMod.CalamityUtils")?.GetMethod("IsEnchanted", Flags, null, new[] { typeof(Item) }, null)
			is { IsStatic: true } isEnchanted && isEnchanted.ReturnType == typeof(bool))
			isCalamityEnchanted = isEnchanted.CreateDelegate<Func<Item, bool>>();
		if (BuiltinPatchSettings.Flag("touch-calamitymod", "touchDash")) {
			RegisterHorizontalDash(calamity.Code);
			RegisterOmnidirectionalDash(calamity.Code);
			RegisterGodSlayerDash(calamity.Code);
		}
		RegisterCharger(calamity);
		RegisterSummonLayout(calamity);
		RegisterEnchantLayout(calamity);
		RegisterDifficultyLayout(calamity.Code);
		RegisterWorldUis(calamity);
		configType = calamity.Code.GetType("CalamityMod.CalamityClientConfig");
		config = configType?.GetProperty("Instance", Flags)?.GetValue(null) ?? configType?.GetField("Instance", Flags)?.GetValue(null);
		if (config == null || configType.GetProperty("MeterPosLock") == null) { config = null; return; }
		getMeterPosLock = ConfigBool("MeterPosLock");
		setMeterPosLock = ConfigBoolSetter("MeterPosLock");
		getConfigStealthMeter = ConfigBool("StealthMeter");
		getConfigChargeMeter = ConfigBool("ChargeMeter");
		getConfigFlightBar = ConfigBool("FlightBar");
		getRageEnabled = MemberGetter<bool>(calamityPlayerType, "RageEnabled");
		getAdrenalineEnabled = MemberGetter<bool>(calamityPlayerType, "AdrenalineEnabled");
		getWearingRogueArmor = MemberGetter<bool>(calamityPlayerType, "wearingRogueArmor");
		getRogueStealthMax = MemberGetter<float>(calamityPlayerType, "rogueStealthMax");
		getUsesCharge = MemberGetter<bool>(calamityGlobalItemType, "UsesCharge");
		getZoneSulphur = MemberGetter<bool>(calamityPlayerType, "ZoneSulphur");
		getZoneAbyssLayer1 = MemberGetter<bool>(calamityPlayerType, "ZoneAbyssLayer1");
		getSulphWaterOpacity = MemberGetter<float>(calamityPlayerType, "SulphWaterUIOpacity");
		visGauntletType = calamity.TryFind<ModItem>("UnstableCastersGauntlet", out var visGauntlet) ? visGauntlet.Type : 0;
		save = calamity.Code.GetType("CalamityMod.CalamityMod")?.GetMethods(Flags).FirstOrDefault(m => m.Name == "SaveConfig" && m.GetParameters().Length == 1)
			?? typeof(Terraria.ModLoader.Config.ConfigManager).GetMethod("Save", Flags, null, new[] { typeof(Terraria.ModLoader.Config.ModConfig) }, null);
		void Add(string typeName, string prefix, string texture, int frames, Func<bool> visible, int touchPadding = 0) {
			Type type = calamity.Code.GetType(typeName);
			PropertyInfo posX = configType.GetProperty(prefix + "PosX"), posY = configType.GetProperty(prefix + "PosY");
			if (type?.GetMethod("Draw", Flags, null, new[] { typeof(SpriteBatch), typeof(Player) }, null) is { IsStatic: true }
				&& type.GetField(texture, Flags) is FieldInfo textureField && posX != null && posY != null) {
				PropertyInfo scale = FindScaleProperty(prefix);
				meters.Add(new(type, prefix, texture, frames, visible, touchPadding, StaticTextureGetter(textureField),
					ConfigFloat(posX), ConfigFloat(posY), ConfigFloatSetter(posX), ConfigFloatSetter(posY),
					ConfigFloat(scale), ConfigFloatSetter(scale)));
			}
		}
		Add("CalamityMod.UI.Rippers.RipperUI", "RageMeter", "rageBorderTex", 1, () => PlayerFlag(getRageEnabled));
		Add("CalamityMod.UI.Rippers.RipperUI", "AdrenalineMeter", "adrenBorderTex", 12, () => PlayerFlag(getAdrenalineEnabled));
		Add("CalamityMod.UI.StealthUI", "StealthMeter", "edgeTexture", 1,
			() => ConfigFlag(getConfigStealthMeter) && PlayerFlag(getWearingRogueArmor) && StealthMax() > 0f);
		Add("CalamityMod.UI.DraedonsArsenal.ChargeMeterUI", "ChargeMeter", "edgeTexture", 1, () => ConfigFlag(getConfigChargeMeter) && ChargedItem());
		Add("CalamityMod.UI.DraedonsArsenal.VisUI", "ChargeMeter", "edgeTexture", 1,
			() => ConfigFlag(getConfigChargeMeter) && visGauntletType > 0 && Main.LocalPlayer.HeldItem?.type == visGauntletType);
		Add("CalamityMod.UI.SulphurousWaterMeter.SulphurousWaterMeterUI", "SulphuricWaterMeter", "edgeTexture", 1,
			() => getSulphWaterOpacity != null && CalamityPlayer is object player && getSulphWaterOpacity(player) > 0f
				&& (PlayerFlag(getZoneSulphur) || PlayerFlag(getZoneAbyssLayer1)));
		Add("CalamityMod.UI.FlightBar", "FlightBar", "borderTexture", 1, FlightBarVisible, touchPadding: 12);
		RegisterLayoutAdapters();
		foreach (Type type in meters.Select(m => m.Ui).Distinct()) {
			MethodInfo draw = type.GetMethod("Draw", Flags, null, new[] { typeof(SpriteBatch), typeof(Player) }, null);
			bool stealth = type.FullName == "CalamityMod.UI.StealthUI";
			if (stealth) {
				drawStealth = draw.CreateDelegate<Action<SpriteBatch, Player>>();
				getStealthAlpha = MemberGetter<float>(calamityPlayerType, "stealthUIAlpha");
				setStealthAlpha = FieldSetter<float>(calamityPlayerType, "stealthUIAlpha");
			}
			if (draw != null) hooks.Add(new Hook(draw, (Action<Action<SpriteBatch, Player>, SpriteBatch, Player>)((orig, batch, player) => {
				MobileSpriteLayerLayout.PreferElementAdapter();
				if (stealth) DrawStealthMeter(orig, batch, player);
				else DrawMeter(orig, batch, player);
				if (layoutEditing) drawnMeters.Add(type);
			})));
		}
	}
	private static bool FlightBarVisible()
	{
		Player player = Main.LocalPlayer;
		return ConfigFlag(getConfigFlightBar) && (player.wingsLogic > 0 && player.wingTimeMax > 0
			|| player.mount.Active && player.mount._data.flightTimeMax > 0 || player.carpet && !player.canCarpet);
	}
	private void RegisterDifficultyLayout(Assembly calamity)
	{
		Type indicator = calamity.GetType("CalamityMod.UI.ModeIndicator.ModeIndicatorUI");
		MethodInfo centerGetter = indicator?.GetProperty("DrawCenter", Flags)?.GetMethod;
		MethodInfo scaleGetter = indicator?.GetProperty("MainIconScale", Flags)?.GetMethod;
		MethodInfo clickGetter = indicator?.GetProperty("MainClickArea", Flags)?.GetMethod;
		MethodInfo draw = indicator?.GetMethod("Draw", Flags, null, new[] { typeof(SpriteBatch) }, null);
		if (centerGetter?.IsStatic != true || centerGetter.ReturnType != typeof(Vector2)
			|| scaleGetter?.IsStatic != true || scaleGetter.ReturnType != typeof(float) || draw?.IsStatic != true || draw.ReturnType != typeof(void)
			|| clickGetter?.IsStatic != true || clickGetter.ReturnType != typeof(Rectangle)) return;
		var mainClickArea = clickGetter.CreateDelegate<Func<Rectangle>>();
		hooks.Add(new Hook(centerGetter, (Func<Func<Vector2>, Vector2>)(orig => {
			Rectangle bounds = UseMobileDifficulty ? DifficultyBounds : Rectangle.Empty;
			return bounds.IsEmpty ? orig() : bounds.Center.ToVector2() / Main.UIScale;
		})));
		hooks.Add(new Hook(scaleGetter, (Func<Func<float>, float>)(orig => {
			Rectangle bounds = UseMobileDifficulty ? DifficultyBounds : Rectangle.Empty;
			if (bounds.IsEmpty) return orig();
			float hoverScale = MobileMenuSystem.DrawingModLayout ? 1f : orig();
			return hoverScale * bounds.Width / (MobileCalamityLayout.DifficultyFrameSize * Main.UIScale);
		})));
		hooks.Add(new Hook(draw, (Action<Action<SpriteBatch>, SpriteBatch>)((orig, batch) => {
			MobileSpriteLayerLayout.PreferElementAdapter();
			bool inventory = Main.playerInventory;
			int x = Main.mouseX, y = Main.mouseY;
			bool preview = UseMobileDifficulty && MobileMenuSystem.DrawingModLayout;
			try {
				// The mod tab can be entered from the HUD. Preview only this inventory-only
				// layer and keep editor gestures out of Calamity's hover/click logic.
				if (preview) {
					Main.playerInventory = true;
					Main.mouseX = Main.mouseY = -10000;
				}
				orig(batch);
				drewDifficulty = Main.playerInventory;
				if (drewDifficulty && UseMobileDifficulty && !MobileMenuSystem.DrawingEditorScene) {
					Rectangle hit = mainClickArea();
					float scale = Main.UIScale;
					difficultyHitPixels = new Rectangle((int)MathF.Floor(hit.Left * scale), (int)MathF.Floor(hit.Top * scale), 0, 0);
					difficultyHitPixels.Width = (int)MathF.Ceiling(hit.Right * scale) - difficultyHitPixels.X;
					difficultyHitPixels.Height = (int)MathF.Ceiling(hit.Bottom * scale) - difficultyHitPixels.Y;
				}
				else difficultyHitPixels = Rectangle.Empty;
			}
			finally {
				if (preview) { Main.playerInventory = inventory; Main.mouseX = x; Main.mouseY = y; }
			}
		})));
		DifficultyAvailable = true;
		ExternalUiLayoutRegistry.Register(DifficultyAdapterId, "CalamityDifficulty",
			() => UseMobileDifficulty && drewDifficulty, () => DifficultyBounds, center => SetDifficultyLayout(center, DifficultyProfile?.Get(DifficultyRegion).Scale ?? 1f),
			() => DifficultyProfile?.Get(DifficultyRegion).Scale ?? 1f, scale => SetDifficultyLayout(DifficultyBounds.Center.ToVector2(), scale),
			() => { }, SetLayoutEditing, () => MobileMenuSystem.InterfaceLayoutDraft?.Reset(DifficultyRegion), usesProfile: true);
	}
	private void DrawStealthMeter(Action<SpriteBatch, Player> orig, SpriteBatch batch, Player player)
	{
		// Keep the empty meter readable on touch while Calamity fades it. Its own
		// renderer still decides eligibility, fill and the stealth-strike indicator.
		object modPlayer = MobileJoystickConfig.Instance?.EnableMobileControls == true && getStealthAlpha != null && setStealthAlpha != null
			? CalamityPlayer : null;
		if (modPlayer == null) {
			DrawMeter(orig, batch, player);
			return;
		}
		float alpha = getStealthAlpha(modPlayer);
		if (alpha >= .35f) {
			DrawMeter(orig, batch, player);
			return;
		}
		setStealthAlpha(modPlayer, .35f);
		try { DrawMeter(orig, batch, player); }
		finally { setStealthAlpha(modPlayer, alpha); }
	}

	public override void ModifyInterfaceLayers(List<GameInterfaceLayer> layers)
	{
		// Input (and inventory drawing) may run before the indicator draws again.
		// Retain its last completed hit area for that interval only.
		if (!drewDifficulty) difficultyHitPixels = Rectangle.Empty;
		drewDifficulty = false;
		drawnMeters.Clear();
		if (drawStealth == null || MobileJoystickConfig.Instance?.EnableMobileControls != true) return;
		int controls = -1, stealth = -1;
		bool hasMouseText = false;
		for (int i = 0; i < layers.Count; i++) {
			string name = layers[i].Name;
			if (controls < 0 && name == "MobileJoystick: Mobile Touch Controls") controls = i;
			else if (stealth < 0 && name == "Stealth UI") stealth = i;
			else if (!hasMouseText && name == "Vanilla: Mouse Text") hasMouseText = true;
		}
		if (controls < 0) return;
		if (stealth >= 0 && stealth < controls) {
			// User-positioned touch controls can otherwise paint over the meter.
			var layer = layers[stealth];
			layers.RemoveAt(stealth);
			layers.Insert(controls, layer);
		}
		else if (stealth < 0 && !hasMouseText) {
			// Calamity uses Mouse Text as its insertion anchor; UI mods can replace it.
			var layer = GetStealthUiLayer();
			layer.Active = true;
			layers.Insert(controls + 1, layer);
		}
	}

	private LegacyGameInterfaceLayer stealthUiLayer;

	private LegacyGameInterfaceLayer GetStealthUiLayer() => stealthUiLayer ??= new LegacyGameInterfaceLayer("Stealth UI", () => {
		drawStealth?.Invoke(Main.spriteBatch, Main.LocalPlayer);
		return true;
	}, InterfaceScaleType.None);

	private static void SetDifficultyLayout(Vector2 center, float scale)
	{
		if (PlayerInput.RealScreenWidth <= 0 || PlayerInput.RealScreenHeight <= 0) return;
		MobileMenuSystem.InterfaceLayoutDraft?.Set(DifficultyRegion, new MobileInterfaceRegionLayout {
			CenterX = center.X / PlayerInput.RealScreenWidth, CenterY = center.Y / PlayerInput.RealScreenHeight, Scale = scale
		});
	}
	internal static bool HitsInteractivePanel(Vector2 point) => HitsSummonPanel(point) || HitsEnchantPanel(point);

	private static Func<Rectangle> RegisterPanelLayout(string id, string nameKey, Func<Rectangle> defaultBounds, Action<SpriteBatch, Rectangle> preview)
	{
		Rectangle Bounds() => MobileCalamityLayout.PanelBounds(defaultBounds(), PlayerInput.RealScreenWidth,
			PlayerInput.RealScreenHeight, ExternalUiLayoutRegistry.Layout(id));
		if (ExternalUiLayoutRegistry.RegisterProfile(id, nameKey, () => MobileMenuSystem.EditingMod("CalamityMod"), Bounds, () => { }, canScale: true))
			ExternalUiLayoutRegistry.Find(id).DrawPreview = preview;
		return Bounds;
	}

	private static void RegisterLayoutAdapters()
	{
		foreach (Meter meter in meters) {
			Func<float> getScale = meter.GetScale;
			Action<float> setScale = meter.SetScale;
			bool isVis = meter.Ui.Name == "VisUI";
			string adapterId = isVis ? "CalamityMod.VisMeter" : "CalamityMod." + meter.Prefix;
			string nameKey = meter.Prefix switch {
				"RageMeter" => "CalamityRage",
				"AdrenalineMeter" => "CalamityAdrenaline",
				"StealthMeter" => "CalamityStealth",
				"FlightBar" => "CalamityFlightBar",
				"SulphuricWaterMeter" => "SulphuricWaterMeter",
				_ => "CalamityCharge"
			};
			ExternalUiLayoutRegistry.Register(adapterId, nameKey,
				() => meter.Visible() && (!layoutEditing || drawnMeters.Contains(meter.Ui)), () => Bounds(meter), center => SetCenter(meter, center), getScale, setScale, Save, SetLayoutEditing);
		}
	}
	private static void SetLayoutEditing(bool editing) => layoutEditing = editing;
	private static PropertyInfo FindScaleProperty(string prefix)
	{
		foreach (string suffix in new[] { "Scale", "ScaleFactor" }) {
			PropertyInfo property = configType.GetProperty(prefix + suffix, Flags);
			if (property?.CanRead == true && property.CanWrite && (property.PropertyType == typeof(float) || property.PropertyType == typeof(double))) return property;
		}
		return null;
	}
	private static void SetCenter(Meter meter, Vector2 center)
	{
		meter.SetPosX?.Invoke(center.X * 100f / PlayerInput.RealScreenWidth);
		meter.SetPosY?.Invoke(center.Y * 100f / PlayerInput.RealScreenHeight);
	}
	private static void DrawMeter(Action<SpriteBatch, Player> orig, SpriteBatch batch, Player player)
	{
		bool locked = Locked;
		bool overrideLock = !locked && ((MobileTouchInput.UsingTouch && Available) || layoutEditing);
		// Suppress Calamity's independent Mouse.GetState drag while our captured
		// touch updates the same saved config. Desktop mouse behavior stays native.
		if (overrideLock) setMeterPosLock?.Invoke(true);
		try { orig(batch, player); }
		finally { if (overrideLock) setMeterPosLock?.Invoke(false); }
	}
	private static Rectangle Bounds(Meter meter)
	{
		if (meter.GetTexture?.Invoke() is not Texture2D texture) return default;
		Vector2 center = new(meter.GetPosX() * .01f * PlayerInput.RealScreenWidth, meter.GetPosY() * .01f * PlayerInput.RealScreenHeight);
		float scale = meter.GetScale?.Invoke() ?? 1f;
		Vector2 size = new Vector2(texture.Width, texture.Height / meter.Frames) * (Main.UIScale * scale);
		return Utils.CenteredRectangle(center, size);
	}
	internal static void ReadInput(IReadOnlyList<MobileTouchContact> contacts)
	{
		contactThisFrame = -1;
		if (!Available || Locked || Main.gameMenu || !Main.hasFocus || Main.ingameOptionsWindow || Main.inFancyUI || MobileChatSystem.IsOpen || Main.mapFullscreen) { Reset(); return; }
		if (finger >= 0) {
			foreach (var contact in contacts) if (contact.Id == finger) {
				contactThisFrame = finger;
				if (contact.State != TouchLocationState.Invalid && contact.Position != lastPosition) {
					Vector2 half = Bounds(captured).Size() / 2;
					Vector2 position = Vector2.Clamp(contact.Position - offset, half, new Vector2(PlayerInput.RealScreenWidth, PlayerInput.RealScreenHeight) - half);
					SetCenter(captured, position);
					lastPosition = contact.Position;
					moved = true;
				}
				if (contact.IsReleased) { Reset(); return; }
				Main.LocalPlayer.mouseInterface = true;
				return;
			}
			Reset();
		}
		foreach (var contact in contacts) {
			if (contact.Id < 0 || MobileJoystickInput.ButtonOwnsContact(contact.Id) || contact.State != TouchLocationState.Pressed || MobileInventorySystem.BlocksControl(contact.Position)) continue;
			foreach (Meter meter in meters) {
				if (!meter.Visible()) continue;
				Rectangle bounds = Bounds(meter);
				if (bounds.IsEmpty) continue;
				Rectangle hit = bounds;
				hit.Inflate(meter.TouchPadding, meter.TouchPadding);
				if (!hit.Contains(contact.Position.ToPoint())) continue;
				captured = meter; finger = contactThisFrame = contact.Id;
				lastPosition = contact.Position;
				offset = lastPosition - bounds.Center.ToVector2();
				Main.LocalPlayer.mouseInterface = true;
				return;
			}
		}
	}
	private static void Save()
	{
		if (!Available || save == null) return;
		try { save.Invoke(null, new[] { config }); }
		catch (Exception ex) { MobileControlsSession.Logger.Warn("Could not save Calamity client config", ex); }
	}
	private static void Reset() {
		bool savePosition = moved;
		captured = null; finger = -1; moved = false;
		if (savePosition) Save();
	}
	public override void OnWorldUnload() { Reset(); ResetWorldUis(); ResetCodebreakerScroll(); contactThisFrame = -1; consumedComputerClick = consumedEnchantClick = false; machineClick = null; difficultyHitPixels = Rectangle.Empty; }
	public override void Unload() {
		Reset(); UnloadWorldUis(); ResetCodebreakerScroll(); foreach (var hook in hooks) hook.Dispose(); hooks.Clear(); meters.Clear();
		DifficultyAvailable = drewDifficulty = false;
		isCalamityEnchanted = null;
		drawStealth = null;
		getStealthAlpha = null;
		setStealthAlpha = null;
		charger = factory = null; machineClick = null; cellTexture = weaponTexture = null;
		computerApi = null; enchantPanelHit = null; enchantSlotApi = null; powerCellType = visGauntletType = 0; consumedComputerClick = consumedEnchantClick = false;
		config = null; configType = null; save = null; contactThisFrame = -1; layoutEditing = false;
		calamityPlayerType = calamityGlobalItemType = null; calamityPlayerIndex = calamityGlobalItemIndex = -1;
		getMeterPosLock = getConfigStealthMeter = getConfigChargeMeter = getConfigFlightBar = null; setMeterPosLock = null;
		getRageEnabled = getAdrenalineEnabled = getWearingRogueArmor = getUsesCharge = getZoneSulphur = getZoneAbyssLayer1 = null;
		getRogueStealthMax = getSulphWaterOpacity = null;
	}
}
