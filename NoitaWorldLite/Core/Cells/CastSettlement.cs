using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace NoitaWorld.Core.Cells;

/// <summary>Identifies material host operations on the shared physical clock. Calls to other coordinates
/// cannot change the ordinal at this coordinate. Cell sources retain their individual birth and reaction keys.</summary>
internal sealed class CastSettlement
{
	private readonly Dictionary<(byte Kind, int X, int Y), uint> _calls = new();
	private long _frame = -1;

	internal CastEventKey Next(CastInputKey cast, long frame, byte kind, int x, int y)
	{
		lock (_calls) {
			if (_frame != frame) { _frame = frame; _calls.Clear(); }
			ref uint ordinal = ref CollectionsMarshal.GetValueRefOrAddDefault(_calls, (kind, x, y), out _);
			return CastEventKey.Settlement(cast, (uint)frame, kind, x, y, ordinal++);
		}
	}

	// A source page belongs entirely to one input. Hundreds of branches of one wand need
	// neither an array nor a scan of their individual bits to determine receipt recipients.
	internal static List<CastInputKey> OtherInputs(CellCastSource sources)
	{
		var first = sources.First.Cast;
		List<CastInputKey> others = null;
		for (int i = 0; i < sources.Words; i++) {
			var input = sources.At(i).Page.Family.Cast;
			if (input == first) continue;
			others ??= new();
			if (!others.Contains(input)) others.Add(input);
		}
		others?.Sort(static (a, b) => {
			int order = a.WorldSession.CompareTo(b.WorldSession);
			if (order == 0) order = a.ActorSession.CompareTo(b.ActorSession);
			if (order == 0) order = a.Wand.CompareTo(b.Wand);
			return order == 0 ? a.Input.CompareTo(b.Input) : order;
		});
		return others;
	}
}
