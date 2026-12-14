using MobileLauncher.Patches;
using System;
using System.ComponentModel;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;
using Terraria.UI;

namespace MobileJoystick;

public sealed partial class MobileExternalUiSystem
{
	private static void RegisterBossLogButton()
	{
		if (!BuiltinPatchSettings.Flag("touch-bosschecklist", "layout")) return;
		if (!ModLoader.TryGetMod("BossChecklist", out Mod mod)) return;
		Assembly code = mod.Code;
		var systemType = code.GetType("BossChecklist.Systems.BossLogSystem");
		object system = systemType?.GetProperty("Instance", Flags)?.GetValue(null);
		if (system == null || systemType.GetField("BossLog", Flags)?.GetValue(system) is not UIState root
			|| root.GetType().GetField("OpenBossLogButton", Flags)?.GetValue(root) is not UIElement button) return;

		var modType = code.GetType("BossChecklist.BossChecklist");
		FieldInfo configField = modType?.GetField("BossLogConfig", Flags);
		PropertyInfo position = configField?.FieldType.GetProperty("BossLogPos", Flags);
		MethodInfo save = (configField == null ? null : modType.GetMethod("SaveConfig", Flags, null, [configField.FieldType], null))
			?? typeof(Terraria.ModLoader.Config.ConfigManager).GetMethod("Save", Flags, null, [typeof(Terraria.ModLoader.Config.ModConfig)], null);
		if (position?.CanWrite != true || position.GetMethod == null || position.PropertyType != typeof(Vector2) || save == null) return;

		FieldInfo dragging = button.GetType().GetField("dragging", Flags);
		Func<object> getConfig = EmitStaticFieldGetter(configField);
		Func<object, Vector2> getPosition = EmitPropertyGetter<Vector2>(position);
		Action<object, Vector2> setPosition = EmitPropertySetter<Vector2>(position);
		Action<object, bool> setDragging = dragging?.FieldType == typeof(bool) ? EmitBoolFieldSetter(dragging) : null;
		object Config() => getConfig();

		void SetOffset(Vector2 offset)
		{
			if (Config() is not object config) return;
			setPosition(config, offset);
			button.Left.Set(offset.X, 1f);
			button.Top.Set(offset.Y, 1f);
			button.Recalculate();
		}

		Rectangle Bounds()
		{
			if (button.Parent != null) return PanelBounds(button);
			object config = Config();
			if (config == null) return Rectangle.Empty;
			Vector2 offset = getPosition(config);
			CalculatedStyle parent = root.GetInnerDimensions();
			return ScreenBounds(parent.X + parent.Width + offset.X, parent.Y + parent.Height + offset.Y,
				button.Width.Pixels, button.Height.Pixels, Main.UIScale);
		}

		void Move(Vector2 center)
		{
			CalculatedStyle parent = root.GetInnerDimensions();
			Vector2 halfSize = new Vector2(button.Width.Pixels, button.Height.Pixels) * .5f;
			SetOffset(center / Main.UIScale - halfSize - new Vector2(parent.X + parent.Width, parent.Y + parent.Height));
		}

		Action reset = position.GetCustomAttribute<DefaultValueAttribute>()?.Value is Vector2 defaults
			? () => SetOffset(defaults) : null;
		if (ExternalUiLayoutRegistry.Register("BossChecklist.LogButton", "BossChecklistLogButton",
			() => (MobileMenuSystem.EditingInterfaceLayout ? MobileMenuSystem.DrawingEditorInventory && DrewRoot(root) : Main.playerInventory) && button.Parent == root, Bounds, Move, null, null,
			() => {
				if (Config() is not object config) return;
				try { save.Invoke(null, [config]); }
				catch (Exception ex) { MobileControlsSession.Logger.Warn("Could not save BossChecklist config", ex); }
			},
			_ => setDragging?.Invoke(button, false), reset))
			ExternalUiLayoutRegistry.Find("BossChecklist.LogButton").BindScalableNativeElement(() => button);
	}

	private static Func<object> EmitStaticFieldGetter(FieldInfo field)
	{
		var dm = new DynamicMethod("BossChecklist_Get_" + field.Name, typeof(object), Type.EmptyTypes, field.DeclaringType, true);
		ILGenerator il = dm.GetILGenerator();
		il.Emit(OpCodes.Ldsfld, field);
		il.Emit(OpCodes.Ret);
		return (Func<object>)dm.CreateDelegate(typeof(Func<object>));
	}

	private static Func<object, T> EmitPropertyGetter<T>(PropertyInfo prop)
	{
		var dm = new DynamicMethod("BossChecklist_Get_" + prop.Name, typeof(T), new[] { typeof(object) }, prop.DeclaringType, true);
		ILGenerator il = dm.GetILGenerator();
		il.Emit(OpCodes.Ldarg_0);
		il.Emit(OpCodes.Castclass, prop.DeclaringType);
		il.Emit(OpCodes.Callvirt, prop.GetMethod);
		il.Emit(OpCodes.Ret);
		return (Func<object, T>)dm.CreateDelegate(typeof(Func<object, T>));
	}

	private static Action<object, T> EmitPropertySetter<T>(PropertyInfo prop)
	{
		var dm = new DynamicMethod("BossChecklist_Set_" + prop.Name, typeof(void), new[] { typeof(object), typeof(T) }, prop.DeclaringType, true);
		ILGenerator il = dm.GetILGenerator();
		il.Emit(OpCodes.Ldarg_0);
		il.Emit(OpCodes.Castclass, prop.DeclaringType);
		il.Emit(OpCodes.Ldarg_1);
		il.Emit(OpCodes.Callvirt, prop.SetMethod);
		il.Emit(OpCodes.Ret);
		return (Action<object, T>)dm.CreateDelegate(typeof(Action<object, T>));
	}

	private static Action<object, bool> EmitBoolFieldSetter(FieldInfo field)
	{
		var dm = new DynamicMethod("BossChecklist_Set_" + field.Name, typeof(void), new[] { typeof(object), typeof(bool) }, field.DeclaringType, true);
		ILGenerator il = dm.GetILGenerator();
		il.Emit(OpCodes.Ldarg_0);
		il.Emit(OpCodes.Castclass, field.DeclaringType);
		il.Emit(OpCodes.Ldarg_1);
		il.Emit(OpCodes.Stfld, field);
		il.Emit(OpCodes.Ret);
		return (Action<object, bool>)dm.CreateDelegate(typeof(Action<object, bool>));
	}
}
