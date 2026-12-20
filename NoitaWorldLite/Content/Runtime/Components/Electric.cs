using System;
using System.Collections.Generic;
using System.Linq;
using NoitaWorld.Content.Cells;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// Electricity's entities: Noita spawns data/entities/misc/electricity.xml wherever electricity starts, and the
/// walker it carries runs in the matter layer (<see cref="Electricity"/>). The source world owns the walker;
/// observers receive its committed charge stamps.
/// </summary>
public static class Electric
{
	public const string WalkerFile = "data/entities/misc/electricity.xml";

	/// <summary>Walker entities spawned (tests count them).</summary>
	public static long Spawned;

	/// <summary>Loads electricity.xml at cell (x, y), as Noita does for sources, charges, explosions and shots in liquid.</summary>
	public static NoitaEntity SpawnWalker(float x, float y) => SpawnWalker(TWorld.Instance, x, y);

	internal static CellWorld CellsFor(EntityWorld world) => world is OwnerSpellWorld owner ? owner.Cells :
		world is TWorld && Authority.Write() ? MatterSystem.World : null;

	internal static NoitaEntity SpawnWalker(EntityWorld world, float x, float y, bool terminalBoxHeat = false, short dpsOwnerSlot = -1)
	{
		if (world is not SpellWorld spells || CellsFor(world) == null) return null;
		if (!world.IsPrivateCast) Spawned++;
		NoitaEntity walker = terminalBoxHeat && spells is TWorld host ? host.Spawn(WalkerFile, x, y, ForElectricBoxTerminal) :
			spells.Spawn(WalkerFile, x, y);
		if (dpsOwnerSlot >= 0 && world is TWorld && walker?.First<ElectricityBehaviour>()?.Spark is { } spark)
			spark.DpsOwnerSlot = dpsOwnerSlot;
		return walker;
	}

	internal static void Sound(SpellWorld world, Spark spark)
	{
		using var sound = new CastEvents.Scope(spark.Voice, spark.Birth);
		world?.PlaySound("data/audio/Desktop/materials.bank", "materials/electric_spark", spark.X, spark.Y);
	}

	internal static Spark SpawnSplitChild(Spark parent, int branch)
	{
		if (parent.Tag is not NoitaEntity { World: SpellWorld world } entity || string.IsNullOrEmpty(entity.FilePath))
			return null;
		// The native pass reloads the parent's entity type, and its component registers a new walker.
		using var origin = new CastEvents.Scope(parent.Voice?.Child((uint)CastEventSite.ElectricSplit, (uint)branch, 0), parent.Birth);
		if (!world.IsPrivateCast) Spawned++;
		var childSpark = world.Spawn(entity.FilePath, parent.X, parent.Y, child => {
			if (child.First<ElectricityBehaviour>() is { } component) component.HeatResponsibility = parent.Birth;
		})?.First<ElectricityBehaviour>()?.Spark;
		if (childSpark != null) {
			if (parent.DamageSource != 0) childSpark.DamageSource = parent.DamageSource;
			if (parent.DpsOwnerSlot >= 0) childSpark.DpsOwnerSlot = parent.DpsOwnerSlot;
		}
		return childSpark;
	}

	private static void ForElectricBoxTerminal(NoitaEntity walker)
	{
		if (walker.First<ElectricityBehaviour>() is { } electricity) electricity.TerminalBoxHeat = true;
	}

	internal static void SpawnPerkWalker(int x, int y, PlayerProxy owner, Func<int, int, bool> allowHeat)
	{
		if (MatterSystem.World is not { } cells)
			return;
		using var origin = CellOrigin.Enter((byte)(CellOrigin.Flags | cells.FlagsAt(x, y)));
		if (SpawnWalker(x, y)?.First<ElectricityBehaviour>()?.Spark is { } spark) {
			spark.DamageSource = owner.Id;
			spark.AllowHeat = allowHeat;
		}
	}

	/// <summary>A creature's or player's DamageModelComponent data: a Noita creature's own, else the proxy's.</summary>
	public static NoitaComponent DamageModelOf(NoitaEntity e) => e switch {
		NpcProxy { Npc.ModNPC: global::NoitaWorld.Content.Creatures.NoitaCreature c } => c.DamageData,
		NpcProxy { Npc.ModNPC: global::NoitaWorld.Content.Creatures.PhysicsCreature c } => c.DamageData,
		null => null,
		_ => e.First("DamageModelComponent"),
	};

	/// <summary>An enabled GameEffectComponent of <paramref name="effect"/> on the entity or its children (perks, held stones, a boss's own).</summary>
	public static bool HasEffect(NoitaEntity e, string effect) => HasEffect(e, effect, includeHolderClocks: true);

