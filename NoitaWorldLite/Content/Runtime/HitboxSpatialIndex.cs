using System;
using System.Collections.Generic;
using System.Numerics;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Entities;
using Vector2 = Microsoft.Xna.Framework.Vector2;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// Spatial 64-Noita-px incremental bucket index over active <see cref="EntityWorld.Hitboxes"/> entries.
/// Updates only dirtied entities, structural changes, and host proxies without <see cref="NoitaEntity.X"/>/<see cref="NoitaEntity.Y"/>
/// setter tracking, while returning candidates in exact ascending <see cref="EntityWorld.Hitboxes"/> registration order.
/// </summary>
internal sealed class HitboxSpatialIndex
{
	private const int CellShift = 6;
	private const int MaxBucketSpan = 64;

	internal readonly struct HitboxEntry(NoitaComponent box, NoitaEntity target, Vector2 min, Vector2 max, bool active)
	{
		internal readonly NoitaComponent Box = box;
		internal readonly NoitaEntity Target = target;
		internal readonly Vector2 Min = min;
		internal readonly Vector2 Max = max;
		internal readonly bool Active = active;
	}

	private HitboxEntry[] _entries = new HitboxEntry[64];
	private NoitaEntity[] _slotEntity = new NoitaEntity[64];
	private int[] _order = new int[64];
	private int[] _slotSyncStamp = new int[64];
	private int[] _slotUpdateStamp = new int[64];
	private int[] _seenStamp = new int[64];
	private int[] _entityNext = new int[64];
	private int[] _hostProxyIndex = new int[64];
	private int[] _oversizedIndex = new int[64];
	private int[] _nonPlayerHerdIndex = new int[64];
	private int[] _slotNodeHead = new int[64];
	private int[] _slotCx0 = new int[64];
	private int[] _slotCx1 = new int[64];
	private int[] _slotCy0 = new int[64];
	private int[] _slotCy1 = new int[64];
	private bool[] _slotInBuckets = new bool[64];
	private int _slotHighWater;
	private int _freeSlotHead = -1;

	private int[] _orderedSlots = new int[64];
	private int[] _prevSlots = new int[64];
	private int _orderedCount;
	private int _activeCount;
	private int _syncStamp;
	private int _updateStamp;
	private int _queryStamp;

	private readonly Dictionary<NoitaComponent, int> _slotByBox = new();
	private readonly Dictionary<NoitaEntity, int> _slotsByEntity = new(ReferenceEqualityComparer.Instance);
	private readonly List<int> _hostProxySlots = new();
	private readonly List<int> _oversized = new();
	private readonly List<int> _nonPlayerHerdSlots = new();

	private int _bucketMask = 255;
	private int[] _bucketStamp = new int[256];
	private int[] _bucketX = new int[256];
	private int[] _bucketY = new int[256];
	private int[] _bucketHead = new int[256];
	private int[] _altStamp;
	private int[] _altX;
	private int[] _altY;
	private int[] _altHead;
	private int _buildStamp;
	private int _occupiedBuckets;
	private int _nonEmptyBuckets;

	private int[] _nodeSlot = new int[256];
	private int[] _nodeCx = new int[256];
	private int[] _nodeCy = new int[256];
	private int[] _nodeNext = new int[256];
	private int[] _nodePrev = new int[256];
	private int[] _nodeSlotNext = new int[256];
	private int _nodeHighWater;
	private int _freeNodeHead = -1;

	private SpellWorld _builtWorld;
	private uint _builtVersion = uint.MaxValue;
	private long _builtFrame = long.MinValue;

	internal int Count => _orderedCount;
	internal int ActiveCount => _activeCount;
	internal int SlotHighWater => _slotHighWater;
	internal int NonPlayerHerdCount => _nonPlayerHerdSlots.Count;
	internal ref readonly HitboxEntry NonPlayerHerdEntry(int index) => ref _entries[_nonPlayerHerdSlots[index]];
	internal ref readonly HitboxEntry this[int index] => ref _entries[_orderedSlots[index]];

