using NoitaWorld.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Content.World;
using Terraria;
using Terraria.Audio;
using Terraria.Graphics.CameraModifiers;
using Terraria.ID;
using BitOperations = System.Numerics.BitOperations;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// Noita ConfigExplosion (config_explosion sub-object) executed in Terraria. Absent fields take ConfigExplosion's
/// defaults (noita.wiki.gg Documentation: ConfigExplosion): damage 5, radius 20, ray_energy 20000, sparks 7-20...
/// </summary>
public static partial class Explosion
{
	private static bool _realSparksNoted;

	// The native pass writes the radial impulse and the recipient's origin into its damage message.
	internal readonly record struct HitImpulse(Vector2 Origin, float Radius, float Min, float Max, float Multiplier)
	{
		public Damage.Blow At(Vector2 at)
		{
			Vector2 delta = at - Origin;
			float distance = delta.Length();
			float proximity = Radius == 0 ? 1 : Math.Clamp(1 - distance / Radius, 0, 1);
			float power = (Min + (Max - Min) * proximity) * Multiplier;
			Vector2 impulse = distance > 0 ? delta / distance * power * NoitaScale.TicksPerSecondSquaredF : Vector2.Zero;
			return new Damage.Blow(impulse, 1, 1, at) { IncludesExplosion = true };
		}
	}

	public const string DefaultSprite = "data/particles/explosion_032.xml";

	public static int TilesDestroyed, TilesBitten;
	private sealed class BlastRequest
	{
		[ThreadStatic] private static Stack<BlastRequest> t_pool;

		public float X, Y, DamageScale, ExtraRadius, ExtraDamage;
		public int DurabilityBonus;
		public bool DontDamageShooter, DamageAllowed, Environment, RetireSourceRoot, TerminalBoxHeat;
		public byte Origin;
		public string ObjectName;
		public NoitaComponent Config, ElectricComponent;
		public NoitaEntity Source, AuthoredOwner;
		public Guid ElectricRoot;
		public CastEventKey? Event;

		private NoitaComponent _projAuthoredCopy, _expAuthoredCopy;
		private NoitaComponent _projMutableCopy, _expMutableCopy;
		private Dictionary<string, object> _projFields, _expFields;
		private string _projMutableObj, _expMutableObj;

		public static BlastRequest Acquire(float x, float y, NoitaComponent cfg, string obj, NoitaEntity source, float damageScale,
			float extraRadius, float extraDamage, int durabilityBonus, bool dontDamageShooter, byte origin, bool damageAllowed,
			bool environment, bool retireSourceRoot = false, Guid electricRoot = default, NoitaComponent electricComponent = null,
			bool terminalBoxHeat = false, CastEventKey? eventKey = null, NoitaEntity authoredOwner = null)
		{
			var pool = t_pool ??= new Stack<BlastRequest>();
			var req = pool.Count > 0 ? pool.Pop() : new BlastRequest();
			req.X = x; req.Y = y; req.ObjectName = obj; req.Source = source; req.DamageScale = damageScale;
			req.ExtraRadius = extraRadius; req.ExtraDamage = extraDamage; req.DurabilityBonus = durabilityBonus;
			req.DontDamageShooter = dontDamageShooter; req.Origin = origin; req.DamageAllowed = damageAllowed;
			req.Environment = environment; req.RetireSourceRoot = retireSourceRoot; req.ElectricRoot = electricRoot;
			req.ElectricComponent = electricComponent; req.TerminalBoxHeat = terminalBoxHeat; req.Event = eventKey;
			req.AuthoredOwner = authoredOwner;
			req.Config = req.CopyConfigPooled(cfg, obj);
			return req;
		}

		public static void Release(BlastRequest req)
		{
			if (req == null) return;
			req.Config = null;
			req.Source = null;
			req.ElectricComponent = null;
			req.AuthoredOwner = null;
			req.ObjectName = null;
			req.Event = null;
			req._projFields?.Clear();
			req._expFields?.Clear();
			var pool = t_pool ??= new Stack<BlastRequest>();
			if (pool.Count < 128) pool.Push(req);
		}

		private NoitaComponent CopyConfigPooled(NoitaComponent cfg, string obj)
		{
			string typeName = cfg.TypeName;
			bool hasFields = cfg.TryPeekObject(obj, out var fields, out bool immutableAuthored);
			if (!hasFields) {
				if (typeName == "ProjectileComponent") {
					if (_projMutableCopy == null) _projMutableCopy = new NoitaComponent("ProjectileComponent");
					else if (_projMutableObj != null) { _projMutableCopy.Objects.Clear(); _projMutableObj = null; }
					return _projMutableCopy;
				}
				if (typeName == "ExplosionComponent") {
					if (_expMutableCopy == null) _expMutableCopy = new NoitaComponent("ExplosionComponent");
					else if (_expMutableObj != null) { _expMutableCopy.Objects.Clear(); _expMutableObj = null; }
					return _expMutableCopy;
				}
				return new NoitaComponent(typeName);
			}
			if (immutableAuthored && cfg.TryGetSingleAuthoredObjectMap(obj) is { } single) {
				if (typeName == "ProjectileComponent") {
					var copy = _projAuthoredCopy ??= new NoitaComponent("ProjectileComponent");
					copy.SeedAuthoredObjects(single);
					return copy;
				}
				if (typeName == "ExplosionComponent") {
					var copy = _expAuthoredCopy ??= new NoitaComponent("ExplosionComponent");
					copy.SeedAuthoredObjects(single);
					return copy;
				}
			}
			if (typeName == "ProjectileComponent") {
				var copy = _projMutableCopy ??= new NoitaComponent("ProjectileComponent");
				var bag = _projFields ??= new Dictionary<string, object>(StringComparer.Ordinal);
				bag.Clear();
				foreach (var kv in fields) bag[kv.Key] = kv.Value;
				if (_projMutableObj != obj) {
					if (_projMutableObj != null) copy.Objects.Clear();
					copy.Objects[obj] = bag;
					_projMutableObj = obj;
				}
				return copy;
			}
			if (typeName == "ExplosionComponent") {
				var copy = _expMutableCopy ??= new NoitaComponent("ExplosionComponent");
				var bag = _expFields ??= new Dictionary<string, object>(StringComparer.Ordinal);
				bag.Clear();
				foreach (var kv in fields) bag[kv.Key] = kv.Value;
				if (_expMutableObj != obj) {
					if (_expMutableObj != null) copy.Objects.Clear();
					copy.Objects[obj] = bag;
					_expMutableObj = obj;
				}
				return copy;
			}
			return CopyConfig(cfg, obj);
		}

		public void Run(EntityWorld world) => Execute(world, X, Y, Config, ObjectName, Source, DamageScale, ExtraRadius,
			ExtraDamage, DurabilityBonus, DontDamageShooter, Origin, DamageAllowed, Environment, RetireSourceRoot, ElectricRoot, TerminalBoxHeat,
			Event, AuthoredOwner);

		public void RunAdmitted(EntityWorld world, out bool retained)
		{
			if (ElectricRoot != Guid.Empty && world is TWorld host && host.ElectricTerminals.ShouldHold) {
				retained = true;
				host.ElectricTerminals.HoldRoot(Source, ElectricComponent, Event, () => {
					try { Run(world); }
					finally { Release(this); }
				});
			}
			else {
				retained = false;
				Run(world);
			}
		}
	}

