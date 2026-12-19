using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;
using Terraria.UI;

namespace NoitaWorld.Content.UI;

/// <summary>
/// Discovers active third-party mod UI panels and modal states via cached soft reflection
/// so automatic wand layout avoids covering them without taking hard mod dependencies.
/// </summary>
internal static class ExternalUiObserver
{
	internal readonly record struct Observation(IReadOnlyList<UiRect> Obstacles, bool ModalOpen);

	private sealed record UiSource(string ModName, Func<UserInterface> Getter);

	private sealed record CalamityMeterSpec(
		PropertyInfo PosX,
		FieldInfo PosXField,
		PropertyInfo PosY,
		FieldInfo PosYField,
		float ScaleX,
		float ScaleY,
		PropertyInfo EnabledProp,
		FieldInfo EnabledField);

	private static readonly List<UiRect> ObstaclesBuffer = new();
	private static readonly List<UiSource> UiSources = new();
	private static readonly HashSet<UserInterface> SeenUis = new();
	private static readonly List<CalamityMeterSpec> CalamityMeters = new();

	private static int _cachedModCount = -1;
	private static Mod _calamityMod;
	private static ModConfig _calamityConfig;
	private static bool _calamityChecked;
	private static bool _calamityReflectionIncomplete;
	private static Mod _calamityOverhaulMod;
	private static bool _calamityOverhaulChecked;

	internal static void Unload()
	{
		ObstaclesBuffer.Clear();
		UiSources.Clear();
		SeenUis.Clear();
		CalamityMeters.Clear();
		_cachedModCount = -1;
		_calamityMod = null;
		_calamityConfig = null;
		_calamityChecked = false;
		_calamityReflectionIncomplete = false;
		_calamityOverhaulMod = null;
		_calamityOverhaulChecked = false;
	}

	internal static Observation Observe()
	{
		ObstaclesBuffer.Clear();
		if (Main.dedServ)
			return new Observation(ObstaclesBuffer, false);

		int screenW = Main.screenWidth;
		int screenH = Main.screenHeight;
		if (screenW <= 0 || screenH <= 0)
			return new Observation(ObstaclesBuffer, false);

		bool modalOpen = false;
		try {
			EnsureCache();
			SeenUis.Clear();
			for (int i = 0; i < UiSources.Count; i++) {
				UiSource src = UiSources[i];
				UserInterface ui;
				try {
					ui = src.Getter();
				}
				catch {
					continue;
				}
				if (ui == null || !SeenUis.Add(ui))
					continue;
				UIState state = ui.CurrentState;
				if (state == null || state.GetType().Assembly == typeof(WandEditor).Assembly)
					continue;

				int beforeCount = ObstaclesBuffer.Count;
				CollectElementBounds(state, screenW, screenH, ObstaclesBuffer, depth: 0);

				if (string.Equals(src.ModName, "CalamityOverhaul", StringComparison.Ordinal)) {
					if (IsLargeModalPanel(state, ObstaclesBuffer, beforeCount, screenW, screenH))
						modalOpen = true;
				}
			}

			CollectCalamityMeters(screenW, screenH, ObstaclesBuffer);
			if (!modalOpen)
				modalOpen = DetectCalamityOverhaulCustomModal(screenW, screenH);
		}
		catch {
			// Silent fallback: external UI reflection failures must never break local rendering.
		}

		return new Observation(ObstaclesBuffer, modalOpen);
	}

	private static void EnsureCache()
	{
		Mod[] mods = ModLoader.Mods;
		if (mods == null || _cachedModCount == mods.Length)
			return;

		UiSources.Clear();
		CalamityMeters.Clear();
		_calamityMod = null;
		_calamityConfig = null;
		_calamityChecked = false;
		_calamityReflectionIncomplete = false;
		_calamityOverhaulMod = null;
		_calamityOverhaulChecked = false;
		_cachedModCount = mods.Length;

		foreach (Mod mod in mods) {
			if (mod == null || mod.Name is "ModLoader" or "NoitaWorldLite")
				continue;
			if (string.Equals(mod.Name, "CalamityMod", StringComparison.Ordinal))
				_calamityMod = mod;
			else if (string.Equals(mod.Name, "CalamityOverhaul", StringComparison.Ordinal))
				_calamityOverhaulMod = mod;

			DiscoverModUiSources(mod);
		}
	}