	internal void EnsureCurrent(SpellWorld world)
	{
		if (!ReferenceEquals(_builtWorld, world)) {
			Rebuild(world);
			return;
		}
		bool versionChanged = _builtVersion != world.HitboxVersion;
		bool frameChanged = _builtFrame != world.Frame;
		if (!versionChanged && !frameChanged)
			return;

		_builtVersion = world.HitboxVersion;
		_builtFrame = world.Frame;

		bool structuralDirty = world.ConsumeHitboxDirty(out var dirtyEntities);
		if (structuralDirty)
			SyncStructure(world);

		bool updateHostProxies = frameChanged && _hostProxySlots.Count != 0;
		if (dirtyEntities.Count == 0 && !updateHostProxies)
			return;

		if (++_updateStamp <= 0) {
			Array.Clear(_slotUpdateStamp, 0, _slotHighWater);
			_updateStamp = 1;
		}
		int stamp = _updateStamp;

		if (dirtyEntities.Count != 0) {
			foreach (NoitaEntity entity in dirtyEntities) {
				if (!_slotsByEntity.TryGetValue(entity, out int slot))
					continue;
				for (int s = slot; s >= 0; s = _entityNext[s]) {
					_slotUpdateStamp[s] = stamp;
					UpdateSlot(s);
				}
			}
			dirtyEntities.Clear();
		}

		if (updateHostProxies) {
			for (int i = 0; i < _hostProxySlots.Count; i++) {
				int s = _hostProxySlots[i];
				if (_slotUpdateStamp[s] == stamp) continue;
				_slotUpdateStamp[s] = stamp;
				UpdateSlot(s);
			}
		}
	}

	private void ClearAllEntries()
	{
		for (int i = 0; i < _orderedCount; i++) {
			int slot = _orderedSlots[i];
			_entries[slot] = default;
			_slotEntity[slot] = null;
		}
		_orderedCount = 0;
		_activeCount = 0;
		_slotHighWater = 0;
		_freeSlotHead = -1;
		_nodeHighWater = 0;
		_freeNodeHead = -1;
		_occupiedBuckets = 0;
		_nonEmptyBuckets = 0;
		_slotByBox.Clear();
		_slotsByEntity.Clear();
		_hostProxySlots.Clear();
		_oversized.Clear();
		_nonPlayerHerdSlots.Clear();
		if (++_buildStamp <= 0) {
			Array.Clear(_bucketStamp);
			_buildStamp = 1;
		}
	}

	private void Rebuild(SpellWorld world)
	{
		_builtWorld = world;
		_builtVersion = world.HitboxVersion;
		_builtFrame = world.Frame;
		world.ConsumeHitboxDirty(out var dirtyEntities);
		dirtyEntities.Clear();
		ClearAllEntries();

		var hitboxes = world.Hitboxes;
		int total = hitboxes.Count;
		if (total == 0)
			return;

		EnsureOrderCapacity(total);
		EnsureSlotCapacity(total);
		if (++_syncStamp <= 0) {
			Array.Clear(_slotSyncStamp, 0, _slotHighWater);
			_syncStamp = 1;
		}
		int syncStamp = _syncStamp;
		for (int i = 0; i < total; i++) {
			int slot = AllocSlot(hitboxes[i], i, syncStamp);
			_orderedSlots[i] = slot;
			UpdateSlot(slot);
		}
		_orderedCount = total;
	}

	private void SyncStructure(SpellWorld world)
	{
		var hitboxes = world.Hitboxes;
		int total = hitboxes.Count;
		if (total == 0) {
			if (_orderedCount > 0) ClearAllEntries();
			return;
		}

		int prevCount = _orderedCount;
		(_orderedSlots, _prevSlots) = (_prevSlots, _orderedSlots);
		EnsureOrderCapacity(total);

		if (++_syncStamp <= 0) {
			Array.Clear(_slotSyncStamp, 0, _slotHighWater);
			_syncStamp = 1;
		}
		int syncStamp = _syncStamp;

		for (int i = 0; i < total; i++) {
			NoitaComponent box = hitboxes[i];
			int slot;
			if (i < prevCount && ReferenceEquals(_entries[_prevSlots[i]].Box, box)) {
				slot = _prevSlots[i];
				_slotSyncStamp[slot] = syncStamp;
				_order[slot] = i;
				_orderedSlots[i] = slot;
				if (!ReferenceEquals(box.Entity, _slotEntity[slot])) {
					UnbindEntity(slot, _slotEntity[slot]);
					BindEntity(slot, box.Entity);
					UpdateSlot(slot);
				}
			}
			else if (_slotByBox.TryGetValue(box, out slot)) {
				_slotSyncStamp[slot] = syncStamp;
				_order[slot] = i;
				_orderedSlots[i] = slot;
				if (!ReferenceEquals(box.Entity, _slotEntity[slot])) {
					UnbindEntity(slot, _slotEntity[slot]);
					BindEntity(slot, box.Entity);
					UpdateSlot(slot);
				}
			}
			else {
				slot = AllocSlot(box, i, syncStamp);
				_orderedSlots[i] = slot;
				UpdateSlot(slot);
			}
		}
		_orderedCount = total;

		for (int k = 0; k < prevCount; k++) {
			int slot = _prevSlots[k];
			if (_slotSyncStamp[slot] != syncStamp)
				FreeSlot(slot);
		}
	}