	private readonly record struct PendingBlast(long Frame, NoitaEntity Source, BlastRequest Blast, int Group, Guid NaturalId,
		bool HoldsCrateDeath = false, Guid ColdCrateId = default, bool Cached = false);
	private sealed class Scheduled
	{
		public const int TimedLimit = 101, CachedLimit = 2;
		public readonly Dictionary<int, long> Groups = new();
		public readonly Dictionary<int, long> NaturalReservations = new();
		public readonly HashSet<int> CrateAffectedGroups = new();
		public readonly List<PendingBlast> Pending = new();
		public readonly Queue<PendingBlast> Cached = new();
		public IEnumerable<PendingBlast> Waiting => Pending.Concat(Cached);
		public float[] ScorchTable;
		public long Frame = long.MinValue;
		public int Executed;
		public int TimedCancellation;
		public void Begin(long frame) { if (Frame != frame) { Frame = frame; Executed = 0; } }
	}
	private static readonly ConditionalWeakTable<EntityWorld, Scheduled> Queues = new();
	internal static bool HasScheduled(EntityWorld world) => Queues.TryGetValue(world, out var queue) &&
		(queue.Pending.Count != 0 || queue.Cached.Count != 0);
	internal static bool HasScheduled(EntityWorld world, CastInputKey input) =>
		Queues.TryGetValue(world, out var queue) && queue.Waiting.Any(p => p.Blast.Event?.Cast == input);
	internal static bool HasPending(NoitaEntity entity) => Queues.TryGetValue(entity.World, out var queue) && queue.Waiting.Any(p => p.Source == entity);
	// The pending row's attribution source may be inherited. Only this crate's admitted death EOD can retain its root.
	internal static bool HasQueuedCrateDeath(NoitaEntity entity) => entity.FilePath == BodyDamage.ExplosiveCrateFile &&
		Queues.TryGetValue(entity.World, out var queue) &&
		queue.Waiting.Any(request => request.HoldsCrateDeath && ReferenceEquals(request.Blast.Source, entity));
	internal static void Clear(EntityWorld world)
	{
		if (world == null || !Queues.TryGetValue(world, out var queue)) return;
		foreach (var item in queue.Waiting) {
			Multiplayer.CastPredictionBridge.ReleaseFuture(item.Blast.Event);
			BlastRequest.Release(item.Blast);
		}
		Queues.Remove(world);
	}
	internal static void Cancel(EntityWorld world, Predicate<NoitaEntity> cancelled, CastInputKey? input = null,
		IReadOnlySet<CastEventKey> events = null)
	{
		if (!Queues.TryGetValue(world, out var queue)) return;
		bool Cancelled(PendingBlast item)
		{
			if (!(input.HasValue && item.Blast.Event?.Cast == input) &&
				!(item.Blast.Event is { } key && events?.Contains(key) == true) && cancelled?.Invoke(item.Source) != true) return false;
			Multiplayer.CastPredictionBridge.ReleaseFuture(item.Blast.Event);
			BlastRequest.Release(item.Blast);
			return true;
		}
		if (queue.Pending.RemoveAll(Cancelled) != 0)
			queue.TimedCancellation++;
		for (int i = queue.Cached.Count; i > 0; i--) {
			PendingBlast pending = queue.Cached.Dequeue();
			if (!Cancelled(pending)) queue.Cached.Enqueue(pending);
		}
	}
	internal static void Tick(EntityWorld world)
	{
		if (world is TWorld host) host.ElectricTerminals.Resume();
		if (!Queues.TryGetValue(world, out var queue)) return;
		queue.Begin(world.Frame);
		// The native pass starts a separate batch. Timed blasts spend its budget before queued zero-delay requests.
		queue.Executed = 0;
		try {
			for (int i = 0; i < queue.Pending.Count && queue.Executed < Scheduled.TimedLimit;) {
				PendingBlast timed = queue.Pending[i];
				if (timed.Frame > world.Frame) { i++; continue; }
				// The native pass fills the released slot with the last timed request and visits that slot again.
				queue.Pending[i] = queue.Pending[^1];
				queue.Pending.RemoveAt(queue.Pending.Count - 1);
				int cancellation = queue.TimedCancellation;
				RunWaiting(world, timed);
				queue.Executed++;
				if (cancellation != queue.TimedCancellation) i = 0;
			}
			for (int slots = Scheduled.CachedLimit - queue.Executed; slots > 0 && queue.Cached.TryDequeue(out var item); slots--) {
				RunWaiting(world, item);
				queue.Executed++;
			}
		}
		finally { queue.Executed = 0; }
	}

	private static void RunWaiting(EntityWorld world, PendingBlast item)
	{
		bool retained = false;
		try {
			if (world is OwnerSpellWorld owner && item.Blast.Event is { } birth &&
				(owner.Waiting(birth.Cast) || OwnerCastReconciliation.Abandoned(birth))) return;
			item.Blast.RunAdmitted(world, out retained);
		}
		catch (Exception error) when (world is OwnerSpellWorld && item.Blast.Event.HasValue) {
			OwnerCastReconciliation.Suspend(item.Blast.Event.Value, error);
		}
		finally {
			Multiplayer.CastPredictionBridge.ReleaseFuture(item.Blast.Event);
			if (!retained) BlastRequest.Release(item.Blast);
		}
	}

	/// <param name="pos">Centre in Noita units.</param>
	/// <param name="cfg">The component holding the config object (ProjectileComponent / ExplosionComponent...).</param>
	/// <param name="obj">Sub-object name, usually "config_explosion".</param>
	public static void Do(EntityWorld world, float x, float y, NoitaComponent cfg, string obj, NoitaEntity source, float damageScale,
		float extraRadius = 0, float extraDamage = 0, int durabilityBonus = 0, bool dontDamageShooter = false) =>
		Admit(world, x, y, cfg, obj, source, damageScale, extraRadius, extraDamage, durabilityBonus, dontDamageShooter, null);

	internal static Action PrepareTerminal(EntityWorld world, float x, float y, NoitaComponent cfg, NoitaEntity source,
		float damageScale, int durabilityBonus, bool dontDamageShooter)
	{
		Action commit = null;
		Admit(world, x, y, cfg, "config_explosion", source, damageScale, 0, 0, durabilityBonus, dontDamageShooter,
			admitted => commit = admitted);
		return commit;
	}

	internal static bool RollDamageProbability(EntityWorld world, float probability)
	{
		// ExplodeOnDamage listeners share.
		if (!(probability > 0)) return false;
		float roll = world is SpellWorld runtime ? runtime.RollEngineUnit() : world.Random.Next(0, 32767) / 32767f;
		return roll <= probability;
	}

	private static void Admit(EntityWorld world, float x, float y, NoitaComponent cfg, string obj, NoitaEntity source,
		float damageScale, float extraRadius, float extraDamage, int durabilityBonus, bool dontDamageShooter, Action<Action> prepare)
	{
		if (world is not OwnerSpellWorld && !Authority.Write()) return;
		// Host projectiles can submit before the first resumed entity tick.
		if (world is TWorld host) NoitaSpawns.RestoreNaturalBlasts(host);
		byte cellSource = Core.Cells.CellOrigin.Flags;
		bool environment = TerrainProtection.FromEnvironment || TerrainProtection.HasEnvironmentTag(source);
		if (environment) cellSource = TerrainProtection.OriginOf(source);
		// The native pass resolves NullDamage before delay/cache selection. Retain this decision even when the source
		// dies or its component changes before a queued blast runs.
		var runtime = world as SpellWorld;
		bool damageAllowed = NullDamageRules.AllowsDamage(source,
			runtime?.EngineDraw ?? (() => world.Random.Next(0, 32767)));
		var eventKey = CastEvents.Next(CastEventSite.Explosion);
		OwnerCastReconciliation.AdmittedBlast(eventKey);
		// The native pass stores the live ExplosionComponent owner's ID before the blast can be queued.
		NoitaEntity authoredOwner = cfg.TypeName == "ExplosionComponent" && source is { Alive: true, Dying: false, DeathSent: false } &&
			(world is not SpellWorld retirement || !retirement.IsMarkedForRemoval(source)) ? source : null;
		// Lightning copies the firing projectile's immediate author into its delayed blast message.
		if (cfg is LightningBehaviour && cfg.Entity?.First<ProjectileBehaviour>(includeDisabled: true) is { } lightning)
			authoredOwner = lightning.DamageSource;
		int a = (int)cfg.OF(obj, "delay.min"), b = (int)cfg.OF(obj, "delay.max");
		// The native pass uses the shared integer range. Fixed bounds do not advance its state.
		int delay = runtime?.RollEngineRange(a, b) ??
			(a == b ? a : Math.Min(a, b) + world.Random.Next(0, 32767) % (Math.Abs(b - a) + 1));
		var queue = Queues.GetValue(world, _ => new Scheduled());
		queue.Begin(world.Frame);
		int group = (int)cfg.OF(obj, "explosion_delay_id", -1);
		bool terminal = source is { DeathSent: true } && source.World == world && cfg.Entity == source &&
			cfg.TypeName == PropBlastComponent && obj == PropBlastConfig && ReferenceEquals(cfg, source.First(PropBlastComponent)) &&
			source.First<MortalBehaviour>() is { Dead: true, Exploding: true };
		Guid coldCrateId = terminal && NaturalPropState.IsExplosiveCrate(source) ? source.PersistentId : Guid.Empty;
		Guid naturalId = NaturalPropBlastId(world, source, cfg, obj);
		Guid electricRoot = terminal && ElectricBoxLive.Owns(source) ? source.PersistentId : Guid.Empty;
		bool terminalBoxHeat = cfg.TypeName == "LightningComponent" && world is TWorld terminalWorld &&
			terminalWorld.ElectricTerminals.OwnsLightning(cfg.Entity);
		// a busy delay group waits for its previous reservation, then advances that reservation by this explosion's
		// delay. A backlog of 91 frames clears the group.
		if (group >= 0) {
			long previous = queue.Groups.GetValueOrDefault(group);
			if (previous < world.Frame) {
				queue.CrateAffectedGroups.Remove(group);
				queue.Groups[group] = world.Frame + delay;
				delay = 0;
			}
			else {
				queue.Groups[group] = previous + delay;
				delay = (int)(previous - world.Frame);
				if (delay >= 91) {
					queue.Groups[group] = 0;
					queue.CrateAffectedGroups.Remove(group);
					delay = 0;
				}
			}
			if (coldCrateId != Guid.Empty && queue.Groups[group] >= world.Frame && queue.Groups[group] != previous)
				queue.CrateAffectedGroups.Add(group);
			if (naturalId != Guid.Empty) queue.NaturalReservations[group] = queue.Groups[group];
		}
		// The native pass puts additional zero-delay requests into the FIFO unless never_cache is set.
		bool cached = delay <= 0 && queue.Executed > 0 && !cfg.OB(obj, "never_cache");
		if (delay > 0 || cached) {
			// Native queues copy the config and position; later script edits or source death do
			// not move or cancel an already requested explosion.
			var pendingBlast = BlastRequest.Acquire(x, y, cfg, obj, source, damageScale, extraRadius, extraDamage,
				durabilityBonus, dontDamageShooter, cellSource, damageAllowed, environment,
				electricRoot: electricRoot, electricComponent: electricRoot == Guid.Empty ? null : cfg, terminalBoxHeat: terminalBoxHeat,
				eventKey: eventKey, authoredOwner: authoredOwner);
			bool holdsCrateDeath = terminal && BodyDamage.HasExplosiveCrateRoot(source);
			var waiting = new PendingBlast(world.Frame + (cached ? 1 : delay), source ?? TerrainProtection.Source, pendingBlast, group,
				naturalId, holdsCrateDeath, coldCrateId, cached);
			if (cached) queue.Cached.Enqueue(waiting);
			else queue.Pending.Add(waiting);
			Multiplayer.CastPredictionBridge.RetainFuture(eventKey);
			return;
		}
		queue.Executed++;
		bool retireSourceRoot = source is { DeathSent: true } && source.World == world && cfg.Entity == source &&
			cfg.TypeName == PropBlastComponent && obj == PropBlastConfig && source.First<MortalBehaviour>() is { Exploding: true };
		if (prepare == null && electricRoot == Guid.Empty) {
			Execute(world, x, y, cfg, obj, source, damageScale, extraRadius, extraDamage, durabilityBonus, dontDamageShooter,
				cellSource, damageAllowed, environment, retireSourceRoot, terminalBoxHeat: terminalBoxHeat, eventKey: eventKey, authoredOwner: authoredOwner);
			return;
		}
		var blast = BlastRequest.Acquire(x, y, cfg, obj, source, damageScale, extraRadius, extraDamage, durabilityBonus,
			dontDamageShooter, cellSource, damageAllowed, environment, retireSourceRoot, electricRoot,
			electricRoot == Guid.Empty ? null : cfg, terminalBoxHeat, eventKey, authoredOwner);
		if (prepare != null) prepare(() => {
			try { blast.Run(world); }
			finally { BlastRequest.Release(blast); }
		});
		else {
			blast.RunAdmitted(world, out bool retained);
			if (!retained) BlastRequest.Release(blast);
		}
	}

