using NoitaWorld.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lua;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Wand;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>The casting client's simulation. Factory definitions, gun source and textures are shared.
/// Mutable Lua, entities, damage recipients, cells and pending explosions live in this registry.</summary>
internal sealed partial class OwnerSpellWorld : SpellWorld
{
	internal readonly WandEngine Gun;
	internal readonly CastMatter Matter;
	internal readonly OwnerBodies Bodies;
	internal readonly CastScriptJournal ScriptState = new();
	internal readonly NativeStatuses.Store StatusTable = new();
	internal CellWorld Cells => Matter.Cells;
	internal CastActor Caster { get; private set; }
	internal readonly List<CastActor> Actors = new();
	internal readonly List<MortalBehaviour> Mortals = new();
	internal bool InCallback, InLaunch;
	private readonly HashSet<NoitaComponent> _early = new();
	private readonly Dictionary<CastInputKey, Dictionary<(ulong High, ulong Low), NoitaEntity>> _indexed = new();
	private readonly Dictionary<CastEventKey, bool> _levitationColour = new();
	private readonly Dictionary<CastEventKey, int> _colourEndsBeforeRegistration = new();
	private readonly HashSet<CastInputKey> _waiting = new();
	private long _calendarFrame;
	private DateTime _calendar;
	private long _projectileOrderAt = -1;
	private uint _projectileInput;
	public override DateTime LocalCalendar => _calendar.AddSeconds((Frame - _calendarFrame) / 60d);
	public override (float x, float y, float w, float h) CameraBounds() => CastViewports.Union(CastViewports.Areas());
	public override IEnumerable<(float x, float y)> CameraCenters() => CastViewports.Centers();
	internal OwnerSpellWorld(NoitaMaterials rules, long materialFrame) : base(NoitaRuntime.Factory, true)
	{
		Matter = new(this, rules, materialFrame);
		ProjectileGroundSprites.Bind(Cells, () => this);
		Bodies = new(this, Cells);
		Cells.Electricity.RollEngine = () => RollEngine15();
		Cells.Electricity.CreateSplitChild = Electric.SpawnSplitChild;
		Cells.Electricity.Sounded = spark => Electric.Sound(this, spark);
		var regions = new List<ParticleUpdateBounds>();
		Cells.Particles.CollectHitboxes = p => Content.Cells.MatterSystem.CollectHitboxes(p, this);
		Cells.Particles.LocalViews = () => Content.Cells.MatterSystem.DedicatedParticleViews(Cells.Cameras(), regions);
		Gun = WandEngine.ForPrediction(NoitaRuntime.Vfs, this);
	}

	internal void Sample(long frame, DateTime calendar, long seed, int plus, double cursor, CastActor caster, List<CastActor> actors,
		bool fullRoster, long age = 0, long order = 0)
	{
		SampleEntityClock(frame,calendar,seed,plus,cursor,age,order);
		if (fullRoster) SampleActors(frame, caster, actors);
		else Caster = AdoptActor(frame, caster) ?? Caster;
	}

	// A server lifetime update applies to every component of the same predicted cast.
	internal void ApplyLifetime(uint input, bool live, uint tick)
	{
		Matter.Lifetime(input, live);
		HitLifetime(input, live);
		if (!live) Bodies.End(input, tick);
	}

	internal void AdvanceReceipts(uint through)
	{
		Matter.Advance(through);
		HitsThrough(through);
	}

	internal bool OwnsColour(CastEventKey key) => !_levitationColour.GetValueOrDefault(key) &&
		(OwnerCastReconciliation.OwnsCompleted(key) || UsesLocalPresentation(key) ||
			FindIndexed(key) is { Alive: true } e && !_waiting.Contains(key.Cast) && e.Components.Any(c => c.Enabled && c is IEntityDrawable));

	internal bool UsesFormalLevitationColour(NoitaEntity entity) =>
		CastPredictionBridge.TryKey(entity, out var key) && _levitationColour.GetValueOrDefault(key) && IsLevitationProjectile(entity);

	internal bool TransferLevitationColour(CastEventKey key)
	{
		if (!_levitationColour.ContainsKey(key)) return false;
		// Latch across empty replica frames and same-key local replay until the cast closes.
		_levitationColour[key] = true;
		return true;
	}