	private int AllocSlot(NoitaComponent box, int order, int syncStamp)
	{
		int slot;
		if (_freeSlotHead >= 0) {
			slot = _freeSlotHead;
			_freeSlotHead = _entityNext[slot];
		}
		else {
			if (_slotHighWater == _entries.Length)
				EnsureSlotCapacity(_slotHighWater + 1);
			slot = _slotHighWater++;
		}
		_entries[slot] = new HitboxEntry(box, box.Entity, default, default, active: false);
		_order[slot] = order;
		_slotSyncStamp[slot] = syncStamp;
		_slotUpdateStamp[slot] = 0;
		_seenStamp[slot] = 0;
		_hostProxyIndex[slot] = -1;
		_oversizedIndex[slot] = -1;
		_nonPlayerHerdIndex[slot] = -1;
		_slotNodeHead[slot] = -1;
		_slotInBuckets[slot] = false;
		_slotByBox[box] = slot;
		BindEntity(slot, box.Entity);
		return slot;
	}

	private void FreeSlot(int slot)
	{
		RemoveOversized(slot);
		RemoveNonPlayerHerd(slot);
		if (_slotInBuckets[slot])
			UnlinkAllNodes(slot);
		if (_entries[slot].Active)
			_activeCount--;
		_slotByBox.Remove(_entries[slot].Box);
		UnbindEntity(slot, _slotEntity[slot]);
		_entries[slot] = default;
		_slotEntity[slot] = null;
		_entityNext[slot] = _freeSlotHead;
		_freeSlotHead = slot;
	}

	private static bool NeedsHostPoll(NoitaEntity entity) => entity is NpcProxy or CastSampleNode or ProjectileProxy;

	private void BindEntity(int slot, NoitaEntity entity)
	{
		_slotEntity[slot] = entity;
		if (entity == null) {
			_entityNext[slot] = -1;
			return;
		}
		if (_slotsByEntity.TryGetValue(entity, out int head))
			_entityNext[slot] = head;
		else
			_entityNext[slot] = -1;
		_slotsByEntity[entity] = slot;

		if (NeedsHostPoll(entity) && _hostProxyIndex[slot] < 0) {
			_hostProxyIndex[slot] = _hostProxySlots.Count;
			_hostProxySlots.Add(slot);
		}
	}

	private void UnbindEntity(int slot, NoitaEntity entity)
	{
		int proxyIdx = _hostProxyIndex[slot];
		if (proxyIdx >= 0) {
			int lastIdx = _hostProxySlots.Count - 1;
			if (proxyIdx != lastIdx) {
				int moved = _hostProxySlots[lastIdx];
				_hostProxySlots[proxyIdx] = moved;
				_hostProxyIndex[moved] = proxyIdx;
			}
			_hostProxySlots.RemoveAt(lastIdx);
			_hostProxyIndex[slot] = -1;
		}
		if (entity != null && _slotsByEntity.TryGetValue(entity, out int cur)) {
			if (cur == slot) {
				int next = _entityNext[slot];
				if (next >= 0) _slotsByEntity[entity] = next;
				else _slotsByEntity.Remove(entity);
			}
			else {
				while (cur >= 0) {
					int next = _entityNext[cur];
					if (next == slot) {
						_entityNext[cur] = _entityNext[slot];
						break;
					}
					cur = next;
				}
			}
		}
		_entityNext[slot] = -1;
	}

	private static bool IsActiveEntry(NoitaComponent box, NoitaEntity target)
	{
		if (!box.Enabled || !target.Alive || target.Dying || target is PlayerProxy ||
			target is CastActor { NativeNpc: false })
			return false;
		if (target is CastSampleNode && target.Root is CastActor { ProjectilePartsReady: false })
			return false;
		if (target is NpcProxy && !ProjectileBehaviour.NativeActor(target))
			return false;
		return true;
	}

