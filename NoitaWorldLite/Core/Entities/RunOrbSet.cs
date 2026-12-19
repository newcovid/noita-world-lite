using System.Collections.Generic;
using System.Linq;
using NoitaWorld.Core.WorldGen;

namespace NoitaWorld.Core.Entities;

/// <summary>
/// Run-wide orb identities: (Noita world, base id). A fused world, its sky and its hell are one Noita world (one map, one
/// set of orbs: the hell sub-world shows the map's bottom rows, orb room 08 among them, which the fused world holds too),
/// so their orbs count under the fused world's index; each parallel world has its own orbs. Parallel entities use
/// Noita's outside-world ids.
/// </summary>
public sealed class RunOrbSet : HashSet<(int World, int Id)>
{
	public static int BaseId(int world, int id) => SubworldArea.Horizontal(world) != 0 && id >= 100 ? id - 100 : id;
	public static int EntityId(int world, int id) => SubworldArea.Horizontal(world) != 0 && id >= 0 && id < 100 ? id + 100 : id;
	/// <summary>
	/// A character's discoveries among its all-time orb ids: Noita's orbs 0–99. An outside-world id (a parallel world's
	/// copy, base id + 100) is kept with the character but discovers nothing (Noita's pickup gives it an evil heart and
	/// progress_orb_evil; GameGetOrbCountAllTime and the progress count stay within the map's orbs).
	/// </summary>
	public static int Discoveries(IEnumerable<int> allTime) => allTime.Count(id => id >= 0 && id < 100);

	/// <summary>The Noita world a world's orbs count in: the fused world (main or parallel) itself, or the one a sky or hell belongs to.</summary>
	public static int WorldOf(int world) => SubworldArea.Horizontal(world);
	public bool Take(int world, int id) => id >= 0 && Add((WorldOf(world), BaseId(world, id)));
	public bool Has(int world, int id) => Contains((WorldOf(world), BaseId(world, id)));
	public int[] Save() => this.OrderBy(o => o.World).ThenBy(o => o.Id).SelectMany(o => new[] { o.World, o.Id }).ToArray();

	public void Load(IEnumerable<int> data)
	{
		Clear();
		using IEnumerator<int> values = data.GetEnumerator();
		while (values.MoveNext()) {
			int world = values.Current;
			if (!values.MoveNext())
				break;
			if (values.Current >= 0)
				Add((WorldOf(world), values.Current));
		}
	}
}
