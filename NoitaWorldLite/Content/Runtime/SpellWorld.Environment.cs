using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using Terraria;

namespace NoitaWorld.Content.Runtime;

public abstract partial class SpellWorld
{
	public override void InflictDamage(NoitaEntity target, float amount, string damageType, string description, NoitaEntity responsible,
		float impulseX = 0, float impulseY = 0, float? x = null, float? y = null)
	{
		if (target == null) return;
		var blow = new Damage.Blow(new Vector2(impulseX, impulseY), 1, 1, new Vector2(x ?? target.X, y ?? target.Y));
		if (amount > 0) { NativeDamage.Script(target, amount, damageType, responsible, description, blow); return; }
		Damage.Apply(target, amount * Balance.NoitaDamageUnit, responsible, Vector2.Zero, crit: false, healing: amount < 0, damageType: damageType, blow: blow, cause: description);
	}

	/// <summary>
	/// On Noita ground its biome's name; on Terraria's, the Noita biome its Terraria biome stands for (snow → snowy
	/// depths, jungle → underground jungle, sand → desert or sand cave, glowing mushrooms → fungal caverns, crimson/corruption → meat
	/// realm, the surface → hills, the rest → mines).
	/// </summary>
	public override string BiomeNameAt(float x, float y)
	{
		Vector2 at = NoitaScale.ToWorld(x, y);
		int i = (int)(at.X / 16), j = (int)(at.Y / 16);
		if (!WorldGen.InWorld(i, j))
			return "";
		byte b = World.NoitaTileData.BiomeAt(i, j);
		string file = b != 0 && b < World.NoitaTileData.Biomes.Count ? World.NoitaTileData.Biomes[b] : World.NoitaZones.FileFor(World.NoitaZones.TerrariaAt(i, j), j);
		return World.NoitaSpawnReplay.NameOf(file);
	}

	public override void Screenshake(float strength, float x, float y)
	{
		if (!(strength > 0f) || !float.IsFinite(strength)) return;
		if (!float.IsNaN(x) || !float.IsNaN(y)) {
			if (float.IsFinite(x) && float.IsFinite(y))
				Cosmetics.Shake(NoitaScale.ToWorld(x, y), strength);
			return;
		}
		// at the camera: every player's own in this world
		if (Main.netMode == Terraria.ID.NetmodeID.SinglePlayer) {
			CameraShake.Add(Main.LocalPlayer.Center, strength);
			return;
		}
		var cameras = CastEvents.Next(CastEventSite.Decoration);
		foreach (Player p in Main.ActivePlayers) {
			using var slot = new CastEvents.Scope(cameras is { } key ? OwnerCastReconciliation.Link(key, key.Child((uint)CastEventSite.Decoration, 0, (uint)p.whoAmI)) : null);
			Cosmetics.Shake(p.Center, strength);
		}
	}