	private static bool IsConfirmedPlayerHerd(NoitaEntity target)
	{
		if (target is CastSampleNode or NpcProxy || !target.HasGenomeData ||
			target.FastProjectileComponent == null || target.HasChildren ||
			target.First("GameEffectComponent") != null)
			return false;
		if (target.FastGenomeDataComponent is not { } genome)
			return false;
		string raw = genome.S("herd_id", "-1");
		string resolved = target.World?.HerdRelations?.Resolve(raw) ?? raw;
		return resolved == "player";
	}

	private void AddNonPlayerHerd(int slot)
	{
		if (_nonPlayerHerdIndex[slot] >= 0) return;
		_nonPlayerHerdIndex[slot] = _nonPlayerHerdSlots.Count;
		_nonPlayerHerdSlots.Add(slot);
	}

	private void RemoveNonPlayerHerd(int slot)
	{
		int idx = _nonPlayerHerdIndex[slot];
		if (idx < 0) return;
		int lastIdx = _nonPlayerHerdSlots.Count - 1;
		if (idx != lastIdx) {
			int moved = _nonPlayerHerdSlots[lastIdx];
			_nonPlayerHerdSlots[idx] = moved;
			_nonPlayerHerdIndex[moved] = idx;
		}
		_nonPlayerHerdSlots.RemoveAt(lastIdx);
		_nonPlayerHerdIndex[slot] = -1;
	}

	private void UpdateSlot(int slot)
	{
		ref HitboxEntry prev = ref _entries[slot];
		NoitaComponent box = prev.Box;
		NoitaEntity target = box.Entity;
		bool wasActive = prev.Active;
		bool nowActive = target != null && IsActiveEntry(box, target);
		if (!nowActive) {
			if (wasActive) {
				_activeCount--;
				RemoveOversized(slot);
				RemoveNonPlayerHerd(slot);
				if (_slotInBuckets[slot]) UnlinkAllNodes(slot);
				prev = new HitboxEntry(box, target, default, default, active: false);
			}
			return;
		}

		if (IsConfirmedPlayerHerd(target))
			RemoveNonPlayerHerd(slot);
		else
			AddNonPlayerHerd(slot);

		TileRay.HitboxBounds(target, box, out Vector2 min, out Vector2 max);
		if (wasActive && min == prev.Min && max == prev.Max && ReferenceEquals(target, prev.Target))
			return;

		if (!wasActive)
			_activeCount++;
		prev = new HitboxEntry(box, target, min, max, active: true);

		float loX = MathF.Min(min.X, max.X), hiX = MathF.Max(min.X, max.X);
		float loY = MathF.Min(min.Y, max.Y), hiY = MathF.Max(min.Y, max.Y);
		if (!float.IsFinite(loX) || !float.IsFinite(loY) || !float.IsFinite(hiX) || !float.IsFinite(hiY)) {
			if (_slotInBuckets[slot]) UnlinkAllNodes(slot);
			AddOversized(slot);
			return;
		}

		int cx0 = ((int)MathF.Floor(loX)) >> CellShift;
		int cx1 = ((int)MathF.Floor(hiX)) >> CellShift;
		int cy0 = ((int)MathF.Floor(loY)) >> CellShift;
		int cy1 = ((int)MathF.Floor(hiY)) >> CellShift;
		long span = (cx1 - (long)cx0 + 1L) * (cy1 - (long)cy0 + 1L);
		if (span <= 0 || span > MaxBucketSpan) {
			if (_slotInBuckets[slot]) UnlinkAllNodes(slot);
			AddOversized(slot);
			return;
		}

		RemoveOversized(slot);
		if (_slotInBuckets[slot] && _slotCx0[slot] == cx0 && _slotCx1[slot] == cx1 &&
			_slotCy0[slot] == cy0 && _slotCy1[slot] == cy1)
			return;

		if (_slotInBuckets[slot])
			UnlinkAllNodes(slot);
		_slotInBuckets[slot] = true;
		_slotCx0[slot] = cx0;
		_slotCx1[slot] = cx1;
		_slotCy0[slot] = cy0;
		_slotCy1[slot] = cy1;
		for (int cy = cy0; cy <= cy1; cy++) {
			for (int cx = cx0; cx <= cx1; cx++)
				InsertBucketNode(cx, cy, slot);
		}
	}