	internal bool EndLevitationColour(CastEventKey key, int id)
	{
		if (TransferLevitationColour(key)) return true;
		// Only the validated binding end can retire a root that prediction has not registered yet.
		if (FindIndexed(key) == null && !OwnerCastReconciliation.Closed(key.Cast))
			_colourEndsBeforeRegistration.TryAdd(key, id);
		return false;
	}

	internal void ForgetLevitationColour(CastInputKey input)
	{
		foreach (var key in _levitationColour.Keys)
			if (key.Cast == input) _levitationColour.Remove(key);
		foreach (var key in _colourEndsBeforeRegistration.Keys)
			if (key.Cast == input) _colourEndsBeforeRegistration.Remove(key);
	}

	private static bool IsLevitationProjectile(NoitaEntity entity) => entity.Parent == null &&
		entity.First<LevitationBehaviour>() != null && entity.First<ProjectileBehaviour>() != null;
	internal bool UsesLocalPresentation(CastEventKey key) => CastOwnerGround.HasLocal(key.Cast) &&
		!_waiting.Contains(key.Cast) && !OwnerCastReconciliation.Abandoned(key);
	internal bool SuppressesFormalPresentation(CastEventKey key) => CastOwnerGround.HasLocal(key.Cast) &&
		!_waiting.Contains(key.Cast) && !OwnerCastReconciliation.AbandonedForFormal(key);
	internal void Unbound(CastInputKey input, IReadOnlySet<CastEventKey> bound, ISet<CastEventKey> missing)
	{
		if (_indexed.TryGetValue(input, out var members)) {
			foreach (var (path, entity) in members) {
				var key = new CastEventKey(input, path.High, path.Low);
				if (!entity.Alive || bound.Contains(key) || !missing.Add(key)) continue;
				RuntimeTestHooks.CastCorrection?.Invoke(key, "binding/missing", entity.First<ProjectileBehaviour>()?.Age ?? -1);
				RuntimeDiagnostics.Observer?.Event("cast_chain_unbound", new { key, entity.Id, entity.FilePath });
			}
		}
		foreach (var (key,component) in DirectComponents)
			if (key.Cast==input && ExternalComponent(component) && !bound.Contains(key) && !CastPredictionBridge.DirectBorn(key))
				missing.Add(key);
	}
	private readonly Dictionary<CastEventKey,(int Id,uint End)> _endingComponents = new();
	internal void ReceiveDirect(CastEventKey birth,int id,bool end,uint at)
	{
		if (CastOwnerGround.HasLocal(birth.Cast)) return;
		if (!DirectComponents.TryGetValue(birth,out var component)) return;
		if (component.Id!=id) { OwnerCastReconciliation.RequestCorrection(birth); return; }
		if (end) _endingComponents[birth]=(id,at);
	}
	private void RetireEndedComponents(long frame)
	{
		foreach (var (key,end) in _endingComponents) {
			if (end.End>frame) continue;
			_endingComponents.Remove(key);
			if (!DirectComponents.TryGetValue(key,out var live) || live.Id!=end.Id) continue;
			live.OnUnloaded(); Scripts.Release(live); RemoveComponent(live);
		}
	}
	// Feedback settlement can ask about an older cast while a different cast still owns thousands of effects.
	internal bool HasLive(CastInputKey input) => _indexed.TryGetValue(input, out var members) && HasLiveMember(members);

	private static bool HasLiveMember(Dictionary<(ulong High, ulong Low), NoitaEntity> members)
	{
		foreach (var entity in members.Values)
			if (entity.Alive) return true;
		return false;
	}

	internal bool UsesMaterialClock => _indexed.Values.Any(HasLiveMember) || DirectComponents.Count != 0 ||
		Explosion.HasScheduled(this) || Content.Cells.MaterialBodyConversions.HasScheduled(this) || Bodies.HasLocalChanges;

