using System;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>DamageModel's fixed material scan and accumulated CollisionWithCell messages.</summary>
public sealed class MaterialContactMessages(int[] materials)
{
	public int[] Materials { get; } = materials;
	public int[] Counts { get; } = new int[materials.Length];
	public void Update(NoitaComponent damage, Func<int, int, int?> materialAt, Action<int, int> send)
	{
		if (!damage.B("materials_create_messages")) return;
		var entity = damage.Entity; int frame = unchecked((int)damage.World.Frame);
		if (DamageModelCellScan.Due(damage)) {
			for (int y = (int)(entity.Y - 12); y <= (int)(entity.Y + 4); y++)
				for (int x = (int)(entity.X - 2); x <= (int)(entity.X + 2); x++) {
					if (materialAt(x, y) is not { } material) continue;
					int index = Array.IndexOf(Materials, material);
					if (index >= 0) Counts[index] = unchecked(Counts[index] + 1);
				}
		}
		if (unchecked((uint)(frame + entity.Id)) % 15 != 0) return;
		for (int i = 0; i < Counts.Length; i++) if (Counts[i] > 0) {
			send(Materials[i], Counts[i]); Counts[i] = 0;
		}
	}
}