	private static NoitaComponent CopyConfig(NoitaComponent cfg, string obj)
	{
		var copy = new NoitaComponent(cfg.TypeName);
		if (cfg.TryPeekObject(obj, out var fields, out bool immutableAuthored)) {
			if (immutableAuthored) {
				var single = cfg.TryGetSingleAuthoredObjectMap(obj);
				copy.SeedAuthoredObjects(single ?? new Dictionary<string, Dictionary<string, object>>(1, StringComparer.Ordinal) { [obj] = fields });
			}
			else {
				copy.Objects[obj] = new Dictionary<string, object>(fields, StringComparer.Ordinal);
			}
		}
		return copy;
	}

	private static Core.Data.NoitaVfs _cachedMagicVfs;
	private static int? _cachedGoreFxProb, _cachedGoreHoleProb, _cachedFallingDirtProb;

	private static float Exposure(NoitaEntity target, float x, float y, float radius, Blast sampled) =>
		ExplosionHitboxes.InRange(target.X - x, target.Y - y, radius)
			? ExplosionHitboxes.Multiplier(target, x, y, radius, sampled) : 0;

	private static void Execute(EntityWorld world, float x, float y, NoitaComponent cfg, string obj, NoitaEntity source, float damageScale,
		float extraRadius, float extraDamage, int durabilityBonus, bool dontDamageShooter, byte cellSource, bool damageAllowed, bool environment,
		bool retireSourceRoot = false, Guid electricRoot = default, bool terminalBoxHeat = false, CastEventKey? eventKey = null,
		NoitaEntity authoredOwner = null)
	{
		// Publish the cut and the material it releases from the same authoritative blast.
		using var execution = new CastEvents.Scope(eventKey, ownsFormalGround: true);
		using var terrainEvent = Multiplayer.TerrainPrediction.BeginAuthoritative(eventKey.GetValueOrDefault());
		var ownerWorld = world as OwnerSpellWorld;
		using var influence = new OwnerCastReconciliation.EffectReads(ownerWorld != null ? eventKey : null);
		if (ownerWorld == null && !Authority.Write()) return;
		if (ownerWorld != null) OwnerCastRuntime.Counters.Explosions++;
		using var cellOrigin = Core.Cells.CellOrigin.Enter(cellSource);
		using var terrainSource = TerrainProtection.Enter(source, environment);
		using var perkBlast = new Perks.LitePerkMatter.BlastScope(source);
		Diagnostics.RuntimeTestHooks.TimedExplosion?.Invoke(world, source);
		float radius = cfg.OF(obj, "explosion_radius", 20) + extraRadius;
		if (!(radius > 0) || !float.IsFinite(radius)) return; // The native pass bypasses the effects and the engine stream.
		float damage = cfg.OF(obj, "damage", 5) + extraDamage;
		Vector2 origin = new(x, y);
		Vector2 center = origin * NoitaScale.Px;
		float worldRadius = radius * NoitaScale.Px;
		TWorld tw = world as TWorld;
		var spells = world as SpellWorld;
		if (retireSourceRoot)
			BodyDamage.RetireDeathBlastRoot(source);

		// The native pass loads children before the first draw in the blast itself.
		string load = cfg.OS(obj, "load_this_entity");
		if (load.Length != 0 && spells != null)
			foreach (string file in load.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
				var child = spells.Spawn(file, x, y, spawned => {
					Damage.InheritDpsOwner(spawned, source);
					TerrainProtection.Inherit(spawned, source);
				});
				if (tw != null) ElectricBoxTerminals.LinkRoot(tw, electricRoot, file, child);
			}

		float[] scorchTable = null;
		int scorchOffset = 0;
		if (spells != null) {
			var schedule = Queues.GetValue(world, _ => new Scheduled());
			// A keyed cast may be the private world's first blast while the server's table
			// is already warm. They use the same immutable table and keep the event cursor.
			scorchTable = eventKey.HasValue ? CellStains.ScorchTable :
				schedule.ScorchTable ??= CellStains.MakeScorchTable(ref spells.MaterialEffectRandom);
			scorchOffset = spells.RollEngine15() % 181;
		}

		string sprite = cfg.OS(obj, "explosion_sprite", DefaultSprite);
		if (sprite.Length > 0 && spells != null) {
			var visual = SpriteDef.Load(NoitaRuntime.Vfs, sprite);
			if (visual != null && !Main.dedServ)
				NoitaRuntime.PrepareTexture1x(visual.ImageFile);
			Vector2 scale = Vector2.One;
			float rotation = 0;
			if (visual != null && cfg.OB(obj, "explosion_sprite_random_rotation", true)) {
				// two independent flips precede the quarter turn.
				scale.X = spells.RollEngine15() % 101 < 50 ? -1f : 1f;
				scale.Y = spells.RollEngine15() % 101 < 50 ? -1f : 1f;
				rotation = (spells.RollEngine15() & 3) * MathHelper.PiOver2;
			}
			// The native pass passes the authored seconds to GTween, or uses the animation duration for zero.
			float seconds = cfg.OF(obj, "explosion_sprite_lifetime", 0);
			if (seconds == 0f && visual?.Get(visual.DefaultAnimation) is { } animation)
				seconds = animation.FrameCount * animation.FrameWait;
			if (!(seconds > 0f)) seconds = 0.05f;
			int lifetime = SpriteParticleLifetime.AuthoredTicks(seconds);
			bool emissive = cfg.OB(obj, "explosion_sprite_emissive");
			// The native pass routes ordinary shaded explosion sprites behind opaque world pixels.
			var layer = emissive ? SpriteParticleLayer.Legacy : SpriteParticleLayer.Rear;
			var fx = spells.Effects.Add(visual, center, lifetime, rotation,
				cfg.OB(obj, "explosion_sprite_additive"), emissive, layer);
			if (fx != null) {
				// ShadedSprite presents frame 0 at age zero; both the animation and tween advance on the next update.
				fx.Scale = scale;
				fx.ExplosionAnimation = true;
				fx.Age = 1;
				fx.PendingBirthStep = true;
			}
		}
		if (cfg.OB(obj, "light_enabled", true)) {
			// A replayable cast uses the existing addressed light receipt. Ordinary authored flashes
			// can publish the native fade as their detached entity light.
			if (spells != null && !eventKey.HasValue) {
				// The native pass uses the applied blast radius times the configured light coefficient.
				float width = radius * cfg.OF(obj, "light_radius_coeff", 8f);
				LightBehaviour.CreateFlash(spells, origin, width, (int)cfg.OF(obj, "light_r", 255), (int)cfg.OF(obj, "light_g", 217),
					(int)cfg.OF(obj, "light_b", 180), cfg.OF(obj, "light_fade_time", .08f));
			}
			else if (radius > 4f)
				Cosmetics.Light(center, new Vector3(1.2f, 0.9f, 0.5f));
		}
		float shake = cfg.OF(obj, "camera_shake", 7.5f);
		if (shake > 0)
			Cosmetics.Shake(center, shake);
		if (spells != null && cfg.OB(obj, "particle_effect", true)) {
			bool visible = Cells.MatterSystem.InBlastSmokeView(x, y);
			// Authored smoke draws keep their phase even when different network cameras cull its presentation.
			if (eventKey.HasValue || visible) EmitAuxiliarySmoke(spells, center, visible);
		}

		// The native pass creates the walkers before the rays. A source may register Lua and advance the engine stream.
		int walkers = (int)cfg.OF(obj, "electricity_count");
		short walkerOwnerSlot = Damage.DpsOwnerSlotOf(source);
		for (int i = 0; i < walkers; i++) Electric.SpawnWalker(world, x, y, terminalBoxHeat, walkerOwnerSlot);

		int maxDurability = (int)cfg.OF(obj, "max_durability_to_destroy", 10) + durabilityBonus;
		int rayEnergy = (int)Math.Clamp(cfg.OF(obj, "ray_energy", Blast.DefaultRayEnergy), 0, int.MaxValue);
		bool hole = cfg.OB(obj, "hole_enabled", true) && TerrainProtection.AllowsSource(source);
		Blast sampled = spells != null
			? Cells.Matter.CastBlastFromEngine(center, radius, maxDurability, rayEnergy, hole, spells.MaterialEffectRandom, scorchOffset, scorchTable)
			: Cells.Matter.CastBlast(center, radius, maxDurability, rayEnergy, hole);
		if (spells != null && sampled != null) spells.MaterialEffectRandom = sampled.Seed;
		if (sampled != null && hole) {
			sampled.StainMargin = cfg.OF(obj, "stains_radius");
			if (cfg.OB(obj, "stains_enabled", true)) sampled.ScorchRadius = sampled.MaterialScanRadius;
			if (spells?.PixelSprites.Count > 0 && cfg.OB(obj, "pixel_sprites_enabled", true)) {
				var sprites = new SpritePixels(spells.PixelSprites, sampled.X, sampled.Y, sampled.Radius, cfg.OB(obj, "is_digger", false));
				if (sprites.Count != 0)
					sampled.Sprites = new SpriteBlast(sampled, sprites);
			}
		}

		// Damage can run Lua synchronously, so the ray stage publishes its state before any hit.
		if (damageAllowed && damage > 0 && cfg.OB(obj, "damage_mortals", true)) {
			float mortalDamage = damage * damageScale;
			var impact = new HitImpulse(origin, radius, cfg.OF(obj, "physics_explosion_power.min", cfg.OF(obj, "physics_explosion_power")),
				cfg.OF(obj, "physics_explosion_power.max", cfg.OF(obj, "physics_explosion_power", .2f)), cfg.OF(obj, "physics_multiplier_ragdoll_force", 1));
			var originTargets = mortalDamage > 0 ? MortalBehaviour.BlastOriginTargets(world, origin, radius, source) : null;
			float dmg = damage * Balance.NoitaDamageUnit * damageScale;
			Player owner = Damage.OwnerOf(source);
			bool authored = cfg.TypeName == "ExplosionComponent";
			NoitaEntity caster = Responsible(source, cfg.TypeName == "ProjectileComponent");
			NoitaEntity responsible = authored ? authoredOwner : authoredOwner ?? caster;
			bool playerSpell = Damage.IsPlayerCaster(caster);
			var critical = new Damage.Critical((int)cfg.OF(obj, "damage_critical.chance"), cfg.OF(obj, "damage_critical.damage_multiplier", 1));
			NPC shooter = (source?.Root.First<ProjectileBehaviour>()?.Shooter as NpcProxy)?.Npc;
			if (ownerWorld != null) {
				foreach (var target in ownerWorld.Actors) {
					if (!target.Alive || target.Invulnerable ||
						target.PlayerActor && target.HostSlot==Damage.OwnerSlot(source) && (dontDamageShooter || !NoitaWorldConfig.SelfDamage) ||
						!target.PlayerActor && target==responsible && dontDamageShooter) continue;
					float multiplier = 1f;
					// ApplyDamage defers a player without a complete set of hitboxes until the host supplies them.
					if (target.NativeNpc || target.PlayerActor && target.GeometryReady) {
						multiplier = Exposure(target, x, y, radius, sampled);
						if (multiplier <= 0) continue;
					}
					else if (!Overlaps(target.Bounds, center, worldRadius)) continue;
					var blow = impact.At(new(target.X, target.Y)) with { Message = "$damage_explosion", Responsible = responsible, Recipient = target };
					using var sample = new Multiplayer.CastActorSamples.HitScope(target);
					float factor = target.PlayerActor ? 1 : critical.Roll(target, 0, blow);
					float raw = target.PlayerActor ? Progression.ToPlayer(dmg, damageScale, "explosion") * Damage.HostileOf(source) * multiplier : dmg * multiplier * (factor>1 && target.HostSlot>=0 ? factor/2 : factor);
					ownerWorld.ApplyDamage(target, raw / Balance.NoitaDamageUnit, "explosion", responsible, null, blow,
						"$damage_explosion", factor > 1, 0, playerSpell: playerSpell);
				}
			}
			else foreach (NPC npc in Main.ActiveNPCs) {
				if (TWorld.IsTargetProxy(npc) || dontDamageShooter && npc == shooter) continue;
				NpcProxy target = npc.ModNPC switch {
					global::NoitaWorld.Content.Creatures.NoitaCreature creature => creature.Proxy,
					global::NoitaWorld.Content.Creatures.PhysicsCreature creature => creature.Proxy,
					_ => null,
				};
				float multiplier = 1;
				if (target != null) {
					multiplier = Exposure(target, x, y, radius, sampled);
					if (multiplier <= 0) continue;
				}
				else {
					if (!Overlaps(npc.Hitbox, center, worldRadius)) continue;
					target = tw?.NpcEntity(npc);
				}
				Vector2 at = target != null ? new(target.X, target.Y) : npc.Center / NoitaScale.Px;
				using var sample = new Multiplayer.CastActorSamples.HitScope(target);
				var blow = impact.At(at) with { Message = "$damage_explosion", Responsible = responsible, Recipient = target };
				float factor = critical.Roll(target, 0, blow);
				bool crit = factor > 1;
				Perks.LitePerkOathKills.Observe(npc, owner);
				using var perkKill = Perks.PerkKillAttribution.Enter(npc, owner,
					Perks.PerkKillAttribution.IsTrickDamage("explosion", responsible, blow),
					Perks.LitePerkCompanions.IsSummonDamage(responsible));
				Damage.HitNpc(npc, dmg * multiplier * (crit ? factor / 2 : 1), owner, npc.Center - center, crit, healing: false,
					knockback: Math.Min(12, radius / 8), damageType: "explosion", source: responsible, blow: blow, playerSpell: playerSpell,
					dpsSource: source);
			}
			MortalBehaviour.Blast(world, impact, mortalDamage, source, responsible, originTargets, sampled, critical);
			if (ownerWorld == null) foreach (Player p in Main.ActivePlayers) {
				if (!Overlaps(p.Hitbox, center, worldRadius)) continue;
				bool isShooter = p == owner;
				if (isShooter && (dontDamageShooter || !NoitaWorldConfig.SelfDamage))
					continue;
				var target = tw?.PlayerEntity(p);
				float exposure = target != null ? Exposure(target, x, y, radius, sampled) : 1;
				if (exposure <= 0) continue;
				using var sample = new Multiplayer.CastActorSamples.HitScope(target);
				// The player's configured type multiplier applies at their character durability.
				float multiplier = (target?.Multiplier("explosion") ?? Balance.PlayerExplosionMultiplier) * exposure;
				Damage.Blow? selfBlow = isShooter && target != null ? impact.At(new(target.X, target.Y)) : null;
				Damage.SelfExplosionFeedback? feedback = Main.netMode == NetmodeID.SinglePlayer && selfBlow is { } blow
					? new(target, blow, critical) : null;
				Damage.HitPlayerWithBlow(p, Progression.ToPlayer(dmg, damageScale, "explosion") * Damage.HostileOf(source) * multiplier,
					owner, p.Center - center, healing: false, selfBlow: selfBlow,
					death: () => DeathMessages.For(p, "explosion", owner, source), source: authored ? authoredOwner : source,
					nativeHurtCue: Damage.PlayerHurtCue("explosion"), wardType: "explosion", feedback: feedback);
			}
		}

		// terrain: the blast's rays over the ground as it stands (Noita's ground spends them), then the tiles, then the
		// matter draws the edge phase after damage, even when the hole is disabled.
		if (spells != null) {
			float phase = spells.RollEngineUnit() * 360f;
			if (sampled != null) sampled.RagPhase = phase;
			Cells.Matter.ObserveCastBlast(sampled);
		}
		bool holeDestroyLiquid = cfg.OB(obj, "hole_destroy_liquid", false);
		Blast blast = hole && radius > .01f ? sampled : null;
		if (blast != null) {
			blast.GoreParticleCount = (int)cfg.OF(obj, "gore_particle_count", 1);
			if (NoitaRuntime.Vfs is { } vfs) {
				if (!ReferenceEquals(_cachedMagicVfs, vfs)) {
					_cachedMagicVfs = vfs;
					_cachedGoreFxProb = int.TryParse(Core.Lua.NoitaApi.MagicNumber(vfs, "EXPLOSION_FACTORY_GORE_FX_PROBABLITY"), out int fxVal) ? fxVal : null;
					_cachedGoreHoleProb = int.TryParse(Core.Lua.NoitaApi.MagicNumber(vfs, "EXPLOSION_FACTORY_GORE_FX_HOLE_PROBABILITY"), out int gapVal) ? gapVal : null;
					_cachedFallingDirtProb = int.TryParse(Core.Lua.NoitaApi.MagicNumber(vfs, "EXPLOSION_FACTORY_FALLING_DIRT_FX_PROBABILITY"), out int dirtVal) ? dirtVal : null;
				}
				if (_cachedGoreFxProb is { } fx) blast.GoreProbability = fx;
				if (_cachedGoreHoleProb is { } gap) blast.GoreHoleProbability = gap;
				const string dirtProbability = "EXPLOSION_FACTORY_FALLING_DIRT_FX_PROBABILITY";
				if (world.MagicNumberOverride(dirtProbability) is { } overrideDirt) {
					if (int.TryParse(overrideDirt, out int dirt)) blast.FallingDirtProbability = dirt;
				}
				else if (_cachedFallingDirtProb is { } dirt) {
					blast.FallingDirtProbability = dirt;
				}
			}
		}
		// material sparks (material_sparks_enabled, default 0): chips off the hard cells the blast reaches
		if (blast != null && cfg.OB(obj, "material_sparks_enabled", false)) {
			if (cfg.OB(obj, "material_sparks_real", false) && !_realSparksNoted) {
				_realSparksNoted = true;
				NoitaWorldMod.Instance?.Logger.Warn("Explosion [material_sparks_real]: real material sparks fly as pieces and land as nothing (a chip " +
					"landing as matter would add matter the blast never broke out).");
			}
			blast.Sparks = new CellWorld.SparkSpec((int)cfg.OF(obj, "material_sparks_min_hp", 10000), (int)cfg.OF(obj, "material_sparks_probability", 5),
				(int)cfg.OF(obj, "material_sparks_count_min", 7), (int)cfg.OF(obj, "material_sparks_count_max", 20), cfg.OB(obj, "material_sparks_real", false),
				cfg.OB(obj, "material_sparks_scale_with_hp", false));
		}
		Cells.GroundBites.BlastDebris.Clear();
		List<CrystalBlastCut> crystalCuts = null;
		try {
			if (hole && rayEnergy > 0 && radius >= 4 && NoitaWorldConfig.TerrainDestruction)
				DestroyBlastTiles(center, worldRadius, maxDurability, blast, spells != null, out crystalCuts, cfg);
			if (blast != null) {
				// Later cell workers can hand off these materials without withdrawing the completed foreground cut.
				using var matter = CellCastOrigin.EnterCast(CastEvents.Next(CastEventSite.BlastMatter), Cells.MatterSystem.World);
				if (spells != null) blast.Seed = spells.MaterialEffectRandom;
				// ConfigExplosion's constructor supplies fire when the XML omits this property.
				bool allowDeathCells = EnemyDeathMatterRules.AllowsDeathEffectMatter(
					NoitaWorldConfig.EnemyDeathMatter,
					TWorld.IsEnemyDeathEffect(source) || TWorld.IsEnemyDeathEffect(authoredOwner));
				float createCellProbability = allowDeathCells ? cfg.OF(obj, "create_cell_probability", 5) : 0f;
				Cells.Matter.Explode(blast, cfg.OS(obj, "create_cell_material", "fire"), createCellProbability, holeDestroyLiquid, Cells.GroundBites.IsBlastDebris);
				if (spells != null) spells.MaterialEffectRandom = blast.Seed;
			}
		}
		finally {
			Cells.GroundBites.BlastDebris.Clear();
		}
		if (blast != null && spells != null) {
			Cells.Matter.ShowShards(spells.Particles);
			if (crystalCuts != null) {
				// The host cuts precede the cell blast, which resets the shard queue.
				CellWorld cells = Cells.MatterSystem.World;
				QueueCrystalShards(cells, blast, crystalCuts);
				ShowCrystalShards(cells, spells.Particles, CastEvents.Next(CastEventSite.BlastDebris));
			}
		}
		// The native passes finalize pixel sprites before ring sparks and another blast can see the scene.
		if (blast?.Sprites?.Pixels is SpritePixels completedSprites)
			completedSprites.CompleteScan();
		// the body pixels the scorch darkened are drawn again
		BodyStains.Flush();

		if (spells != null && cfg.OB(obj, "sparks_enabled", true))
			EmitNativeSparks(spells, origin, radius, cfg, obj, sampled);

		// The native pass starts each crack at the selected ray's endpoint, when the radius strictly exceeds the cutoff.
		int cracks = (int)cfg.OF(obj, "crack_count", 10);
		if (cracks > 0 && radius > cfg.OF(obj, "min_radius_for_cracks", 10) && spells != null) {
			for (int i = 0; i < cracks; i++) {
				float a = spells.RollEngineUnit() * MathF.Tau;
				spells.RollEngine15(); // The native pass draws the second sample even with a fixed unit length.
				var d = new Vector2((float)Math.Cos(a), (float)Math.Sin(a));
				float reach = sampled == null ? radius : MathF.Sqrt(sampled.Reach2[Blast.Sector(d.X, d.Y)]);
				if (spells.Spawn(Cracks.File, x + d.X * reach, y + d.Y * reach) is { } e && e.First<ElectricityBehaviour>()?.Crack is { } c)
					(c.DirX, c.DirY) = (d.X * 5, d.Y * 5);
			}
		}
		if (cfg.OB(obj, "physics_throw_enabled", true) && radius >= 3)
			Cells.PhysicsSystem.World?.BlastRange(x, y, radius, cfg.OF(obj, "physics_explosion_power.min"),
				cfg.OF(obj, "physics_explosion_power.max", cfg.OF(obj, "physics_explosion_power", .2f)),
				(b, dir, dist) => BodyDamage.CanBlastThrow(b) &&
					(sampled == null || dist * dist <= sampled.Reach2[Core.Cells.Blast.Sector(dir.X, dir.Y)] + 64f));
		spells?.AddVerletBlast(origin, radius, cfg.OF(obj, "stains_radius"));
		PlayAudio(spells, cfg, obj, x, y, radius, center);
	}