	internal bool AlignProjectileOrder(NetworkPeer.ProjectileOrderSample sample, uint input, long launchAt)
	{
		bool adopted = sample != null && sample.Frame > _projectileOrderAt && sample.ResolvedInput >= _projectileInput &&
			(launchAt < 0 || sample.Frame <= launchAt) && !UsesMaterialClock && ProjectileSlots.Follow(sample.Order);
		if (adopted) _projectileOrderAt = sample.Frame;
		_projectileInput = input;
		return adopted;
	}
	internal void Retire(CastEventKey key)
	{
		if (CastOwnerGround.HasLocal(key.Cast)) return;
		if (FindIndexed(key) is not { Alive: true } entity) return;
		// Server age can lead this owner's simulation. Let the common final projectile update
		// produce its death, payload and effects; the corresponding age sample reconciles any difference.
		var shot = entity.First<ProjectileBehaviour>();
		bool terminalSample = OwnerCastReconciliation.HasTerminalSample(key);
		RuntimeDiagnostics.Observer?.Event("cast_chain_entity_end", new { key, entity.Id, entity.FilePath, age = shot?.Age, terminalSample });
		if (shot != null && terminalSample) return;
		if (shot != null) RuntimeTestHooks.CastCorrection?.Invoke(key, "binding/earlyEnd", shot.Age);
		RuntimeTestHooks.CastFlightRetired?.Invoke(entity, key, "formal-end", null);
		// Unload never dispatches projectile death or replays its trigger.
		Bodies.DetachForTransfer(entity);
		Unload(entity);
	}
	internal void AttachedReaders(CastEventKey key, long since, Action<CastEventKey, long> schedule)
	{
		if (FindIndexed(key) is not { Alive: true } entity) return;
		foreach (var child in entity.Children)
			if (child.Alive && CastPredictionBridge.TryKey(child, out var birth)) schedule(birth, since);
	}

	internal void Withdraw(IReadOnlySet<CastEventKey> events, CastEventKey[] causes = null)
	{
		Content.Cells.MaterialBodyConversions.Reject(this, events);
		Explosion.Cancel(this, null, events: events);
		Bodies.RejectEvents(events);
		if (events.Count > 64) {
			if (_endingComponents.Count > 0) {
				if (events.Count > _endingComponents.Count) {
					List<CastEventKey> endingMatches = null;
					foreach (var key in _endingComponents.Keys)
						if (events.Contains(key)) (endingMatches ??= new()).Add(key);
					if (endingMatches != null)
						foreach (var key in endingMatches) _endingComponents.Remove(key);
				}
				else foreach (var key in events) _endingComponents.Remove(key);
			}
			if (DirectComponents.Count > 0) {
				List<CastEventKey> directMatches = null;
				foreach (var key in DirectComponents.Keys)
					if (events.Contains(key)) (directMatches ??= new()).Add(key);
				if (directMatches != null) {
					foreach (var key in directMatches) {
						if (DirectComponents.TryGetValue(key, out var component)) {
							component.OnUnloaded(); Scripts.Release(component); RemoveComponent(component);
						}
					}
				}
			}
			if (_indexed.Count > 0) {
				List<(CastEventKey Key, NoitaEntity Entity)> entityMatches = null;
				foreach (var (castKey, map) in _indexed) {
					foreach (var (path, ent) in map) {
						if (!ent.Alive) continue;
						var fullKey = new CastEventKey(castKey, path.High, path.Low);
						if (events.Contains(fullKey))
							(entityMatches ??= new()).Add((fullKey, ent));
					}
				}
				if (entityMatches != null) {
					foreach (var (key, e) in entityMatches) {
						if (!e.Alive) continue;
						RuntimeTestHooks.CastFlightRetired?.Invoke(e, key, "reconciliation", causes);
						OwnerCastReconciliation.Handoff(key, NoitaScale.ToWorld(e));
						Bodies.DetachForTransfer(e);
						Unload(e);
						Unindex(key, e);
					}
				}
			}
		}
		else {
			foreach (var key in events) {
				_endingComponents.Remove(key);
				if (DirectComponents.TryGetValue(key,out var component)) {
					component.OnUnloaded(); Scripts.Release(component); RemoveComponent(component);
				}
				if (FindIndexed(key) is not { Alive: true } e) continue;
				RuntimeTestHooks.CastFlightRetired?.Invoke(e, key, "reconciliation", causes);
				OwnerCastReconciliation.Handoff(key, NoitaScale.ToWorld(e));
				Bodies.DetachForTransfer(e);
				Unload(e);
				Unindex(key, e);
			}
		}
		ScriptState.Reject(events);
		CastOwnerGround.Withdraw(events);
		TerrainPrediction.RejectEvents(events);
		Matter.RejectEvents(events);
		RestoreActorDamage(events);
		NativeStatuses.Reject(this, events.Contains);
		CastPredictionBridge.RetireBranch(events);
	}
	internal void Cancel(CastInputKey key)
	{
		Content.Cells.MaterialBodyConversions.Reject(this, key);
		RuntimeDiagnostics.Observer?.Event("cast_chain_cancel_input", new { key, Frame });
		OwnerCastReconciliation.RejectConsumers(key, this);
		OwnerCastReconciliation.Forget(key);
		Bodies.Reject(key);
		NativeStatuses.Reject(this, k => k.Cast == key);
		foreach (var pair in DirectComponents)
			if (pair.Key.Cast==key) { pair.Value.OnUnloaded(); Scripts.Release(pair.Value); RemoveComponent(pair.Value); }
		_waiting.Remove(key);
		Explosion.Cancel(this, null, key);
		if (_indexed.TryGetValue(key, out var members)) {
			foreach (var e in members.Values.ToArray()) {
				if (!e.Alive) continue;
				if (RuntimeTestHooks.CastFlightRetired is { } observe && CastPredictionBridge.TryKey(e, out var birth))
					observe(e, birth, "cancelled-cast", null);
				Bodies.DetachForTransfer(e); Unload(e);
			}
		}
		TerrainPrediction.Reject(key);
		Matter.Reject(key);
		foreach (var actor in Actors) {
			ForgetStatuses(actor,k=>k.Cast==key);
			actor.UncertainHealth.RemoveWhere(k=>k.Cast==key);
			if (!actor.Health.HasEvents) continue;
			actor.Health.Reject(key);
			actor.ApplyHealth();
		}
		CastPredictionBridge.RejectFeedback(key);
	}

