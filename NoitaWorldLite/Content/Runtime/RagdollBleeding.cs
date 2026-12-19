using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// BLOOD_EXPLOSION / BLOOD_SPRAY parts carry one finite MaterialInventory. Their real and optional cosmetic emitters
/// consume the same material; the remaining amount and both emitter clocks survive BodyKeep's piece save.
/// </summary>
internal sealed class RagdollBleeding : NoitaComponent, IOrdered
{
	private const string Bag = "count_per_material_type";
	private static readonly HashSet<string> Noted = new(StringComparer.Ordinal);
	private readonly RagdollBloodRules.Store _store;
	private readonly string _material;
	private readonly Vector2 _outlet;
	private readonly RagdollBloodRules.VelocityRange _realVelocity, _cosmeticVelocity;
	private MaterialInventoryBehaviour _inventory;
	public int Order => 75;
	internal int InitialBudget => _store.Initial;
	internal int RemainingBudget => Remaining();
	internal int RealEmitted { get; private set; }
	internal int CosmeticEmitted { get; private set; }

	private RagdollBleeding(string material, RagdollBloodRules.Store store, Vector2 outlet,
		RagdollBloodRules.VelocityRange realVelocity, RagdollBloodRules.VelocityRange cosmeticVelocity)
		: base("RagdollBleeding") => (_material, _store, _outlet, _realVelocity, _cosmeticVelocity) =
			(material, store, outlet, realVelocity, cosmeticVelocity);

	/// <summary>
	/// Attach after every corpse body's mass is known. outletLocal and sourceToOutlet are Noita px; sourceToOutlet is
	/// the world-space vector from the living creature's origin to that outlet. The caller resolves the death's native FX.
	/// </summary>
	internal static RagdollBleeding Attach(TWorld world, NoitaEntity corpse, NoitaComponent damageModel, int ragdollFx,
		double partMass, double totalMass, float magicMultiplier, Vector2 outletLocal, Vector2 sourceToOutlet)
	{
		if (!Authority.Write() || !NoitaWorldConfig.EnemyDeathMatter || world == null || corpse == null || damageModel == null || !RagdollBloodRules.Bleeds(ragdollFx) ||
			corpse.First<RagdollBleeding>() != null || corpse.First<MaterialInventoryBehaviour>() != null ||
			Matter.Id(damageModel.S("blood_material")) == 0) return null;
		string material = damageModel.S("blood_spray_material");
		if (material.Length == 0) material = damageModel.S("blood_material");
		if (Matter.Id(material) == 0) return null;
		uint seed = (uint)world.Random.Next(0, int.MaxValue - 1);
		int amount = RagdollBloodRules.Budget(ragdollFx, partMass, totalMass, damageModel.I("ragdoll_blood_amount_absolute", -1),
			magicMultiplier, world.BloodProfile.Multiplier, RagdollBloodRules.Unit(ref seed));
		if (amount <= 0) return null;
		var state = new RagdollBloodRules.Store { Initial = amount, Remaining = amount,
			Cosmetic = damageModel.B("blood_spray_create_some_cosmetic"), RandomState = seed };
		float Unit() => RagdollBloodRules.Unit(ref state.RandomState);
		float cos = MathF.Cos(corpse.Rotation), sin = MathF.Sin(corpse.Rotation);
		Vector2 localDirection = new(sourceToOutlet.X * cos + sourceToOutlet.Y * sin, -sourceToOutlet.X * sin + sourceToOutlet.Y * cos);
		var real = RagdollBloodRules.Velocities(partMass, localDirection.X, localDirection.Y, Unit);
		var cosmetic = state.Cosmetic ? RagdollBloodRules.Velocities(partMass, localDirection.X, localDirection.Y, Unit) : default;
		var component = new RagdollBleeding(material, state, outletLocal, real, cosmetic);
		component.Add(world, corpse);
		string source = damageModel.Entity?.FilePath ?? "";
		if (Noted.Add(source))
			global::NoitaWorldLite.NoitaWorldMod.Instance?.Logger.Warn($"Ragdoll blood [ragdoll_blood_adaptation]: '{source}' uses a host outline outlet and a saved per-corpse random stream.");
		return component;
	}

	private void Add(TWorld world, NoitaEntity entity)
	{
		_inventory = (MaterialInventoryBehaviour)world.Factory.CreateComponent("MaterialInventoryComponent",
			new Dictionary<string, string> { ["kill_when_empty"] = "0", ["drop_as_item"] = "0", ["on_death_spill"] = "0" });
		_inventory.SetObjectField(Bag, _material, _store.Remaining);
		world.AddComponent(entity, _inventory);
		world.AddComponent(entity, this);
	}

	private int Remaining()
	{
		object held = _inventory?.GetObjectField(Bag, _material);
		if (held is int exact) return Math.Clamp(exact, 0, _store.Initial);
		float amount = held == null ? _store.Remaining : NoitaComponent.ToFloat(held);
		return !float.IsFinite(amount) || amount <= 0 ? 0 : amount >= _store.Initial ? _store.Initial : (int)amount;
	}

