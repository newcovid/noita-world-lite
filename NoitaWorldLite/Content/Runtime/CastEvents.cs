using NoitaWorld.Core;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;

namespace NoitaWorld.Content.Runtime;

internal enum CastEventSite : byte
{
	Shot, XmlChild, Component, Added, Update, Death, Payload, LoadEntity, Explosion, Audio, Decoration, MaterialFlight, Damage,
	Terrain, MatterSettlement, Body, Status, LuaState, ElectricWalker, RegisterEntity, RegisterComponent, LuaRandom,
	BlastMatter, BlastDebris, ElectricSplit, Count,
}

/// <summary>Identities follow native calls, including calls made by Lua before the projectile's first update.
/// The temporary scope is only an address for events. World access and simulation ownership are separate.</summary>
internal static class CastEvents
{
	[InlineArray((int)CastEventSite.Count)]
	private struct Counts { private uint _first; }
	private readonly record struct Recipient(bool Spawned, ulong High, ulong Low);
	private struct Invocation
	{
		internal CastEventKey? Key, Predecessor;
		internal Counts Calls;
		internal uint RandomDraw, FirstHitCount, EngineCursor;
		internal bool EngineStarted, OwnsLuaCursor, OwnsFormalGround;
		internal double LuaCursor;
		internal Recipient FirstHit, FirstStatus;
		internal uint FirstStatusCount;
		internal Dictionary<Recipient, uint> OtherHits, OtherStatuses;
	}
	[ThreadStatic] private static Invocation _current;
	internal static bool LuaCursorUse(double cursor, out CastEventKey parent, out uint ordinal, out bool known)
	{
		ordinal = 0; known = false;
		if (Current is not { } key) { parent = default; return false; }
		parent = key; ordinal = _current.Calls[(int)CastEventSite.LuaRandom]++;
		known = _current.OwnsLuaCursor && _current.LuaCursor == cursor;
		return true;
	}
	internal static void MarkLuaCursor(double cursor)
	{
		_current.LuaCursor = cursor; _current.OwnsLuaCursor = _current.Key.HasValue;
	}

	internal static ref uint EngineStream(ref uint worldCursor)
	{
		if (_current.Key is not { } key) return ref worldCursor;
		if (!_current.EngineStarted) {
			_current.EngineStarted = true;
			_current.EngineCursor = key.RandomSeed(1);
		}
		return ref _current.EngineCursor;
	}
	internal static int EngineRoll15(ref uint worldCursor) => NoitaRandom.EngineRoll15(ref EngineStream(ref worldCursor));
	internal static void SeedEngine(uint seed, ref uint worldCursor)
	{
		if (!_current.Key.HasValue) worldCursor = seed;
		else { _current.EngineCursor = seed; _current.EngineStarted = true; }
	}
	internal static CastEventKey? Current {
		get {
			if (_current.Predecessor is { } parent && _current.Key is { } key) {
				OwnerCastReconciliation.Link(parent, key);
				_current.Predecessor = null;
			}
			return _current.Key;
		}
	}
	internal static bool OwnsFormalGround(CastEventKey key) => _current.OwnsFormalGround && _current.Key == key;

	// Separate launch, callback and delayed blast streams keep unrelated effects from consuming a shot's draw.
	internal static float UnitRandom()
	{
		if (_current.Key is not { } key) return Main.rand.NextFloat();
		ulong seed = key.PathHigh ^ System.Numerics.BitOperations.RotateLeft(key.PathLow, 17) ^
			key.RandomOwner ^ unchecked(++_current.RandomDraw * 0x9e3779b97f4a7c15ul);
		seed = unchecked((seed ^ seed >> 30) * 0xbf58476d1ce4e5b9ul);
		seed = unchecked((seed ^ seed >> 27) * 0x94d049bb133111ebul);
		return ((seed ^ seed >> 31) >> 40) * (1f / 16777216f);
	}

	internal readonly struct Scope : IDisposable
	{
		private readonly Invocation _previous;
		private readonly Core.Cells.CellCastOrigin.Scope _matter;
		internal Scope(CastEventKey? key, bool ownsFormalGround = false) : this(key, null, ownsFormalGround) { }
		internal Scope(CastEventKey? key, CastEventKey? predecessor, bool ownsFormalGround = false)
		{
			OwnerCastReconciliation.BeginScope();
			_previous = _current; _current = new() { Key = key, Predecessor = predecessor, OwnsFormalGround = ownsFormalGround };
			_matter = Core.Cells.CellCastOrigin.EnterCast(key, key.HasValue ? TerrainPrediction.SimulationMatter ?? Content.Cells.MatterSystem.World : null);
		}
		public void Dispose() { _matter.Dispose(); _current = _previous; }
	}

	internal static CastEventKey? Next(CastEventSite site) => Current is { } parent ?
		OwnerCastReconciliation.Link(parent, parent.Child((uint)site, _current.Calls[(int)site]++, 0)) : null;