	internal bool Waiting(CastInputKey key) => _waiting.Contains(key);

	internal void Defer(CastInputKey key, Exception error)
	{
		if (_waiting.Contains(key)) return;
		Cancel(key);
		WaitFor(key, error.Message);
	}

	internal void WaitFor(CastInputKey key, string reason)
	{
		if (_waiting.Add(key)) {
			RuntimeTestHooks.CastCorrection?.Invoke(CastEventKey.Root(key), "wait/" + reason, -1);
			OwnerCastRuntime.Counters.Suspended++;
			RuntimeDiagnostics.Observer?.Event("cast_prediction_wait", new { input = key.Input, reason, frame = Frame });
		}
	}
	private protected override bool WaitingForComponent(NoitaEntity entity) =>
		CastPredictionBridge.TryKey(entity, out var key) && _waiting.Contains(key.Cast);
	private NoitaEntity FindIndexed(CastEventKey key) => _indexed.TryGetValue(key.Cast, out var members) ?
		members.GetValueOrDefault((key.PathHigh, key.PathLow)) : null;

	internal void IndexRegistration(NoitaEntity entity, CastEventKey birth)
	{
		if (!_indexed.TryGetValue(birth.Cast, out var members)) _indexed.Add(birth.Cast, members = new());
		members[(birth.PathHigh, birth.PathLow)] = entity;
		if (!IsLevitationProjectile(entity)) return;
		if (_colourEndsBeforeRegistration.Remove(birth, out int endedId)) {
			_levitationColour[birth] = true;
			CastPredictionBridge.ReleaseTerminalColour(endedId, birth);
		}
		else if (_levitationColour.TryAdd(birth, false) &&
			CastPredictionBridge.TryFormalColour(birth, out int id, out _) && EntityReplica.HasColour(id))
			TransferLevitationColour(birth);
	}

	private void Unindex(CastEventKey key, NoitaEntity entity)
	{
		var path = (key.PathHigh, key.PathLow);
		if (!_indexed.TryGetValue(key.Cast, out var members) || members.GetValueOrDefault(path) != entity) return;
		members.Remove(path);
		if (members.Count == 0) _indexed.Remove(key.Cast);
	}

