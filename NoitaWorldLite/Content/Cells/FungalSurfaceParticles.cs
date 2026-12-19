using System;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Cells;

/// <summary>The client-side grid sampler for the particle effect on a converted material's exposed top.</summary>
internal static class FungalSurfaceParticles
{
	private const int Width = WorldScale.PhysicsViewWidth, Height = WorldScale.PhysicsViewHeight;
	private const string Material = "fungal_shift_particle_fx";
	private readonly record struct Profile(float Chance, float Velocity, float MinVelocity, float MaxVelocity,
		float MinLife, float MaxLife, float Drag, float AirForce, float AirScale, PngImage Texture);
	private static NoitaMaterials _baseline;
	private static Profile _profile;
	private static ulong _last = ulong.MaxValue;
	internal static double LastSampleMs { get; private set; }

	internal static Rectangle View
	{
		get {
			Vector2 center = (Main.screenPosition + new Vector2(Main.screenWidth, Main.screenHeight) * 0.5f) / NoitaScale.Px;
			return new((int)MathF.Floor(center.X) - Width / 2, (int)MathF.Floor(center.Y) - Height / 2, Width, Height);
		}
	}

	internal static void Clear()
	{
		_baseline = null;
		_profile = default;
		_last = ulong.MaxValue;
		LastSampleMs = 0;
	}

	internal static void Prepare()
	{
		if (MatterSystem.BaseRules is not { } rules || ReferenceEquals(_baseline, rules)) return;
		_baseline = rules;
		var definition = rules.Defs[rules.Id(Material)];
		var effect = definition?.ParticleEffect;
		if (effect == null || (string)definition.Graphics?.Attribute("texture_file") is not { Length: > 0 } path ||
			NoitaRuntime.Image(path) is not { Width: > 0, Height: > 0 } texture) {
			_profile = default;
			return;
		}
		_profile = new(Math.Clamp(Read("probability"), 0f, 1f), Read("vel.y"), Read("vel_random.min_y"), Read("vel_random.max_y"),
			Read("lifetime.min"), Read("lifetime.max", 1f), Read("friction") / NoitaScale.TicksPerSecondF, Read("airflow_force"), Read("airflow_scale", 1f), texture);

		float Read(string name, float fallback = 0) => float.TryParse((string)effect.Attribute(name), NumberStyles.Float,
			CultureInfo.InvariantCulture, out float value) && float.IsFinite(value) ? value : fallback;
	}

	internal static void Emit(CellWorld world)
	{
		ulong frame = Main.GameUpdateCount;
		if (frame == _last) return;
		LastSampleMs = 0;
		if (world.Rules?.HasFungalProfiles != true) return;
		Particles particles = Main.netMode == NetmodeID.MultiplayerClient ? CosmeticReplica.ClientParticles : TWorld.Instance?.Particles;
		if (particles == null) return;
		_last = frame;
		Prepare();
		if (_profile.Chance <= 0) return;

		long start = Stopwatch.GetTimestamp();
		Rectangle view = View;
		var rules = world.Rules;
		int candidates = 0, emitted = 0;
		for (int cy = view.Top >> CellChunk.Bits; cy <= (view.Bottom - 1) >> CellChunk.Bits; cy++) {
			int oy = cy << CellChunk.Bits;
			for (int cx = view.Left >> CellChunk.Bits; cx <= (view.Right - 1) >> CellChunk.Bits; cx++) {
				if (world.GetChunk(cx, cy) is not { Population: > 0 } chunk) continue;
				int ox = cx << CellChunk.Bits;
				var materials = chunk.Mat;
				int startX = Math.Max(ox, view.Left);
				int endX = Math.Min(view.Right, ox + CellChunk.Size);
				int endY = Math.Min(view.Bottom, oy + CellChunk.Size);
				for (int y = Math.Max(oy, view.Top); y < endY; y++) {
					int row = (y - oy) << CellChunk.Bits;
					for (int x = startX; x < endX; x++) {
						int index = row + x - ox;
						ushort material = materials[index];
						if (!rules.IsFungalSlot(material) || rules.Table.Kind[material] == CellKind.Fire) continue;
						bool occupied;
						if (row == 0) ReadMatter(world, x, y - 1, out occupied);
						else CellWorld.MaterialIn(chunk, x - ox, y - oy - 1, out occupied);
						if (occupied) continue;
						candidates++;
						if (Unit(CellWorld.Hash(x, y, unchecked((int)frame))) >= _profile.Chance ||
							!world.Particles.HasCapacity(GridParticleAppearance.Front)) continue;
						if (EmitOne(particles, frame, x, y, material)) emitted++;
					}
				}
			}
		}
		LastSampleMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
		RuntimeDiagnostics.Observer?.Event("fungal_surface_scan", new { frame, candidates, emitted, view });
	}

