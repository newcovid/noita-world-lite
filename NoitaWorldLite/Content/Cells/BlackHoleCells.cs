using System;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using Terraria;

namespace NoitaWorld.Content.Cells;

/// <summary>Black hole pass cell rays over the shared body, loose-matter and host-ground occupancy.</summary>
internal sealed class BlackHoleCells
{
	private CellWorld _world;
	private short _pull = -1;

	public void Update(SpellWorld world, NoitaComponent hole)
	{
		if (!NoitaWorldConfig.TerrainDestruction || MatterSystem.World is not { } w) return;
		if (_world != w) { _world = w; _pull = w.Particles.NewAttractor(); }
		float cx = hole.Entity.X, cy = hole.Entity.Y, radius = hole.F("radius", 16), force = hole.F("particle_attractor_force", 2);
		w.Particles.SetAttractor(_pull, cx, cy, force);
		bool Occupied(int x, int y) {
			if (hole.World.IsPrivateCast ? w.RigidAt(x,y) is { RemoveRequested: false } : BodyCells.TryCell(x,y,out _,out _)) return true;
			w.MaterialAt(x,y,out bool occupied); return occupied;
		}
		void Consume(int x, int y) {
			uint colour = world.IsPrivateCast ? w.RigidAt(x, y)?.Colour ?? 0 : BodyPixelColour(x, y);
			if (!SpellTerrain.ConsumeBody(x,y,out ushort material)) {
				material = w.MaterialAt(x,y);
				if (w.IsExternalSolid(x,y)) {
					int i=x>>WorldScale.TileBits, j=y>>WorldScale.TileBits;
					if (!WorldGen.InWorld(i,j,10)) return;
					var tile=new SpellTerrain.Foreground(i,j);
					int limit=CellEaterBehaviour.BaseMaxDurability+(hole.Entity.Root.First<ProjectileBehaviour>()?.DurabilityBonus ?? 0);
					if (!CellEaterBehaviour.CanEatGround(tile, limit, blackHole: true)) return;
					if (!tile.Bitable(out material,allowCursed:true)) { CellEaterBehaviour.EatTile(i,j,limit); return; }
					SpellTerrain.FellSupportedTreeIfAny(i, j, limit, hole.Entity, margin: 10);
					colour = MaterialBodyConversions.ColourAt(x, y, material);
					int detail=0, bit=((y&WorldScale.TileMask)<<WorldScale.TileBits)|(x&WorldScale.TileMask);
					var bite=GroundBites.Take(i,j,1UL<<bit,ref detail); bite.Material=material;
					GroundBites.Settle(i,j,i,j);
					GroundBites.Scatter(new() { bite },blasted:false);
					if (bite.Taken==0) return;
				}
				else {
					if (w.Rules != null && w.Rules.IsProtectedLiquid(material)) return;
					colour = MaterialBodyConversions.ColourAt(x, y, material);
					if (w.Get(x, y) != 0) { if (!w.Set(x, y, 0)) return; }
					else if (!w.TakeHostCell(x, y)) return;
				}
			}
			Matter.CellsTouched++;
			var d = new Vector2(x-cx,y-cy);
			if (d != Vector2.Zero) d.Normalize();
			// The native pass pays two initial velocity draws even though it immediately replaces the velocity.
			world.RollEngine15();
			world.RollEngine15();
			uint next = world.EngineRandomState;
			bool drawLong = (NoitaRandom.EngineRoll15(ref next) & 1) == 0;
			// The native pass uses the foreground pool and pays its three particle draws only on admission.
			if (w.Particles.Add(x + .5f,y + .5f,-d.Y*force*4/60,d.X*force*4/60,material,gravity:0,
				life:120,airForce:1,airScale:0.05f,pull:_pull,carriesCell:false,drawLong:drawLong,bounded:true,
				birthColour:colour,renderBack:false)) {
				NoitaRandom.Step(ref w.MaterialParticleRandom);
				NoitaRandom.Step(ref w.MaterialParticleRandom);
				NoitaRandom.Step(ref w.MaterialParticleRandom);
				world.RollEngine15();
			}
		}
		BlackHoleRay.Erode(cx,cy,radius,()=>world.RollEngineUnit()*MathF.Tau-MathF.PI,Occupied,Consume);
	}

	private static uint BodyPixelColour(int x, int y)
	{
		if (!BodyCells.TryImagePixel(x, y, out _, out var source, out var local, out _)) return 0;
		return source switch {
			FallingGround ground => ground.ShownColour(local.X, local.Y),
			PhysicsImageShapeBehaviour shape => shape.ShownColour(local.X, local.Y),
			_ => 0
		};
	}
}
