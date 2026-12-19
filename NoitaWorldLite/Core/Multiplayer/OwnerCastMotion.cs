namespace NoitaWorld.Core.Multiplayer;

/// <summary>Both endpoints derive the audited root's initial spread and speed from the bound cast identity.</summary>
public readonly record struct OwnerCastMotion(float Spread, float Direction, float Speed)
{
	public static OwnerCastMotion From(uint actor, uint input)
	{
		static float Unit(uint value)
		{
			value ^= value >> 16;
			value = unchecked(value * 0x7feb352d);
			value ^= value >> 15;
			value = unchecked(value * 0x846ca68b);
			value ^= value >> 16;
			return (value >> 8) * (1f / (1 << 24));
		}
		uint seed = unchecked(actor * 0x9e3779b9 + input);
		return new(Unit(seed) * 2 - 1, Unit(seed ^ 0x86d2950b) * 2 - 1, Unit(seed ^ 0xb5f86da3));
	}
}
