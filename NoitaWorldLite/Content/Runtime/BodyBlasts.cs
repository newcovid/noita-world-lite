using System.Globalization;
using System.Linq;
using Box2D.NetStandard.Dynamics.Bodies;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// Rigid bodies of a solid_on_collision_explode material (brimstone's sulphur_box2d, the meteorites, collapsed
/// concrete) go off where they hit something (Noita's collision handler): at the contact point, with the radius
/// <see cref="BodyCellRule.ContactExplosionRadius"/> takes from the body's speed and Noita mass and the material's
/// ExplosionConfig.
/// </summary>
public static class BodyBlasts
{
	/// <summary>Explosions set off by contacts so far, and the last one's radius (tests).</summary>
	public static int Started;
	public static float LastRadius;

	/// <summary>
	/// After a physics step: each dynamic body of such a material at its fastest contact of the step, with its velocity
	/// after the step, as Noita's handler reads the body's (vanilla 2026-10-28: brimstone dropped at 40 units/s onto rock
	/// is handled at 15, grazing the floor at 110 at 96).
	/// </summary>
	public static void AfterStep(PhysicsWorld pw) => AfterStep(pw, TWorld.Instance);

	internal static void AfterStep(PhysicsWorld pw, SpellWorld world)
	{
		if (world == null || pw.Touches.Count == 0 || MatterSystem.Rules is not { } rules)
			return;
		foreach (var (body, (at, _, _)) in pw.Touches.ToList()) {
			if (body.Type() != BodyType.Dynamic || body.UserData is not NoitaEntity { Alive: true } e || e.Host != null)
				continue;
			ushort m = Material(world, e, body, rules);
			if (m == 0) continue;
			var cause = CastBodyContacts.Next(pw, body, blast: true);
			if (world.IsPrivateCast && !cause.HasValue) continue;
			using var contact = new CastEvents.Scope(cause);
			if (world is OwnerSpellWorld owner) owner.Bodies.ReadBody(body);
			float speed = body.GetLinearVelocity().Length() * PhysicsWorld.PxPerMeter / BodyCellRule.PxPerUnit;
			if (BodyCellRule.ContactExplosionRadius(speed, BodyCells.NoitaMass(e, body), rules.ExplosionPower[m], rules.ExplosionRadiusMin[m],
				rules.ExplosionRadiusMax[m], rules.ExplosionVelocityMin[m], rules.ExplosionProbability[m], CastEvents.UnitRandom) is not float r)
				continue;
			BodyCells.Note("contact_blast", "a body's hit explosion goes off at its fastest contact of the step, with the body's velocity after the step (Noita: per collision record)");
			try {
				if (world is TWorld hostWorld && BodyCharacterContacts.IsHostFallingGround(e))
					BodyCharacterContacts.ObserveHostBodyBeforeBlast(hostWorld, body, e);
				using var origin = TerrainProtection.Enter(e);
				ExplodeContact(world, e, body, (int)at.X, (int)at.Y, m, r, rules);
				if (!world.IsPrivateCast) { Started++; LastRadius = r; }
			}
			catch (PredictionTerrainUnavailableException error) when (world.IsPrivateCast && cause.HasValue) {
				OwnerCastReconciliation.Suspend(cause.Value, error);
			}
		}
	}

	private static void ExplodeContact(SpellWorld world, NoitaEntity bodyEntity, Body body, int x, int y, ushort material, float radius, NoitaMaterials rules)
	{
		if (ResolveBlastSource(world, bodyEntity, body) is { } source &&
			material < rules.Defs.Count && rules.Defs[material].Explosion is { } cfg) {
			var comp = new NoitaComponent("ExplosionComponent");
			foreach (var a in cfg.Attributes())
				comp.SetObjectField("config_explosion", a.Name.LocalName, a.Value);
			comp.SetObjectField("config_explosion", "explosion_radius", radius.ToString(CultureInfo.InvariantCulture));
			comp.SetObjectField("config_explosion", "never_cache", "0");
			Explosion.Do(world, x, y, comp, "config_explosion", source, 1f);
			return;
		}
		MatterSystem.Explode(x, y, material, radius);
	}

	private static NoitaEntity ResolveBlastSource(SpellWorld world, NoitaEntity bodyEntity, Body body)
	{
		if (bodyEntity == null) return null;
		if (world is OwnerSpellWorld ownerWorld) {
			if (!ownerWorld.Bodies.TryBody(body, out var mirror) || mirror.Hosted)
				return null;
			foreach (var image in mirror.Images) {
				if (!image.Loose || image.IsCorpse || (image.Origin & CellChunk.EnemyMatter) != 0 || image.CasterSlot < 0)
					continue;
				foreach (var actor in ownerWorld.Actors)
					if (actor.Alive && actor.PlayerActor && actor.HostSlot == image.CasterSlot)
						return actor;
			}
			return null;
		}
		if (world is not TWorld) return null;
		return BodyCharacterContacts.TryGetFallingGroundCaster(bodyEntity, out int casterId, requireDamagesPlayer: false)
			? world.Get(casterId)
			: null;
	}

	private static ushort Material(SpellWorld world, NoitaEntity entity, Body body, NoitaMaterials rules)
	{
		if (world is OwnerSpellWorld owner && owner.Bodies.TryBody(body, out var mirror)) {
			if (mirror.Hosted) return 0;
			foreach (var image in mirror.Images)
				if (ExplodingMaterial(image, rules) is var id and > 0) return id;
			return 0;
		}
		foreach (var (shape, mask, _, material) in BodyDamage.Shapes(entity, body)) {
			ushort id = BodyCellRule.ContactExplosionMaterial(mask, shape.PixelMaterials, shape.BridgeMaterial,
				m => Explodes(m, rules), Matter.Id(material));
			if (id > 0) return id;
		}
		if (entity.First<FallingGround>() is { } piece && piece.Body == body)
			return BodyCellRule.ContactExplosionMaterial(piece.Mask, piece.PixelMaterials, Matter.Id(piece.Material),
				m => Explodes(m, rules));
		return 0;
	}

	private static ushort ExplodingMaterial(OwnerBodyImage image, NoitaMaterials rules) =>
		BodyCellRule.ContactExplosionMaterial(image.Mask, image.PixelMaterials, image.ImpactMaterial,
			m => Explodes(m, rules), image.StainMaterial);

	private static bool Explodes(ushort material, NoitaMaterials rules) =>
		material > 0 && material < rules.CollisionExplode.Length &&
		rules.CollisionExplode[material] && rules.ExplodesWhenBurnt[material];
}
