using System;
using System.Collections.Generic;
using System.Linq;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>
/// Server: what the receipts for a character gave it that its client has not acknowledged yet, until the character
/// next joins (MP S6). A receipt that waits while the connection is lost, or is sent into it, never arrives, and the
/// character its client saved goes without it; the client acknowledges each receipt it applied, and what is
/// acknowledged is forgotten. When the character joins again, what the unacknowledged receipts gave and it comes
/// without is given again: the orbs and flags it lacks, the hearts' life up to what the server's copy had, the items
/// those receipts took that it still holds (no more than they took). Lines for the chat are not sent again. Kept by the
/// character's name, which Terraria lets only one player in a world have at a time, for as long as this server runs.
/// </summary>
public sealed class OwedLore
{
	private sealed record Given(uint Sequence, int[] Orbs, string[] Flags, int Life, (int Type, int Held)[] Taken);

	private readonly Dictionary<string, List<Given>> _byName = new(StringComparer.Ordinal);

	/// <summary>Characters with receipts not acknowledged.</summary>
	public int Count => _byName.Count;

	/// <summary>
	/// What receipt <paramref name="sequence"/> for <paramref name="name"/>'s client gave: <paramref name="life"/> is the
	/// hearts' life the server's copy has with it, <paramref name="held"/> how many of an item type the copy holds with it.
	/// </summary>
	public void Gave(string name, uint sequence, LoreReceipt r, int life, Func<int, int> held)
	{
		if (r.Orbs.Count == 0 && r.Flags.Count == 0 && r.HeartLife == 0 && r.Taken.Count == 0)
			return;
		if (!_byName.TryGetValue(name, out List<Given> list))
			_byName[name] = list = new();
		list.Add(new(sequence, r.Orbs.ToArray(), r.Flags.ToArray(), r.HeartLife > 0 ? life : 0, r.Taken.Select(t => (t, held(t))).ToArray()));
	}

	/// <summary>The client applied <paramref name="name"/>'s receipts up to <paramref name="sequence"/>.</summary>
	public void Acknowledged(string name, uint sequence)
	{
		if (!_byName.TryGetValue(name, out List<Given> list))
			return;
		list.RemoveAll(g => g.Sequence <= sequence);
		if (list.Count == 0)
			_byName.Remove(name);
	}

	/// <summary>
	/// <paramref name="name"/> joined with these orbs, flags and hearts' life, holding <paramref name="held"/> of each item
	/// type: what its unacknowledged receipts gave and it goes without, as a receipt to send again (null: nothing). They
	/// are forgotten either way; the receipt sent again is recorded in its turn.
	/// </summary>
	public LoreReceipt Joined(string name, ISet<int> orbs, ISet<string> flags, int life, Func<int, int> held)
	{
		if (!_byName.Remove(name, out List<Given> list))
			return null;
		var r = new LoreReceipt();
		r.Orbs.AddRange(list.SelectMany(g => g.Orbs).Distinct().Where(x => !orbs.Contains(x)).Order());
		r.Flags.AddRange(list.SelectMany(g => g.Flags).Distinct(StringComparer.Ordinal).Where(f => !flags.Contains(f)).Order(StringComparer.Ordinal));
		r.HeartLife = (ushort)Math.Clamp(list.Max(g => g.Life) - life, 0, ushort.MaxValue);
		foreach (var taken in list.SelectMany(g => g.Taken).GroupBy(t => t.Type).OrderBy(t => t.Key))
			for (int k = Math.Min(taken.Count(), held(taken.Key) - taken.Min(t => t.Held)); k > 0; k--)
				r.Taken.Add(taken.Key);
		return r.Empty ? null : r;
	}

	public void Clear() => _byName.Clear();
}