	private static void DiscoverModUiSources(Mod mod)
	{
		try {
			ExtractMemberUiSources(mod.Name, mod.GetType(), mod);
			foreach (ModSystem system in mod.GetContent<ModSystem>()) {
				if (system != null)
					ExtractMemberUiSources(mod.Name, system.GetType(), system);
			}
			Assembly asm = mod.Code;
			if (asm == null)
				return;
			Type[] types;
			try {
				types = asm.GetTypes();
			}
			catch (ReflectionTypeLoadException ex) {
				types = ex.Types;
			}
			if (types == null)
				return;
			foreach (Type t in types) {
				if (t == null || t.IsGenericTypeDefinition)
					continue;
				if (typeof(Mod).IsAssignableFrom(t) || typeof(ModSystem).IsAssignableFrom(t))
					continue;
				ExtractMemberUiSources(mod.Name, t, instance: null);
			}
		}
		catch {
			// Ignore reflection failures for individual mods.
		}
	}

	private static void ExtractMemberUiSources(string modName, Type type, object instance)
	{
		const BindingFlags InstanceFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
		const BindingFlags StaticFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly;

		for (Type cur = type; cur != null && cur != typeof(object) && cur != typeof(ModSystem) && cur != typeof(Mod); cur = cur.BaseType) {
			BindingFlags flags = instance != null ? InstanceFlags | StaticFlags : StaticFlags;
			foreach (FieldInfo f in cur.GetFields(flags)) {
				if (!f.IsStatic && instance == null)
					continue;
				object target = f.IsStatic ? null : instance;
				if (typeof(UserInterface).IsAssignableFrom(f.FieldType)) {
					FieldInfo captured = f;
					UiSources.Add(new UiSource(modName, () => captured.GetValue(target) as UserInterface));
				}
				else if (typeof(IEnumerable).IsAssignableFrom(f.FieldType) && f.FieldType != typeof(string) &&
					IsUserInterfaceCollectionType(f.FieldType)) {
					FieldInfo captured = f;
					AddEnumerableSource(modName, () => captured.GetValue(target) as IEnumerable);
				}
			}
			foreach (PropertyInfo p in cur.GetProperties(flags)) {
				if (p.GetIndexParameters().Length != 0 || !p.CanRead)
					continue;
				MethodInfo getter = p.GetGetMethod(nonPublic: true);
				if (getter == null || (!getter.IsStatic && instance == null))
					continue;
				object target = getter.IsStatic ? null : instance;
				if (typeof(UserInterface).IsAssignableFrom(p.PropertyType)) {
					PropertyInfo captured = p;
					UiSources.Add(new UiSource(modName, () => captured.GetValue(target) as UserInterface));
				}
				else if (typeof(IEnumerable).IsAssignableFrom(p.PropertyType) && p.PropertyType != typeof(string) &&
					IsUserInterfaceCollectionType(p.PropertyType)) {
					PropertyInfo captured = p;
					AddEnumerableSource(modName, () => captured.GetValue(target) as IEnumerable);
				}
			}
		}
	}

	private static bool IsUserInterfaceCollectionType(Type t)
	{
		if (t.IsArray)
			return typeof(UserInterface).IsAssignableFrom(t.GetElementType());
		if (!t.IsGenericType)
			return false;
		foreach (Type arg in t.GetGenericArguments()) {
			if (typeof(UserInterface).IsAssignableFrom(arg))
				return true;
		}
		return false;
	}

	private static void AddEnumerableSource(string modName, Func<IEnumerable> getCollection)
	{
		// Probe once to avoid registering unused collections; dynamically iterate up to a bounded count.
		UiSources.Add(new UiSource(modName, () => null));
		UiSources.RemoveAt(UiSources.Count - 1);
		for (int idx = 0; idx < 4; idx++) {
			int capturedIdx = idx;
			UiSources.Add(new UiSource(modName, () => {
				IEnumerable col = getCollection();
				if (col == null)
					return null;
				int i = 0;
				foreach (object item in col) {
					if (item is UserInterface ui) {
						if (i == capturedIdx)
							return ui;
						i++;
					}
					else if (item is DictionaryEntry entry && entry.Value is UserInterface dui) {
						if (i == capturedIdx)
							return dui;
						i++;
					}
				}
				return null;
			}));
		}
	}

