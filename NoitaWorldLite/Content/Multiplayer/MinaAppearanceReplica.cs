using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Items;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using Terraria;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>The server projects one actor's robe appearance to its owner and nearby observers.</summary>
internal sealed class MinaAppearanceReplica
{
	private const uint Refresh = 120, Lifetime = 240;
	private const int MaxBytesPerSend = 4352, MaxSamplesPerSend = 8;
	private sealed record Receipt(MinaAppearance Sample, Player Player, object LocalLife, uint Received);
	private readonly record struct Update(MinaAppearance Sample, byte[] Grid, uint GridRevision, int Priority, uint Age);
	private readonly Dictionary<byte, (MinaAppearance Sample, uint GridRevision)> _sent = new();
	private readonly List<Update> _pending = new();
	private Receipt[] _received;
	private object _life;
	private uint _lifeNumber;
	private int _chunkX, _chunkY;
	private MinaAppearance _current;
	private SpriteStains _pixels;
	private uint _stainVersion;
	private uint _gridRevision;
	private byte[] _grid;

	internal void Capture(NetworkPeer peer)
	{
		_current = default;
		Player p = Main.player[peer.Guard.Sender];
		if (!p.active || p.dead || !peer.Guard.Ready || !NetworkStains.Ready(p))
			return;
		object life = p.GetModPlayer<MatterContactPlayer>().Life;
		if (!ReferenceEquals(life, _life)) {
			_life = life;
			_lifeNumber = Protocol.Next(_lifeNumber);
			_pixels = null;
			_grid = null;
		}
		if (!WitchCostume.Worn(p))
			return;
		WitchPlayer witch = p.GetModPlayer<WitchPlayer>();
		bool native = witch.AuthoritativeNativeInvisibility;
		var flags = MinaAppearanceFlags.Worn;
		if (native) flags |= MinaAppearanceFlags.NativeInvisibility;
		if (native && witch.AuthoritativeSpriteInvisible) flags |= MinaAppearanceFlags.Invisible;
		var (pixels, version) = Stains.RenderStains(p);
		if (!ReferenceEquals(pixels, _pixels) || version != _stainVersion) {
			_pixels = pixels;
			_stainVersion = version;
			_grid = pixels is { Stained: > 0 } && EntitySpriteStain.Supports(pixels) ? EntitySpriteStain.EncodeGrid(pixels) : null;
			_gridRevision++;
		}
		if (_grid != null) flags |= MinaAppearanceFlags.Stains;
		const int chunkPixels = CellChunk.TilesPerSide * WorldScale.TileWorldPixels;
		_chunkX = (int)(p.Center.X / chunkPixels);
		_chunkY = (int)(p.Center.Y / chunkPixels);
		_current = new((byte)p.whoAmI, peer.Guard.ActorSession, _lifeNumber, Main.GameUpdateCount, flags);
	}

	private bool InView(int observer, ChunkRect area) => _current.Worn && (_current.Slot == observer ||
		_chunkX >= area.X0 - 1 && _chunkX <= area.X1 + 1 && _chunkY >= area.Y0 - 1 && _chunkY <= area.Y1 + 1);

	internal VomitPoseCue ScopeVomitCue(NetworkPeer observer, VomitPoseCue cue) =>
		InView(observer.Guard.Sender, WorldReplication.Visible(observer)) ? cue with { Actor = _current.Actor, Life = _current.Life } : default;

	internal void Send(NetworkPeer observer, NetworkPeer[] peers)
	{
		int owner = observer.Guard.Sender;
		uint tick = Main.GameUpdateCount;
		ChunkRect area = WorldReplication.Visible(observer);
		foreach (var (slot, sent) in _sent) {
			if (!NetworkSession.Peers.TryGetValue(slot, out NetworkPeer actor) || !actor.MinaAppearance.InView(owner, area))
				_pending.Add(new(sent.Sample with { Tick = tick, Flags = 0 }, null, 0, 0, tick - sent.Sample.Tick));
		}
		foreach (NetworkPeer actor in peers) {
			var source = actor.MinaAppearance;
			if (!source.InView(owner, area))
				continue;
			MinaAppearance sample = source._current;
			var sent = _sent.GetValueOrDefault(sample.Slot);
			uint age = tick - sent.Sample.Tick;
			bool stateChanged = sample.Actor != sent.Sample.Actor || sample.Life != sent.Sample.Life || sample.Flags != sent.Sample.Flags;
			if (stateChanged || source._gridRevision != sent.GridRevision || age >= Refresh) {
				int priority = stateChanged ? 1 : 2;
				if (stateChanged && sample.Slot == owner) priority = 0;
				_pending.Add(new(sample, source._grid, source._gridRevision, priority, age));
			}
		}
		_pending.Sort(static (a, b) => a.Priority != b.Priority ? a.Priority.CompareTo(b.Priority) : b.Age.CompareTo(a.Age));
		long now = Environment.TickCount64;
		int remaining = MaxBytesPerSend, count = 0;
		foreach (Update update in _pending) {
			int bytes = MinaAppearance.HeaderBytes + (update.Grid?.Length ?? 0) + Protocol.Header + NetworkSession.EnvelopeBytes;
			int available = Math.Min(observer.Budget.Available(now), ReplicationTraffic.Server.Available(now));
			if (bytes > remaining || bytes > available - (update.Priority == 2 ? 4096 : 0))
				continue;
			NetworkSession.Send(observer, PacketKind.MinaAppearance, w => update.Sample.Write(w, update.Grid));
			if (update.Sample.Worn) _sent[update.Sample.Slot] = (update.Sample, update.GridRevision);
			else _sent.Remove(update.Sample.Slot);
			remaining -= bytes;
			if (++count == MaxSamplesPerSend)
				break;
		}
		_pending.Clear();
	}

	internal void Receive(NetworkPeer peer, BinaryReader reader)
	{
		MinaAppearance sample = MinaAppearance.Read(reader, MatterSystem.Rules?.Table.Count ?? 0);
		if (!peer.Guard.Ready || (sample.Slot == Main.myPlayer) != (sample.Actor == peer.Guard.ActorSession))
			return;
		_received ??= new Receipt[byte.MaxValue];
		Receipt last = Volatile.Read(ref _received[sample.Slot]);
		if (last != null && !sample.IsNewerThan(last.Sample))
			return;
		Player p = Main.player[sample.Slot];
		object life = sample.Worn && p.active && !p.dead ? p.GetModPlayer<MatterContactPlayer>().Life : null;
		Volatile.Write(ref _received[sample.Slot], new(sample, p, life, Main.GameUpdateCount));
	}

	internal MinaAppearance Visual(Player p)
	{
		if (_received is not { } receipts || !p.active || p.dead || p.whoAmI is < 0 or >= byte.MaxValue)
			return default;
		Receipt receipt = Volatile.Read(ref receipts[p.whoAmI]);
		return receipt != null && ReferenceEquals(receipt.Player, p) &&
			ReferenceEquals(receipt.LocalLife, p.GetModPlayer<MatterContactPlayer>().Life) && Main.GameUpdateCount - receipt.Received < Lifetime
			? receipt.Sample : default;
	}
}
