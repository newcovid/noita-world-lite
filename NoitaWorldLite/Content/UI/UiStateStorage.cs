using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using NoitaWorld.Core.Wand;
using Terraria;

namespace NoitaWorld.Content.UI;

/// <summary>
/// Persists client-local UI panel positions and collapse/visibility states to
/// <c>NoitaWorldLite_UiState.json</c> under <see cref="Main.SavePath"/> using atomic temp-file replacement.
/// </summary>
public static class UiStateStorage
{
	public const string FileName = "NoitaWorldLite_UiState.json";

	private static readonly JsonSerializerOptions JsonOptions = new() {
		WriteIndented = true,
		PropertyNameCaseInsensitive = true,
		Converters = { new JsonStringEnumConverter() },
	};

	public sealed class WandOpenState
	{
		public bool HasAnchor { get; set; }
		public float AnchorX { get; set; }
		public float AnchorY { get; set; }
		public WandPanelMode PanelMode { get; set; } = WandPanelMode.All;
	}

	public sealed class WandClosedState
	{
		public bool HasAnchor { get; set; }
		public float AnchorX { get; set; }
		public float AnchorY { get; set; }
		public bool Collapsed { get; set; }
	}

	public sealed class WindowUiState
	{
		public bool HasAnchor { get; set; }
		public float AnchorX { get; set; }
		public float AnchorY { get; set; }
		public bool Collapsed { get; set; }
	}

	public sealed class UiStateDocument
	{
		public WandOpenState WandOpen { get; set; } = new();
		public WandClosedState WandClosed { get; set; } = new();
		public Dictionary<string, WindowUiState> Windows { get; set; } = new(StringComparer.Ordinal);
	}

	private static UiStateDocument _cached;
	private static string _loadedPath;

	public static string FilePath
	{
		get {
			string savePath = Main.SavePath;
			return string.IsNullOrWhiteSpace(savePath) ? null : Path.Combine(savePath, FileName);
		}
	}

	public static UiStateDocument Current => EnsureLoaded();

	public static WandOpenState WandOpen => EnsureLoaded().WandOpen;
	public static WandClosedState WandClosed => EnsureLoaded().WandClosed;

	public static WindowUiState GetWindow(string windowId)
	{
		if (string.IsNullOrWhiteSpace(windowId))
			return new WindowUiState();
		var doc = EnsureLoaded();
		if (!doc.Windows.TryGetValue(windowId, out WindowUiState state) || state == null) {
			state = new WindowUiState();
			doc.Windows[windowId] = state;
		}
		return state;
	}

	public static void UpdateWandOpenAnchorTransient(float anchorX, float anchorY)
	{
		var open = WandOpen;
		open.HasAnchor = true;
		open.AnchorX = ClampUnit(anchorX);
		open.AnchorY = ClampUnit(anchorY);
	}

	public static void SetWandOpenAnchor(float anchorX, float anchorY)
	{
		UpdateWandOpenAnchorTransient(anchorX, anchorY);
		Save();
	}

	public static void ResetWandOpenAnchor()
	{
		var open = WandOpen;
		open.HasAnchor = false;
		open.AnchorX = 0f;
		open.AnchorY = 0f;
		Save();
	}

	public static void SetWandOpenMode(WandPanelMode mode)
	{
		WandOpen.PanelMode = Enum.IsDefined(mode) ? mode : WandPanelMode.All;
		Save();
	}

	public static void UpdateWandClosedAnchorTransient(float anchorX, float anchorY)
	{
		var closed = WandClosed;
		closed.HasAnchor = true;
		closed.AnchorX = ClampUnit(anchorX);
		closed.AnchorY = ClampUnit(anchorY);
	}

	public static void SetWandClosedAnchor(float anchorX, float anchorY)
	{
		UpdateWandClosedAnchorTransient(anchorX, anchorY);
		Save();
	}

	public static void ResetWandClosedAnchor()
	{
		var closed = WandClosed;
		closed.HasAnchor = false;
		closed.AnchorX = 0f;
		closed.AnchorY = 0f;
		Save();
	}

	public static void SetWandClosedCollapsed(bool collapsed)
	{
		WandClosed.Collapsed = collapsed;
		Save();
	}