	private static void CollectElementBounds(UIElement element, int screenW, int screenH, List<UiRect> dest, int depth)
	{
		if (element == null || depth > 8)
			return;
		CalculatedStyle dims = element.GetDimensions();
		bool isFullscreenWrapper = dims.Width >= 0.90f * screenW && dims.Height >= 0.90f * screenH;
		if (element is UIState || isFullscreenWrapper) {
			foreach (UIElement child in element.Children)
				CollectElementBounds(child, screenW, screenH, dest, depth + 1);
			return;
		}
		Rectangle rect = dims.ToRectangle();
		if (rect.Width < 16 || rect.Height < 16)
			return;
		if (rect.Right <= 0 || rect.Bottom <= 0 || rect.X >= screenW || rect.Y >= screenH)
			return;
		dest.Add(new UiRect(rect.X, rect.Y, rect.Width, rect.Height));
	}

	private static bool IsLargeModalPanel(UIState state, List<UiRect> obstacles, int startIndex, int screenW, int screenH)
	{
		for (int i = startIndex; i < obstacles.Count; i++) {
			UiRect r = obstacles[i];
			if (r.W >= 0.35f * screenW && r.H >= 0.35f * screenH)
				return true;
		}
		CalculatedStyle dims = state.GetDimensions();
		if (dims.Width >= 0.35f * screenW && dims.Height >= 0.35f * screenH &&
			!(dims.Width >= 0.90f * screenW && dims.Height >= 0.90f * screenH))
			return true;
		return false;
	}

	private static void CollectCalamityMeters(int screenW, int screenH, List<UiRect> dest)
	{
		if (_calamityMod == null)
			return;
		if (!_calamityChecked) {
			_calamityChecked = true;
			InitializeCalamityCache();
		}
		if (_calamityConfig == null || _calamityReflectionIncomplete) {
			dest.Add(new UiRect(Math.Max(0, screenW / 2 - 180), 0, Math.Min(360, screenW), WandUiLayout.TopBand));
			return;
		}

		for (int i = 0; i < CalamityMeters.Count; i++) {
			CalamityMeterSpec spec = CalamityMeters[i];
			if (spec.EnabledProp != null && spec.EnabledProp.GetValue(_calamityConfig) is bool enProp && !enProp)
				continue;
			if (spec.EnabledField != null && spec.EnabledField.GetValue(_calamityConfig) is bool enField && !enField)
				continue;

			float? rawX = ReadFloat(spec.PosX, spec.PosXField, _calamityConfig);
			float? rawY = ReadFloat(spec.PosY, spec.PosYField, _calamityConfig);
			if (rawX is not { } rx || rawY is not { } ry || !float.IsFinite(rx) || !float.IsFinite(ry))
				continue;

			float normX = Math.Clamp(rx / spec.ScaleX, 0f, 1f);
			float normY = Math.Clamp(ry / spec.ScaleY, 0f, 1f);
			const int meterW = 140;
			const int meterH = 40;
			int px = Math.Clamp((int)MathF.Round(normX * screenW) - meterW / 2, 0, Math.Max(0, screenW - meterW));
			int py = Math.Clamp((int)MathF.Round(normY * screenH) - meterH / 2, 0, Math.Max(0, screenH - meterH));
			dest.Add(new UiRect(px, py, meterW, meterH));
		}
	}

