using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>
/// Electricity on clients (MP S3). Every cell the authoritative walkers stamp is recorded with its matter frame
/// (<see cref="Electricity.Fresh"/>), and each client gets the stamps and the first-step spark sounds around its
/// player, a batch a frame (<see cref="SparkBatch"/>). The client lays a batch over its matter copy when the copy
/// reaches that frame, so it draws exactly the server's electrified cells, and plays the sound with them. The copy
/// keeps no record of Terraria's resting liquid in its chunks; its electricity looks at the client's tiles for it
/// (<see cref="HostLiquid"/>), so electrified Terraria water is drawn.
/// </summary>
public static class ElectricReplica
{
	private static readonly List<(int X, int Y, int Frame)> SoundsMade = new();
	private static readonly List<(long Frame, List<(int X, int Y)> Cells, List<(float X, float Y)> Sounds)> Collected = new();
	private static readonly List<SparkBatch> Queue = new();
	private static readonly TileSolids Solids = new();
	private static long _lastApplied = -1;

	/// <summary>Server: stamps and batches sent; client: batches received, laid over the copy, cells laid, batches that came after their frame.</summary>
	public static long SentBatches, SentCells, DroppedCells, ReceivedBatches, AppliedBatches, InjectedCells, LateBatches, SoundsPlayed;
	private static bool _droppedNoted;

	public static void Clear()
	{
		SoundsMade.Clear();
		Collected.Clear();
		Queue.Clear();
		_lastApplied = -1;
	}

	// ---- server ----------------------------------------------------------------------------------------------------

	/// <summary>A server's matter layer: its walkers' stamps are recorded, their spark sounds go to clients with them.</summary>
	public static void Serve(CellWorld world)
	{
		world.Electricity.Fresh = new();
		world.Electricity.Began = CastPredictionBridge.RetainFuture;
		world.Electricity.Ended = CastPredictionBridge.ReleaseFuture;
		world.Electricity.Sounded = s => {
			if (s.Voice.HasValue) Electric.Sound(TWorld.Instance, s);
			else SoundsMade.Add(((int)s.X, (int)s.Y, (int)world.Frame));
		};
	}

	/// <summary>Server, once a tick before sending: the stamps and sounds made since the last tick, a group a frame.</summary>
	public static void Collect()
	{
		Collected.Clear();
		var fresh = MatterSystem.World?.Electricity.Fresh;
		if (fresh == null || fresh.Count == 0 && SoundsMade.Count == 0)
			return;
		(long Frame, List<(int, int)> Cells, List<(float, float)> Sounds) Group(int frame)
		{
			foreach (var g in Collected)
				if (g.Frame == frame)
					return g;
			var made = ((long)frame, new List<(int, int)>(), new List<(float, float)>());
			Collected.Add(made);
			return made;
		}
		foreach (var (x, y, frame) in fresh)
			Group(frame).Cells.Add((x, y));
		foreach (var (x, y, frame) in SoundsMade)
			Group(frame).Sounds.Add((x, y));
		fresh.Clear();
		SoundsMade.Clear();
		Collected.Sort((a, b) => a.Frame.CompareTo(b.Frame));
	}

	/// <summary>Server: this tick's stamps and sounds in the peer's area (the matter it follows), a packet a frame.</summary>
	public static void Send(NetworkPeer peer)
	{
		if (Collected.Count == 0)
			return;
		ChunkRect area = WorldReplication.Interest(peer);
		bool In(int x, int y) => x >= 0 && y >= 0 && area.Contains(new ChunkKey((ushort)Math.Min(x >> CellChunk.Bits, ushort.MaxValue), (ushort)Math.Min(y >> CellChunk.Bits, ushort.MaxValue)));
		foreach (var (frame, cells, sounds) in Collected) {
			var mine = new List<(int, int)>();
			foreach (var (x, y) in cells)
				if (In(x, y))
					mine.Add((x, y));
			var heard = new List<(float, float)>();
			foreach (var (x, y) in sounds)
				if (In((int)x, (int)y))
					heard.Add((x, y));
			Vector2 player = Main.player[peer.Guard.Sender].Center / NoitaScale.Px;
			SparkBatch b = SparkBatch.Of(frame, mine, heard, (player.X, player.Y));
			if (b.Dropped > 0) {
				DroppedCells += b.Dropped;
				if (!_droppedNoted) {
					_droppedNoted = true;
					NoitaWorldMod.Instance?.Logger.Warn($"Sparks [cap]: {b.Dropped} electrified cells of frame {frame} past the {SparkBatch.MaxCells} a client gets a frame " +
						"were not sent (the farthest from its player).");
				}
			}
			if (b.Empty)
				continue;
			NetworkSession.Send(peer, PacketKind.Sparks, b.Write);
			SentBatches++;
			SentCells += b.CellCount;
		}
	}

