using System;
using System.IO;
using NoitaWorld.Core.Wand;

namespace NoitaWorld.Core.Multiplayer;

public static class CastLayout
{
	[ThreadStatic] private static BinaryWriter _layoutWriter;
	public static ulong Fingerprint(WandState state)
	{
		var w = _layoutWriter ??= new BinaryWriter(new MemoryStream());
		var m = (MemoryStream)w.BaseStream;
		m.SetLength(0);
		Span<byte> card = stackalloc byte[16];
		var s = state.Stats;
		w.Write(s.ActionsPerRound); w.Write(s.Shuffle); w.Write(s.ReloadTime); w.Write(s.FireRateWait); w.Write(s.SpreadDegrees); w.Write(s.SpeedMultiplier);
		w.Write(s.Capacity); w.Write(s.ManaMax); w.Write(s.ManaChargeSpeed);
		w.Write(s.AlwaysCasts.Count); foreach (string a in s.AlwaysCasts) w.Write(a);
		w.Write(state.Slots.Length); foreach (var a in state.Slots) {
			w.Write(a?.ActionId ?? "");
			(a?.CardId ?? Guid.Empty).TryWriteBytes(card);
			w.Write(card);
			w.Write(a?.Count ?? 0);
		}
		return Protocol.Hash(m.GetBuffer().AsSpan(0, checked((int)m.Length)));
	}
}