	public static void UpdateWindowAnchorTransient(string windowId, float anchorX, float anchorY)
	{
		if (string.IsNullOrWhiteSpace(windowId))
			return;
		var win = GetWindow(windowId);
		win.HasAnchor = true;
		win.AnchorX = ClampUnit(anchorX);
		win.AnchorY = ClampUnit(anchorY);
	}

	public static void SetWindowAnchor(string windowId, float anchorX, float anchorY)
	{
		if (string.IsNullOrWhiteSpace(windowId))
			return;
		UpdateWindowAnchorTransient(windowId, anchorX, anchorY);
		Save();
	}

	public static void ResetWindowAnchor(string windowId)
	{
		if (string.IsNullOrWhiteSpace(windowId))
			return;
		var win = GetWindow(windowId);
		win.HasAnchor = false;
		win.AnchorX = 0f;
		win.AnchorY = 0f;
		Save();
	}

	public static void SetWindowCollapsed(string windowId, bool collapsed)
	{
		if (string.IsNullOrWhiteSpace(windowId))
			return;
		GetWindow(windowId).Collapsed = collapsed;
		Save();
	}

	public static UiStateDocument Reload()
	{
		_cached = null;
		_loadedPath = null;
		return EnsureLoaded();
	}

	public static void Save()
	{
		if (Main.dedServ)
			return;
		string path = FilePath;
		if (string.IsNullOrWhiteSpace(path))
			return;
		UiStateDocument doc = EnsureLoaded();
		Sanitize(doc);
		try {
			string dir = Path.GetDirectoryName(path);
			if (!string.IsNullOrEmpty(dir))
				Directory.CreateDirectory(dir);
			string tmpPath = path + ".tmp";
			string json = JsonSerializer.Serialize(doc, JsonOptions);
			File.WriteAllText(tmpPath, json);
			File.Move(tmpPath, path, overwrite: true);
		}
		catch {
			// Silent resilience: UI persistence errors must never disrupt gameplay.
		}
	}

	internal static void Unload()
	{
		_cached = null;
		_loadedPath = null;
	}

	private static UiStateDocument EnsureLoaded()
	{
		string path = Main.dedServ ? null : FilePath;
		if (_cached != null && string.Equals(_loadedPath, path, StringComparison.OrdinalIgnoreCase))
			return _cached;
		_loadedPath = path;
		_cached = LoadFromDisk(path);
		return _cached;
	}

	private static UiStateDocument LoadFromDisk(string path)
	{
		if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
			return new UiStateDocument();
		try {
			string json = File.ReadAllText(path);
			if (string.IsNullOrWhiteSpace(json))
				return new UiStateDocument();
			UiStateDocument doc = JsonSerializer.Deserialize<UiStateDocument>(json, JsonOptions);
			return Sanitize(doc ?? new UiStateDocument());
		}
		catch {
			return new UiStateDocument();
		}
	}

	private static UiStateDocument Sanitize(UiStateDocument doc)
	{
		doc.WandOpen ??= new WandOpenState();
		doc.WandOpen.AnchorX = ClampUnit(doc.WandOpen.AnchorX);
		doc.WandOpen.AnchorY = ClampUnit(doc.WandOpen.AnchorY);
		if (!Enum.IsDefined(doc.WandOpen.PanelMode))
			doc.WandOpen.PanelMode = WandPanelMode.All;

		doc.WandClosed ??= new WandClosedState();
		doc.WandClosed.AnchorX = ClampUnit(doc.WandClosed.AnchorX);
		doc.WandClosed.AnchorY = ClampUnit(doc.WandClosed.AnchorY);

		var cleanWindows = new Dictionary<string, WindowUiState>(StringComparer.Ordinal);
		if (doc.Windows != null) {
			foreach (var (key, val) in doc.Windows) {
				if (string.IsNullOrWhiteSpace(key) || val == null)
					continue;
				val.AnchorX = ClampUnit(val.AnchorX);
				val.AnchorY = ClampUnit(val.AnchorY);
				cleanWindows[key] = val;
			}
		}
		doc.Windows = cleanWindows;
		return doc;
	}

	private static float ClampUnit(float value) => float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 0f;
}