	private static NoitaEntity Responsible(NoitaEntity source, bool projectileExplosion)
	{
		// A hit effect can attach an unowned projectile to the recipient. Its own shooter field controls the blast.
		var shot = projectileExplosion ? source?.First<ProjectileBehaviour>(includeDisabled: true) : null;
		shot ??= source?.Root.First<ProjectileBehaviour>(includeDisabled: true);
		return shot == null ? source : shot.Shooter;
	}

	private static void EmitAuxiliarySmoke(SpellWorld world, Vector2 center, bool visible)
	{
		var smoke = CastEvents.Next(CastEventSite.Decoration);
		// five engine draws per smoke sprite, in the order used by the native constructor.
		for (int i = 0; i < 10; i++) {
			string file = (world.RollEngine15() & 1) == 0 ? "data/particles/smoke_02.xml" : "data/particles/smoke_03.xml";
			float life = .25f + .5f * world.RollEngineUnit();
			float angle = 1.7f + 3.1415002f * world.RollEngineUnit();
			float speed = 75f + 25f * world.RollEngineUnit();
			float spin = 2f * world.RollEngineUnit() - 1f;
			if (!visible) continue;
			using var presentation = new CastEvents.Scope(smoke?.Child((uint)CastEventSite.Decoration, (uint)i, 0), smoke);
			var sprite = SpriteDef.Load(NoitaRuntime.Vfs, file);
			var fx = world.Effects.Add(sprite, center, (int)MathF.Ceiling(NoitaScale.SecondsToTicks(life)), emissive: false);
			if (fx == null) continue;
			fx.Vel = NoitaScale.VelToWorld(new Vector2((float)Math.Sin(angle), (float)Math.Cos(angle)) * speed);
			fx.Gravity = NoitaScale.GravityToTick(-100f);
			fx.Slowdown = 1f - .95f;
			fx.AngularVel = spin / NoitaScale.TicksPerSecondF;
			fx.Rgba = Vector4.One;
			fx.RgbaVel.W = -1f / NoitaScale.SecondsToTicks(life);
		}
	}