	private void AddOversized(int slot)
	{
		if (_oversizedIndex[slot] >= 0) return;
		_oversizedIndex[slot] = _oversized.Count;
		_oversized.Add(slot);
	}

	private void RemoveOversized(int slot)
	{
		int idx = _oversizedIndex[slot];
		if (idx < 0) return;
		int lastIdx = _oversized.Count - 1;
		if (idx != lastIdx) {
			int moved = _oversized[lastIdx];
			_oversized[idx] = moved;
			_oversizedIndex[moved] = idx;
		}
		_oversized.RemoveAt(lastIdx);
		_oversizedIndex[slot] = -1;
	}

	private void InsertBucketNode(int cx, int cy, int slot)
	{
		if ((_occupiedBuckets + 1) * 2 > _bucketStamp.Length)
			RehashBuckets();
		int node;
		if (_freeNodeHead >= 0) {
			node = _freeNodeHead;
			_freeNodeHead = _nodeNext[node];
		}
		else {
			if (_nodeHighWater == _nodeSlot.Length) {
				int nextCap = _nodeSlot.Length * 2;
				Array.Resize(ref _nodeSlot, nextCap);
				Array.Resize(ref _nodeCx, nextCap);
				Array.Resize(ref _nodeCy, nextCap);
				Array.Resize(ref _nodeNext, nextCap);
				Array.Resize(ref _nodePrev, nextCap);
				Array.Resize(ref _nodeSlotNext, nextCap);
			}
			node = _nodeHighWater++;
		}

		int bSlot = FindOrCreateBucket(cx, cy);
		int oldHead = _bucketHead[bSlot];
		_nodeSlot[node] = slot;
		_nodeCx[node] = cx;
		_nodeCy[node] = cy;
		_nodePrev[node] = -1;
		_nodeNext[node] = oldHead;
		if (oldHead >= 0) _nodePrev[oldHead] = node;
		_bucketHead[bSlot] = node;

		_nodeSlotNext[node] = _slotNodeHead[slot];
		_slotNodeHead[slot] = node;
	}

	private void UnlinkAllNodes(int slot)
	{
		int node = _slotNodeHead[slot];
		_slotNodeHead[slot] = -1;
		_slotInBuckets[slot] = false;
		while (node >= 0) {
			int nextForSlot = _nodeSlotNext[node];
			int prev = _nodePrev[node];
			int next = _nodeNext[node];
			if (prev >= 0) {
				_nodeNext[prev] = next;
			}
			else {
				int bSlot = FindBucketSlot(_nodeCx[node], _nodeCy[node]);
				if (bSlot >= 0) {
					_bucketHead[bSlot] = next;
					if (next < 0)
						_nonEmptyBuckets--;
				}
			}
			if (next >= 0)
				_nodePrev[next] = prev;
			_nodeNext[node] = _freeNodeHead;
			_freeNodeHead = node;
			node = nextForSlot;
		}
	}

	private void EnsureOrderCapacity(int needed)
	{
		if (_orderedSlots.Length >= needed) return;
		int cap = (int)BitOperations.RoundUpToPowerOf2((uint)needed);
		Array.Resize(ref _orderedSlots, cap);
		Array.Resize(ref _prevSlots, cap);
	}

	private void EnsureSlotCapacity(int needed)
	{
		if (_entries.Length >= needed) return;
		int cap = (int)BitOperations.RoundUpToPowerOf2((uint)needed);
		Array.Resize(ref _entries, cap);
		Array.Resize(ref _slotEntity, cap);
		Array.Resize(ref _order, cap);
		Array.Resize(ref _slotSyncStamp, cap);
		Array.Resize(ref _slotUpdateStamp, cap);
		Array.Resize(ref _seenStamp, cap);
		Array.Resize(ref _entityNext, cap);
		Array.Resize(ref _hostProxyIndex, cap);
		Array.Resize(ref _oversizedIndex, cap);
		Array.Resize(ref _nonPlayerHerdIndex, cap);
		Array.Resize(ref _slotNodeHead, cap);
		Array.Resize(ref _slotCx0, cap);
		Array.Resize(ref _slotCx1, cap);
		Array.Resize(ref _slotCy0, cap);
		Array.Resize(ref _slotCy1, cap);
		Array.Resize(ref _slotInBuckets, cap);
	}