	public override void CreateSpriteForFrames(string file, float x, float y, bool centered, float offsetX, float offsetY, int frames, bool emissive)
	{
		if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(offsetX) || !float.IsFinite(offsetY)) return;
		var at = NoitaScale.ToWorld(x + offsetX, y + offsetY);
		if (!(MathF.Abs(at.X) <= 1e7f && MathF.Abs(at.Y) <= 1e7f)) return;
		var def = SpriteDef.Load(NoitaRuntime.Vfs, file);
		if (def == null)
			return;
		Effects.Add(def, at, Math.Max(1, frames), 0, false, emissive);
	}
	public override IEnumerable<NoitaEntity> InRadiusWithTag(float x, float y, float radius, string tag)
	{
		if (!RawWithTag(tag).GetEnumerator().MoveNext())
			return Array.Empty<NoitaEntity>();
		return InRadiusWithTagIterator(x, y, radius, tag);
	}

	private IEnumerable<NoitaEntity> InRadiusWithTagIterator(float x, float y, float radius, string tag)
	{
		float r2 = radius * radius;
		bool strict = UpdatedEntity?.FilePath == Perks.LitePerkPlayer.RiskyCriticalFile;
		bool isTWorld = this is TWorld;
		bool isPlayerUnit = tag == "player_unit";
		NoitaEntity musician = isPlayerUnit ? LiteSpellAdaptations.InstrumentShooter(UpdatedEntity) : null;
		if (isTWorld && isPlayerUnit && UpdatedEntity is { Host: global::NoitaWorld.Content.Creatures.PhysicsCreature { IsKolmi: true } }) {
			foreach (NoitaEntity e in WithTag(tag)) {
				if (musician != null && e != musician) continue;
				float dx = e.X - x, dy = e.Y - y;
				float distance = dx * dx + dy * dy;
				if (strict ? distance < r2 : distance <= r2)
					yield return e;
			}
			yield break;
		}
		bool hunting = isTWorld && isPlayerUnit && UpdatedEntity?.Root is NpcProxy { Npc: { friendly: false, boss: false } } hunter && !TWorld.IsBoss(hunter);
		foreach (NoitaEntity e in RawWithTag(tag)) {
			if (isTWorld && e is PlayerProxy p) {
				if (!p.Player.active || p.Player.dead || p.Player.ghost) continue;
				if (hunting && p.Player.GetModPlayer<Perks.LitePerkTactics>().Hidden) continue;
			}
			if (musician != null && e != musician) continue;
			float dx = e.X - x, dy = e.Y - y;
			float distance = dx * dx + dy * dy;
			if (strict ? distance < r2 : distance <= r2)
				yield return e;
		}
	}

	private long _homingCenterCacheFrame = long.MinValue;
	private readonly Dictionary<int, (NoitaComponent Hitbox, uint FieldVersion, float ScaleX, float ScaleY, Vector2 Offset)> _homingCenterCache = new();
	private long _lastCenterFrame = long.MinValue;
	private uint _lastCenterHitboxVersion = uint.MaxValue, _lastCenterFv;
	private NoitaEntity _lastCenterTarget;
	private NoitaComponent _lastCenterHitbox;
	private float _lastCenterSx, _lastCenterSy;
	private Vector2 _lastCenterOffset;
	private long _homingQueryFrame = long.MinValue;
	private uint _homingQueryTagVersion = uint.MaxValue, _homingQueryHitboxVersion = uint.MaxValue;
	private NoitaEntity _homingQuerySelf, _homingQueryUpdatedEntity, _homingQueryTarget;
	private Vector2 _homingQueryCenterOffset;
	private float _homingQueryX, _homingQueryY, _homingQueryRadius, _homingQueryTargetX, _homingQueryTargetY;
	private string _homingQueryTag;
	private int _homingQueryWhoShotId;
	private bool _homingQueryRootsOnly;

	private struct SerialHomingCandidate
	{
		internal NoitaEntity Entity;
		internal int Id;
		internal bool IsNpcProxy, IsPlayerProxy;
		internal NoitaComponent Hitbox;
		internal uint HbVer, HbFieldVersion;
		internal float ScaleX, ScaleY;
		internal Vector2 CenterOffset;
	}

	private readonly List<SerialHomingCandidate> _serialHomingTargetSnap = new();
	private readonly List<SerialHomingCandidate> _serialPlayerUnitSnap = new();
	private long _serialHomingSnapFrame = long.MinValue;
	private uint _serialHomingSnapTagVersion = uint.MaxValue;
	private long _serialPlayerUnitSnapFrame = long.MinValue;
	private uint _serialPlayerUnitSnapTagVersion = uint.MaxValue;

	internal Vector2 GetHomingTargetCenterOffset(NoitaEntity target)
	{
		if (target == null)
			return Vector2.Zero;
		long frame = Frame;
		uint hbVer = HitboxVersion;
		float sx = target.ScaleX, sy = target.ScaleY;
		if (_lastCenterFrame == frame &&
			_lastCenterHitboxVersion == hbVer &&
			ReferenceEquals(target, _lastCenterTarget) &&
			_lastCenterSx == sx &&
			_lastCenterSy == sy &&
			(_lastCenterHitbox == null || (!_lastCenterHitbox.HasDirectFieldBagAccess && _lastCenterHitbox.FieldVersion == _lastCenterFv)))
			return _lastCenterOffset;
		if (_homingCenterCacheFrame != frame) {
			_homingCenterCacheFrame = frame;
			_homingCenterCache.Clear();
		}
		NoitaComponent hitbox = target.FastHitboxComponent ?? target.First("HitboxComponent");
		if (hitbox == null) {
			_lastCenterFrame = frame;
			_lastCenterHitboxVersion = hbVer;
			_lastCenterTarget = target;
			_lastCenterHitbox = null;
			_lastCenterSx = sx;
			_lastCenterSy = sy;
			_lastCenterOffset = Vector2.Zero;
			return Vector2.Zero;
		}
		uint fv = hitbox.FieldVersion;
		Vector2 offset;
		if (!hitbox.HasDirectFieldBagAccess &&
			_homingCenterCache.TryGetValue(target.Id, out var cached) &&
			ReferenceEquals(cached.Hitbox, hitbox) &&
			cached.FieldVersion == fv && cached.ScaleX == sx && cached.ScaleY == sy) {
			offset = cached.Offset;
		}
		else {
			offset = new(
				(hitbox.F("aabb_min_x") + hitbox.F("aabb_max_x")) * .5f + hitbox.F("offset.x") * sx,
				(hitbox.F("aabb_min_y") + hitbox.F("aabb_max_y")) * .5f + hitbox.F("offset.y") * sy);
			if (!hitbox.HasDirectFieldBagAccess)
				_homingCenterCache[target.Id] = (hitbox, fv, sx, sy, offset);
		}
		if (!hitbox.HasDirectFieldBagAccess) {
			_lastCenterFrame = frame;
			_lastCenterHitboxVersion = hbVer;
			_lastCenterTarget = target;
			_lastCenterHitbox = hitbox;
			_lastCenterFv = fv;
			_lastCenterSx = sx;
			_lastCenterSy = sy;
			_lastCenterOffset = offset;
		}
		return offset;
	}

	internal readonly struct HomingCandidateSnapshot(
		NoitaEntity entity,
		int id,
		float x,
		float y,
		int width,
		int height,
		bool active,
		int team,
		Vector2 centerOffset,
		bool hasParent,
		bool isHiddenPlayer,
		bool markedForRemoval)
	{
		internal readonly NoitaEntity Entity = entity;
		internal readonly int Id = id;
		internal readonly float X = x, Y = y;
		internal readonly int Width = width, Height = height;
		internal readonly bool Active = active;
		internal readonly int Team = team;
		internal readonly Vector2 CenterOffset = centerOffset;
		internal readonly bool HasParent = hasParent, IsHiddenPlayer = isHiddenPlayer, MarkedForRemoval = markedForRemoval;
	}

	private readonly List<HomingCandidateSnapshot> _homingTargetSnap = new();
	private readonly List<HomingCandidateSnapshot> _playerUnitSnap = new();
	private readonly Dictionary<int, Vector2> _frozenHomingCenters = new();
	private readonly Dictionary<int, HomingCandidateSnapshot> _frozenHomingTargetsById = new();
	private bool _homingSnapReady;
	private long _homingSnapFrame = long.MinValue;
	private NoitaEntity _frozenSinglePlayer;
	private Vector2 _frozenSinglePlayerOffset;

	private HomingCandidateSnapshot CreateFrozenSnapshot(NoitaEntity e, Vector2 offset, bool active, bool isHiddenPlayer)
	{
		int width = 0, height = 0, team = 0;
		if (e is PlayerProxy pp) {
			width = pp.Player.width;
			height = pp.Player.height;
			team = pp.Player.team;
		}
		else if (e is NpcProxy np) {
			width = np.Npc.width;
			height = np.Npc.height;
		}
		else if ((e.FastHitboxComponent ?? e.First("HitboxComponent")) is { } hb) {
			hb.GetLocalHitboxBounds(out _, out float minX, out float minY, out float maxX, out float maxY);
			width = (int)MathF.Ceiling(maxX - minX);
			height = (int)MathF.Ceiling(maxY - minY);
		}
		return new HomingCandidateSnapshot(e, e.Id, e.X, e.Y, width, height, active, team, offset, e.Parent != null, isHiddenPlayer, IsMarkedForRemoval(e));
	}

	internal void PrepareHomingFrameSnapshot()
	{
		_homingSnapReady = false;
		_homingTargetSnap.Clear();
		_playerUnitSnap.Clear();
		_frozenHomingCenters.Clear();
		_frozenHomingTargetsById.Clear();
		_frozenSinglePlayer = null;
		_frozenSinglePlayerOffset = Vector2.Zero;
		_homingSnapFrame = Frame;
		bool isTWorld = this is TWorld;

		var homingEnum = RawWithTag("homing_target").GetEnumerator();
		while (homingEnum.MoveNext()) {
			NoitaEntity e = homingEnum.Current;
			if (!e.Alive) continue;
			if (e is NpcProxy np && (np.Npc.friendly || np.Npc.dontTakeDamage)) continue;
			if (isTWorld && e is PlayerProxy p && (!p.Player.active || p.Player.dead || p.Player.ghost)) continue;
			e.EnsureComponentCache();
			Vector2 offset = GetHomingTargetCenterOffset(e);
			_frozenHomingCenters[e.Id] = offset;
			var snap = CreateFrozenSnapshot(e, offset, active: true, isHiddenPlayer: false);
			_homingTargetSnap.Add(snap);
			_frozenHomingTargetsById[e.Id] = snap;
		}

		var playerEnum = RawWithTag("player_unit").GetEnumerator();
		while (playerEnum.MoveNext()) {
			NoitaEntity e = playerEnum.Current;
			if (!e.Alive) continue;
			if (e is NpcProxy np && (np.Npc.friendly || np.Npc.dontTakeDamage)) continue;
			bool hidden = false;
			if (isTWorld && e is PlayerProxy p) {
				if (!p.Player.active || p.Player.dead || p.Player.ghost) continue;
				hidden = p.Player.GetModPlayer<Perks.LitePerkTactics>().Hidden;
			}
			e.EnsureComponentCache();
			Vector2 offset = GetHomingTargetCenterOffset(e);
			_frozenHomingCenters[e.Id] = offset;
			var snap = CreateFrozenSnapshot(e, offset, active: true, isHiddenPlayer: hidden);
			_playerUnitSnap.Add(snap);
			_frozenHomingTargetsById[e.Id] = snap;
		}

		if (this is TWorld tw) {
			foreach (Player p in Main.ActivePlayers) {
				var proxy = tw.PlayerEntity(p);
				if (proxy != null) {
					proxy.EnsureComponentCache();
					if (!_frozenHomingCenters.TryGetValue(proxy.Id, out Vector2 playerOffset)) {
						playerOffset = GetHomingTargetCenterOffset(proxy);
						_frozenHomingCenters[proxy.Id] = playerOffset;
					}
					if (!_frozenHomingTargetsById.ContainsKey(proxy.Id)) {
						bool active = proxy.Alive && p.active && !p.dead && !p.ghost && !IsMarkedForRemoval(proxy);
						bool hidden = p.GetModPlayer<Perks.LitePerkTactics>().Hidden;
						_frozenHomingTargetsById[proxy.Id] = CreateFrozenSnapshot(proxy, playerOffset, active, hidden);
					}
					if (_frozenSinglePlayer == null) {
						_frozenSinglePlayer = proxy;
						_frozenSinglePlayerOffset = playerOffset;
					}
				}
			}
		}
		_homingSnapReady = true;
	}

	internal void FreezeHomingDirectTarget(NoitaEntity target)
	{
		if (!_homingSnapReady || _homingSnapFrame != Frame || target == null || _frozenHomingTargetsById.ContainsKey(target.Id))
			return;
		target.EnsureComponentCache();
		if (!_frozenHomingCenters.TryGetValue(target.Id, out Vector2 offset)) {
			offset = GetHomingTargetCenterOffset(target);
			_frozenHomingCenters[target.Id] = offset;
		}
		bool active = target.Alive && !IsMarkedForRemoval(target);
		if (this is TWorld && target is PlayerProxy p)
			active &= p.Player.active && !p.Player.dead && !p.Player.ghost;
		_frozenHomingTargetsById[target.Id] = CreateFrozenSnapshot(target, offset, active, isHiddenPlayer: false);
	}

	internal bool TryGetFrozenHomingTarget(int targetId, out HomingCandidateSnapshot snapshot)
	{
		if (_homingSnapReady && _homingSnapFrame == Frame && targetId != 0)
			return _frozenHomingTargetsById.TryGetValue(targetId, out snapshot);
		snapshot = default;
		return false;
	}

	internal bool HasFrozenHomingCenterOffset(NoitaEntity target) =>
		_homingSnapReady && _homingSnapFrame == Frame && target != null &&
		(ReferenceEquals(target, _frozenSinglePlayer) || _frozenHomingCenters.ContainsKey(target.Id));

	internal bool TryGetFrozenHomingCenterOffset(NoitaEntity target, out Vector2 offset)
	{
		if (_homingSnapReady && _homingSnapFrame == Frame && target != null) {
			if (ReferenceEquals(target, _frozenSinglePlayer)) {
				offset = _frozenSinglePlayerOffset;
				return true;
			}
			if (_frozenHomingCenters.TryGetValue(target.Id, out offset))
				return true;
		}
		offset = Vector2.Zero;
		return false;
	}

	internal bool TryFindClosestHomingTargetReadOnly(NoitaEntity self, float x, float y, float radius, string tag, int whoShotId, bool rootsOnly,
		out NoitaEntity best, out Vector2 centerOffset)
	{
		if (!TryFindClosestHomingTargetReadOnly(self, x, y, radius, tag, whoShotId, rootsOnly, out HomingCandidateSnapshot snap)) {
			best = null;
			centerOffset = Vector2.Zero;
			return false;
		}
		best = snap.Entity;
		centerOffset = snap.CenterOffset;
		return true;
	}

	internal bool TryFindClosestHomingTargetReadOnly(NoitaEntity self, float x, float y, float radius, string tag, int whoShotId, bool rootsOnly,
		out HomingCandidateSnapshot bestSnapshot)
	{
		bestSnapshot = default;
		if (!_homingSnapReady || _homingSnapFrame != Frame || self.FilePath == Perks.LitePerkPlayer.RiskyCriticalFile)
			return false;
		bool isPlayerUnit = tag == "player_unit";
		if (!isPlayerUnit && tag != "homing_target")
			return false;
		if (isPlayerUnit && LiteSpellAdaptations.InstrumentShooter(self) != null)
			return false;
		var list = isPlayerUnit ? _playerUnitSnap : _homingTargetSnap;
		if (list.Count == 0)
			return true;
		bool hunting = this is TWorld && isPlayerUnit && self.Root is NpcProxy { Npc: { friendly: false, boss: false } } hunter && !TWorld.IsBoss(hunter);
		float r2 = radius * radius;
		float bestDistSq = float.PositiveInfinity;
		for (int i = 0; i < list.Count; i++) {
			ref readonly var snap = ref System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list)[i];
			if (whoShotId != 0 && snap.Id == whoShotId && !snap.MarkedForRemoval) continue;
			if (rootsOnly && snap.HasParent) continue;
			if (hunting && snap.IsHiddenPlayer) continue;
			float dx = snap.X - x, dy = snap.Y - y;
			float distSq = dx * dx + dy * dy;
			if (!(distSq <= r2)) continue;
			if (bestSnapshot.Entity == null || distSq < bestDistSq) {
				bestSnapshot = snap;
				bestDistSq = distSq;
			}
		}
		return true;
	}

	private List<SerialHomingCandidate> GetSerialHomingCandidates(long frame, uint tagVer, uint hbVer, bool isTWorld, bool isPlayerUnit)
	{
		ref long snapFrame = ref (isPlayerUnit ? ref _serialPlayerUnitSnapFrame : ref _serialHomingSnapFrame);
		ref uint snapTagVer = ref (isPlayerUnit ? ref _serialPlayerUnitSnapTagVersion : ref _serialHomingSnapTagVersion);
		List<SerialHomingCandidate> list = isPlayerUnit ? _serialPlayerUnitSnap : _serialHomingTargetSnap;
		if (snapFrame == frame && snapTagVer == tagVer)
			return list;
		snapFrame = frame;
		snapTagVer = tagVer;
		list.Clear();
		var enumerator = RawWithTag(isPlayerUnit ? "player_unit" : "homing_target").GetEnumerator();
		while (enumerator.MoveNext()) {
			NoitaEntity e = enumerator.Current;
			if (!e.Alive) continue;
			NoitaComponent hb = e.FastHitboxComponent ?? e.First("HitboxComponent");
			Vector2 offset = hb != null ? GetHomingTargetCenterOffset(e) : Vector2.Zero;
			list.Add(new SerialHomingCandidate {
				Entity = e,
				Id = e.Id,
				IsNpcProxy = e is NpcProxy,
				IsPlayerProxy = isTWorld && e is PlayerProxy,
				Hitbox = hb,
				HbVer = hbVer,
				HbFieldVersion = hb?.FieldVersion ?? 0u,
				ScaleX = e.ScaleX,
				ScaleY = e.ScaleY,
				CenterOffset = offset,
			});
		}
		return list;
	}

	internal NoitaEntity FindClosestHomingTarget(NoitaEntity self, float x, float y, float radius, string tag, int whoShotId, bool rootsOnly, out Vector2 centerOffset)
	{
		long frame = Frame;
		uint tagVer = TagVersion, hbVer = HitboxVersion;
		if (_homingQueryFrame == frame &&
			_homingQueryTagVersion == tagVer &&
			_homingQueryHitboxVersion == hbVer &&
			ReferenceEquals(_homingQuerySelf, self) &&
			ReferenceEquals(_homingQueryUpdatedEntity, UpdatedEntity) &&
			_homingQueryX == x &&
			_homingQueryY == y &&
			_homingQueryRadius == radius &&
			_homingQueryWhoShotId == whoShotId &&
			_homingQueryRootsOnly == rootsOnly &&
			string.Equals(_homingQueryTag, tag, StringComparison.Ordinal) &&
			(_homingQueryTarget == null || (_homingQueryTarget.Alive && !IsMarkedForRemoval(_homingQueryTarget) && _homingQueryTarget.X == _homingQueryTargetX && _homingQueryTarget.Y == _homingQueryTargetY))) {
			centerOffset = _homingQueryCenterOffset;
			return _homingQueryTarget;
		}

		bool isTWorld = this is TWorld;
		bool isPlayerUnit = tag == "player_unit";
		bool isHomingTarget = !isPlayerUnit && tag == "homing_target";
		NoitaEntity best = null;
		Vector2 bestOffset = Vector2.Zero;
		bool hasBestOffset = false;

		if (isHomingTarget || isPlayerUnit) {
			List<SerialHomingCandidate> list = GetSerialHomingCandidates(frame, tagVer, hbVer, isTWorld, isPlayerUnit);
			if (list.Count != 0) {
				float r2 = radius * radius;
				bool strict = UpdatedEntity?.FilePath == Perks.LitePerkPlayer.RiskyCriticalFile;
				NoitaEntity musician = isPlayerUnit ? LiteSpellAdaptations.InstrumentShooter(UpdatedEntity) : null;
				bool hunting = isTWorld && isPlayerUnit && UpdatedEntity?.Root is NpcProxy { Npc: { friendly: false, boss: false } } hunter && !TWorld.IsBoss(hunter);
				bool hasMarked = _markedForRemoval.Count != 0;
				float bestDistSq = float.PositiveInfinity;
				int bestIndex = -1;
				var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list);
				for (int i = 0; i < span.Length; i++) {
					ref readonly var cand = ref span[i];
					NoitaEntity e = cand.Entity;
					if (!e.Alive) continue;
					if (whoShotId != 0 && cand.Id == whoShotId && (!hasMarked || !IsMarkedForRemoval(e))) continue;
					if (rootsOnly && e.Parent != null) continue;
					if (cand.IsNpcProxy) {
						var np = (NpcProxy)e;
						if (np.Npc.friendly || np.Npc.dontTakeDamage) continue;
					}
					if (cand.IsPlayerProxy) {
						var p = (PlayerProxy)e;
						if (!p.Player.active || p.Player.dead || p.Player.ghost) continue;
						if (hunting && p.Player.GetModPlayer<Perks.LitePerkTactics>().Hidden) continue;
					}
					if (musician != null && e != musician) continue;
					float dx = e.X - x, dy = e.Y - y;
					float distSq = dx * dx + dy * dy;
					if (!(strict ? distSq < r2 : distSq <= r2)) continue;
					if (best == null || distSq < bestDistSq) {
						best = e;
						bestDistSq = distSq;
						bestIndex = i;
					}
				}
				if (best != null) {
					ref var bestCand = ref span[bestIndex];
					NoitaComponent hb = bestCand.Hitbox;
					if (bestCand.HbVer == hbVer ||
						(hb == null ? best.FastHitboxComponent == null : !hb.HasDirectFieldBagAccess && hb.FieldVersion == bestCand.HbFieldVersion && bestCand.ScaleX == best.ScaleX && bestCand.ScaleY == best.ScaleY && ReferenceEquals(best.FastHitboxComponent, hb))) {
						bestOffset = bestCand.CenterOffset;
					}
					else {
						bestOffset = GetHomingTargetCenterOffset(best);
						bestCand.Hitbox = best.FastHitboxComponent ?? best.First("HitboxComponent");
						bestCand.HbVer = hbVer;
						bestCand.HbFieldVersion = bestCand.Hitbox?.FieldVersion ?? 0u;
						bestCand.ScaleX = best.ScaleX;
						bestCand.ScaleY = best.ScaleY;
						bestCand.CenterOffset = bestOffset;
					}
					hasBestOffset = true;
				}
			}
		}
		else {
			var enumerator = RawWithTag(tag).GetEnumerator();
			if (enumerator.MoveNext()) {
				float r2 = radius * radius;
				bool strict = UpdatedEntity?.FilePath == Perks.LitePerkPlayer.RiskyCriticalFile;
				bool hasMarked = _markedForRemoval.Count != 0;
				float bestDistSq = float.PositiveInfinity;
				do {
					NoitaEntity e = enumerator.Current;
					if (!e.Alive) continue;
					if (whoShotId != 0 && e.Id == whoShotId && (!hasMarked || !IsMarkedForRemoval(e))) continue;
					if (rootsOnly && e.Parent != null) continue;
					if (e is NpcProxy np && (np.Npc.friendly || np.Npc.dontTakeDamage)) continue;
					if (isTWorld && e is PlayerProxy p && (!p.Player.active || p.Player.dead || p.Player.ghost)) continue;
					float dx = e.X - x, dy = e.Y - y;
					float distSq = dx * dx + dy * dy;
					if (!(strict ? distSq < r2 : distSq <= r2)) continue;
					if (best == null || distSq < bestDistSq) {
						best = e;
						bestDistSq = distSq;
					}
				} while (enumerator.MoveNext());
			}
		}

		_homingQueryFrame = frame;
		_homingQueryTagVersion = tagVer;
		_homingQueryHitboxVersion = hbVer;
		_homingQuerySelf = self;
		_homingQueryUpdatedEntity = UpdatedEntity;
		_homingQueryX = x;
		_homingQueryY = y;
		_homingQueryRadius = radius;
		_homingQueryTag = tag;
		_homingQueryWhoShotId = whoShotId;
		_homingQueryRootsOnly = rootsOnly;
		_homingQueryTarget = best;
		if (best != null) {
			_homingQueryTargetX = best.X;
			_homingQueryTargetY = best.Y;
		}
		else {
			_homingQueryTargetX = 0f;
			_homingQueryTargetY = 0f;
		}
		centerOffset = _homingQueryCenterOffset = best == null ? Vector2.Zero : (hasBestOffset ? bestOffset : GetHomingTargetCenterOffset(best));
		return best;
	}
}