	private static void EmitNativeSparks(SpellWorld world, Vector2 origin, float radius, NoitaComponent cfg, string obj, Blast rays)
	{
		// choose a uniform radius within the ring and reject points blocked by the explosion's rays.
		string material = cfg.OS(obj, "spark_material", "spark");
		bool hasMaterial = NoitaRuntime.Materials?[material] != null;
		var (color, glow, authoredGlow) = Particles.GridMaterialLook(material);
		byte type = Particles.MaterialCellType(material);
		ushort materialId = Cells.Matter.Id(material);
		float inner = cfg.OF(obj, "sparks_inner_radius_coeff", .333f) * radius;
		int min = (int)cfg.OF(obj, "sparks_count_min", 7), max = (int)cfg.OF(obj, "sparks_count_max", 20);
		// The native pass uses signed division, including the installed nuke's descending authored range.
		long range = (long)max - min + 1;
		int remaining = (int)Math.Clamp(min + world.RollEngine15() % (range == 0 ? 1 : range), 0, Particles.Max);
		for (int attempt = 0, limit = remaining * 5; attempt < limit && remaining > 0; attempt++) {
			float angle = world.RollEngineUnit() * MathHelper.TwoPi;
			float distance = world.RollEngineUnit() * (radius - inner) + inner;
			Vector2 offset = new Vector2((float)Math.Cos(angle), (float)Math.Sin(angle)) * distance;
			float reach = rays == null ? radius * radius : rays.Reach2[Blast.Sector(offset.X, offset.Y)];
			if (offset.LengthSquared() >= reach) continue;
			remaining--;
			if (!hasMaterial) continue;
			// The native pass samples the installed material at the integer source texel before the half-pixel translation.
			Vector2 at = origin + offset;
			if (materialId != 0) color.PackedValue = Cells.MatterRenderer.CellColor(materialId, (int)at.X, (int)at.Y);
			world.Particles.Emit((at + new Vector2(.5f)) * NoitaScale.Px, NoitaScale.VelToWorld(offset * 4), color,
				NoitaScale.SecondsToTicks(5f + 5f * (Main.rand.Next(32768) / 32767f)), NoitaScale.GravityToTick(100f), glow: glow, fade: false, collide: true, noitaAlpha: true,
				drawLong: true, drawOnGrid: Main.rand.Next(32768) % 101 >= 75, appearance: GridParticleGlow.Classify(authoredGlow, true, false), cellType: type);
		}
	}