	internal static bool HasEffect(NoitaEntity e, string effect, bool includeHolderClocks)
	{
		if (e == null)
			return false;
		if (e is CastActor sampled && sampled.HasLocalEffect(effect)) return true;
		foreach (NoitaComponent c in e.Components)
			if (c.Enabled && c.TypeName == "GameEffectComponent" && c.S("effect") == effect &&
				(includeHolderClocks || c is not GameEffectBehaviour { OwnsTeleportClock: true }))
				return true;
		foreach (NoitaEntity child in e.Children)
			if (HasEffect(child, effect, includeHolderClocks))
				return true;
		return false;
	}

	private static readonly HashSet<string> Noted = new();

	/// <summary>Where electricity works otherwise than in Noita, said once a session.</summary>
	public static void Note(string key, string what)
	{
		lock (Noted)
			if (!Noted.Add(key))
				return;
		NoitaWorldMod.Instance?.Logger.Warn($"Electricity [{key}]: {what}.");
	}

	/// <summary>The keys noted this session (tests list them).</summary>
	public static IReadOnlyCollection<string> NotedKeys
	{
		get {
			lock (Noted)
				return Noted.ToArray();
		}
	}
}

/// <summary>
/// The rigid bodies' pixels of conducting materials (metal props, chains, wires) as the walkers see them: each frame a
/// walker runs, every dynamic body of such a material is laid onto the cells its pixels' centres fall in (Noita's bodies
/// are cells of the grid). The server's (or single player's): the walkers run there.
/// </summary>
public static class ElectricBodies
{
	private static readonly Dictionary<long, ushort> Laid = new();
	private static long _frame = -1;
	private static PhysicsWorld _world;

	private static long Key(int x, int y) => (long)x << 32 | (uint)y;

	/// <summary>The conducting body material at a cell, 0 where none is (<see cref="Electricity.BodyAt"/>).</summary>
	public static ushort At(int x, int y)
	{
		if (MatterSystem.World is not { } cells || Content.Cells.PhysicsSystem.World is not { OwnedBodies.Count: > 0 } pw)
			return 0;
		if (cells.Frame != _frame || pw != _world)
			Lay(cells.Frame, pw);
		return Laid.Count > 0 && Laid.TryGetValue(Key(x, y), out ushort m) ? m : (ushort)0;
	}

	private static void Lay(long frame, PhysicsWorld pw)
	{
		(_frame, _world) = (frame, pw);
		Laid.Clear();
		if (MatterSystem.Rules is not { } rules)
			return;
		foreach (var body in pw.OwnedBodies) {
			if (body.UserData is not NoitaEntity { Alive: true } e || e.Host != null)
				continue;
			foreach (var (_, mask, pivot, material) in BodyDamage.Shapes(e, body)) {
				ushort m = Matter.Id(material);
				if (m == 0 || !rules.Conductive[m])
					continue;
				Electric.Note("bodies", "a moving body's placed pixels conduct at their current grid positions");
				for (int y = 0; y < mask.GetLength(1); y++)
					for (int x = 0; x < mask.GetLength(0); x++)
						if (mask[x, y]) {
							var local = new System.Numerics.Vector2(x + 0.5f - pivot.X, y + 0.5f - pivot.Y) / PhysicsWorld.PxPerMeter;
							System.Numerics.Vector2 at = body.GetWorldPoint(local) * PhysicsWorld.PxPerMeter;
							Laid[Key((int)MathF.Floor(at.X), (int)MathF.Floor(at.Y))] = m;
						}
			}
		}
	}
}

/// <summary>
/// ElectricityComponent: a walker of electricity (<see cref="Spark"/>). The entity rides on its walker and dies with it.
/// hack_is_set_fire (fire.xml, candle flames) sets the cell it is on burning every frame instead, one energy a frame;
/// hack_is_material_crack (crack.xml, crack_ice.xml) makes it a crack walker (<see cref="CrackWalker"/>, <see cref="Cracks"/>).
/// </summary>
public sealed class ElectricityBehaviour() : NoitaComponent("ElectricityComponent"), IOrdered
{
	public int Order => 70;
	private CellWorld _cells;
	private Spark _spark;
	internal bool TerminalBoxHeat;
	internal CastEventKey? HeatResponsibility;

	public Spark Spark => _spark;

	/// <summary>The crack walker the entity rides on (hack_is_material_crack), null otherwise.</summary>
	public CrackWalker Crack { get; private set; }

