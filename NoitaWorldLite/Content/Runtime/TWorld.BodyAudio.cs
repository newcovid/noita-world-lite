using System;
using Box2D.NetStandard.Dynamics.Bodies;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;
using Vector2 = Microsoft.Xna.Framework.Vector2;

namespace NoitaWorld.Content.Runtime;

public sealed partial class TWorld
{
	private readonly record struct BodyImpactMix(float SpeedMultiplier, float SizeMultiplier, float WallSize, float WallSpeedMultiplier);
	private BodyImpactMix? _bodyImpactMix;

	/// <summary>One-shot material audio for newly added first manifold points, consumed by the physics owner.</summary>
	internal void PlayBodyImpacts(PhysicsWorld physics)
	{
		if (physics.NewContacts.Count == 0 || !NativeAudioSystem.CanPublish ||
			NoitaRuntime.MaterialAudio is not { } relations || MatterSystem.Rules is not { } rules)
			return;
		BodyImpactMix mix = _bodyImpactMix ??= new(
			ReadMaterialAudioSetting("AUDIO_COLLISION_SPEED_MULTIPLIER", .01f),
			ReadMaterialAudioSetting("AUDIO_COLLISION_SIZE_MULTIPLIER", .15f),
			ReadMaterialAudioSetting("AUDIO_COLLISION_STATIC_WALL_INTENSITY", .2f),
			ReadMaterialAudioSetting("AUDIO_COLLISION_STATIC_WALL_SPEED_MULTIPLIER", .5f));

		foreach (PhysicsWorld.NewContact contact in physics.NewContacts) {
			// The native pass gates on relative point speed and reads the same fixture-order B speed for both sides.
			float relative = (contact.VelocityA - contact.VelocityB).Length();
			if (!(relative > 20f))
				continue;
			Body bodyA = contact.A, bodyB = contact.B;
			float bSpeed = contact.VelocityB.Length();
			// Generated Terraria terrain is the native synthetic wall side, regardless of the host's fixture order.
			if (bodyA.Type() == BodyType.Static && bodyA.UserData == null && bodyB.UserData is NoitaEntity) {
				(bodyA, bodyB) = (bodyB, bodyA);
				bSpeed = contact.VelocityA.Length();
			}
			MaterialDef a = BodyImpactMaterial(bodyA, rules), b = BodyImpactMaterial(bodyB, rules);
			string first = a?.S("audio_physics_material_solid") ?? "";
			string second = b?.S("audio_physics_material_solid") ?? "";
			if (first.Length == 0 && second.Length == 0)
				continue;
			Vector2 at = new(contact.At.X, contact.At.Y);
			float intensity = bSpeed * mix.SpeedMultiplier;
			if (first.Length != 0)
				PlayMaterialCollision(relations, first, at, intensity,
					ImpactFixtureArea(bodyA) * a.F("audio_size_multiplier", 1f) * mix.SizeMultiplier);
			if (second.Length != 0)
				PlayMaterialCollision(relations, second, at, intensity,
					ImpactFixtureArea(bodyB) * b.F("audio_size_multiplier", 1f) * mix.SizeMultiplier);
			else if (a?.B("audio_is_soft") == false && BodyImpactWall(at, first) is { } wall)
				PlayMaterialCollision(relations, wall, at, intensity * mix.WallSpeedMultiplier, mix.WallSize);
		}
	}

	private static MaterialDef BodyImpactMaterial(Body body, NoitaMaterials rules)
	{
		if (body.UserData is not NoitaEntity { Alive: true, Host: null } entity)
			return null;
		if (entity.First<FallingGround>() is { } piece && piece.Body == body)
			return rules.Defs[rules.Id(piece.Material)];
		foreach (var (shape, _, _, _) in BodyDamage.Shapes(entity, body))
			return rules.Defs[shape.BridgeMaterial];
		return null;
	}

	private static float ImpactFixtureArea(Body body)
	{
		// The native pass sums this body's fixture area and each directly linked other body's area.
		float area = FixtureArea(body);
		for (var link = body.GetJointList(); link != null; link = link.next)
			area += FixtureArea(link.other);
		return area;

		static float FixtureArea(Body owner)
		{
			double area = 0;
			for (var fixture = owner.GetFixtureList(); fixture != null; fixture = fixture.GetNext()) {
				fixture.Shape.ComputeMass(out var mass, 1d);
				area += mass.mass;
			}
			return (float)area;
		}
	}

	private static string BodyImpactWall(Vector2 at, string primary)
	{
		// The native pass starts down, checks eight directions and samples the previous ray cell plus the truncated direction.
		float angle = 0;
		for (int ray = 0; ray < 8; ray++, angle += MathF.PI / 4f) {
			float dx = -(float)Math.Sin(angle), dy = (float)Math.Cos(angle);
			if (!CellRay.Walk(at.X, at.Y, at.X + 3 * dx, at.Y + 3 * dy, BodyImpactRayPasses, out float px, out float py))
				continue;
			Vector2 sample = NoitaScale.ToWorld((int)px + (int)dx + .5f, (int)py + (int)dy + .5f);
			if (AudioMaterialAt(sample) is not { } material || material.B("audio_is_soft"))
				continue;
			string category = material.S("audio_physics_material_wall");
			if (category.Length != 0 && category != primary)
				return category;
		}
		return null;
	}

	private static bool BodyImpactRayPasses(int x, int y)
	{
		// The native pass admits platform type 1 and all projected body cells. The host supplies its own occupied tile pixels.
		CellWorld cells = MatterSystem.World;
		if (!cells.InBounds(x, y))
			return true;
		if (BodyCells.TryCell(x, y, out _, out _) || TileRay.SolidPixelAt(NoitaScale.ToWorld(x + .5f, y + .5f)))
			return false;
		ushort material = cells.Get(x, y);
		if (material == 0)
			return true;
		int platform = BodyPlatform.Type(cells.Rules.Defs[material]);
		if (!cells.Rules.LiquidCell[material])
			return platform != 1 && !cells.Rules.IsBox2D[material];
		if (!cells.M.Sand[material] || platform == 0)
			return true;
		if (cells.M.Kind[material] == CellKind.Solid)
			return false;
		CellChunk chunk = cells.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		int index = (y & CellChunk.Mask) * CellChunk.Size + (x & CellChunk.Mask);
		return chunk == null || (chunk.Flags[index] & CellChunk.Stuck) == 0 && chunk.Fall[index] != 0;
	}
}