	private static void PlayAudio(SpellWorld world, NoitaComponent cfg, string obj, float x, float y, float radius, Vector2 center)
	{
		// ConfigExplosion: select the cue when the queued explosion executes, in Noita units.
		if (radius < 2.05f || !cfg.OB(obj, "audio_enabled", true)) return;
		string cue = cfg.OS(obj, "audio_event_name");
		if (cue.Length == 0)
			cue = radius <= 7 ? "explosion_small" : "explosion";
		// The native pass takes the two variation draws after the event and listener admit the voice.
		if (Main.netMode == NetmodeID.SinglePlayer)
			world?.AccountVoiceStart(cue, new Vector2(x, y));
		else {
			world?.RollEngine15();
			world?.RollEngine15();
		}
		float liquid = cfg.OF(obj, "audio_liquid_amount_normalized");
		if (!float.IsFinite(liquid) || liquid <= 0)
			liquid = 0;
		SoundStyle? fallback = radius >= 6
			? (radius > 40 ? SoundID.Item14 : SoundID.Item62) with { Volume = Math.Clamp(radius / 60f, 0.25f, 1f), MaxInstances = 6 }
			: null;
		if (!NativeAudioSystem.TryPlayExplosion(cue, x, y, radius, liquid, fallback) && fallback is { } style)
			Cosmetics.Sound(style, center);
	}

	public static bool Overlaps(Rectangle box, Vector2 center, float radius)
	{
		float cx = Math.Clamp(center.X, box.Left, box.Right), cy = Math.Clamp(center.Y, box.Top, box.Bottom);
		return (cx - center.X) * (cx - center.X) + (cy - center.Y) * (cy - center.Y) <= radius * radius;
	}

	/// <summary>
	/// Does a circle (world px) touch tile (i, j)? Noita destroys pixels and a Terraria tile is several of them, so a tile
	/// is hit when the circle reaches a quarter of a tile (4 world px) into it (a small dig still opens the tiles it bites into).
	/// </summary>
	public static bool TileTouched(int i, int j, Vector2 c, float r)
	{
		float cx = Math.Clamp(c.X, i * 16 + 4, i * 16 + 12), cy = Math.Clamp(c.Y, j * 16 + 4, j * 16 + 12);
		return (cx - c.X) * (cx - c.X) + (cy - c.Y) * (cy - c.Y) <= r * r;
	}

	/// <summary>Tiles killed through WorldGen.KillTile (dust, sound, drops) before the bulk path takes over.</summary>
	public const int DetailedKillsPerExplosion = 40;

	/// <summary>
	/// Plain vanilla blocks (solid, not frame-important) can be cleared directly and reframed once for the whole area;
	/// KillTile on thousands of tiles (a nuke) costs hundreds of milliseconds in dust, sounds and per-tile reframing.
	/// </summary>
	private static bool BulkClearable(Tile t) => t.TileType < TileID.Count && Main.tileSolid[t.TileType] && !Main.tileFrameImportant[t.TileType];

	/// <summary>
	/// The pixels of tile (i, j), all of one Noita material, that a blast's rays break, as on Noita's ground: inside the
	/// radius, reached by their ray (it stops at the first cell harder than the blast or where its energy ran out), and
	/// with no hp left once the ray's strength is taken off (bit ly × 4 + lx, as <see cref="Core.Cells.PixelMasks.Disc"/>).
	/// </summary>
	public static ulong RayMask(Blast b, int i, int j, ushort material)
	{
		if (b == null || Cells.MatterSystem.Rules is not { } rules || material == 0 || material >= rules.Hp.Length)
			return ulong.MaxValue;
		if (rules.Durability[material] > b.MaxDurability)
			return 0;
		const int n = WorldScale.NoitaPixelsPerTile;
		int hp = rules.Hp[material], icx = (int)MathF.Floor(b.X), icy = (int)MathF.Floor(b.Y);
		float r2 = b.Radius * b.Radius;
		ulong m = 0;
		for (int ly = 0; ly < n; ly++)
			for (int lx = 0; lx < n; lx++) {
				int dx = i * n + lx - icx, dy = j * n + ly - icy, d2 = dx * dx + dy * dy;
				if (d2 >= r2)
					continue;
				float reach2 = b.ScanReachAt(dx, dy, out int s);
				if (d2 <= reach2 && hp - b.Strength[s] <= 0)
					m |= 1UL << (ly * n + lx);
			}
		return m;
	}

	/// <summary>
	/// The blast on the ground. Ground with a Noita material loses the Noita pixels the blast's rays break
	/// (<see cref="RayMask"/>; pixel-exact ground, <see cref="Cells.GroundBites"/>): loose ground's pixels fly as powder, the
	/// rest is gone, as in Noita. Ores, gems, objects and blocks without a material go whole when the blast reaches into
	/// them, as in Terraria (ores and gems always drop).
	/// </summary>
	public static void DestroyTiles(Vector2 center, float radius, int maxDurability, Blast rays = null) =>
		DestroyBlastTiles(center, radius, maxDurability, rays, collectCrystals: false, out _, sourceComponent: null);

	private readonly record struct CrystalBlastCut(int TileX, int TileY, ushort Material, ulong Taken, CastGroundLook Look);

	[ThreadStatic] private static List<(int I, int J, ulong Disc)> t_blastCandidates;