	internal static CastStamp NextDecorationStamp(bool ownerOnly)
	{
		if (Current is not { } parent) return null;
		const CastEventSite site = CastEventSite.Decoration;
		uint ordinal = _current.Calls[(int)site]++;
		var key = parent.Child((uint)site, ordinal, 0);
		OwnerCastReconciliation.Terminal(parent, key, (uint)site, ordinal);
		return new CastStamp(key) {
			OwnerOnly = ownerOnly,
			HasTerminalParent = true,
			TerminalParentHigh = parent.PathHigh,
			TerminalParentLow = parent.PathLow,
			TerminalSite = (uint)site,
			TerminalOrdinal = ordinal,
		};
	}

	// Data-only XML components need real handles, without introducing a separate reconciliation edge for every field holder.
	internal static CastEventKey? NextRegistration(CastEventSite site) => _current.Key is { } parent ?
		parent.Child((uint)site, _current.Calls[(int)site]++, 0) : null;

	internal static bool TryComponent(NoitaComponent component,out CastEventKey key)
	{
		if (component.CastInvocation is { } binding) { key=binding.Key; return true; }
		key=default; return false;
	}
	internal static void BindDirect(NoitaComponent component,CastEventKey key)
	{
		component.CastInvocation ??= new(key);
	}

	internal static CastEventKey? NextHit(NoitaEntity actor) =>
		NextRecipient(actor, CastEventSite.Damage, ref _current.FirstHit, ref _current.FirstHitCount, ref _current.OtherHits);

	internal static CastEventKey? NextStatus(NoitaEntity actor) =>
		NextRecipient(actor, CastEventSite.Status, ref _current.FirstStatus, ref _current.FirstStatusCount, ref _current.OtherStatuses);

	private static CastEventKey? NextRecipient(NoitaEntity actor, CastEventSite site, ref Recipient first, ref uint count, ref Dictionary<Recipient, uint> others)
	{
		if (Current is not { } source || actor == null) return null;
		Recipient target;
		if (CastPredictionBridge.TryKey(actor, out var birth)) target = new(true, birth.PathHigh, birth.PathLow);
		else if (site == CastEventSite.Status) {
			Span<byte> generation = stackalloc byte[16];
			actor.PersistentId.TryWriteBytes(generation);
			target = new(false, System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(generation),
				System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(generation[8..]));
		}
		else target = new(false, 0, (uint)actor.Id);
		uint ordinal;
		if (count == 0 || target == first) { first = target; ordinal = count++; }
		else {
			others ??= new();
			ordinal = others.GetValueOrDefault(target); others[target] = ordinal + 1;
		}
		var key = source.Child((uint)site, ordinal, (uint)target.Low, (int)(target.Low >> 32), (uint)target.High);
		if (target.Spawned || site == CastEventSite.Status) key = key.Child((uint)site, (uint)(target.High >> 32), target.Spawned ? 1u : 0u);
		return OwnerCastReconciliation.Link(source, key);
	}

	internal static ulong ComponentIdentity(NoitaComponent component) =>
		component == null ? 0 : component.CastInvocation is { } bound ? bound.Key.PathHigh ^ bound.Key.PathLow : (uint)component.Id;

	internal static void BindTree(NoitaEntity entity, CastEventKey? key)
	{
		if (!key.HasValue || entity == null) return;
		if (Current is { } source) OwnerCastReconciliation.Link(source, key.Value);
		if (CastPredictionBridge.Bind(entity, key.Value) is not { } binding) return;
		binding.TracksComponents = true;
		foreach (var component in entity.Components)
			if (component.CastInvocation == null) Add(component, binding);
		for (int i = 0; i < entity.Children.Count; i++) {
			var child = entity.Children[i];
			if (!CastPredictionBridge.TryKey(child, out _))
				BindTree(child, OwnerCastReconciliation.Link(key.Value, key.Value.Child((uint)CastEventSite.XmlChild, 0, (uint)i)));
		}
	}

	internal static void Registered(NoitaComponent component)
	{
		if (component.World is SpellWorld world && world.DirectKey(component,out var attached)) { BindDirect(component,attached); return; }
		if (CastPredictionBridge.Registration(component.Entity) is { TracksComponents: true } binding)
			Add(component, binding);
	}

	private static void Add(NoitaComponent component, NoitaEntity.CastRegistration binding)
	{
		if (component.CastInvocation != null) throw new InvalidOperationException("cast component already bound");
		var owner = binding.Key;
		var address = owner.Child((uint)CastEventSite.Component, 0, binding.NextComponent++);
		component.CastInvocation = new(OwnerCastReconciliation.Member(owner, address));
	}

	internal static Scope Enter(NoitaComponent component, CastEventSite site)
	{
		if (component.CastInvocation is { } callback) {
			uint ordinal = site switch {
				CastEventSite.Added => callback.Added++,
				CastEventSite.Update => callback.Updated++,
				CastEventSite.Death => callback.Died++,
				_ => throw new ArgumentOutOfRangeException(nameof(site))
			};
			return new(callback.Key.Child((uint)site, ordinal, 0), callback.Key);
		}
		// A hit can execute a target's existing scripts inside its parent's damage callback.
		return new(Next(site));
	}
}
