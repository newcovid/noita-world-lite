using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.GameInput;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.UI.Gamepad;

namespace NoitaWorld.Content.UI;

/// <summary>
/// The wand interface on a gamepad (1.1), through Terraria's own gamepad navigation: a link page whose points are the
/// quick bar's wands, the spell storage's boxes and the cards' slots, placed on them every frame. The stick or d-pad
/// moves between them by position; right from the ammo column, or the page buttons (Terraria's hotbar − / +) after the
/// ammo page, enter it, and left from its leftmost boxes goes back to the ammo column. Terraria puts the cursor on the
/// current point and its gamepad "mouse left" (A) and "mouse right" are the clicks the interface already takes: take or
/// place a spell, take a wand in hand, send a spell to the inventory.
/// </summary>
public sealed class WandGamepad : ModSystem
{
	/// <summary>Page and point ids above Terraria's own (its points end at 15000, the research slot).</summary>
	public const int PageId = 21000;
	private const int QuickBase = 21000, StorageBase = 21100, SlotBase = 21200;
	private const int MaxQuick = 10, MaxStorage = 100, MaxCards = 10, SlotsPerCard = 80;
	private const int AmmoPage = GamepadPageID.Ammo, AmmoFirst = 54, AmmoLast = 57;

	private static UILinkPage _page;
	/// <summary>The points in use this frame and the box each one stands on (UI pixels).</summary>
	private static readonly Dictionary<int, UiRect> Active = new();
	/// <summary>Terraria's own links out of the ammo column, put back when the interface is not shown.</summary>
	private static readonly Dictionary<int, int> AmmoRight = new();
	private static readonly Dictionary<int, int> CachedAmmoTarget = new();
	private static readonly Dictionary<int, UiRect> LastActive = new();
	private static readonly Vector2[] LastAmmoPositions = new Vector2[AmmoLast - AmmoFirst + 1];
	private static readonly bool[] LastAmmoPresent = new bool[AmmoLast - AmmoFirst + 1];
	private static float _lastScale = float.NaN;
	private static int _ammoPageRight = -1;

	public static bool Registered => _page != null;
	public static IReadOnlyDictionary<int, UiRect> Points => Active;
	public static int QuickPoint(int i) => QuickBase + i;
	public static int StoragePoint(int j) => StorageBase + j;
	public static int SlotPoint(int card, int k) => SlotBase + card * SlotsPerCard + k;

	public override void Load()
	{
		if (Main.dedServ || !UILinkPointNavigator.Pages.TryGetValue(AmmoPage, out UILinkPage ammo))
			return;
		var page = new UILinkPage();
		void Add(int id) => page.LinkMap.Add(id, new UILinkPoint(id, enabled: true, -3, -4, -1, -2));
		for (int i = 0; i < MaxQuick; i++)
			Add(QuickPoint(i));
		for (int j = 0; j < MaxStorage; j++)
			Add(StoragePoint(j));
		for (int c = 0; c < MaxCards; c++)
			for (int k = 0; k < SlotsPerCard; k++)
				Add(SlotPoint(c, k));
		page.IsValidEvent += () => Main.playerInventory && Active.Count > 0;
		page.CanEnterEvent += () => Main.playerInventory && Active.Count > 0;
		page.EnterEvent += () => {
			// entered by the page buttons: start on the held wand's quick box, or the first point there is
			if (!Active.ContainsKey(page.CurrentPoint))
				page.CurrentPoint = Active.ContainsKey(QuickPoint(0)) ? QuickPoint(0) : First();
		};
		page.OnSpecialInteracts += () =>
			PlayerInput.BuildCommand(Language.GetTextValue(ModIdentity.LocalizationPrefix + "Gamepad.Take"), false, PlayerInput.ProfileGamepadUI.KeyStatus["MouseLeft"])
			+ PlayerInput.BuildCommand(Language.GetTextValue(ModIdentity.LocalizationPrefix + "Gamepad.ToInventory"), false, PlayerInput.ProfileGamepadUI.KeyStatus["MouseRight"]);
		page.PageOnLeft = AmmoPage;
		page.PageOnRight = ammo.PageOnRight;
		UILinkPointNavigator.RegisterPage(page, PageId);
		for (int id = AmmoFirst; id <= AmmoLast; id++)
			if (ammo.LinkMap.TryGetValue(id, out UILinkPoint p))
				AmmoRight[id] = p.Right;
		_ammoPageRight = ammo.PageOnRight;
		_page = page;
	}

	public override void Unload()
	{
		if (_page == null)
			return;
		Active.Clear();
		LinkAmmo();
		if (UILinkPointNavigator.CurrentPage == PageId || UILinkPointNavigator.OldPage == PageId)
			UILinkPointNavigator.CurrentPage = UILinkPointNavigator.OldPage = GamepadPageID.Inventory;
		UILinkPointNavigator.Pages.Remove(PageId);
		foreach (int id in _page.LinkMap.Keys)
			UILinkPointNavigator.Points.Remove(id);
		AmmoRight.Clear();
		CachedAmmoTarget.Clear();
		LastActive.Clear();
		Array.Clear(LastAmmoPositions);
		Array.Clear(LastAmmoPresent);
		_lastScale = float.NaN;
		_page = null;
	}

	private static int First()
	{
		foreach (int id in Active.Keys)
			return id;
		return -1;
	}