	private protected override void BeforeActivation(NoitaEntity e)
	{
		if (CastPredictionBridge.TryKey(e, out var key)) IndexRegistration(e, key);
	}
	protected override void OnKilled(NoitaEntity e)
	{
		if (CastPredictionBridge.TryKey(e, out var key)) Unindex(key, e);
		base.OnKilled(e);
	}
	internal override NoitaEntity Spawn(string file, float x, float y, Action<NoitaEntity> beforeActivation)
	{
		file = Core.Data.WakArchive.Normalize(file.Trim());
		if (!LiteRuntimePolicy.AllowsEntity(file)) return null;
		var e = Factory.Create(this, file, x, y);
		if (e == null) return null;
		CastEvents.BindTree(e, CastEvents.Next(CastEventSite.LoadEntity));
		TerrainProtection.Inherit(e, TerrainProtection.Source);
		beforeActivation?.Invoke(e);
		Activate(e);
		return e;
	}
	public override NoitaEntity Load(string file, float x, float y) => Spawn(file, x, y);

	internal void ApplyDamage(NoitaEntity target, float amount, string type, NoitaEntity source, NoitaComponent projectile,
		Damage.Blow? blow, string cause, bool critical, float knockback, CastDamageRoute route=CastDamageRoute.PreparedStrike, bool scaled=true,
		bool playerSpell=false)
	{
		CheckRegistry(target.World);
		if (!target.Alive || target.DeathSent || amount == 0) return;
		if (target.First<MortalBehaviour>() is { } mortal) {
			mortal.TakeDamage(Math.Abs(amount), source, cause ?? type, damageType: type, projectile: projectile,
				healing: amount < 0, critical: critical, knockback: knockback, blow: blow);
			return;
		}
		if (target is not CastActor actor || CastEvents.Current is not { } key || !MayHit(key) || actor.Health.Received(key)) return;
		var profile=actor.Combat;
		var owner=Damage.SampledOwner(source);
		bool direct=route==CastDamageRoute.Direct, healing=amount<0;
		bool summon=Perks.LitePerkCompanions.IsSummonDamage(source);
		bool rat=(source?.Root.First<ProjectileBehaviour>(true)?.Shooter?.Root ?? source?.Root)?.HasTag("rat")==true;
		if (!profile.CanReceive(owner?.Combat,actor==owner,summon,rat,healing,direct,type)) return;
		if (!actor.GeometryReady || actor.WaitingStatus.Count != 0) {
			DeferTargetHit(actor,key,ActorRead(actor,"DamageModelComponent combat fields"));
			return;
		}
		if (target.First("DamageModelComponent") == null) return;
		if (direct && Damage.UsesNativeHitRandom(actor)) RollEngine15();
		if (!healing && route==CastDamageRoute.Strike && actor.PlayerActor)
			amount=Progression.ToPlayer(amount*Balance.NoitaDamageUnit,Damage.ScaleOf(source),type,projectile,scaled)*Damage.HostileOf(source)/Balance.NoitaDamageUnit;
		if (!healing && actor.PlayerActor) amount *= Damage.BannerDefense(null,source);
		else if (!healing && direct && owner!=null) amount *= profile.BannerOffense;
		double delta=amount*Damage.Multiplier(actor,healing?"healing":type,healing?null:projectile);
		bool hosted=actor.HostSlot>=0;
		bool native=profile.Has(CastCombatProfile.Traits.NativeNpc|CastCombatProfile.Traits.NativeMortal);
		bool uncertain=false;
		if (!direct && hosted) {
			float points=(float)(delta*Balance.NoitaDamageUnit);
			if (delta<0) {
				if (!native) delta=-Math.Round(Math.Abs(points))/profile.Units;
			}
			else if (actor.PlayerActor) {
				int input=(int)Math.Clamp(Math.Round(points),1,int.MaxValue);
				delta=Math.Max(1,(int)(input*profile.DefenseShare*(1-Math.Clamp(profile.Endurance,0,1))))/profile.Units;
				uncertain=true; // Player.Hurt owns dodge, external hooks and the resolved hit.
			}
			else {
				bool tip=projectile?.Entity?.FilePath==VerletPhysicsBehaviour.RevengeTentacle;
				if (owner!=null && !tip) points=owner.Combat.ClassDamage(points,summon);
				bool authored=native && (projectile is ProjectileBehaviour || blow?.IncludesExplosion==true);
				if (!authored) points=Math.Max(1,(float)Math.Round(points));
				float channelPen=blow?.ChannelPenetration??SpellDefenseRules.ChannelPenetration(type);
				delta=profile.NpcImpact(points,critical,authored,owner!=null,owner?.Combat,summon,channelPen,NoitaWorldConfig.SpellDefenseRule)/profile.Units;
				uncertain=!authored && !tip || profile.Has(CastCombatProfile.Traits.ForeignNpc);
			}
		}
		double hpBefore=actor.Health.Value;
		if (delta==0 || !actor.Health.Predict(key,delta)) return;
		if (uncertain) actor.UncertainHealth.Add(key);
		actor.ApplyHealth();
		bool fatal=actor.Health.Value<=0;
		if (!native && !(direct && delta<0)) return;
		try {
			using (new DamageCallbackHealth.Scope(target, delta>0 && !uncertain ? hpBefore : null))
				foreach (var script in target.ComponentsOf("LuaComponent").OfType<LuaScriptComponent>().ToArray()) {
					if (script.S("script_damage_received").Length==0) continue;
					if (uncertain) throw ActorRead(actor,"host strike result for script_damage_received");
					ValidateScriptState(script);
					script.DamageReceived((float)delta,blow?.Message??cause??type,(blow?.Responsible??source)?.Id??0,fatal,projectile?.Entity);
				}
			if (fatal) {
				if (!actor.Detailed || uncertain) throw ActorRead(actor,"confirmed fatal HP and death callbacks");
				SendDeath(target);
			}
		}
		catch (UnavailableActorRead missing) { DeferTargetHit(actor,key,missing); }
	}

