using NoitaWorld.Content.Cells;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Content.Runtime;

/// <summary>Character contacts use each body cell's platform_type, independently of its physical fixtures.</summary>
internal sealed class BodyMaterialCharacters
{
	private bool[,] _source;
	private ushort[] _materials;
	private Core.Cells.NoitaMaterials _rules;
	private bool _corpse;
	internal bool[,] Mask { get; private set; }
	internal NormalBodyVisibility Visibility { get; private set; }
	internal bool Any { get; private set; }
	internal void Invalidate() => _source = null;

	internal void Update(bool[,] source, ushort[] materials, bool corpse = false)
	{
		var rules = MatterSystem.Rules;
		if (_source == source && _materials == materials && _rules == rules && _corpse == corpse) return;
		_source = source; _materials = materials; _rules = rules; _corpse = corpse;
		Mask = new bool[source.GetLength(0), source.GetLength(1)]; Any = false;
		for (int y = 0; y < source.GetLength(1); y++) for (int x = 0; x < source.GetLength(0); x++) {
			if (!source[x, y] || corpse) continue;
			ushort material = materials[y * source.GetLength(0) + x];
			if (material == 0 || BodyPlatform.CarriesCharacters(rules.Defs[material])) { Mask[x, y] = true; Any = true; }
		}
		Visibility = new(source.Length, BodyPixels.Pack(Mask));
	}
}
