using System.Runtime.CompilerServices;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lite;

namespace NoitaWorld.Content.Runtime;

internal static class NativeDifficultyRuntime
{
	private sealed class CachedRules(NightmareGameplayScripts scripts)
	{
		internal readonly NightmareGameplayScripts Scripts = scripts;
	}

	private static readonly ConditionalWeakTable<NoitaVfs, CachedRules> RulesByVfs = new();
	internal static bool Nightmare => Difficulty.Mode == NoitaDifficultyMode.Nightmare;
	internal static NightmareGameplayScripts Rules {
		get {
			if (NoitaRuntime.Vfs is not { } vfs) return null;
			return RulesByVfs.GetValue(vfs, static source => {
				if (NightmareGameplayScripts.TryLoad(source, out var loaded, out var error))
					return new CachedRules(loaded);
				string reason = error == null
					? "optional files not found in the active Noita directory"
					: error.Message;
				NoitaWorldMod.Instance?.Logger.Warn(
					$"Nightmare gameplay scripts are unavailable ({reason}); falling back to standard potion and blood rules.");
				return new CachedRules(null);
			}).Scripts;
		}
	}
	internal static (int Min, int Max) BloodRange => Nightmare && Rules is { } rules
		? (rules.BloodMin, rules.BloodMax)
		: (Core.Cells.BloodSpray.AmountMin, Core.Cells.BloodSpray.AmountMax);
	internal static float CorpseBloodMultiplier => Nightmare && Rules is { } rules
		? rules.CorpseBloodMultiplier
		: float.TryParse(Core.Lua.NoitaApi.MagicNumber(NoitaRuntime.Vfs, "RAGDOLL_BLOOD_MULTIPLIER"),
			System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float value) ? value : 2;
}

public sealed partial class TWorld
{
	private readonly BloodGovernor _bloodGovernor = new();
	private int? _goreMultiplier;

	internal (int Multiplier, bool Alternate) BloodProfile => _bloodGovernor.Read(Frame);

	internal void PublishMoreBlood(NoitaEntity owner)
	{
		_goreMultiplier ??= int.TryParse(Core.Lua.NoitaApi.MagicNumber(NoitaRuntime.Vfs, BloodGovernor.MultiplierKey),
			System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int multiplier)
			? System.Math.Max(0, multiplier) : 3; // Default fallback before magic_numbers.xml is loaded.
		_bloodGovernor.Publish(owner.Id, Frame, _goreMultiplier.Value);
	}

	public override int RandomNewGamePlusCount => Difficulty.Mode == NoitaDifficultyMode.NewGamePlus ? 1 : 0;
	public override string LuaSourceVariant(string file) => file == NightmareGameplayScripts.Potion ||
		file.StartsWith("data/scripts/items/drop_money", System.StringComparison.Ordinal) || file == DifficultyAcquisitionScripts.KolmiScript
		? Difficulty.Mode.ToString() : "";
	public override string AdaptLuaSource(string file, string source)
	{
		bool nightmare = NativeDifficultyRuntime.Nightmare;
		if (nightmare && file == NightmareGameplayScripts.Potion && NativeDifficultyRuntime.Rules is { } rules)
			source = rules.Transform(file, source);
		source = DifficultyAcquisitionScripts.Transform(file, source, nightmare);
		return DifficultyAcquisitionScripts.TransformKolmi(file, source, Difficulty.Mode == NoitaDifficultyMode.NewGamePlus);
	}
	public override string MagicNumberOverride(string key) =>
		NativeDifficultyRuntime.Nightmare ? NativeDifficultyRuntime.Rules?.MagicNumber(key) : null;
	public override void InflictDamageWithFx(NoitaEntity target, float amount, string damageType, string description, string ragdollFx,
		NoitaEntity responsible, float impulseX = 0, float impulseY = 0, float? x = null, float? y = null)
	{
		using var context = EdibleRagdolls.EnterDamage(target, damageType, ragdollFx);
		InflictDamage(target, amount, damageType, description, responsible, impulseX, impulseY, x, y);
	}
}