	public override void OnAdded()
	{
		if (Electric.CellsFor(World) is not { } cells)
			return;
		_cells = cells;
		SpellWorld host = World as SpellWorld;
		if (B("hack_is_material_crack")) {
			if (B("hack_crack_ice"))
				MaterialBodyConversions.Trigger((int)Entity.X, (int)Entity.Y, Entity);
			// Noita's crack walker cracks ice and glass along a jagged line: no electricity
			Crack = CrackWalker.Start(Entity.X, Entity.Y, I("energy", 1000), I("speed", 32), I("splittings_min"), I("splittings_max"),
				I("splitting_energy_min"), I("splitting_energy_max"), host == null ? (uint)Main.rand.Next() : host.MaterialEffectRandom, Entity);
			if (host != null) {
				host.MaterialEffectRandom = Crack.Rng;
				host.RegisterCrack(this);
			}
			return;
		}
		if (B("hack_is_set_fire"))
			return;
		Electric.Note("approximations", "the charge glow uses Terraria lighting");
		var voice = CastEvents.Next(CastEventSite.ElectricWalker);
		var birth = HeatResponsibility ?? voice;
		// The native pass initializes the heading and nontrivial split ranges from the shared stream.
		_spark = cells.Electricity.Add(Entity.X, Entity.Y, I("energy", 1000), I("speed", 32), F("probability_to_heat"),
			I("splittings_min"), I("splittings_max"), I("splitting_energy_min"), I("splitting_energy_max"),
			seed: host == null ? birth?.RandomSeed(1) : host.MaterialEffectRandom, tag: Entity, terminalBoxHeat: TerminalBoxHeat,
			birth: birth, initializeFromEngine: host != null, voice: voice);
		if (host != null) host.MaterialEffectRandom = _spark.Rng;
	}

	public override void Update()
	{
		if (_cells == null)
			return;
		if (_cells != Electric.CellsFor(World)) {
			World.Kill(Entity); // the matter layer it walked in is gone
			return;
		}
		if (Crack != null) {
			StepCrack();
			return;
		}
		if (B("hack_is_set_fire")) {
			SetFire();
			return;
		}
		if (_spark == null)
			return;
		if (_spark.Dead) {
			World.Kill(Entity);
			return;
		}
		Entity.X = _spark.X;
		Entity.Y = _spark.Y;
		Set("energy", _spark.Energy);
	}

	/// <summary>One frame of the crack walker; walkers it splits into ride on new entities of the same file.</summary>
	private void StepCrack()
	{
		if (World is not SpellWorld world) return;
		var target = world.CrackTarget;
		target.Around(Crack.X, Crack.Y);
		try { Crack.Step(target, RegisterCrackChild, world.EngineDraw); }
		finally { target.Show(); }
		Entity.X = Crack.X;
		Entity.Y = Crack.Y;
		Set("energy", Crack.Energy);
		if (Crack.Dead)
			World.Kill(Entity);
	}

	private void RegisterCrackChild(CrackWalker child)
	{
		if (World.Load(Entity.FilePath, child.X, child.Y) is { } entity && entity.First<ElectricityBehaviour>() is { } component) {
			child.Tag = entity;
			component.Crack = child;
		}
	}

	/// <summary>Noita ignites the cell at the entity each frame, then spends one energy and goes at none left.</summary>
	private void SetFire()
	{
		int x = (int)Entity.X, y = (int)Entity.Y;
		_cells.Electricity.IgniteAt(x, y, _cells.MaterialAt(x, y));
		int energy = I("energy", 1000);
		if (energy <= 0)
			return;
		Set("energy", energy - 1);
		if (energy - 1 == 0)
			World.Kill(Entity);
	}

	public override void OnEntityDeath()
	{
		if (_spark != null)
			_spark.Dead = true;
	}
}

/// <summary>
/// ElectricitySourceComponent (electricity traps, thunder skulls): every emission_interval_frames, a walker on the first
/// conductor of each row of the disc of radius round it that isn't electrified already.
/// </summary>
public sealed class ElectricitySourceBehaviour() : NoitaComponent("ElectricitySourceComponent"), IOrdered
{
	public int Order => 71;

	public override void Update()
	{
		if (Electric.CellsFor(World) is not { } cells)
			return;
		int now = (int)World.Frame;
		if (now < I("mNextFrameEmitElectricity"))
			return;
		cells.Electricity.Emit((int)Entity.X, (int)Entity.Y, I("radius", 5), (x, y) => {
			Electric.SpawnWalker(World, x, y, dpsOwnerSlot: Damage.DpsOwnerSlotOf(Entity));
			Set("mNextFrameEmitElectricity", now + I("emission_interval_frames", 15));
		});
	}
}