	private void RehashBuckets()
	{
		int oldCap = _bucketStamp.Length;
		int newCap = _nonEmptyBuckets * 2 > oldCap ? oldCap * 2 : oldCap;
		int oldBuild = _buildStamp;
		int[] oldStamp, oldX, oldY, oldHead;
		if (newCap != oldCap) {
			oldStamp = _bucketStamp;
			oldX = _bucketX;
			oldY = _bucketY;
			oldHead = _bucketHead;
			_bucketMask = newCap - 1;
			_bucketStamp = new int[newCap];
			_bucketX = new int[newCap];
			_bucketY = new int[newCap];
			_bucketHead = new int[newCap];
			if (++_buildStamp <= 0)
				_buildStamp = 1;
		}
		else {
			if (_altStamp == null || _altStamp.Length != oldCap) {
				_altStamp = new int[oldCap];
				_altX = new int[oldCap];
				_altY = new int[oldCap];
				_altHead = new int[oldCap];
			}
			(_bucketStamp, _altStamp) = (_altStamp, _bucketStamp);
			(_bucketX, _altX) = (_altX, _bucketX);
			(_bucketY, _altY) = (_altY, _bucketY);
			(_bucketHead, _altHead) = (_altHead, _bucketHead);
			oldStamp = _altStamp;
			oldX = _altX;
			oldY = _altY;
			oldHead = _altHead;
			if (++_buildStamp <= 0) {
				Array.Clear(_bucketStamp);
				_buildStamp = 1;
			}
		}

		int newBuild = _buildStamp;
		int mask = _bucketMask;
		int copied = 0;
		for (int i = 0; i < oldCap; i++) {
			if (oldStamp[i] != oldBuild || oldHead[i] < 0) continue;
			int cx = oldX[i], cy = oldY[i];
			int slot = HashBucket(cx, cy) & mask;
			while (_bucketStamp[slot] == newBuild)
				slot = (slot + 1) & mask;
			_bucketStamp[slot] = newBuild;
			_bucketX[slot] = cx;
			_bucketY[slot] = cy;
			_bucketHead[slot] = oldHead[i];
			copied++;
		}
		_occupiedBuckets = copied;
		_nonEmptyBuckets = copied;
	}

	private static int HashBucket(int cx, int cy)
	{
		unchecked {
			uint h = (uint)cx * 0x9E3779B1u ^ (uint)cy * 0x85EBCA77u;
			return (int)(h ^ (h >> 16));
		}
	}

	private int FindOrCreateBucket(int cx, int cy)
	{
		int mask = _bucketMask, stamp = _buildStamp;
		int slot = HashBucket(cx, cy) & mask;
		while (_bucketStamp[slot] == stamp) {
			if (_bucketX[slot] == cx && _bucketY[slot] == cy) {
				if (_bucketHead[slot] < 0)
					_nonEmptyBuckets++;
				return slot;
			}
			slot = (slot + 1) & mask;
		}
		_bucketStamp[slot] = stamp;
		_bucketX[slot] = cx;
		_bucketY[slot] = cy;
		_bucketHead[slot] = -1;
		_occupiedBuckets++;
		_nonEmptyBuckets++;
		return slot;
	}

	private int FindBucketSlot(int cx, int cy)
	{
		int mask = _bucketMask, stamp = _buildStamp;
		int slot = HashBucket(cx, cy) & mask;
		while (_bucketStamp[slot] == stamp) {
			if (_bucketX[slot] == cx && _bucketY[slot] == cy)
				return slot;
			slot = (slot + 1) & mask;
		}
		return -1;
	}

	private int FindBucket(int cx, int cy)
	{
		int slot = FindBucketSlot(cx, cy);
		return slot >= 0 ? _bucketHead[slot] : -1;
	}