	private static ushort ReadMatter(CellWorld world, int x, int y, out bool occupied)
	{
		if (!world.InBounds(x, y) || !ParticleContactGrid.Available(x, y)) {
			occupied = true;
			return 0;
		}
		if (world.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits) is { } chunk)
			return CellWorld.MaterialIn(chunk, x & CellChunk.Mask, y & CellChunk.Mask, out occupied);
		int tx = x >> WorldScale.TileBits, ty = y >> WorldScale.TileBits;
		int bit = (y & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (x & WorldScale.TileMask);
		ulong solids = world.Solids?.SolidCells(tx, ty) ?? 0;
		if ((solids >> bit & 1) != 0) {
			occupied = true;
			return 0;
		}
		byte amount = 0;
		if (Main.netMode == NetmodeID.MultiplayerClient) ClientMatter.ShownLiquid(tx, ty, out amount);
		else world.Liquids?.LiquidAt(tx, ty, out amount);
		occupied = (HostLiquid.Occupied(solids, amount) >> bit & 1) != 0;
		return 0;
	}

	internal static bool HitsGrid(Vector2 from, Vector2 to, out Vector2 lastFree)
	{
		lastFree = from;
		if ((MatterSystem.World ?? ClientMatter.World) is not { Rules: { } rules } world) return false;
		Vector2 start = from / NoitaScale.Px, finish = to / NoitaScale.Px;
		int steps = Math.Clamp((int)MathF.Ceiling(Vector2.Distance(start, finish)), 1, 60);
		for (int i = 1; i <= steps; i++) {
			Vector2 at = Vector2.Lerp(start, finish, i / (float)steps);
			ushort material = ReadMatter(world, (int)MathF.Floor(at.X), (int)MathF.Floor(at.Y), out bool occupied);
			if (occupied && (material == 0 || rules.Table.Kind[material] is not (CellKind.Gas or CellKind.Fire))) return true;
			lastFree = at * NoitaScale.Px;
		}
		return false;
	}

	internal static bool Bounce(Vector2 pos, Vector2 movement, ref Vector2 velocity)
	{
		const float minimumSpeed = 10f * NoitaScale.Px / NoitaScale.TicksPerSecondF;
		int x = (int)(pos.X / NoitaScale.Px), y = (int)(pos.Y / NoitaScale.Px), frame = unchecked((int)Main.GameUpdateCount);
		if (MathF.Abs(movement.X) > MathF.Abs(movement.Y)) velocity.X = -velocity.X;
		else velocity.Y = -velocity.Y;
		if (MathF.Abs(velocity.X) < minimumSpeed)
			velocity.X += MathHelper.Lerp(-minimumSpeed, minimumSpeed, Unit(CellWorld.Hash(x, y, frame ^ 0x7411)));
		velocity *= MathHelper.Lerp(0.1f, 0.3f, Unit(CellWorld.Hash(x, y, frame ^ 0x3617)));
		return velocity.LengthSquared() >= minimumSpeed * minimumSpeed;
	}

	private static bool EmitOne(Particles particles, ulong frame, int x, int y, ushort material)
	{
		int seed = unchecked((int)frame);
		float life = NoitaScale.SecondsToTicks(MathHelper.Lerp(_profile.MinLife, _profile.MaxLife, Unit(CellWorld.Hash(x, y, seed ^ 0x3a45))));
		if (life <= 0) return false;
		float velocityY = _profile.Velocity + MathHelper.Lerp(_profile.MinVelocity, _profile.MaxVelocity, Unit(CellWorld.Hash(x, y, seed ^ 0x7424)));
		var texture = _profile.Texture;
		uint color = texture.GetPixel(x % texture.Width, (y - 1) % texture.Height);
		particles.Emit(new Vector2(x + 0.5f, y - 0.5f) * NoitaScale.Px, NoitaScale.VelToWorld(new Vector2(0, velocityY)),
			new Color { PackedValue = color }, life, drag: _profile.Drag, airForce: _profile.AirForce, airScale: _profile.AirScale,
			noitaAlpha: true, drawLong: true, drawOnGrid: true, fungalSurface: true);
		RuntimeDiagnostics.Observer?.Event("fungal_surface_fleck", new { frame, x, y, material, life, velocityY, color });
		return true;
	}

	private static float Unit(uint hash) => (hash >> 8) * (1f / (1 << 24));
}
