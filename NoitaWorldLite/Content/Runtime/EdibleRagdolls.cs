using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using Terraria;

namespace NoitaWorld.Content.Runtime;

internal static class EdibleRagdolls
{
	private sealed record Fatal(string Type, int? Fx, string Material);
	private static readonly ConditionalWeakTable<NoitaEntity, Fatal> Deaths = new();
	[ThreadStatic] private static string _type;
	[ThreadStatic] private static int? _fx;
	[ThreadStatic] private static string _material;
	[ThreadStatic] private static NoitaEntity _target;
	internal static bool SuppressHitBlood(NoitaEntity entity) => ReferenceEquals(_target, entity) && _fx == 0;
	internal static string DamageTypeFor(NoitaEntity entity) => ReferenceEquals(_target, entity) ? _type : null;
	internal readonly struct DamageScope : IDisposable
	{
		private readonly string _beforeType;
		private readonly int? _beforeFx;
		private readonly string _beforeMaterial;
		private readonly NoitaEntity _beforeTarget;
		internal DamageScope(NoitaEntity target, string type, string fx, string material) {
			_beforeType = _type; _beforeFx = _fx; _beforeTarget = _target; _beforeMaterial = _material;
			if (!ReferenceEquals(_target, target)) { _fx = null; _material = null; }
			_target = target; _type = type;
			if (fx != null) { _fx = ParseFx(fx); _material = material; }
		}
		public void Dispose() { _type = _beforeType; _fx = _beforeFx; _target = _beforeTarget; _material = _beforeMaterial; }
	}
	internal static DamageScope EnterDamage(NoitaEntity target, string type, string fx = null, string material = null) => new(target, type, fx, material);
	internal static bool ConvertsCorpse(TWorld world, NoitaEntity target, NoitaComponent model) =>
		model is { } && model.B("create_ragdoll", true) && DeathFx(world, target, model, out _) == 5;
	internal static bool ConvertsPlayerCorpse(Player player) =>
		_target is PlayerProxy target && target.Player == player && _fx == 5 && _material != null &&
		_target.World is TWorld world && TerrainProtection.AllowsSource() && Matter.Id(_material) != 0 &&
		ConvertsCorpse(world, target, Electric.DamageModelOf(target));
	internal static void RememberFatal(NoitaEntity entity, string type)
	{
		bool current = ReferenceEquals(_target, entity);
		Deaths.Remove(entity); Deaths.Add(entity, new(current ? _type ?? type : type, current ? _fx : null, current ? _material : null));
	}
	internal static void RaiseProjectileFx(NoitaComponent projectile, int gunFx)
	{
		const string field = "ragdoll_fx_on_collision";
		if (gunFx > (ParseFx(projectile.S(field)) ?? 1))
			projectile.Set(field, gunFx);
	}

	private static int? ParseFx(string value) => string.IsNullOrEmpty(value) ? null : int.TryParse(value, out int number) ? number : value switch {
		"NONE" => 0, "NORMAL" => 1, "BLOOD_EXPLOSION" => 2, "BLOOD_SPRAY" => 3, "FROZEN" => 4,
		"CONVERT_TO_MATERIAL" => 5, "CUSTOM_RAGDOLL_ENTITY" => 6, "DISINTEGRATED" => 7, "NO_RAGDOLL_FILE" => 8,
		"PLAYER_RAGDOLL_CAMERA" => 9, _ => -1,
	};
	private static int DeathFx(TWorld world, NoitaEntity source, NoitaComponent model, out string frozenMaterial)
	{
		frozenMaterial = null;
		Deaths.TryGetValue(source, out var fatal);
		bool current = ReferenceEquals(_target, source);
		int fx = fatal?.Fx ?? (current ? _fx : null) ?? 1;
		string type = NewGamePlusRules.TypeName(fatal?.Type ?? (current ? _type : null) ?? "none");
		foreach (var effect in CreatureAllegiance.Effects(source)) {
			if (effect.I("frames", -1) == 0) continue;
			int stateFx = ParseFx(effect.S("ragdoll_effect")) ?? 0;
			if (stateFx <= fx) continue;
			fx = stateFx;
			frozenMaterial = stateFx == 4 ? effect.S("ragdoll_material") : null;
		}
		if (source is NpcProxy npc && npc.Npc.HasBuff(Terraria.ID.BuffID.Frozen)) fx = Math.Max(fx, 4);
		if (model.S("ragdoll_filenames_file").Length == 0) fx = 8;
		// damage model pass promotes NORMAL for projectile/explosion deaths, then applies ragdoll_fx_forced.
		int chance = int.TryParse(Core.Lua.NoitaApi.MagicNumber(NoitaRuntime.Vfs, "DAMAGE_BLOOD_SPRAY_CHANCE"), out int configured) ? Math.Clamp(configured, 0, 100) : 20;
		if (fx == 1 && type is "projectile" or "explosion" && world.Random.Next(1, 100) <= chance) fx = 3;
		int? forced = ParseFx(model.S("ragdoll_fx_forced"));
		return forced is { } chosen && chosen != 0 ? chosen : fx;
	}
	private static readonly HashSet<string> DisintegrationSources = new(StringComparer.Ordinal);
	internal static bool IsPart(string path) => path?.StartsWith("data/ragdolls/", StringComparison.Ordinal) == true;
	internal static bool IsCorpse(FallingGround part) => part.IsCorpse;