	/// <summary>
	/// Populates <paramref name="candidates"/> with matching registration indices in ascending <see cref="EntityWorld.Hitboxes"/> order.
	/// Returns false when the query span is too wide and the caller should scan <c>0..Count-1</c> linearly.
	/// </summary>
	internal bool Query(Vector2 low, Vector2 high, List<int> candidates, bool sort = true)
	{
		candidates.Clear();
		if (_activeCount == 0)
			return true;
		if (!float.IsFinite(low.X) || !float.IsFinite(low.Y) || !float.IsFinite(high.X) || !float.IsFinite(high.Y))
			return false;

		int cx0 = ((int)MathF.Floor(low.X)) >> CellShift;
		int cx1 = ((int)MathF.Floor(high.X)) >> CellShift;
		int cy0 = ((int)MathF.Floor(low.Y)) >> CellShift;
		int cy1 = ((int)MathF.Floor(high.Y)) >> CellShift;
		long span = (cx1 - (long)cx0 + 1L) * (cy1 - (long)cy0 + 1L);
		if (span <= 0 || span > MaxBucketSpan)
			return false;

		if (cx0 == cx1 && cy0 == cy1 && _oversized.Count == 0) {
			int head = FindBucket(cx0, cy0);
			if (head < 0)
				return true;
			for (int node = head; node >= 0; node = _nodeNext[node])
				candidates.Add(_order[_nodeSlot[node]]);
			if (sort && candidates.Count > 1)
				candidates.Sort();
			return true;
		}

		if (++_queryStamp <= 0) {
			Array.Clear(_seenStamp, 0, _slotHighWater);
			_queryStamp = 1;
		}
		int qStamp = _queryStamp;
		for (int i = 0; i < _oversized.Count; i++) {
			int slot = _oversized[i];
			_seenStamp[slot] = qStamp;
			candidates.Add(_order[slot]);
		}
		for (int cy = cy0; cy <= cy1; cy++) {
			for (int cx = cx0; cx <= cx1; cx++) {
				for (int node = FindBucket(cx, cy); node >= 0; node = _nodeNext[node]) {
					int slot = _nodeSlot[node];
					if (_seenStamp[slot] == qStamp) continue;
					_seenStamp[slot] = qStamp;
					candidates.Add(_order[slot]);
				}
			}
		}
		if (sort && candidates.Count > 1)
			candidates.Sort();
		return true;
	}

	/// <summary>Thread-safe read-only spatial query using caller-owned stamp and candidate scratch buffers.</summary>
	internal bool QueryThreadSafe(Vector2 low, Vector2 high, ref int[] seenStamp, ref int queryStamp, List<int> candidates, bool sort = true)
	{
		candidates.Clear();
		if (_activeCount == 0)
			return true;
		if (!float.IsFinite(low.X) || !float.IsFinite(low.Y) || !float.IsFinite(high.X) || !float.IsFinite(high.Y))
			return false;

		int cx0 = ((int)MathF.Floor(low.X)) >> CellShift;
		int cx1 = ((int)MathF.Floor(high.X)) >> CellShift;
		int cy0 = ((int)MathF.Floor(low.Y)) >> CellShift;
		int cy1 = ((int)MathF.Floor(high.Y)) >> CellShift;
		long span = (cx1 - (long)cx0 + 1L) * (cy1 - (long)cy0 + 1L);
		if (span <= 0 || span > MaxBucketSpan)
			return false;

		if (cx0 == cx1 && cy0 == cy1 && _oversized.Count == 0) {
			int head = FindBucket(cx0, cy0);
			if (head < 0)
				return true;
			for (int node = head; node >= 0; node = _nodeNext[node])
				candidates.Add(_order[_nodeSlot[node]]);
			if (sort && candidates.Count > 1)
				candidates.Sort();
			return true;
		}

		int needed = _slotHighWater;
		if (seenStamp == null || seenStamp.Length < needed) {
			seenStamp = new int[Math.Max(_entries.Length, needed)];
			queryStamp = 0;
		}
		if (++queryStamp <= 0) {
			Array.Clear(seenStamp, 0, needed);
			queryStamp = 1;
		}
		int qStamp = queryStamp;
		for (int i = 0; i < _oversized.Count; i++) {
			int slot = _oversized[i];
			seenStamp[slot] = qStamp;
			candidates.Add(_order[slot]);
		}
		for (int cy = cy0; cy <= cy1; cy++) {
			for (int cx = cx0; cx <= cx1; cx++) {
				for (int node = FindBucket(cx, cy); node >= 0; node = _nodeNext[node]) {
					int slot = _nodeSlot[node];
					if (seenStamp[slot] == qStamp) continue;
					seenStamp[slot] = qStamp;
					candidates.Add(_order[slot]);
				}
			}
		}
		if (sort && candidates.Count > 1)
			candidates.Sort();
		return true;
	}
}
