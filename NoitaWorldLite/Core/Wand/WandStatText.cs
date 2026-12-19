using System;
using System.Collections.Generic;
using System.Globalization;

namespace NoitaWorld.Core.Wand;

/// <summary>
/// A wand's and a spell's numbers as Noita's inventory writes them: times in seconds with two decimals through
/// <c>$inventory_seconds</c> ("$0 s"), spread with one decimal through <c>$inventory_degrees</c> ("$0 DEG"), mana as whole
/// numbers, shuffle as <c>$menu_yes</c>/<c>$menu_no</c>. <paramref name="t"/> translates a "$key" in the current language.
/// </summary>
public static class WandStatText
{
	/// <summary>One line of a stat card or tooltip: Noita's icon (data/ui_gfx/inventory/...), label and value.</summary>
	public readonly record struct Row(string Icon, string Label, string Value);

	public const string IconDir = "data/ui_gfx/inventory/";

	private static string Num(float v, string format) => (v == 0 ? 0f : v).ToString(format, CultureInfo.InvariantCulture);

	public static string Seconds(float frames, Func<string, string> t, bool signed = false) =>
		t("$inventory_seconds").Replace("$0", Num(MathF.Round(frames / WorldScale.TicksPerSecondF, 2), signed ? "+0.00;-0.00;0.00" : "0.00"));

	public static string Degrees(float degrees, Func<string, string> t, bool signed = false) =>
		t("$inventory_degrees").Replace("$0", Num(MathF.Round(degrees, 1), signed ? "+0.0;-0.0;0.0" : "0.0"));

	public static string Whole(float v) => Num(MathF.Round(v), "0");

	public static string YesNo(bool v, Func<string, string> t) => t(v ? "$menu_yes" : "$menu_no");

	/// <summary>Formats total mana capacity: wand max alone, or combined total with the caster's backup mana bonus.</summary>
	public static string ManaMaxText(float wandManaMax, int backupManaMax = 0)
	{
		int bonus = Math.Max(0, backupManaMax);
		if (bonus == 0) return Whole(wandManaMax);
		float total = Math.Max(0f, float.IsFinite(wandManaMax) ? wandManaMax : 0f) + bonus;
		return $"{Whole(total)} (+{Whole(bonus)})";
	}

	/// <summary>The eight wand stats in the order of Noita's wand tooltip.</summary>
	public static List<Row> Rows(WandStats s, Func<string, string> t, int backupManaMax = 0) => new() {
		new(IconDir + "icon_gun_shuffle.png", t("$inventory_shuffle"), YesNo(s.Shuffle, t)),
		new(IconDir + "icon_gun_actions_per_round.png", t("$inventory_actionspercast"), s.ActionsPerRound.ToString(CultureInfo.InvariantCulture)),
		new(IconDir + "icon_fire_rate_wait.png", t("$inventory_castdelay"), Seconds(s.FireRateWait, t)),
		new(IconDir + "icon_gun_reload_time.png", t("$inventory_rechargetime"), Seconds(s.ReloadTime, t)),
		new(IconDir + "icon_mana_max.png", t("$inventory_manamax"), ManaMaxText(s.ManaMax, backupManaMax)),
		new(IconDir + "icon_mana_charge_speed.png", t("$inventory_manachargespeed"), Whole(s.ManaChargeSpeed)),
		new(IconDir + "icon_gun_capacity.png", t("$inventory_capacity"), s.Capacity.ToString(CultureInfo.InvariantCulture)),
		new(IconDir + "icon_spread_degrees.png", t("$inventory_spread"), Degrees(s.SpreadDegrees, t)),
	};

	/// <summary>Noita's inventory names for action types, for the "$inventory_actiontype_*" keys.</summary>
	public static string TypeKey(ActionType type) => type switch {
		ActionType.Projectile => "projectile",
		ActionType.StaticProjectile => "staticprojectile",
		ActionType.Modifier => "modifier",
		ActionType.DrawMany => "drawmany",
		ActionType.Material => "material",
		ActionType.Utility => "utility",
		ActionType.Passive => "passive",
		_ => "other",
	};

	/// <summary>A spell's own lines before its modifier stats: type, mana drain and, for limited spells, the uses left.</summary>
	public static List<Row> SpellRows(ActionInfo a, int usesRemaining, Func<string, string> t)
	{
		var rows = new List<Row> {
			new(IconDir + "icon_action_type.png", t("$inventory_actiontype"), t("$inventory_actiontype_" + TypeKey(a.Type))),
			new(IconDir + "icon_mana_drain.png", t("$inventory_manadrain"), Whole(a.Mana)),
		};
		if (a.MaxUses > 0)
			rows.Add(new(IconDir + "icon_action_max_uses.png", t("$inventory_usesremaining"), usesRemaining.ToString(CultureInfo.InvariantCulture)));
		return rows;
	}
}