	internal static IEnumerable<(string File, bool[,] Mask)> Parts(string list)
	{
		if (string.IsNullOrEmpty(list) || !NoitaRuntime.Vfs.Exists(list)) yield break;
		foreach (string file in NoitaRuntime.Vfs.ReadText(list).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
			if (PhysicsBodyBehaviour.MaskOf(file) is { } mask)
				yield return (file, mask);
	}

	internal static List<NoitaEntity> Drop(TWorld world, NoitaEntity source, NPC npc)
	{
		if (!Authority.Write() || source is not { Alive: true, DeathSent: false, Dying: false } ||
			npc.GetGlobalNPC<NecromancyNPC>().Raised != null || Cells.PhysicsSystem.World == null || MatterSystem.Rules is not { } rules)
			return null;
		var damage = Electric.DamageModelOf(source);
		if (damage == null || !damage.B("create_ragdoll", true)) return null;
		string material = damage.S("ragdoll_material", "meat");
		bool isNoitaEnemy = TerrainProtection.IsNoitaEnemy(source);
		Deaths.TryGetValue(source, out var fatal);
		string converted = fatal?.Material ?? (ReferenceEquals(_target, source) ? _material : null);
		if (!string.IsNullOrEmpty(converted) && TerrainProtection.AllowsSource()) {
			int effect = DeathFx(world, source, damage, out _);
			bool playerConversion = effect == 5;
			if ((effect is 5 or 8) && EnemyDeathMatterRules.AllowsCorpseDrop(NoitaWorldConfig.EnemyDeathMatter, isNoitaEnemy, playerConversion)) {
				// The native pass chooses sprite ragdolls for targets without a ragdoll file.
				var stencil = new DeathMaterialStencil();
				CollectConversionSprites(source, stencil, damage.B("ragdollify_child_entity_sprites"));
				return stencil.Publish(world, effect == 5 ? converted : material,
					NoitaScale.FromWorld(npc.velocity) * NoitaScale.TicksPerSecondF, preserveArtwork: effect == 8);
			}
		}
		if (!EnemyDeathMatterRules.AllowsCorpseDrop(NoitaWorldConfig.EnemyDeathMatter, isNoitaEnemy, isPlayerMaterialConversion: false)) {
			if (source is CreatureProxy {
				FilePath: "data/entities/animals/boss_fish/fish_giga.xml", Retired: false
			} fishNoMatter && npc.ModNPC is NoitaCreature { Movement: NoitaCreature.Kind.Native, PuppetOf: < 0 } fishHost &&
				fishHost.Proxy == fishNoMatter && fishNoMatter.Npc == npc && !Polymorph.IsMorphed(npc)) {
				DisintegrateGiantFish(world, fishNoMatter, material);
				return [];
			}
			DisintegrateEnemy(world, source, npc, damage, material);
			return [];
		}
		ushort id = rules.Id(material);
		// Authored rigid materials such as wood_prop can form a physical corpse.
		if (id == 0 || (!rules.IsBox2D[id] && !IngestibleMaterial.Solid(rules.Defs[id]))) return null;
		int fx = DeathFx(world, source, damage, out string frozenMaterial);
		if (fx == 7 && source is CreatureProxy {
			FilePath: "data/entities/animals/boss_fish/fish_giga.xml", Retired: false
		} fish && npc.ModNPC is NoitaCreature { Movement: NoitaCreature.Kind.Native, PuppetOf: < 0 } host &&
			host.Proxy == fish && fish.Npc == npc && !Polymorph.IsMorphed(npc)) {
			DisintegrateGiantFish(world, fish, material);
			return [];
		}
		string list = damage.S("ragdoll_filenames_file");
		if (list.Length != 0 && (!IsPart(list) || list.EndsWith("/filenames_empty.txt", StringComparison.Ordinal))) return null;
		// The native pass selects the higher-priority effect's material before the no-file sprite branch.
		if (list.Length == 0 && fx is 4 or 8 && frozenMaterial is { Length: > 0 } &&
			rules.Id(frozenMaterial) is > 0 and var frozenId && rules.IsBox2D[frozenId])
			material = frozenMaterial;
		// The installed no-file branch sees the death script's drops before creating and turning the sprite body.
		if (fx == 8 && list.Length == 0) world.SendDeath(source);
		List<NoitaEntity> parts = list.Length == 0 ? DropSprites(world, source, npc, material, damage, fx == 8)
			: CreateListed(world, source, npc, list, material, damage);
		AttachBlood(world, source, damage, fx, parts);
		return parts;
	}

	private static void CollectConversionSprites(NoitaEntity entity, DeathMaterialStencil stencil, bool children)
	{
		if (!entity.Alive) return;
		foreach (var sprite in entity.Components.OfType<SpriteBehaviour>())
			if (sprite.TryRagdoll(out var pixels, out Vector2 position, out float angle))
				stencil.Add(pixels, position, angle);
		if (children)
			foreach (NoitaEntity child in entity.Children)
				CollectConversionSprites(child, stencil, true);
	}

	/// <summary>The same physical corpse supplies ordinary deaths and CUSTOM_RAGDOLL_ENTITY (native).</summary>
	internal static List<NoitaEntity> CreateListed(TWorld world, NoitaEntity source, NPC npc, string list, string material, NoitaComponent damage)
	{
		bool flip = source.ScaleX <= 0;
		float x = (int)(source.X + (source.ScaleX < 0 ? -1 : 1) * (damage?.F("ragdoll_offset_x") ?? 0));
		float y = (int)(source.Y + (damage?.F("ragdoll_offset_y") ?? 0));
		Vector2 velocity = NoitaScale.FromWorld(npc.velocity) * NoitaScale.TicksPerSecondF;
		var spawned = new List<NoitaEntity>();
		foreach (var (file, mask) in Parts(list)) {
			if (!IsPart(file) || NoitaRuntime.Image(file) is not { } art || BodyDamage.Count(mask) == 0) continue;
			int width = art.Width, height = art.Height;
			var shape = new bool[width, height];
			var values = new uint[width, height];
			var pixels = new uint[width * height];
			for (int j = 0; j < height; j++)
				for (int i = 0; i < width; i++) {
					int authoredX = flip ? width - 1 - i : i;
					if (shape[i, j] = mask[authoredX, j])
						pixels[j * width + i] = values[i, j] = art.GetPixel(authoredX, j);
				}
			Core.Physics.BodyOutline.SetValues(shape, values);
			var corpse = world.Register(new NoitaEntity { X = x - width / 2, Y = y - height / 2 });
			world.AddComponent(corpse, new FallingGround(shape, pixels) {
				SourceFile = file, Material = material, IsCorpse = true, CollisionGroup = ListedRagdoll.CollisionGroup,
				Velocity = velocity, Key = BodyKeep.NewKey(),
			});
			world.Activate(corpse);
			spawned.Add(corpse);
		}
		if (spawned.Count == 0) return spawned;
		bool motor = ListedRagdoll.HasMotor(world.Random.Next(0, 32767));
		var grounds = spawned.Select(e => e.First<FallingGround>()).ToArray();
		// Native cache compares coordinates before centering and uses the last image's origin for shared anchors.
		var origin = spawned[^1];
		var physics = Cells.PhysicsSystem.World;
		foreach (var joint in ListedRagdoll.Joints(grounds.Select(g => g.Mask).ToArray())) {
			var a = grounds[joint.A].Body; var b = grounds[joint.B].Body;
			if (a == null || b == null) continue;
			a.SetAngularDamping(ListedRagdoll.AngularDamping); b.SetAngularDamping(ListedRagdoll.AngularDamping);
			var link = physics.Join(a, b, origin.X + joint.X, origin.Y + joint.Y, weld: false,
				limit: ListedRagdoll.BreakForce(a.GetMass(), b.GetMass()), maxMotorTorque: motor ? ListedRagdoll.MotorTorque : 0);
			link.BreakDistance = MathF.Sqrt(2f);
		}
		return spawned;
	}

	private static List<NoitaEntity> DropSprites(TWorld world, NoitaEntity source, NPC npc, string material, NoitaComponent damage, bool randomTorque)
	{
		var spawned = new List<NoitaEntity>();
		bool children = damage.B("ragdollify_child_entity_sprites"), disintegrate = damage.B("ragdollify_disintegrate_nonroot");
		float damping = Math.Max(0, damage.F("ragdollify_root_angular_damping"));
		bool mainCreated = false;
		var rootBody = source.Components.OfType<PhysicsBodyBehaviour>().Select(c => c.OwnedBody).FirstOrDefault(b => b != null);
		Drop(source);
		return spawned;
		void Drop(NoitaEntity entity)
		{
			if (!entity.Alive) return;
			var body = entity.Components.OfType<PhysicsBodyBehaviour>().Select(c => c.OwnedBody).FirstOrDefault(b => b != null) ?? rootBody;
			foreach (var sprite in entity.Components.OfType<SpriteBehaviour>()) {
				if (!sprite.TryRagdoll(out var pixels, out Vector2 position, out float rotation)) continue;
				bool root = ReferenceEquals(entity, source), main = root && !mainCreated;
				Vector2 velocity = NoitaScale.FromWorld(npc.velocity) * NoitaScale.TicksPerSecondF;
				if (body != null) {
					var moving = body.GetLinearVelocityFromWorldPointPrecise(PhysicsWorld.ToMetersPrecise(position.X, position.Y)) * PhysicsWorld.PxPerMeter;
					velocity = new((float)moving.X, (float)moving.Y);
				}
				if (root && !main && disintegrate) {
					Disintegrate(world, source, pixels, position, rotation, velocity, material);
					continue;
				}
				if (rotation != 0) {
					Vector2 scale = sprite.StainContactPose().Scale;
					if (MathF.Abs(scale.X) == 1 && MathF.Abs(scale.Y) == 1 &&
						SpriteRagdoll.TryRotateForBody(pixels, new(position.X, position.Y), rotation, out var oriented, out var origin)) {
						// The native pass returns before creating a body if rotation removed all material.
						if (!oriented.Rgba.AsSpan().ContainsAnyExcept(0u)) continue;
						pixels = oriented;
						position = new(origin.X, origin.Y);
						rotation = 0;
					}
				}
				int width = pixels.Mask.GetLength(0), height = pixels.Mask.GetLength(1);
				var values = new uint[width, height];
				for (int y = 0; y < height; y++)
					for (int x = 0; x < width; x++) values[x, y] = pixels.Rgba[y * width + x];
				BodyOutline.SetValues(pixels.Mask, values);
				Vector2 pivot = new(pixels.Pivot.X, pixels.Pivot.Y);
				// The native pass truncates the transformed image's top-left before the body is created.
				Vector2 birth = rotation == 0 ? PhysicsBodyBehaviour.Body1Position(position, pivot, circle: false) : position;
				var corpse = world.Register(new NoitaEntity { X = birth.X, Y = birth.Y });
				var ground = new FallingGround(pixels.Mask, pixels.Rgba) {
					SourceFile = sprite.Def.ImageFile, Material = material, IsCorpse = true,
					Pivot = pivot, Angle = rotation,
					Velocity = velocity, Spin = body?.GetAngularVelocity() ?? 0,
					AngularDamping = main ? damping : 0,
				};
				world.AddComponent(corpse, ground);
				world.Activate(corpse);
				if (ground.Body is { } rigid) {
					// The native pass draws the initial torque after a no-file sprite body is built.
					if (randomTorque) rigid.ApplyTorque(world.RollEngineUnit() * 8f - 4f, true);
					BodyCells.PublishImageBirth(rigid, ground, ground.Mask, ground.Pivot, Matter.Id(ground.Material));
				}
				spawned.Add(corpse);
				mainCreated |= main;
			}
			if (children) foreach (var child in entity.Children) Drop(child);
		}
	}

	private static void DisintegrateEnemy(TWorld world, NoitaEntity source, NPC npc, NoitaComponent damage, string material)
	{
		var sprites = new List<(SpriteRagdoll.Pixels Pixels, Vector2 Position, float Angle)>();
		bool children = damage.B("ragdollify_child_entity_sprites");
		void Collect(NoitaEntity entity)
		{
			if (!entity.Alive) return;
			foreach (var sprite in entity.Components.OfType<SpriteBehaviour>())
				if (sprite.TryRagdoll(out var pixels, out Vector2 position, out float angle))
					sprites.Add((pixels, position, angle));
			if (children)
				foreach (var child in entity.Children)
					Collect(child);
		}
		Collect(source);
		if (sprites.Count == 0) return;

		const int maxParticles = 160;
		int total = 0;
		foreach (var (pixels, _, _) in sprites)
			foreach (uint rgba in pixels.Rgba)
				if (rgba >> 24 != 0) total++;
		if (total == 0) return;

		int stride = (total + maxParticles - 1) / maxParticles;
		var random = new Random(unchecked(source.Id * 397 ^ (int)world.Frame));
		int remaining = total, skip = random.Next(Math.Min(stride, remaining)), inGroup = 0;
		Vector2 baseVelocity = NoitaScale.FromWorld(npc.velocity) * NoitaScale.TicksPerSecondF;
		byte cellType = Particles.MaterialCellType(material);

		// Cosmetic-only pixel dissolve so disabled death matter leaves zero matter cells or rigid bodies.
		using var decoration = new CastEvents.Scope(null);
		foreach (var (pixels, position, angle) in sprites) {
			int width = pixels.Mask.GetLength(0);
			float cos = MathF.Cos(angle), sin = MathF.Sin(angle);
			for (int index = 0; index < pixels.Rgba.Length; index++) {
				uint rgba = pixels.Rgba[index];
				if (rgba >> 24 == 0) continue;
				if (inGroup++ == skip) {
					float x = index % width + .5f - pixels.Pivot.X, y = index / width + .5f - pixels.Pivot.Y;
					Vector2 at = position + new Vector2(x * cos - y * sin, x * sin + y * cos);
					Vector2 drift = new((random.NextSingle() * 40f - 20f) / NoitaScale.TicksPerSecondF, (random.NextSingle() * 40f - 25f) / NoitaScale.TicksPerSecondF);
					world.Particles.Emit(at * NoitaScale.Px, (baseVelocity / NoitaScale.TicksPerSecondF + drift) * NoitaScale.Px,
						new Color { PackedValue = rgba }, random.Next(25, 55),
						gravity: .03f * NoitaScale.Px, noitaAlpha: true, cellType: cellType);
				}
				if (inGroup < Math.Min(stride, remaining)) continue;
				remaining -= inGroup;
				if (remaining == 0) return;
				inGroup = 0;
				skip = random.Next(Math.Min(stride, remaining));
			}
		}
	}

	private static void Disintegrate(TWorld world, NoitaEntity source, SpriteRagdoll.Pixels pixels, Vector2 position, float angle, Vector2 velocity, string material)
	{
		if (DisintegrationSources.Add(source.FilePath))
			NoitaWorldLite.NoitaWorldMod.Instance?.Logger.Warn($"Sprite disintegration [ragdoll_disintegration_motion]: '{source.FilePath}' uses source pixels with host particle motion.");
		int width = pixels.Mask.GetLength(0), height = pixels.Mask.GetLength(1);
		float cos = MathF.Cos(angle), sin = MathF.Sin(angle);
		for (int y = 0; y < height; y++)
			for (int x = 0; x < width; x++) {
				if (!pixels.Mask[x, y]) continue;
				float dx = x + .5f - pixels.Pivot.X, dy = y + .5f - pixels.Pivot.Y;
				Vector2 at = position + new Vector2(dx * cos - dy * sin, dx * sin + dy * cos);
				Vector2 drift = new(world.Random.Next(-20, 21) / NoitaScale.TicksPerSecondF, world.Random.Next(-20, 21) / NoitaScale.TicksPerSecondF);
				world.Particles.Emit(at * NoitaScale.Px, (velocity / NoitaScale.TicksPerSecondF + drift) * NoitaScale.Px,
					new Color { PackedValue = pixels.Rgba[y * width + x] }, world.Random.Next(35, 66),
					gravity: .03f * NoitaScale.Px, noitaAlpha: true, cellType: Particles.MaterialCellType(material));
			}
	}

	private static void DisintegrateGiantFish(TWorld world, CreatureProxy fish, string material)
	{
		var sprite = fish.Components.OfType<SpriteBehaviour>().FirstOrDefault(c =>
			c.Def?.ImageFile == "data/entities/animals/boss_fish/body.png");
		if (sprite == null || !sprite.TryRagdoll(out var pixels, out Vector2 position, out float angle))
			return;

		// The 256×384 image can exceed a cosmetic packet. Sample across all opaque rows within the peer budget.
		const int maxParticles = 400;
		int remaining = 0;
		foreach (uint rgba in pixels.Rgba)
			if (rgba >> 24 != 0) remaining++;
		int stride = (remaining + maxParticles - 1) / maxParticles;
		var random = new Random(unchecked(fish.Id * 397 ^ (int)world.Frame));
		int skip = random.Next(Math.Min(stride, remaining)), inGroup = 0;
		int width = pixels.Mask.GetLength(0);
		float cos = MathF.Cos(angle), sin = MathF.Sin(angle);
		byte cellType = Particles.MaterialCellType(material);

		// Death is authoritative even when the killing cast's presentation is locally predicted.
		using var decoration = new CastEvents.Scope(null);
		for (int index = 0; index < pixels.Rgba.Length; index++) {
			uint rgba = pixels.Rgba[index];
			if (rgba >> 24 == 0) continue;
			if (inGroup++ == skip) {
				float x = index % width + .5f - pixels.Pivot.X, y = index / width + .5f - pixels.Pivot.Y;
				Vector2 at = position + new Vector2(x * cos - y * sin, x * sin + y * cos);
				// The native pass sends source colours with upward scatter and a 3–7 second life.
				float vy = random.NextSingle() * 200f - 200f;
				float vx = random.NextSingle() * 200f - 100f;
				world.Particles.Emit(at * NoitaScale.Px, NoitaScale.VelToWorld(new(vx, vy)),
					new Color { PackedValue = rgba }, NoitaScale.SecondsToTicks(3f + random.NextSingle() * 4f),
					gravity: NoitaScale.GravityToTick(100f), fade: false, noitaAlpha: true, drawLong: true,
					drawOnGrid: random.Next(101) >= 75, cellType: cellType);
			}
			if (inGroup < Math.Min(stride, remaining)) continue;
			remaining -= inGroup;
			if (remaining == 0) break;
			inGroup = 0;
			skip = random.Next(Math.Min(stride, remaining));
		}
	}

	private static void AttachBlood(TWorld world, NoitaEntity source, NoitaComponent damage, int fx, List<NoitaEntity> parts)
	{
		if (!RagdollBloodRules.Bleeds(fx)) return;
		double totalMass = parts.Sum(e => e.First<FallingGround>()?.Body?.GetMass() ?? 0);
		foreach (var part in parts) {
			var ground = part.First<FallingGround>();
			if (ground?.Body == null) continue;
			// The host's sprite/part conversion has no native split-cut array; use a valid boundary pixel as outlet.
			Vector2 outlet = Vector2.Zero; float farthest = -1;
			for (int y = 0; y < ground.Mask.GetLength(1); y++) for (int x = 0; x < ground.Mask.GetLength(0); x++) {
				if (!ground.Mask[x, y]) continue;
				Vector2 point = new Vector2(x, y) - ground.Pivot;
				if (point.LengthSquared() > farthest) { farthest = point.LengthSquared(); outlet = point; }
			}
			float cos = MathF.Cos(part.Rotation), sin = MathF.Sin(part.Rotation);
			Vector2 direction = new(part.X + outlet.X * cos - outlet.Y * sin - source.X, part.Y + outlet.X * sin + outlet.Y * cos - source.Y);
			RagdollBleeding.Attach(world, part, damage, fx, ground.Body.GetMass(), totalMass,
				NativeDifficultyRuntime.CorpseBloodMultiplier, outlet, direction);
		}
	}
}
