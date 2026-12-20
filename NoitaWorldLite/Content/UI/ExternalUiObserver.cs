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
/// Discovers active third-party mod UI panels and modal states via explicit, visibility-verified
/// soft reflection so automatic wand layout avoids covering open panels without false positives
/// from permanently mounted inactive <see cref="UIState"/> trees.
/// </summary>
internal static class ExternalUiObserver
{
	internal readonly record struct Observation(IReadOnlyList<UiRect> Obstacles, bool ModalOpen);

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
	private static readonly List<CalamityMeterSpec> CalamityMeters = new();

	private static int _cachedModCount = -1;
	private static Mod _calamityMod;
	private static ModConfig _calamityConfig;
	private static bool _calamityChecked;
	private static bool _calamityReflectionIncomplete;

	private static Mod _calamityOverhaulMod;

	private static Mod _magicStorageMod;
	private static FieldInfo _magicStorageUiField;
	private static bool _magicStorageChecked;

	private static Mod _recipeBrowserMod;
	private static FieldInfo _recipeBrowserUiInstanceField;
	private static PropertyInfo _recipeBrowserShowProp;
	private static FieldInfo _recipeBrowserShowField;
	private static FieldInfo _recipeBrowserMainPanelField;
	private static PropertyInfo _recipeBrowserShowFavProp;
	private static FieldInfo _recipeBrowserShowFavField;
	private static FieldInfo _recipeBrowserFavPanelField;
	private static bool _recipeBrowserChecked;

	private static Mod _bossChecklistMod;
	private static Func<object> _bossLogUiGetter;
	private static PropertyInfo _bossLogVisibleProp;
	private static FieldInfo _bossLogVisibleField;
	private static bool _bossChecklistChecked;

	internal static void Unload()
	{
		ObstaclesBuffer.Clear();
		CalamityMeters.Clear();
		_cachedModCount = -1;
		_calamityMod = null;
		_calamityConfig = null;
		_calamityChecked = false;
		_calamityReflectionIncomplete = false;
		_calamityOverhaulMod = null;

		_magicStorageMod = null;
		_magicStorageUiField = null;
		_magicStorageChecked = false;

		_recipeBrowserMod = null;
		_recipeBrowserUiInstanceField = null;
		_recipeBrowserShowProp = null;
		_recipeBrowserShowField = null;
		_recipeBrowserMainPanelField = null;
		_recipeBrowserShowFavProp = null;
		_recipeBrowserShowFavField = null;
		_recipeBrowserFavPanelField = null;
		_recipeBrowserChecked = false;

		_bossChecklistMod = null;
		_bossLogUiGetter = null;
		_bossLogVisibleProp = null;
		_bossLogVisibleField = null;
		_bossChecklistChecked = false;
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
			CollectMagicStorageObstacles(screenW, screenH, ObstaclesBuffer);
			CollectRecipeBrowserObstacles(screenW, screenH, ObstaclesBuffer);
			CollectCalamityMeters(screenW, screenH, ObstaclesBuffer);
			modalOpen = DetectBossChecklistModal() || DetectCalamityOverhaulCustomModal(screenW, screenH);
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

		Unload();
		_cachedModCount = mods.Length;

		foreach (Mod mod in mods) {
			if (mod == null)
				continue;
			switch (mod.Name) {
				case "CalamityMod":
					_calamityMod = mod;
					break;
				case "CalamityOverhaul":
					_calamityOverhaulMod = mod;
					break;
				case "MagicStorage":
					_magicStorageMod = mod;
					break;
				case "RecipeBrowser":
					_recipeBrowserMod = mod;
					break;
				case "BossChecklist":
					_bossChecklistMod = mod;
					break;
			}
		}
	}