	// ---- client ----------------------------------------------------------------------------------------------------

	public static void Receive(BinaryReader r)
	{
		int chunksX = (Main.maxTilesX + CellChunk.TilesPerSide - 1) / CellChunk.TilesPerSide, chunksY = (Main.maxTilesY + CellChunk.TilesPerSide - 1) / CellChunk.TilesPerSide;
		SparkBatch b = SparkBatch.Read(r, chunksX, chunksY);
		Protocol.End(r);
		ReceivedBatches++;
		int at = Queue.Count;
		while (at > 0 && Queue[at - 1].Frame > b.Frame)
			at--;
		Queue.Insert(at, b);
		if (Queue.Count > 4096)
			Queue.RemoveRange(0, Queue.Count - 4096);
	}

	/// <summary>
	/// Client, after the copy stepped: the batches whose frame it reached are laid over it (stamps keep the server's frame,
	/// so a batch that came late shows the cells for what is left of their time); sounds play with them.
	/// </summary>
	public static void Apply(CellWorld copy)
	{
		Electricity e = copy.Electricity;
		if (_lastApplied > copy.Frame + Electricity.Recent) {
			// the copy's clock went back (it jumped to a new server frame): stamps from its old future go
			e.Clear();
			_lastApplied = -1;
		}
		int n = 0;
		while (n < Queue.Count && Queue[n].Frame <= copy.Frame) {
			SparkBatch b = Queue[n++];
			long age = copy.Frame - b.Frame;
			if (age > 0)
				LateBatches++;
			if (age >= Electricity.Recent * 3)
				continue;
			AppliedBatches++;
			_lastApplied = Math.Max(_lastApplied, b.Frame);
			foreach (var (cx, cy, cells) in b.Regions)
				foreach (ushort i in cells) {
					e.Inject((cx << CellChunk.Bits) + (i & CellChunk.Mask), (cy << CellChunk.Bits) + (i >> CellChunk.Bits), (int)b.Frame);
					InjectedCells++;
				}
			if (age < Electricity.Recent && SoundMap.ForProjectile("materials/electric_spark") is { } sound)
				foreach (var (x, y) in b.Sounds) {
					var fallback = sound with { Volume = 0.4f, MaxInstances = 6, SoundLimitBehavior = Terraria.Audio.SoundLimitBehavior.IgnoreNew };
					if (!NativeAudioSystem.TryPlay("data/audio/Desktop/materials.bank", "materials/electric_spark", x, y, fallback))
						Cosmetics.Sound(fallback, NoitaScale.ToWorld(x, y));
					SoundsPlayed++;
				}
		}
		if (n > 0)
			Queue.RemoveRange(0, n);
	}

	/// <summary>
	/// The client's look at Terraria's liquid for its copy's electricity: the liquid's material where it sits in its tile
	/// (as the server's matter layer places it, <see cref="Core.Cells.HostLiquid.Occupied"/>), 0 elsewhere.
	/// </summary>
	public static ushort HostLiquid(int x, int y)
	{
		int tx = x >> WorldScale.TileBits, ty = y >> WorldScale.TileBits;
		if (MatterSystem.Rules is not { } rules || !WorldGen.InWorld(tx, ty))
			return 0;
		Tile t = Main.tile[tx, ty];
		int amount = t.LiquidAmount, kind = t.LiquidType + 1;
		if (amount == 0 || kind >= rules.LiquidMaterial.Length)
			return 0;
		ulong solid = Solids.SolidCells(tx, ty) ?? 0;
		int bit = (y & WorldScale.TileMask) << WorldScale.TileBits | x & WorldScale.TileMask;
		return (Core.Cells.HostLiquid.Occupied(solid, amount) >> bit & 1) != 0 ? rules.LiquidMaterial[kind] : (ushort)0;
	}
}