	private static void DestroyBlastTiles(Vector2 center, float radius, int maxDurability, Blast rays,
		bool collectCrystals, out List<CrystalBlastCut> crystalCuts, NoitaComponent sourceComponent)
	{
		crystalCuts = null;
		bool local = Multiplayer.TerrainPrediction.Simulating && CastEvents.Current.HasValue;
		if (!local && !Authority.Write()) return;
		int r = (int)Math.Ceiling(radius / WorldScale.TileWorldPixels) + 1;
		int ci = (int)(center.X / WorldScale.TileWorldPixels), cj = (int)(center.Y / WorldScale.TileWorldPixels);
		float ncx = center.X / NoitaScale.Px, ncy = center.Y / NoitaScale.Px, nr = radius / NoitaScale.Px;
		int drops = 0, detailed = 0;
		int visualFragments = 0;
		CellWorld cells = Cells.MatterSystem.World;
		int iStart = Math.Max(10, ci - r), iEnd = Math.Min(Main.maxTilesX - 11, ci + r);
		int jStart = Math.Max(10, cj - r), jEnd = Math.Min(Main.maxTilesY - 11, cj + r);
		var candidates = t_blastCandidates ??= new(256);
		candidates.Clear();
		// Killing the first tile can reframe its neighbours. Snapshot source frames for the entire blast before any kill.
		Dictionary<Point, TileFragmentLook> sourceLooks = null;
		if (local) {
			if (cells != null) {
				for (int i = iStart; i <= iEnd; i++)
					for (int j = jStart; j <= jEnd; j++) {
						Tile tile = Main.tile[i, j];
						if (!tile.HasTile || Core.Cells.PixelMasks.Disc(i, j, ncx, ncy, nr) == 0 ||
							tile.TileType == TileID.ShadowOrbs || World.NoitaTileKinds.IsNoitaTile(tile.TileType) ||
							Cells.CrystallizedAppearance.HasNativeColours(i, j) ||
							Balance.TileDurability(i, j, tile) > maxDurability || !TerrainProtection.CanDamageTile(i, j))
							continue;
						var look = Cells.TileSkins.CaptureFragment(i, j, tile);
						if (look.IsPresent) (sourceLooks ??= new()).Add(new(i, j), look);
					}
			}
		}
		else {
			for (int i = iStart; i <= iEnd; i++) {
				for (int j = jStart; j <= jEnd; j++) {
					Tile tile = Main.tile[i, j];
					if (!tile.HasTile)
						continue;
					ulong disc = Core.Cells.PixelMasks.Disc(i, j, ncx, ncy, nr);
					if (disc == 0 || !TerrainProtection.CanDamageTile(i, j))
						continue;
					if (cells != null &&
						tile.TileType != TileID.ShadowOrbs && !World.NoitaTileKinds.IsNoitaTile(tile.TileType) &&
						!Cells.CrystallizedAppearance.HasNativeColours(i, j) &&
						Balance.TileDurability(i, j, tile) <= maxDurability) {
						var look = Cells.TileSkins.CaptureFragment(i, j, tile);
						if (look.IsPresent) (sourceLooks ??= new()).Add(new(i, j), look);
					}
					candidates.Add((i, j, disc));
				}
			}
		}
		int minI = int.MaxValue, minJ = int.MaxValue, maxI = int.MinValue, maxJ = int.MinValue;
		List<Cells.GroundBites.Bite> bites = null;
		int localTileCols = iEnd >= iStart && jEnd >= jStart ? iEnd - iStart + 1 : 0;
		int localTileRows = localTileCols > 0 ? jEnd - jStart + 1 : 0;
		int totalVisits = local ? localTileCols * localTileRows : candidates.Count;
		for (int cIdx = 0; cIdx < totalVisits; cIdx++) {
			int i, j;
			ulong disc;
			if (local) {
				i = iStart + cIdx / localTileRows;
				j = jStart + cIdx % localTileRows;
				disc = 0;
			}
			else {
				(i, j, disc) = candidates[cIdx];
			}
			{
				Tile t = Main.tile[i, j];
				PredictedTerrainTile predicted = default;
				bool changed = local && Multiplayer.TerrainPrediction.ReadCollision(i, j, out predicted);
				ushort type = changed ? predicted.Type : t.TileType;
				if (!(changed ? predicted.HasTile : t.HasTile) || Main.tileContainer[type] || TileID.Sets.BasicChest[type] ||
					type is TileID.DemonAltar or TileID.LihzahrdAltar or TileID.PlanteraBulb ||
					(local && !TerrainProtection.CanDamageTile(i, j)))
					continue;
				if (local) {
					disc = Core.Cells.PixelMasks.Disc(i, j, ncx, ncy, nr);
					if (disc == 0) continue;
				}
				if (Balance.TileDurability(i, j, type) > maxDurability)
					continue;
				if (type == TileID.ShadowOrbs) {
					if (local) continue;
					if (TileTouched(i, j, center, radius) && TryBreakOrb(i, j, t, out Point topLeft, sourceComponent)) {
						for (int ox = 0; ox < 2; ox++)
							for (int oy = 0; oy < 2; oy++)
								Multiplayer.TerrainPrediction.NoteAuthoritative(topLeft.X + ox, topLeft.Y + oy);
						TilesDestroyed++;
						Grow(topLeft.X, topLeft.Y, ref minI, ref minJ, ref maxI, ref maxJ);
						Grow(topLeft.X + 1, topLeft.Y + 1, ref minI, ref minJ, ref maxI, ref maxJ);
					}
					continue;
				}
				if (!CanExplodeHostTile(i, j, local, sourceComponent, maxDurability))
					continue;
				ushort ground = changed ? predicted.Material : (ushort)0;
				bool bitable = changed ? predicted.BlocksRay && !Main.tileFrameImportant[type] && !Cells.FusionMap.DropsInsteadOfMatter(type) && ground != 0 :
					Cells.GroundBites.Bitable(i, j, t, out ground);
				if (bitable) {
					ulong taken = disc & RayMask(rays, i, j, ground);
					if (taken == 0)
						continue;
					SpellTerrain.FellSupportedTreeIfAny(i, j, maxDurability, sourceComponent?.Entity, margin: 10);
					TileFragmentLook source = CaptureSource(i, j, t);
					ushort loose = Cells.MatterSystem.LooseOf(ground);
					CastGroundLook crystalLook = collectCrystals && rays != null && loose == 0
						? CaptureCrystalBlastLook(i, j, type, ground, local, changed ? predicted : null) : null;
					Cells.GroundBites.Bite b;
					if (local) {
						if (!Multiplayer.TerrainPrediction.TryCut(CastEvents.Current.Value, i, j, taken, ref detailed, out ulong cut, out ulong rest)) continue;
						b = new() { I = i, J = j, Taken = cut, Leftover = rest };
					}
					else b = Cells.GroundBites.Take(i, j, taken, ref detailed);
					if (b.Taken != 0) {
						b.Material = ground;
						b.Fragment = source;
						(bites ??= new()).Add(b);
						if (crystalLook != null)
							(crystalCuts ??= new()).Add(new(i, j, ground, b.Taken, crystalLook));
						else if (loose == 0)
							VisualDebris(i, j, b.Taken, source, ground);
						if (!local) { TilesBitten++; TilesDestroyed++; }
						TraceCut(i, j, b.Taken | b.Leftover);
						Grow(i, j, ref minI, ref minJ, ref maxI, ref maxJ);
					}
					continue;
				}
				if (!TileTouched(i, j, center, radius))
					continue;
				if (Main.tileFrameImportant[t.TileType] && !TerrainProtection.CanDamageFootprint(TerrainProtection.Footprint(i, j, t)))
					continue;
				TileFragmentLook wholeSource = CaptureSource(i, j, t);
				SpellTerrain.FellSupportedTreeIfAny(i, j, maxDurability, sourceComponent?.Entity, margin: 10);
				ulong hitPixels = disc & (changed ? predicted.Pixels : Cells.GroundBites.MaskOf(i, j, t));
				ushort material = changed ? predicted.Material : Cells.MatterSystem.MaterialOfTile(i, j, t);
				if (local) {
					if (Multiplayer.TerrainPrediction.TryCut(CastEvents.Current.Value, i, j, PixelMasks.Full, out ulong cut)) {
						TraceCut(i, j, cut);
						VisualDebris(i, j, hitPixels, wholeSource, material);
						Grow(i, j, ref minI, ref minJ, ref maxI, ref maxJ);
					}
					continue;
				}
				bool ore = Cells.FusionMap.DropsInsteadOfMatter(t.TileType);
				Multiplayer.TerrainPrediction.BeforeAuthoritative(i, j);
				if (detailed >= DetailedKillsPerExplosion && BulkClearable(t) && !ore) {
					t.HasTile = false;
					t.ClearBlockPaintAndCoating();
					Cells.GroundBites.Forget(i, j);
					Multiplayer.TerrainPrediction.NoteAuthoritative(i, j);
					TilesDestroyed++;
					Grow(i, j, ref minI, ref minJ, ref maxI, ref maxJ);
					VisualDebris(i, j, hitPixels, wholeSource, material);
					continue;
				}
				// ores and gems always drop (a resource never goes up in smoke); other whole blocks as many as the cap allows
				bool noItem = !ore && drops >= Balance.MaxTileDropsPerExplosion;
				detailed++;
				KillBlastHostTile(i, j, noItem, sourceComponent);
				if (!Main.tile[i, j].HasTile) {
					Multiplayer.TerrainPrediction.NoteAuthoritative(i, j);
					VisualDebris(i, j, hitPixels, wholeSource, material);
					TilesDestroyed++;
					if (!noItem)
						drops++;
					Grow(i, j, ref minI, ref minJ, ref maxI, ref maxJ);
				}
			}
		}
		if (minI > maxI)
			return;
		if (local) cells.RefreshSolids(minI * WorldScale.NoitaPixelsPerTile, minJ * WorldScale.NoitaPixelsPerTile,
			(maxI + 1) * WorldScale.NoitaPixelsPerTile - 1, (maxJ + 1) * WorldScale.NoitaPixelsPerTile - 1);
		else Cells.GroundBites.Settle(minI, minJ, maxI, maxJ);
		if (bites != null) {
			// The material scan throws these fragments after the foreground cut completes.
			using var debris = CellCastOrigin.EnterCast(CastEvents.Next(CastEventSite.BlastDebris), cells);
			Cells.GroundBites.Scatter(bites, blasted: true);
		}

		void TraceCut(int i, int j, ulong removed)
		{
			if (Diagnostics.RuntimeDiagnostics.Observer == null) return;
			ulong after = local && Multiplayer.TerrainPrediction.TryRead(i, j, out var view) ? view.Pixels :
				(Main.tile[i, j].HasTile ? Cells.GroundBites.MaskOf(i, j, Main.tile[i, j]) : 0);
			Diagnostics.RuntimeDiagnostics.Observer.Event("cast_chain_blast_commit", new {
				mode = local ? "owner" : "authority", cast = CastEvents.Current?.Cast.Input ?? 0, entity = CastEvents.Current?.PathLow ?? 0,
				parent = CastEvents.Current?.PathHigh ?? 0, cellX = i * WorldScale.NoitaPixelsPerTile, cellY = j * WorldScale.NoitaPixelsPerTile,
				before = after | removed, after, tick = Main.GameUpdateCount });
		}

		TileFragmentLook CaptureSource(int x, int y, Tile tile) => sourceLooks?.GetValueOrDefault(new(x, y)) is { IsPresent: true } look &&
			look.TileType == tile.TileType ? look : default;

		void VisualDebris(int tileX, int tileY, ulong mask, TileFragmentLook look, ushort material)
		{
			if (!look.IsPresent || cells == null || visualFragments >= Cells.Matter.MaxShards) return;
			if (material == 0) material = cells.Rules.Id("rock_static");
			while (mask != 0 && visualFragments < Cells.Matter.MaxShards) {
				int bit = BitOperations.TrailingZeroCount(mask);
				mask &= mask - 1;
				float px = tileX * WorldScale.NoitaPixelsPerTile + bit % WorldScale.NoitaPixelsPerTile + 0.5f;
				float py = tileY * WorldScale.NoitaPixelsPerTile + bit / WorldScale.NoitaPixelsPerTile + 0.5f;
				var direction = new Vector2(px - ncx, py - ncy);
				if (direction != Vector2.Zero) direction.Normalize();
				float speed = 0.5f + (CellWorld.Hash((int)px, (int)py, (int)cells.Frame) & 255) / 128f;
				cells.Particles.Add(px, py, direction.X * speed, -0.5f - MathF.Abs(direction.Y) * speed,
					material, life: 38, carriesCell: false, fragment: look.At(bit));
				visualFragments++;
			}
		}
	}