	private static void DeferTargetHit(CastActor actor, CastEventKey key, Exception missing)
	{
		// A hit's authority receipt includes this recipient's HP, even when the server rejects its damage.
		// Its callers still execute independent projectile motion, sibling hits, terrain and death payloads.
		OwnerCastReconciliation.Suspend(key,missing);
		actor.UncertainHealth.Add(key);
	}

	internal void Tick(long frame)
	{
		FrameCounter = frame;
		using var simulation = TerrainPrediction.BeginSimulation(Cells);
		bool cosmeticsUpdated = false;
		try {
			BeginEntityFrame();
			Content.Cells.MaterialBodyConversions.Flush(this);
			Bodies.Step(frame);
			if (_live.Count == 0 && !Explosion.HasScheduled(this) && !Particles.HasActive && Effects.Count == 0 && StatusTable.Count == 0 && !HasRunningGameEffects) return;
			if (_live.Count != 0 || Explosion.HasScheduled(this)) FollowActors();
			Explosion.Tick(this);
			int count = _live.Count;
			PrepareBodiesForScripts(count);
			RunGameEffects(_early);
			NativeStatuses.Tick(this);
			UpdateCrackWalkers();
			UpdateLifetimes();
			RunEntityBatch(count, _early);
			RetireMarkedEntities();
			Particles.Update();
			Effects.Update();
			cosmeticsUpdated = true;
			foreach (var laser in _personalLaserEmitters)
				if (laser.Enabled && laser.Entity is { Alive: true } holder) UpdateComponent(laser, holder);
		}
		finally {
			if (!cosmeticsUpdated) {
				Particles.Update();
				Effects.Update();
			}
			PrepareAmbienceSkyQueries();
			RetireEndedComponents(frame);
			ClearProjectileBatch();
			_personalLaserEmitters.Clear(); _early.Clear();
			UpdatedEntity = null; UpdatedComponent = null;
			_live.RemoveAll(e => !e.Alive);
		}
	}

	internal void Close()
	{
		foreach (var actor in StatusTable.Keys.ToArray()) NativeStatuses.Forget(actor);
		Bodies.Dispose();
		Explosion.Clear(this);
		foreach (var e in Entities.ToArray())
			if (e.Alive) { Bodies.DetachForTransfer(e); Unload(e); }
		Particles.Clear(); Effects.Clear();
	}
}
