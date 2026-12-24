using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Dynamics.Bodies;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.World;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using Terraria;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Cells;

/// <summary>The owner's native static-material conversion queue. Pending work is part of the current world save.</summary>
public sealed class MaterialBodyConversions : ModSystem
{
	private readonly record struct Pending(int X, int Y, string Source, string Target, byte Origin, CastEventKey? Event = null,
		bool Connected = false, CellCastSource Sources = null);
	private sealed class PendingConversions
	{
		internal readonly List<Pending> Direct = new(), Worker = new();
	}
	private static readonly List<Pending> Queue = new();
	private static readonly List<Pending> WorkerQueue = new();
	private static readonly ConditionalWeakTable<OwnerSpellWorld, PendingConversions> Private = new();
	private static CellWorld _cells;
	private static bool _loaded;
	public static long ConvertedPixels, TriggerPixels;
	public static int CreatedBodies;

	private static void Reset()
	{
		Queue.Clear(); WorkerQueue.Clear(); Private.Clear(); _cells = null; _loaded = false;
		ConvertedPixels = TriggerPixels = 0; CreatedBodies = 0;
	}
	public override void OnWorldLoad() => Reset();
	public override void OnWorldUnload() => Reset();

	private static void Bind(CellWorld cells)
	{
		if (_cells == cells) return;
		if (!_loaded) Queue.Clear();
		WorkerQueue.Clear();
		_cells = cells; _loaded = false;
	}

	/// <summary>The native pass removes one convertible source cell and queues its former material and target.</summary>
	internal static bool Trigger(int x, int y, NoitaWorld.Core.Entities.NoitaEntity source)
	{
		var owner = source?.World as OwnerSpellWorld;
		if (owner == null ? !Authority.Write() : !TerrainPrediction.Simulating || !ReferenceEquals(owner.Cells, TerrainPrediction.SimulationMatter) ||
			!CastEvents.Current.HasValue) return false;
		if (!NoitaWorldConfig.TerrainDestruction || MatterSystem.World is not { } cells ||
			PhysicsSystem.World == null || MatterSystem.Rules is not { } rules) return false;
		if (owner == null) Bind(cells);
		using var operation = SpellTerrain.Begin();
		using var reads = new OwnerCastReconciliation.EffectReads(owner == null ? null : CastEvents.Current);
		byte origin = (byte)(CellOrigin.Flags | (TerrainProtection.FromEnemy(source) ? CellChunk.EnemyMatter : 0));
		using var flags = CellOrigin.Enter(origin);
		ushort material = MaterialAt(x, y);
		if (material == 0) return false;
		string targetName = rules.Defs[material].S("convert_to_box2d_material");
		ushort target = Matter.Id(targetName);
		if (target == 0 || !rules.Defs[target].IsBox2D) return false;
		Remove([new(x, y, ColourAt(x, y, material))], material);
		var deferred = CastEvents.Next(CastEventSite.Terrain);
		(owner == null ? Queue : Private.GetOrCreateValue(owner).Direct).Add(new(x, y, rules.Defs[material].Name, targetName, origin, deferred));
		CastPredictionBridge.RetainFuture(deferred);
		if (owner == null) TriggerPixels++;
		return true;
	}

	/// <summary>The native pass records the seed with its source material still in the grid.</summary>
	internal static void QueueIgnition(int x, int y, ushort source, ushort target, bool worker) =>
		QueueIgnition(null, x, y, source, target, worker);

	internal static void QueueIgnition(OwnerSpellWorld owner, int x, int y, ushort source, ushort target, bool worker)
	{
		if (owner == null ? !Authority.Write() : TerrainPrediction.SimulationMatter != owner.Cells) return;
		if (MatterSystem.World is not { } cells || !cells.Rules.IsBox2D[target]) return;
		var causes = cells.ActiveSources(CellCastOrigin.Current);
		var key = causes == null ? CastEvents.Next(CastEventSite.Terrain) :
			SpellTerrain.SettlementKey(causes, cells, (byte)SpellTerrain.SettlementKind.ConnectedConversion, x, y);
		if (owner != null && !key.HasValue) return;
		List<Pending> queue;
		if (owner == null) {
			Bind(cells);
			queue = worker ? WorkerQueue : Queue;
		} else {
			var pending = Private.GetOrCreateValue(owner);
			queue = worker ? pending.Worker : pending.Direct;
		}
		queue.Add(new(x, y, cells.Rules.Table.Name(source), cells.Rules.Table.Name(target), CellOrigin.Flags, key, Connected: true, Sources: causes));
		CastPredictionBridge.RetainFuture(key);
	}

