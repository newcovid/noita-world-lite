using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.World;
using Terraria.ID;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;

namespace NoitaWorld.Content.Runtime;

/// <summary>Owner-only continuations for the three original effects of a registered natural electric box.</summary>
internal sealed class ElectricBoxTerminals(TWorld world)
{
	internal enum Effect { ThunderBall, ThunderBurst, Lightning }
	private sealed record Origin(TWorld World, Guid Root, Effect Stage);
	private sealed record Terminal(NoitaEntity Entity, NoitaComponent Component, NoitaEntity AmbientEntity,
		NoitaComponent AmbientComponent, bool RequiresLive, bool BirthsWaitForNextFrame, Action Commit, Action Finish = null);

	private sealed class NativeCutWatch
	{
		internal int Version, Uses;
	}

	private static readonly ConditionalWeakTable<NoitaEntity, Origin> Origins = new();
	private readonly Queue<Terminal> _pending = new();
	private readonly Dictionary<NoitaEntity, Terminal> _waiting = new();
	private readonly Dictionary<Point, NativeCutWatch> _cutWatches = new();
	private bool _unsupportedCutReported;
	internal bool DeferBirthUpdate { get; private set; }
	internal bool HasWaiting => _waiting.Count != 0;
	internal bool IsWaiting(NoitaEntity entity) => _waiting.ContainsKey(entity);
	internal bool OwnsLightning(NoitaEntity entity) => entity?.World == world && TWorld.Instance == world &&
		Origins.TryGetValue(entity, out var origin) && origin.World == world && origin.Stage == Effect.Lightning;
	internal bool ShouldHold => _pending.Count != 0 || LiteWorldState.IsSaving(world);

	internal static void LinkRoot(TWorld world, Guid id, string file, NoitaEntity child)
	{
		if (id != Guid.Empty) Link(new(world, id, Effect.ThunderBall), file, child);
	}

	internal static void Link(NoitaEntity parent, string file, NoitaEntity child, Effect from, Effect to)
	{
		if (parent != null && Origins.TryGetValue(parent, out var origin) && origin.Stage == from)
			Link(origin with { Stage = to }, file, child);
	}

	private static void Link(Origin origin, string file, NoitaEntity child)
	{
		if (child == null || child.World != origin.World || origin.World != TWorld.Instance) return;
		string expected = origin.Stage switch {
			Effect.ThunderBall => "data/entities/projectiles/thunderball.xml",
			Effect.ThunderBurst => "data/entities/projectiles/thunderburst_thundermage.xml",
			_ => "data/entities/projectiles/lightning_thunderburst.xml",
		};
		if (file == expected && child.FilePath == expected)
			Origins.Add(child, origin);
	}

	internal bool CanHold(NoitaEntity entity) => ShouldHold && Origins.TryGetValue(entity, out var origin) && origin.World == world;

	internal bool TryHold(NoitaComponent component, Func<Action> prepare)
	{
		NoitaEntity entity = component.Entity;
		if (!Origins.TryGetValue(entity, out var origin) || origin.World != world || !ShouldHold) return false;
		if (_waiting.ContainsKey(entity)) return true;
		var terminal = new Terminal(entity, component, entity, component, true, true, prepare());
		_pending.Enqueue(terminal);
		_waiting.Add(entity, terminal);
		return true;
	}

	internal bool TryHoldNativeCut(ProjectileBehaviour shot, Point at, ushort type, Action<Func<bool>> commit)
	{
		var entity = shot.Entity;
		if (!ShouldHold || !Origins.TryGetValue(entity, out var origin) || origin.World != world) return false;
		// Vanilla cobweb is a one-tile object. Its replacement and removal use the observed host entry points.
		if (type != TileID.Cobweb) {
			if (!_unsupportedCutReported) {
				_unsupportedCutReported = true;
				NoitaWorldMod.Instance?.Logger.Info($"Natural electric box deferred an unverified native cut for tile type {type}.");
			}
			return true;
		}

		if (!_cutWatches.TryGetValue(at, out var watch)) _cutWatches.Add(at, watch = new());
		watch.Uses++;
		int version = watch.Version;
		_pending.Enqueue(new(entity, shot, entity, shot, true, true,
			() => commit(() => watch.Version == version && world == TWorld.Instance && !LiteWorldState.IsSaving(world)),
			() => { if (--watch.Uses == 0) _cutWatches.Remove(at); }));
		return true;
	}

	internal void NativeCutTileChanged(int x, int y)
	{
		if (_cutWatches.TryGetValue(new Point(x, y), out var watch)) watch.Version++;
	}

	internal void HoldRoot(NoitaEntity entity, NoitaComponent component, CastEventKey? key, Action commit)
	{
		// A timed blast can hand off its last reference to this save boundary.
		CastPredictionBridge.RetainFuture(key);
		_pending.Enqueue(new(entity, component, world.UpdatedEntity, world.UpdatedComponent, false,
			!world.BeforeLiveEntityBatch, commit, key.HasValue ? () => CastPredictionBridge.ReleaseFuture(key) : null));
	}

	internal void Clear()
	{
		while (_pending.TryDequeue(out var terminal)) terminal.Finish?.Invoke();
		_waiting.Clear();
		_cutWatches.Clear();
	}

	internal void Resume()
	{
		while (!LiteWorldState.IsSaving(world) && _pending.TryDequeue(out var terminal)) {
			if (_waiting.TryGetValue(terminal.Entity, out var claimed) && ReferenceEquals(terminal, claimed))
				_waiting.Remove(terminal.Entity);
			try {
				if (world != TWorld.Instance || terminal.Entity.World != world ||
					(terminal.RequiresLive && (!terminal.Entity.Alive || terminal.Component.Entity != terminal.Entity))) continue;
				var previousEntity = world.UpdatedEntity;
				var previousComponent = world.UpdatedComponent;
				bool previousBirthScope = DeferBirthUpdate;
				try {
					DeferBirthUpdate = terminal.BirthsWaitForNextFrame;
					world.UpdatedEntity = terminal.AmbientEntity;
					world.UpdatedComponent = terminal.AmbientComponent;
					TWorld.SafeCall(terminal.Component, terminal.Commit);
				}
				finally {
					world.UpdatedEntity = previousEntity;
					world.UpdatedComponent = previousComponent;
					DeferBirthUpdate = previousBirthScope;
				}
			}
			finally { terminal.Finish?.Invoke(); }
		}
	}
}
