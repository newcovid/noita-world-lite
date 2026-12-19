using System;

namespace NoitaWorld.Core.Entities;

/// <summary>Separate environmental dosage from an explicitly applied effect when their host status shares a clock.</summary>
public readonly record struct StatusSourceLifetime(long Material, long Explicit)
{
	public long Until => Math.Max(Material, Explicit);
	public StatusSourceLifetime Add(long deadline, bool material) => material ? this with { Material = Math.Max(Material, deadline) }
		: this with { Explicit = Math.Max(Explicit, deadline) };
	public StatusSourceLifetime ClearMaterial() => this with { Material = 0 };
	public StatusSourceLifetime Shift(long delta) => new(Move(Material, delta), Move(Explicit, delta));
	private static long Move(long value, long delta) => value is 0 or long.MaxValue ? value : value + delta;
}