	/// <summary>The next owner update drains the native queue before its crack walkers run.</summary>
	internal static void Flush() => Flush(Queue);

	/// <summary>The native pass forwards worker records before the native pass drains the grid's conversions.</summary>
	internal static void FlushWorkerConversions() => Flush(WorkerQueue);

	private static void Flush(List<Pending> queue)
	{
		if (!Authority.Write() || MatterSystem.World is not { } cells || TWorld.Instance is not { } world || PhysicsSystem.World == null) return;
		Bind(cells);
		Drain(world, cells, queue);
	}
	internal static void Flush(OwnerSpellWorld owner, bool worker = false)
	{
		if (TerrainPrediction.Simulating && Private.TryGetValue(owner, out var queues))
			Drain(owner, owner.Cells, worker ? queues.Worker : queues.Direct);
	}
	internal static bool HasScheduled(OwnerSpellWorld owner, CastInputKey input) =>
		Private.TryGetValue(owner, out var queues) && (queues.Direct.Exists(p => p.Event?.Cast == input) || queues.Worker.Exists(p => p.Event?.Cast == input));
	internal static bool HasScheduled(OwnerSpellWorld owner) =>
		Private.TryGetValue(owner, out var queues) && (queues.Direct.Count != 0 || queues.Worker.Count != 0);
	internal static void Reject(OwnerSpellWorld owner, CastInputKey cast) => RemovePending(owner, p => p.Event?.Cast == cast);
	internal static void Reject(OwnerSpellWorld owner, IReadOnlySet<CastEventKey> events) =>
		RemovePending(owner, p => p.Event is { } key && events.Contains(key));
	private static void RemovePending(OwnerSpellWorld owner, Predicate<Pending> reject)
	{
		if (!Private.TryGetValue(owner, out var queues)) return;
		queues.Direct.RemoveAll(reject);
		queues.Worker.RemoveAll(reject);
	}
	private static void Drain(SpellWorld world, CellWorld cells, List<Pending> queue)
	{
		if (queue.Count == 0) return;
		Pending[] pending = queue.ToArray(); queue.Clear();
		foreach (Pending p in pending) {
			try { Convert(p); }
			catch (PredictionTerrainUnavailableException ex) when (world.IsPrivateCast && p.Event.HasValue) {
				OwnerCastReconciliation.Suspend(p.Event.Value, ex);
			}
			finally { CastPredictionBridge.ReleaseFuture(p.Event); }
		}
		void Convert(Pending p)
		{
			if (world.IsPrivateCast && (p.Event is not { } key || OwnerCastReconciliation.Abandoned(key))) return;
			using var operation = new SpellTerrain.Operation(p.Event, source: cells.ActiveSources(p.Sources));
			using var reads = new OwnerCastReconciliation.EffectReads(world.IsPrivateCast ? p.Event : null);
			ushort source = Matter.Id(p.Source), target = Matter.Id(p.Target);
			if (source == 0 || target == 0) return;
			using var origin = CellOrigin.Enter(p.Origin);
			StaticBodyConversion.Cell Read(int x, int y) {
				ushort material = MaterialAt(x, y);
				return material == source ? new(material, ColourAt(x, y, material)) : default;
			}
			if (p.Connected) {
				if (StaticBodyConversion.CollectConnected(p.X, p.Y, source, Read) is { } connected)
					Publish(world, cells, p, source, target, connected);
				return;
			}
			foreach (var region in StaticBodyConversion.Collect(p.X, p.Y, source, Read))
				Publish(world, cells, p, source, target, region);
		}
	}

