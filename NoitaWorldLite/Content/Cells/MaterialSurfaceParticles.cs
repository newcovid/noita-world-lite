using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Cells;

/// <summary>Cosmetic particles requested by the visible tops of authored material pixels.</summary>
internal static class MaterialSurfaceParticles
{
	private readonly record struct Request(int X, int Y, ushort Material, int Order);
	private static readonly List<Request> Exposed = new();
	private static ulong _frame = ulong.MaxValue;
	private static ParticleUpdateBounds _view;
	private static int _blocksWide;
	private static uint _displayEngine = 1;
	private static double _displayRandom = 1;

	internal static void Clear()
	{
		Exposed.Clear();
		_frame = ulong.MaxValue;
		_displayEngine = 1;
		_displayRandom = 1;
	}

	internal static bool Begin(CellWorld world)
	{
		if (world?.Rules == null || _frame == Main.GameUpdateCount) return false;
		_frame = Main.GameUpdateCount;
		// The native pass places the 32×32 jobs on the drawn scene origin.
		Vector2 screen = new(Main.screenWidth, Main.screenHeight);
		Vector2 scene = screen / Main.GameViewMatrix.Zoom;
		Vector2 origin = (Main.screenPosition + (screen - scene) * .5f) / NoitaScale.Px;
		int x = (int)origin.X, y = (int)origin.Y;
		_view = new(x, y, x + (int)(scene.X / NoitaScale.Px) - 1, y + (int)(scene.Y / NoitaScale.Px) - 1);
		_blocksWide = ((_view.Right - _view.Left) >> 5) + 1;
		Exposed.Clear();
		return true;
	}

	internal static void EmitBeforeGrid(CellWorld world)
	{
		if (!Begin(world)) return;
		var effects = world.Rules.SurfaceEffects;
		for (int cy = _view.Top >> CellChunk.Bits; cy <= _view.Bottom >> CellChunk.Bits; cy++)
			for (int cx = _view.Left >> CellChunk.Bits; cx <= _view.Right >> CellChunk.Bits; cx++) {
				if (world.GetChunk(cx, cy) is not { Population: > 0 } chunk) continue;
				ReadOnlySpan<ushort> materials = chunk.ReadMaterials();
				int ox = cx << CellChunk.Bits, oy = cy << CellChunk.Bits;
				for (int i = 0; i < materials.Length; i++) {
					ushort material = materials[i];
					if (material == 0) {
						int next = materials[i..].IndexOfAnyExcept((ushort)0);
						if (next < 0) break;
						i += next;
						material = materials[i];
					}
					if (effects[material] != null && (i < CellChunk.Size || materials[i - CellChunk.Size] == 0))
						Collect(ox + (i & CellChunk.Mask), oy + (i >> CellChunk.Bits), material);
				}
			}
		MatterRenderer.CollectLocalLiquidSurfaces(world, _view);
		Emit(world);
	}

	internal static void Collect(int chunkX, int chunkY, List<(int Index, ushort Material)> candidates)
	{
		if (candidates == null) return;
		int ox = chunkX << CellChunk.Bits, oy = chunkY << CellChunk.Bits;
		foreach (var (index, material) in candidates)
			Collect(ox + (index & CellChunk.Mask), oy + (index >> CellChunk.Bits), material);
	}

	internal static void Collect(int x, int y, ushort material)
	{
		if (!_view.Contains(x, y) || ParticleContactGrid.CellTypeAt(x, y - 1) != 0) return;
		int column = x - _view.Left, row = y - _view.Top;
		int block = (row >> 5) * _blocksWide + (column >> 5);
		int order = (block << 10) | ((row & 31) << 5) | (column & 31);
		Exposed.Add(new(x, y - 1, material, order));
	}

	internal static void Emit(CellWorld world)
	{
		bool remote = Main.netMode == NetmodeID.MultiplayerClient;
		TWorld owner = TWorld.Instance;
		Particles particles = remote ? CosmeticReplica.ClientParticles : owner?.Particles;
		if (particles == null) return;
		if (!remote) BodyCells.CollectMaterialSurfaces(world);
		if (Exposed.Count == 0) return;
		// The native pass merges the 32×32 draw jobs in screen-grid order, then the native pass drains them.
		Exposed.Sort(static (a, b) => a.Order.CompareTo(b.Order));
		ref uint engine = ref (remote ? ref _displayEngine : ref owner.EngineRandomState);
		ref double random = ref (remote ? ref _displayRandom : ref world.MaterialParticleRandom);
		var rules = world.Rules;
		foreach (var (x, y, material, _) in Exposed) {
			MaterialSurfaceEffect effect = rules.SurfaceEffects[material];
			int count = effect.Count(ref engine);
			for (int i = 0; i < count; i++) {
				if (!effect.TryVelocity(ref engine, ref random, out Vec2 velocity)) continue;
				var appearance = GridParticleGlow.Classify(rules.Glow[material] > 0, effect.RenderBack, ultrabright: false);
				Vector2 at = NoitaScale.ToWorld(x, y);
				if (!particles.CanEmitMaterial(at, appearance, bounded: true) ||
					!effect.ForceCreate && ParticleContactGrid.CellTypeAt(x, y) != 0) continue;
				float life = effect.AllocatedLifetime(ref random);
				var color = new Color { PackedValue = rules.ParticleColour(material, x, y) };
				particles.EmitSurfaceMaterial(at + new Vector2(NoitaScale.Px * .5f), new(velocity.X, velocity.Y), color,
					life, appearance, ParticleContactGrid.MaterialType(material), effect);
				RuntimeDiagnostics.Observer?.Event("material_surface_particle", new { x, y, material, velocity, life, appearance });
			}
		}
	}
}