	private static void InitializeCalamityCache()
	{
		try {
			Type cfgType = _calamityMod.Code?.GetType("CalamityMod.CalamityClientConfig");
			if (cfgType == null) {
				_calamityReflectionIncomplete = true;
				return;
			}
			MethodInfo getInstance = typeof(ModContent).GetMethod("GetInstance", BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes);
			_calamityConfig = getInstance?.MakeGenericMethod(cfgType).Invoke(null, null) as ModConfig;
			if (_calamityConfig == null) {
				_calamityReflectionIncomplete = true;
				return;
			}
			Type t = _calamityConfig.GetType();
			string[][] meterNames = [
				["RageMeterPosX", "RageMeterPosY", "RageMeter"],
				["AdrenalineMeterPosX", "AdrenalineMeterPosY", "AdrenalineMeter"],
				["FlightBarPosX", "FlightBarPosY", "FlightBar"],
				["StealthBarPosX", "StealthBarPosY", "StealthBar"],
			];
			int resolved = 0;
			foreach (string[] names in meterNames) {
				if (TryBindMeter(t, names[0], names[1], names[2]) is { } spec) {
					CalamityMeters.Add(spec);
					resolved++;
				}
			}
			if (resolved < 2)
				_calamityReflectionIncomplete = true;
		}
		catch {
			_calamityReflectionIncomplete = true;
		}
	}

	private static CalamityMeterSpec TryBindMeter(Type cfgType, string xName, string yName, string enabledName)
	{
		const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
		PropertyInfo px = cfgType.GetProperty(xName, Flags);
		FieldInfo fx = px == null ? cfgType.GetField(xName, Flags) : null;
		PropertyInfo py = cfgType.GetProperty(yName, Flags);
		FieldInfo fy = py == null ? cfgType.GetField(yName, Flags) : null;
		if ((px == null && fx == null) || (py == null && fy == null))
			return null;

		float scaleX = DetectRangeScale((MemberInfo)px ?? fx);
		float scaleY = DetectRangeScale((MemberInfo)py ?? fy);
		PropertyInfo enProp = cfgType.GetProperty(enabledName, Flags);
		FieldInfo enField = enProp == null ? cfgType.GetField(enabledName, Flags) : null;
		if (enProp != null && enProp.PropertyType != typeof(bool))
			enProp = null;
		if (enField != null && enField.FieldType != typeof(bool))
			enField = null;

		return new CalamityMeterSpec(px, fx, py, fy, scaleX, scaleY, enProp, enField);
	}

	private static float DetectRangeScale(MemberInfo member)
	{
		if (member?.GetCustomAttribute<RangeAttribute>() is { } range) {
			try {
				float max = Convert.ToSingle(range.Max);
				if (max > 2f)
					return max;
			}
			catch {
				// Ignore conversion failures.
			}
		}
		return 100f;
	}

	private static float? ReadFloat(PropertyInfo prop, FieldInfo field, object target)
	{
		object raw = prop != null ? prop.GetValue(target) : field?.GetValue(target);
		return raw switch {
			float f => f,
			double d => (float)d,
			int i => i,
			_ => null,
		};
	}

	private static bool DetectCalamityOverhaulCustomModal(int screenW, int screenH)
	{
		if (_calamityOverhaulMod == null)
			return false;
		if (!_calamityOverhaulChecked)
			_calamityOverhaulChecked = true;
		try {
			foreach (ModSystem system in _calamityOverhaulMod.GetContent<ModSystem>()) {
				if (system == null)
					continue;
				string name = system.GetType().Name;
				if (!name.Contains("UI", StringComparison.OrdinalIgnoreCase) &&
					!name.Contains("Menu", StringComparison.OrdinalIgnoreCase))
					continue;
				const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
				foreach (PropertyInfo p in system.GetType().GetProperties(Flags)) {
					if (p.PropertyType == typeof(bool) && p.CanRead && p.GetIndexParameters().Length == 0 &&
						p.Name is "Active" or "IsOpen" or "Visible" or "Show" or "Enabled") {
						object target = p.GetGetMethod(true)?.IsStatic == true ? null : system;
						if (p.GetValue(target) is true &&
							(name.Contains("Overhaul", StringComparison.OrdinalIgnoreCase) ||
							name.Contains("Recipe", StringComparison.OrdinalIgnoreCase) ||
							name.Contains("Supertable", StringComparison.OrdinalIgnoreCase) ||
							name.Contains("Dialogue", StringComparison.OrdinalIgnoreCase) ||
							name.Contains("Modify", StringComparison.OrdinalIgnoreCase)))
							return true;
					}
				}
			}
		}
		catch {
			// Silent fallback.
		}
		return false;
	}
}