	private static void Publish(SpellWorld world, CellWorld cells, Pending pending, ushort source, ushort target,
		StaticBodyConversion.Region region)
	{
		var mask = new bool[region.Width, region.Height];
		var colours = new uint[mask.Length];
		foreach (var pixel in region.Pixels) {
			int x = pixel.X - region.X, y = pixel.Y - region.Y;
			mask[x, y] = true;
			colours[y * region.Width + x] = pixel.Colour;
		}
		Remove(region.Pixels, source);
		var birth = CastEvents.Next(CastEventSite.Body);
		if (birth.HasValue && world is OwnerSpellWorld owner && owner.Bodies.HasBirth(birth.Value)) return;
		var entity = new NoitaWorld.Core.Entities.NoitaEntity { X = region.OriginX, Y = region.OriginY };
		TerrainProtection.Inherit(entity, null);
		world.RegisterFallingBody(entity, new FallingGround(mask, colours, NormalImageSurface.Plain(colours.Length)) {
			Material = pending.Target,
			SourceClearance = new MatterClearance(cells.Frame, region.Pixels.Select(pixel => new ChunkKey((ushort)(pixel.X >> CellChunk.Bits), (ushort)(pixel.Y >> CellChunk.Bits))).Distinct().ToArray()),
			Pivot = new Vector2(region.OriginX - region.X, region.OriginY - region.Y),
			Origin = pending.Origin,
			InitialType = cells.Rules.Defs[target].F("solid_static_type") > 0 ? BodyType.Static : BodyType.Dynamic,
		}, birth);
		if (!world.IsPrivateCast) { CreatedBodies++; ConvertedPixels += region.Pixels.Length; }
	}

	private static ushort MaterialAt(int x, int y)
	{
		CellWorld cells = MatterSystem.World;
		int tx = x >> WorldScale.TileBits, ty = y >> WorldScale.TileBits;
		if (!cells.InBounds(x, y) || !TerrainProtection.CanDamageTile(tx, ty)) return 0;
		var tile = new SpellTerrain.Foreground(tx, ty);
		if (tile.HasTile && !NoitaTileKinds.IsNoitaTile(tile.Type) &&
			(!tile.Bitable(out _) || !WorldGen.CanKillTile(tx, ty) || !TileLoader.CanExplode(tx, ty))) return 0;
		if (OwnerCastReconciliation.ReadingTerrain) OwnerCastReconciliation.MatterRead(cells.SourcesAt(x, y));
		if (tile.Changed) {
			// The physics callback can follow a placement in the same entity phase, before the
			// material worker has refreshed its wall cache. Sample loose matter then the live host.
			ushort loose = cells.Get(x,y);
			if (loose != 0) return loose;
			ulong solid = TileSolids.SolidMask(tx,ty,out ushort material);
			int bit = (y & WorldScale.TileMask) << WorldScale.TileBits | (x & WorldScale.TileMask);
			if ((solid >> bit & 1) != 0) return material;
			byte kind = cells.Liquids.LiquidAt(tx,ty,out byte volume);
			return kind > 0 && kind < cells.Rules.LiquidMaterial.Length && (HostLiquid.Occupied(solid,volume) >> bit & 1) != 0
				? cells.Rules.LiquidMaterial[kind] : (ushort)0;
		}
		return cells.MaterialAt(x, y);
	}