/// <summary>
/// ElectricChargeComponent (electric spell cards in a held wand, thunder mages, shock powder): in a liquid it charges for
/// charge_time_frames, then emits a walker at itself every electricity_emission_interval_frames; out of it the charge
/// drains two a frame. The card's charge_indicator sparks show while it holds a charge, denser and closer in as it fills.
/// </summary>
public sealed class ElectricChargeBehaviour() : NoitaComponent("ElectricChargeComponent"), IOrdered
{
	public int Order => 72;

	public override void Update()
	{
		if (Electric.CellsFor(World) is not { } cells)
			return;
		int x = (int)Entity.X, y = (int)Entity.Y, charge = I("charge"), time = I("charge_time_frames", 120);
		if (cells.Electricity.Submerged(x, y)) {
			if (charge < time)
				charge++;
			else if (World.Frame % Math.Max(1, I("electricity_emission_interval_frames", 5)) == 0)
				Electric.SpawnWalker(World, Entity.X, Entity.Y, dpsOwnerSlot: Damage.DpsOwnerSlotOf(Entity)); // The native pass uses the original float pose after the cell test.
		}
		else if (charge >= 1)
			charge -= 2;
		Set("charge", charge);
		float f = time > 0 ? 1 - Math.Clamp(charge / (float)time, 0, 1) : 0;
		foreach (NoitaComponent c in Entity.Components) {
			if (!c.Tags.Contains("charge_indicator"))
				continue;
			c.Enabled = charge > 0;
			if (c.TypeName != "SpriteParticleEmitterComponent")
				continue;
			float v = F("fx_velocity_max", 120) * f;
			c.Set("randomize_velocity.min_x", -v);
			c.Set("randomize_velocity.max_x", v);
			c.Set("randomize_velocity.min_y", -v);
			c.Set("randomize_velocity.max_y", v);
			c.Set("emission_interval_min_frames", (int)(I("fx_emission_interval_min", 2) * f));
			c.Set("emission_interval_max_frames", (int)(I("fx_emission_interval_max", 15) * f));
		}
	}
}

/// <summary>
/// ElectricityReceiverComponent (traps, puzzle targets): electrified while a cell in the square of radius round it
/// (plus offset) was electrified within active_time_frames. Its Lua hears electricity_receiver_switched(is_electrified)
/// as that changes (switching on no more often than switch_on_msg_interval_frames) and electricity_receiver_electrified()
/// every electrified_msg_interval_frames while it lasts.
/// </summary>
public sealed class ElectricityReceiverBehaviour() : NoitaComponent("ElectricityReceiverComponent"), IOrdered
{
	public int Order => 73;

	/// <summary>Switch messages sent (tests read them).</summary>
	public int SwitchedOn, SwitchedOff;

	public override void Update()
	{
		if (Electric.CellsFor(World) is not { } cells)
			return;
		// the matter layer's clock: the stamps are its frames
		int now = (int)cells.Frame, active = I("active_time_frames", 1), last = I("mLastFrameElectrified", -1000), r = I("radius", 1);
		int cx = (int)Entity.X + I("offset_x"), cy = (int)Entity.Y + I("offset_y");
		bool wasActive = now - last - 1 < active;
		if (cells.Electricity.AnyRecent(cx - r, cy - r, cx + r, cy + r))
			Set("mLastFrameElectrified", last = now);
		bool isActive = now - last < active;
		int every = I("electrified_msg_interval_frames", -1);
		if (isActive && every >= 0 && now >= I("mNextElectrifiedMsgFrame")) {
			Set("mNextElectrifiedMsgFrame", now + every);
			foreach (LuaScriptComponent lua in Entity.Components.OfType<LuaScriptComponent>().ToArray())
				TWorld.SafeCall(lua, lua, static l => l.ElectricityReceiverElectrified());
		}
		if (isActive == wasActive)
			return;
		if (isActive) {
			int gap = I("switch_on_msg_interval_frames");
			if (gap > 0) {
				if (now < I("mNextSwitchOnMsgFrame"))
					return;
				Set("mNextSwitchOnMsgFrame", now + gap);
			}
			SwitchedOn++;
		}
		else
			SwitchedOff++;
		foreach (LuaScriptComponent lua in Entity.Components.OfType<LuaScriptComponent>().ToArray())
			TWorld.SafeCall(lua, (lua, isActive), static s => s.lua.ElectricityReceiverSwitched(s.isActive));
	}
}