	private static void CollectMagicStorageObstacles(int screenW, int screenH, List<UiRect> dest)
	{
		if (_magicStorageMod == null || !Main.playerInventory)
			return;
		if (!_magicStorageChecked) {
			_magicStorageChecked = true;
			Type magicUi = _magicStorageMod.Code?.GetType("MagicStorage.Common.Systems.MagicUI");
			_magicStorageUiField = magicUi?.GetField("uiInterface", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
		}
		if (_magicStorageUiField?.GetValue(null) is UserInterface { CurrentState: { } activeState })
			CollectElementBounds(activeState, screenW, screenH, dest, depth: 0);
	}

	private static void CollectRecipeBrowserObstacles(int screenW, int screenH, List<UiRect> dest)
	{
		if (_recipeBrowserMod == null)
			return;
		if (!_recipeBrowserChecked) {
			_recipeBrowserChecked = true;
			const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
			Type rbUi = _recipeBrowserMod.Code?.GetType("RecipeBrowser.RecipeBrowserUI");
			if (rbUi != null) {
				_recipeBrowserUiInstanceField = rbUi.GetField("instance", Flags);
				_recipeBrowserShowProp = rbUi.GetProperty("ShowRecipeBrowser", Flags);
				_recipeBrowserShowField = rbUi.GetField("showRecipeBrowser", Flags);
				_recipeBrowserMainPanelField = rbUi.GetField("mainPanel", Flags);
				_recipeBrowserShowFavProp = rbUi.GetProperty("ShowFavoritePanel", Flags);
				_recipeBrowserShowFavField = rbUi.GetField("showFavoritePanel", Flags);
				_recipeBrowserFavPanelField = rbUi.GetField("favoritePanel", Flags);
			}
		}
		object instance = _recipeBrowserUiInstanceField?.GetValue(null);
		if (instance == null)
			return;

		if (ReadBool(_recipeBrowserShowProp, _recipeBrowserShowField, instance) &&
			_recipeBrowserMainPanelField?.GetValue(instance) is UIElement mainPanel)
			AddElementRect(mainPanel, screenW, screenH, dest);

		if (Main.playerInventory &&
			ReadBool(_recipeBrowserShowFavProp, _recipeBrowserShowFavField, instance) &&
			_recipeBrowserFavPanelField?.GetValue(instance) is UIElement favPanel)
			AddElementRect(favPanel, screenW, screenH, dest);
	}

	private static bool DetectBossChecklistModal()
	{
		if (_bossChecklistMod == null)
			return false;
		if (!_bossChecklistChecked) {
			_bossChecklistChecked = true;
			const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
			Type logType = _bossChecklistMod.Code?.GetType("BossChecklist.BossLogUI");
			if (logType != null) {
				_bossLogVisibleProp = logType.GetProperty("BossLogVisible", Flags);
				_bossLogVisibleField = logType.GetField("bossLogVisible", Flags);
				foreach (ModSystem sys in _bossChecklistMod.GetContent<ModSystem>()) {
					if (sys == null)
						continue;
					foreach (FieldInfo f in sys.GetType().GetFields(Flags)) {
						if (logType.IsAssignableFrom(f.FieldType)) {
							FieldInfo capturedField = f;
							object target = f.IsStatic ? null : sys;
							_bossLogUiGetter = () => capturedField.GetValue(target);
							break;
						}
					}
					if (_bossLogUiGetter != null)
						break;
				}
			}
		}
		object logUi = _bossLogUiGetter?.Invoke();
		return logUi != null && ReadBool(_bossLogVisibleProp, _bossLogVisibleField, logUi);
	}

	private static bool ReadBool(PropertyInfo prop, FieldInfo field, object target)
	{
		if (prop != null && prop.PropertyType == typeof(bool) && prop.GetValue(target) is bool pb)
			return pb;
		if (field != null && field.FieldType == typeof(bool) && field.GetValue(target) is bool fb)
			return fb;
		return false;
	}

	private static void AddElementRect(UIElement element, int screenW, int screenH, List<UiRect> dest)
	{
		Rectangle rect = element.GetDimensions().ToRectangle();
		if (rect.Width < 16 || rect.Height < 16)
			return;
		if (rect.Right <= 0 || rect.Bottom <= 0 || rect.X >= screenW || rect.Y >= screenH)
			return;
		if (rect.Width >= 0.90f * screenW && rect.Height >= 0.90f * screenH)
			return;
		dest.Add(new UiRect(rect.X, rect.Y, rect.Width, rect.Height));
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
		AddElementRect(element, screenW, screenH, dest);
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