	internal static uint ColourAt(int x, int y, ushort material)
	{
		CellWorld cells = MatterSystem.World;
		if (cells.Get(x, y) != 0) {
			var chunk = cells.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
			int index = (y & CellChunk.Mask) * CellChunk.Size + (x & CellChunk.Mask);
			return chunk.ColourStainAt(index) is var stain and not 0 ? stain : cells.MadeColourAt(chunk, index);
		}
		int tx = x >> WorldScale.TileBits, ty = y >> WorldScale.TileBits;
		if (TerrainPrediction.Simulating && TerrainPrediction.TryLocalChange(tx, ty, out var local) && local.Look is { } look) {
			int bit = (y & WorldScale.TileMask) << WorldScale.TileBits | (x & WorldScale.TileMask);
			if (look.Stain?[bit] is > 0 and var tint) return tint;
			if (look.Made?[bit] is > 0 and var made) return made;
		}
		if (NoitaTileData.ShownAt(tx, ty) is { } colours)
			return colours[(y & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (x & WorldScale.TileMask)];
		return MatterRenderer.CellColor(material, x, y);
	}

	/// <summary>Transfer exact selected pixels; host crumbling leftovers are restored as static source cells.</summary>
	private static void Remove(IReadOnlyList<StaticBodyConversion.Pixel> pixels, ushort source)
	{
		CellWorld cells = MatterSystem.World;
		var tiles = new Dictionary<Point, ulong>();
		foreach (var p in pixels) {
			if (cells.Get(p.X, p.Y) == source) {
				cells.Set(p.X, p.Y, 0);
				if (!TerrainPrediction.Simulating) Matter.CellsTouched++;
				continue;
			}
			var tile = new Point(p.X >> WorldScale.TileBits, p.Y >> WorldScale.TileBits);
			int bit = (p.Y & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (p.X & WorldScale.TileMask);
			tiles[tile] = tiles.GetValueOrDefault(tile) | 1UL << bit;
		}
		var restore = new List<(int X, int Y, uint Colour, uint Stain)>(); int detailed = 0;
		foreach (var (at, remove) in tiles) {
			var foreground = new SpellTerrain.Foreground(at.X, at.Y);
			ulong left = foreground.Pixels & ~remove;
			var colours = new uint[WorldScale.TileArea];
			var look = foreground.Changed ? foreground.State.Look : null;
			var stains = (look?.Stain ?? NoitaTileData.StainsAt(at.X, at.Y))?.AsSpan().ToArray();
			var made = look?.Made ?? NoitaTileData.VisualAt(at.X, at.Y);
			for (int bit = 0; bit < colours.Length; bit++)
				if ((left >> bit & 1) != 0) colours[bit] = made?[bit] ?? ColourAt((at.X << WorldScale.TileBits) + (bit & WorldScale.TileMask), (at.Y << WorldScale.TileBits) + (bit >> WorldScale.TileBits), source);
			var bite = GroundBites.Take(at.X, at.Y, remove, ref detailed);
			for (int bit = 0; bit < colours.Length; bit++)
				if ((bite.Leftover >> bit & 1) != 0) restore.Add(new((at.X << WorldScale.TileBits) + (bit & WorldScale.TileMask), (at.Y << WorldScale.TileBits) + (bit >> WorldScale.TileBits), colours[bit], stains?[bit] ?? 0));
		}
		GroundBites.SettleTiles(tiles.Keys);
		foreach (var p in restore) {
			if (!cells.Set(p.X, p.Y, source)) throw new InvalidOperationException("material conversion leftover ownership");
			var chunk = cells.GetChunk(p.X >> CellChunk.Bits, p.Y >> CellChunk.Bits);
			int index = (p.Y & CellChunk.Mask) * CellChunk.Size + (p.X & CellChunk.Mask);
			chunk.SetMade(index, p.Colour);
			chunk.SetStain(index, p.Stain);
		}
	}

	public override void SaveWorldData(TagCompound tag)
	{
		if (Runtime.NativeGoldSaving.CopySnapshot<MaterialBodyConversions>(tag)) return;
		if (!Authority.IsOwner) return;
		Runtime.NativeGoldSaving.Capture(() => {
			tag["materialBodyConversions"] = Queue.Select(p => new TagCompound {
				["x"] = p.X, ["y"] = p.Y, ["source"] = p.Source, ["target"] = p.Target, ["origin"] = p.Origin, ["connected"] = p.Connected,
			}).ToList();
		});
	}
	public override void LoadWorldData(TagCompound tag)
	{
		if (!Authority.IsOwner) return;
		Queue.Clear();
		foreach (var p in tag.GetList<TagCompound>("materialBodyConversions"))
			Queue.Add(new(p.GetInt("x"), p.GetInt("y"), p.GetString("source"), p.GetString("target"), p.GetByte("origin"), Connected: p.GetBool("connected")));
		_loaded = true;
	}
}
