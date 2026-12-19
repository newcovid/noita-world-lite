using System;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Cells;

/// <summary>
/// A rigid pixel's fire counters. Unlike loose matter's fire_hp roll, ages a body pixel only when its grid worker
/// visits it. Extinguishing and re-igniting retain that age.
/// </summary>
public struct BodyBurning
{
	public bool Burning;
	public sbyte Heat;
	public ushort Age;

	/// <summary>The native pass stores the low byte of the supplied temperature, even for a material that is not burnable.</summary>
	public void Ignite(int heat)
	{
		Burning = true;
		Heat = unchecked((sbyte)heat);
	}

	/// <summary>natural spread checks burnable before calling; direct converters do not.</summary>
	public bool TryIgnite(int autoignitionTemperature, int heat, uint random)
	{
		if ((random >> 16 & NoitaRandom.LcgMask) % 101 >= 100 - autoignitionTemperature) return false;
		Ignite(heat);
		return true;
	}

	/// <summary>The native pass clears only the fire flag.</summary>
	public void Extinguish() => Burning = false;

	/// <summary>
	/// The part of after its shared burn tick. Call only if the pixel was burning on entry, even if oxygen or a
	/// reaction has since extinguished it. The caller supplies the worker's roll only when extinguishChance is
	/// nonzero. Burn explosions are a later, separate branch of that same 32-frame check.
	/// </summary>
	public BodyBurnEnd FinishTick(long frame, int fireHp, byte extinguishChance, uint extinguishRandom,
		bool removalGuard, ref uint colour)
	{
		Age = unchecked((ushort)(Age + 1));
		if (extinguishChance != 0 && (extinguishRandom >> 16 & NoitaRandom.LcgMask) % 100 + 1 < extinguishChance)
			Extinguish();
		if ((Age & 7) == 0) colour = Darken(colour);
		if ((frame & 31) != 0 || fireHp == -1 || fireHp >= Age) return BodyBurnEnd.Continue;
		return removalGuard ? BodyBurnEnd.Guarded : BodyBurnEnd.Remove;
	}

	private static uint Darken(uint colour)
	{
		uint red = colour & 255, green = colour >> 8 & 255, blue = colour >> 16 & 255;
		return 0xff000000 | (red > 0 ? red - 1 : 0) | (green > 0 ? green - 1 : 0) << 8 |
			(blue > 0 ? blue - 1 : 0) << 16;
	}
}

/// <summary>A guarded expired pixel also skips the burn explosion/reaction remainder.</summary>
public enum BodyBurnEnd : byte { Continue, Guarded, Remove }

/// <summary>
/// A host-owned rigid pixel exposed read-only as a grid mapping during the worker passes. Workers mutate its cell
/// state; the owner consumes colour/removal changes after the passes, before rebuilding physical shapes.
/// </summary>
public sealed class RigidCell(ushort material, uint colour, byte origin = 0)
{
	public ushort Material = material;
	internal Electricity.CellStamp Charge;
	public uint Colour = colour;
	public byte Origin = origin;
	public BodyBurning Fire;
	/// <summary>A queued on_fire_convert_to_material, consumed by the owner after the worker passes.</summary>
	public ushort ConvertTo;
	public bool FireByDefault;
	public bool RemovalGuard, Removed;
	/// <summary>The owning fixture's mobility and per-pixel overrides for ordinary spell cuts.</summary>
	public bool IsStatic;
	public int PixelHp = -1, PixelDurability = -1;
	/// <summary>The physics bridge gates only the body's own full/fast checks; neighbours can still react with it.</summary>
	public bool Reactions = true;
	public bool RemoveRequested;
	/// <summary>Transient body membership/mass; never saved or mutated by the workers.</summary>
	public BodyBurnSource BurnSource;
}