	private static CastGroundLook CaptureCrystalBlastLook(int x, int y, ushort type, ushort material, bool local,
		PredictedTerrainTile? view)
	{
		if (view is { } predicted) {
			if ((predicted.Flags & (PredictedTileFlags.Actuated | PredictedTileFlags.Invisible | PredictedTileFlags.Fullbright)) != 0 ||
				predicted.Paint != PaintID.None)
				return null;
			if (predicted.Look is { Made: { Length: WorldScale.TileArea } } look &&
				Cells.MatterSystem.TryCrystalTile(material, out ushort carrier) &&
				(type == carrier || carrier == TileID.Grass && type == TileID.Dirt))
				return look;
		}
		// A replacement can have identical collision fields and still lack the old carrier's colours.
		if (local && !Multiplayer.TerrainPrediction.RetainsRawLook(x, y))
			return null;
		Tile tile = Main.tile[x, y];
		if (tile.TileType != type || World.NoitaTileData.MaterialAt(x, y) != material ||
			!Cells.CrystallizedAppearance.HasNativeColours(x, y))
			return null;
		return new(World.NoitaTileData.VisualAt(x, y).AsSpan().ToArray(),
			World.NoitaTileData.StainsAt(x, y)?.AsSpan().ToArray(),
			World.NoitaTileData.FragmentsAt(x, y)?.AsSpan().ToArray());
	}

	private static void QueueCrystalShards(CellWorld cells, Blast blast, List<CrystalBlastCut> cuts)
	{
		int cx = (int)MathF.Floor(blast.X), cy = (int)MathF.Floor(blast.Y);
		uint seed = blast.Seed, impulse = blast.PixelImpulseSeed;
		try {
			foreach (var cut in cuts) {
				ulong mask = cut.Taken;
				while (mask != 0) {
					int bit = BitOperations.TrailingZeroCount(mask);
					mask &= mask - 1;
					int x = cut.TileX * WorldScale.NoitaPixelsPerTile + (bit & WorldScale.TileMask);
					int y = cut.TileY * WorldScale.NoitaPixelsPerTile + (bit >> WorldScale.TileBits);
					uint stain = cut.Look.Stain?[bit] ?? 0;
					uint colour = stain != 0 ? stain : cut.Look.Made[bit];
					var fragment = stain == 0 ? cut.Look.Fragments?[bit] ?? default : default;
					blast.BeginPixel();
					var velocity = CellWorld.ShardVelocity(blast, CellWorld.PixelForce(blast, x - cx, y - cy), liquid: false);
					cells.AddBrokenPixel(x, y, cut.Material, velocity, colour >> 24 != 0 ? colour : 0, fragment);
				}
			}
		}
		finally {
			blast.Seed = seed;
			blast.PixelImpulseSeed = impulse;
		}
	}

	private static void ShowCrystalShards(CellWorld cells, Particles particles, CastEventKey? debris)
	{
		if (debris is not { } parent) {
			Cells.Matter.ShowShards(particles);
			return;
		}
		// Both worlds may cut different subsets. Identical pixels must keep their presentation key.
		while (cells.TakeShard(out var shard)) {
			var key = OwnerCastReconciliation.Link(parent,
				parent.Child((uint)CastEventSite.BlastDebris, (uint)shard.X, (uint)shard.Y));
			using var pixel = new CastEvents.Scope(key);
			Cells.Matter.ShowNativeShard(cells, particles, shard);
		}
	}

	private static bool TryBreakOrb(int x, int y, Tile part, out Point topLeft, NoitaComponent sourceComponent)
	{
		// Both styles use type 31. Terraria's frame callback consumes the whole 2×2 object and advances its event.
		int styleX = part.TileFrameX < 36 ? 0 : 36;
		Rectangle footprint = TerrainProtection.Footprint(x, y, part);
		topLeft = footprint.Location;
		if (!TerrainProtection.CanDamageFootprint(footprint)) return false;
		for (int dy = 0; dy < 2; dy++) {
			for (int dx = 0; dx < 2; dx++) {
				int i = topLeft.X + dx, j = topLeft.Y + dy;
				Tile tile = Main.tile[i, j];
				if (!tile.HasTile || tile.TileType != TileID.ShadowOrbs || tile.TileFrameX != styleX + dx * 18 || tile.TileFrameY != dy * 18 ||
					!CanExplodeHostTile(i, j, local: false, sourceComponent))
					return false;
			}
		}
		for (int dy = 0; dy < 2; dy++)
			for (int dx = 0; dx < 2; dx++)
				Multiplayer.TerrainPrediction.BeforeAuthoritative(topLeft.X + dx, topLeft.Y + dy);
		KillBlastHostTile(x, y, noItem: false, sourceComponent);
		return !Main.tile[x, y].HasTile;
	}

	private static bool CanExplodeHostTile(int i, int j, bool local, NoitaComponent source, int maxDurability = int.MaxValue)
	{
		if (local)
			return (WorldGen.CanKillTile(i, j) && Terraria.ModLoader.TileLoader.CanExplode(i, j)) ||
				new SpellTerrain.Foreground(i, j).Breakable(maxDurability, source?.Entity, allowSupportedTree: true);
		try {
			return (WorldGen.CanKillTile(i, j) && Terraria.ModLoader.TileLoader.CanExplode(i, j)) ||
				new SpellTerrain.Foreground(i, j).Breakable(maxDurability, source?.Entity, allowSupportedTree: true);
		}
		catch (Exception ex) {
			ReportTileHookError(source, ex);
			return false;
		}
	}

	private static void KillBlastHostTile(int i, int j, bool noItem, NoitaComponent source)
	{
		try {
			Multiplayer.TileBreakSounds.KillTile(i, j, noItem);
		}
		catch (Exception ex) {
			ReportTileHookError(source, ex);
		}
	}

	private static void ReportTileHookError(NoitaComponent source, Exception ex)
	{
		if (source != null) ComponentErrors.Report(source, ex);
		else NoitaWorldMod.Instance?.Logger.Warn($"Noita explosion tile hook error: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
	}

	private static void Grow(int i, int j, ref int minI, ref int minJ, ref int maxI, ref int maxJ)
	{
		minI = Math.Min(minI, i);
		minJ = Math.Min(minJ, j);
		maxI = Math.Max(maxI, i);
		maxJ = Math.Max(maxJ, j);
	}
}
