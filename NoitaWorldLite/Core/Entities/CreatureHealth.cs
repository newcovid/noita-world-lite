using System;
using System.Globalization;

namespace NoitaWorld.Core.Entities;

/// <summary>Native health stays in Noita units; a bounded host bar projects its fraction without changing damage.</summary>
public sealed class CreatureHealth
{
	public double Hp { get; private set; }
	public double MaxHp { get; private set; }
	public double Units { get; set; } = 25;
	public bool Dead => Hp <= 0;
	public int BarMax => (int)Math.Clamp(Math.Ceiling(MaxHp * Units), 1, int.MaxValue - 1d);
	public int BarLife => (int)Math.Clamp(Math.Ceiling(Math.Max(0, Hp) / Math.Max(double.Epsilon, MaxHp) * BarMax), 1, BarMax);

	public CreatureHealth(double hp) => Hp = MaxHp = Math.Max(0, hp);

	public void Set(string field, object value)
	{
		if (!double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out double n) || !double.IsFinite(n))
			return;
		if (field == "hp") Hp = Math.Max(0, n);
		if (field == "max_hp") MaxHp = Math.Max(double.Epsilon, n);
	}

	public void Damage(double hostDamage) => Hp = Math.Max(0, Hp - Math.Max(0, hostDamage) / Units);
	public void Heal(double hostAmount) => Hp = Math.Min(MaxHp, Hp + Math.Max(0, hostAmount) / Units);

	internal static float TypeMultiplier(NoitaComponent model, string type, float effect) =>
		(model?.OF("damage_multipliers", type, 1) ?? 1) * effect;

	public static float Multiplier(NoitaComponent model, string type, NoitaComponent projectile = null, Func<string, float> effects = null)
	{
		float Taken(string t) => TypeMultiplier(model, t, effects?.Invoke(t) ?? 1);
		return projectile == null ? Taken(NewGamePlusRules.TypeName(type)) : NewGamePlusRules.ByType(projectile, Taken);
	}
}