	public override void Update()
	{
		if (!Authority.Write() || !Matter.Active || World is not TWorld world || Entity is not { Alive: true }) return;
		ushort material = Matter.Id(_material);
		if (material == 0) return;
		_store.Remaining = Remaining();
		var pulse = RagdollBloodRules.Tick(_store);
		_inventory.SetObjectField(Bag, _material, _store.Remaining);
		var table = MatterSystem.Rules?.Table;
		float density = table != null && material < table.Density.Length ? table.Density[material] : 0;
		Emit(pulse.Real, pulse.RealFullness, _realVelocity, false);
		Emit(pulse.Cosmetic, pulse.CosmeticFullness, _cosmeticVelocity, true);
		RealEmitted += pulse.Real; CosmeticEmitted += pulse.Cosmetic;
		if (pulse.Remove) { world.SendDeath(Entity); world.Kill(Entity); }

		void Emit(int count, float fullness, RagdollBloodRules.VelocityRange velocity, bool cosmetic)
		{
			float cos = MathF.Cos(Entity.Rotation), sin = MathF.Sin(Entity.Rotation);
			float speed = density != 0 ? fullness * 4 / density : fullness;
			for (int i = 0; i < count; i++) {
				float Unit() => RagdollBloodRules.Unit(ref _store.RandomState);
				float vx = Between(velocity.XMin, velocity.XMax, Unit()) * speed;
				float vy = Between(velocity.YMin, velocity.YMax, Unit()) * speed;
				float px = _outlet.X + Unit() * 2 - 1, py = _outlet.Y + Unit() * 2 - 1;
				var position = new Vector2(Entity.X + px * cos - py * sin, Entity.Y + px * sin + py * cos) * NoitaScale.Px;
				var moving = NoitaScale.VelToWorld(new Vector2(vx * cos - vy * sin, vx * sin + vy * cos));
				if (cosmetic) {
					var (color, glow, _) = Particles.GridMaterialLook(_material);
					world.Particles.Emit(position, moving, color, (5 + Unit() * 5) * 60, glow: glow, fade: false,
						airForce: 1, airScale: 0.0833f, noitaAlpha: true, cellType: Particles.MaterialCellType(_material));
				}
				else Matter.EmitOne(position, moving, material, life: 3600, airForce: 1, airScale: 0.0833f, bounces: true);
			}
		}
	}

	private static float Between(float a, float b, float unit) => Math.Min(a, b) + Math.Abs(a - b) * unit;

	/// <summary>The piece save owns this snapshot; restoring it never recalculates a birth budget.</summary>
	internal static TagCompound Capture(NoitaEntity entity)
	{
		if (entity.First<RagdollBleeding>() is not { } blood) return null;
		var s = blood._store;
		return new TagCompound {
			["material"] = blood._material, ["initial"] = s.Initial, ["remaining"] = blood.Remaining(),
			["realWait"] = s.RealWait, ["cosmeticWait"] = s.CosmeticWait, ["random"] = unchecked((int)s.RandomState), ["cosmetic"] = s.Cosmetic,
			["realSelected"] = s.RealSelected, ["cosmeticSelected"] = s.CosmeticSelected,
			["x"] = blood._outlet.X, ["y"] = blood._outlet.Y,
			["realVelocity"] = Pack(blood._realVelocity), ["cosmeticVelocity"] = Pack(blood._cosmeticVelocity),
			["realEmitted"] = blood.RealEmitted, ["cosmeticEmitted"] = blood.CosmeticEmitted,
		};
	}

	internal static RagdollBleeding Restore(TWorld world, NoitaEntity corpse, TagCompound saved)
	{
		if (!Authority.Write() || saved == null || corpse.First<RagdollBleeding>() != null ||
			corpse.First<MaterialInventoryBehaviour>() != null || saved.GetInt("initial") <= 0) return null;
		var state = new RagdollBloodRules.Store {
			Initial = saved.GetInt("initial"), Remaining = Math.Clamp(saved.GetInt("remaining"), 0, saved.GetInt("initial")),
			RealWait = Math.Clamp(saved.GetInt("realWait"), 0, 4), CosmeticWait = Math.Clamp(saved.GetInt("cosmeticWait"), 0, 1),
			RandomState = unchecked((uint)saved.GetInt("random")), Cosmetic = saved.GetBool("cosmetic"),
			RealSelected = saved.GetBool("realSelected"), CosmeticSelected = saved.GetBool("cosmeticSelected"),
		};
		var component = new RagdollBleeding(saved.GetString("material"), state, new(saved.GetFloat("x"), saved.GetFloat("y")),
			Unpack(saved.Get<float[]>("realVelocity")), Unpack(saved.Get<float[]>("cosmeticVelocity"))) {
			RealEmitted = saved.GetInt("realEmitted"), CosmeticEmitted = saved.GetInt("cosmeticEmitted"),
		};
		component.Add(world, corpse);
		return component;
	}

	private static float[] Pack(RagdollBloodRules.VelocityRange range) => new[] { range.XMin, range.XMax, range.YMin, range.YMax };
	private static RagdollBloodRules.VelocityRange Unpack(float[] values) => values is { Length: 4 } ? new(values[0], values[1], values[2], values[3]) : default;
}