	/// <summary>Places the points on this frame's interface (null: not shown) and links them by position.</summary>
	public static void Sync(WandUiLayoutResult layout)
	{
		if (_page == null)
			return;
		Active.Clear();
		if (layout != null && Main.playerInventory) {
			for (int i = 0; i < layout.QuickBoxes.Count && i < MaxQuick; i++)
				Active[QuickPoint(i)] = layout.QuickBoxes[i];
			for (int j = 0; j < layout.StorageBoxes.Count && j < MaxStorage; j++)
				Active[StoragePoint(j)] = layout.StorageBoxes[j];
			for (int c = 0; c < layout.Panels.Count && c < MaxCards; c++)
				for (int k = 0; k < layout.Panels[c].Slots.Count && k < SlotsPerCard; k++)
					Active[SlotPoint(c, k)] = layout.Panels[c].Slots[k];
		}
		if (Active.Count > 0 && UILinkPointNavigator.CurrentPage == PageId && !Active.ContainsKey(_page.CurrentPoint))
			_page.CurrentPoint = Active.ContainsKey(QuickPoint(0)) ? QuickPoint(0) : First();
		if (LayoutUnchanged()) {
			ApplyAmmoLinks();
			return;
		}
		SaveLayoutCache();
		foreach (var (id, box) in Active) {
			UILinkPoint p = _page.LinkMap[id];
			UILinkPointNavigator.SetPosition(id, Center(box));
			p.Up = Nearest(box, 0, -1) ?? -1;
			p.Down = Nearest(box, 0, 1) ?? -2;
			p.Right = Nearest(box, 1, 0) ?? -4;
			p.Left = Nearest(box, -1, 0) ?? NearestAmmo(Center(box).Y) ?? -3;
		}
		LinkAmmo();
	}

	private static bool LayoutUnchanged()
	{
		if (_lastScale != Main.UIScale || Active.Count != LastActive.Count)
			return false;
		foreach (var (id, box) in Active) {
			if (!LastActive.TryGetValue(id, out UiRect previous) || previous != box)
				return false;
		}
		for (int id = AmmoFirst; id <= AmmoLast; id++) {
			int idx = id - AmmoFirst;
			bool present = UILinkPointNavigator.Points.TryGetValue(id, out UILinkPoint p);
			if (present != LastAmmoPresent[idx] || present && p.Position != LastAmmoPositions[idx])
				return false;
		}
		return true;
	}

	private static void SaveLayoutCache()
	{
		_lastScale = Main.UIScale;
		LastActive.Clear();
		foreach (var (id, box) in Active)
			LastActive[id] = box;
		for (int id = AmmoFirst; id <= AmmoLast; id++) {
			int idx = id - AmmoFirst;
			if (UILinkPointNavigator.Points.TryGetValue(id, out UILinkPoint p)) {
				LastAmmoPresent[idx] = true;
				LastAmmoPositions[idx] = p.Position;
			}
			else {
				LastAmmoPresent[idx] = false;
				LastAmmoPositions[idx] = Vector2.Zero;
			}
		}
	}

	private static Vector2 Center(UiRect r) => new(r.X + r.W / 2f, r.Y + r.H / 2f);

	/// <summary>
	/// The point to go to from <paramref name="from"/> in direction (dx, dy): of the points ahead of it, the one nearest
	/// counting the sideways distance twice, so a row or column is followed before a jump across.
	/// </summary>
	private static int? Nearest(UiRect from, int dx, int dy)
	{
		Vector2 c = Center(from);
		int? best = null;
		float score = float.MaxValue;
		foreach (var (id, box) in Active) {
			Vector2 d = Center(box) - c;
			float ahead = d.X * dx + d.Y * dy, side = Math.Abs(d.X * dy) + Math.Abs(d.Y * dx);
			if (ahead < 1 || side > 4 * ahead + WandUiLayout.Box)
				continue;
			float s = ahead + 2 * side;
			if (s < score) {
				score = s;
				best = id;
			}
		}
		return best;
	}

	private static int? NearestAmmo(float y)
	{
		int? best = null;
		float dist = float.MaxValue;
		for (int id = AmmoFirst; id <= AmmoLast; id++)
			if (UILinkPointNavigator.Points.TryGetValue(id, out UILinkPoint p) && Math.Abs(p.Position.Y / Main.UIScale - y) < dist) {
				dist = Math.Abs(p.Position.Y / Main.UIScale - y);
				best = id;
			}
		return best;
	}

	/// <summary>The ammo column's right links and the ammo page's next page: into the interface while it is shown, else Terraria's own.</summary>
	private static void LinkAmmo()
	{
		CachedAmmoTarget.Clear();
		if (!UILinkPointNavigator.Pages.TryGetValue(AmmoPage, out UILinkPage ammo))
			return;
		bool shown = Active.Count > 0;
		foreach (var (id, right) in AmmoRight) {
			if (!ammo.LinkMap.TryGetValue(id, out UILinkPoint p))
				continue;
			int target = (shown ? NearestFrom(p.Position / Main.UIScale) : null) ?? right;
			CachedAmmoTarget[id] = target;
			p.Right = target;
		}
		ammo.PageOnRight = shown ? PageId : _ammoPageRight;
	}

	private static void ApplyAmmoLinks()
	{
		if (!UILinkPointNavigator.Pages.TryGetValue(AmmoPage, out UILinkPage ammo))
			return;
		bool shown = Active.Count > 0;
		foreach (var (id, target) in CachedAmmoTarget) {
			if (ammo.LinkMap.TryGetValue(id, out UILinkPoint p))
				p.Right = target;
		}
		ammo.PageOnRight = shown ? PageId : _ammoPageRight;
	}

	/// <summary>The interface's point nearest to the right of a spot (the ammo slots sit left of it).</summary>
	private static int? NearestFrom(Vector2 at)
	{
		int? best = null;
		float score = float.MaxValue;
		foreach (var (id, box) in Active) {
			Vector2 d = Center(box) - at;
			float s = Math.Abs(d.X) + 2 * Math.Abs(d.Y);
			if (s < score) {
				score = s;
				best = id;
			}
		}
		return best;
	}
}
