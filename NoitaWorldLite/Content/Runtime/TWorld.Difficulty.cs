using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lite;

namespace NoitaWorld.Content.Runtime;

internal static class NativeDifficultyRuntime
{
	private static NoitaVfs _source;
	private static NightmareGameplayScripts _rules;
	internal static bool Nightmare => Difficulty.Mode == NoitaDifficultyMode.Nightmare;
	internal static NightmareGameplayScripts Rules {
		get {
			if (!ReferenceEquals(_source, NoitaRuntime.Vfs)) { _source = NoitaRuntime.Vfs; _rules = new(_source); }
			return _rules;
		}
	}
	internal static (int Min, int Max) BloodRange => Nightmare ? (Rules.BloodMin, Rules.BloodMax) :
		(Core.Cells.BloodSpray.AmountMin, Core.Cells.BloodSpray.AmountMax);
	internal static float CorpseBloodMultiplier => Nightmare ? Rules.CorpseBloodMultiplier :
		float.TryParse(Core.Lua.NoitaApi.MagicNumber(NoitaRuntime.Vfs, "RAGDOLL_BLOOD_MULTIPLIER"),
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
		if (nightmare && file == NightmareGameplayScripts.Potion) source = NativeDifficultyRuntime.Rules.Transform(file, source);
		source = DifficultyAcquisitionScripts.Transform(file, source, nightmare);
		return DifficultyAcquisitionScripts.TransformKolmi(file, source, Difficulty.Mode == NoitaDifficultyMode.NewGamePlus);
	}
	public override string MagicNumberOverride(string key) => NativeDifficultyRuntime.Nightmare ? NativeDifficultyRuntime.Rules.MagicNumber(key) : null;
	public override void InflictDamageWithFx(NoitaEntity target, float amount, string damageType, string description, string ragdollFx,
		NoitaEntity responsible, float impulseX = 0, float impulseY = 0, float? x = null, float? y = null)
	{
		using var context = EdibleRagdolls.EnterDamage(target, damageType, ragdollFx);
		InflictDamage(target, amount, damageType, description, responsible, impulseX, impulseY, x, y);
	}
}
