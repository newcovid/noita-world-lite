using System;
using System.Linq;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Content.Runtime;

public sealed partial class PhysicsAIBehaviour
{
	private MaterialContactMessages _foodContacts;
	private NoitaComponent _foodDamage;
	private static bool _foodParticlesNoted;
	private static int? FoodCell(int x, int y)
	{
		if (Cells.BodyCells.TryCell(x, y, out _, out ushort body)) return body;
		if (Cells.MatterSystem.World is not { } cells) return null;
		ushort material = cells.MaterialAt(x, y);
		return material != 0 ? material : null;
	}
	private void InitializeFoodContacts()
	{
		if (Entity.First("DamageModelComponent") is not { } damage) return;
		if (_foodDamage != damage) {
			_foodDamage = damage;
			_foodContacts = new(!damage.B("materials_create_messages") ? Array.Empty<int>() : damage.S("materials_that_create_messages", "meat")
				.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(name => (int)Cells.Matter.Id(name)).ToArray());
			damage.Set("mCollisionMessageMaterials", _foodContacts.Materials);
			damage.Set("mCollisionMessageMaterialCountsThisFrame", _foodContacts.Counts);
		}
	}
	private void PublishFoodContacts(NoitaComponent animal)
	{
		InitializeFoodContacts();
		_foodContacts?.Update(_foodDamage, FoodCell, (material, count) => AnimalFood.Contact(animal, Cells.Matter.Id(animal.S("food_material")), material, count));
	}
	private bool TryEnterFood(NoitaComponent animal, NoitaEntity prey, PathFindingBehaviour path)
	{
		if (animal.I("ai_state") == 0) { animal.Set("ai_state", 18); animal.Set("mAiStateLastSwitchFrame", World.Frame); }
		animal.Set("ai_state_timer", World.Frame + 2);
		Entity.First("SpriteAnimatorComponent")?.Set("enabled", false);
		bool liquid = path?.CurrentNode is { } node && ((SpellWorld)World).FlightGrid.Liquid(FlyingPathSearch.Point.FromPixel((int)node.X, (int)node.Y));
		return AnimalFood.TryEnter(animal, _defaultJob.Tasks, prey, liquid, () => World.Random.Next(0, 32767));
	}

	private void UpdateFood(NoitaComponent animal, int state)
	{
		foreach (var controls in Entity.ComponentsOf("ControlsComponent")) controls.Set("mButtonDownRun", false);
		if (state == 4) {
			StopFoodMovement(); PlayAttackAnimation("raise_head"); return;
		}
		if (Cells.MatterSystem.World is not { } cells) return;
		ushort food = Cells.Matter.Id(animal.S("food_material")), particles = Cells.Matter.Id(animal.S("food_particle_effect_material"));
		using var operation = SpellTerrain.Begin();
		var terrain = new TerrainCut(Entity);
		var sprite = Entity.Components.OfType<SpriteBehaviour>().FirstOrDefault(c => c.Enabled);
		bool found = AnimalFood.Eat(animal, food, particles, sprite?.AnimationFrame == 2, FoodCell,
			(x, y, material) => terrain.ReplaceFoodCell(x, y, (ushort)material),
			() => World.Random.Next(0, 32767), particle => {
				if (particles == 0) return;
				if (!_foodParticlesNoted) {
					_foodParticlesNoted = true;
					NoitaWorldMod.Instance?.Logger.Warn("PhysicsAI [food_particles]: native mouth emission ranges use host cosmetic seeds, particle motion and update phase.");
				}
				var (colour, glow) = Particles.MaterialLook(animal.S("food_particle_effect_material"));
				((SpellWorld)World).Particles.Emit(new Microsoft.Xna.Framework.Vector2(particle.Position.X, particle.Position.Y) * NoitaScale.Px,
					new Microsoft.Xna.Framework.Vector2(particle.Velocity.X, particle.Velocity.Y) * NoitaScale.Px / 60,
					colour, Terraria.Main.rand.Next(300, 601), glow: glow, noitaAlpha: true,
					cellType: Particles.MaterialCellType(animal.S("food_particle_effect_material")));
			});
		terrain.Finish();
		if (!found) return;
		StopFoodMovement();
		if (AttackSprite?.AnimationName is not ("eat" or "lower_head" or "raise_head")) PlayAttackAnimation("lower_head");
	}

	private void StopFoodMovement()
	{
		foreach (var controls in Entity.ComponentsOf("ControlsComponent"))
			foreach (string field in new[] { "mButtonDownLeft", "mButtonDownRight", "mButtonDownUp" }) controls.Set(field, false);
		Entity.First("SpriteAnimatorComponent")?.Set("enabled", false);
	}
}
