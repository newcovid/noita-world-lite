using System.Linq;
using System.Numerics;
using Box2D.NetStandard.Dynamics.Bodies;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;
using Color = Microsoft.Xna.Framework.Color;
using XnaVector = Microsoft.Xna.Framework.Vector2;

namespace NoitaWorld.Content.Cells;

internal static partial class BodyCells
{
	internal static int ImpactDrops, ImpactTransfers;
	internal static System.Action<Body, ushort, ushort, int, bool> ImpactObserved;
	internal static void MaterialImpacts(PhysicsWorld physics, CellWorld cells)
	{
		if (physics.NewContacts.Count == 0 || TWorld.Instance is not { } world) return;
		bool viewReady = false;
		foreach (var contact in physics.NewContacts) {
			Impact(contact.A, contact.At, contact.VelocityA);
			Impact(contact.B, contact.At, contact.VelocityB);
		}
		void Impact(Body body, Vector2 point, Vector2 velocity)
		{
			if (!Bodies.TryGetValue(body, out var placed) || placed.Members == 0 ||
				body.UserData is not NoitaEntity { Alive: true, Host: null } entity) return;
			ushort primary = placed.BridgeMaterial, target = cells.Rules.CollisionMaterial[primary];
			float power = cells.Rules.CollisionSplashPower[primary];
			int emitted = 0;
			if (target != 0 && power > 0 && body.GetLinearVelocity().LengthSquared() > .04f) {
				if (!viewReady) { cells.Particles.RefreshViews(); viewReady = true; }
				bool glow = cells.Rules.Glow[target] > 0;
				bool CanCreate(BodyImpactSplash.Attempt attempt)
				{
					int x = (int)attempt.Position.X, y = (int)attempt.Position.Y;
					return cells.Particles.HasCapacity(target) && cells.Particles.InLocalView(x, y) &&
						(attempt.Force || ParticleContactGrid.CellTypeAt(x, y) == 0);
				}
				void Create(BodyImpactSplash.Drop drop)
				{
					uint colour = MatterRenderer.CellColor(target, (int)(drop.Position.X - .5f), (int)(drop.Position.Y - .5f));
					world.Particles.Emit(new XnaVector(drop.Position.X, drop.Position.Y) * NoitaScale.Px,
						new XnaVector(drop.Velocity.X, drop.Velocity.Y) * (NoitaScale.Px / NoitaScale.TicksPerSecondF), new Color { PackedValue = colour },
						NoitaScale.SecondsToTicks(drop.Lifetime), NoitaScale.GravityToTick(100f), glow: glow, fade: false, noitaAlpha: true,
						drawOnGrid: drop.DrawOnGrid, appearance: GridParticleGlow.Classify(glow, true, false),
						cellType: ParticleContactGrid.MaterialType(target));
				}
				emitted = BodyImpactSplash.Emit(point, velocity / PhysicsWorld.PxPerMeter, body.GetLinearVelocity().Length(),
					placed.Members, placed.Width, placed.Height, ImpactBounds(body, placed), power, ref _rng,
					ref cells.MaterialParticleRandom, CanCreate, Create);
				ImpactDrops += emitted;
			}
			bool converted = cells.Rules.CollisionConvert[primary] && Materialize(cells, world, body, entity, MaterialImages(entity, body).ToArray(), target);
			if (converted) ImpactTransfers++;
			ImpactObserved?.Invoke(body, primary, target, emitted, converted);
		}
	}

	private static Vector4 ImpactBounds(Body body, Placed placed)
	{
		Vector2 At(int x, int y) => PhysicsWorld.ToPixels(body.GetWorldPointPrecise(PhysicsWorld.ImageToMeters(x, y)));
		int left = placed.LocalLeft, top = placed.LocalTop, right = left + placed.Width, bottom = top + placed.Height;
		var a = At(left, top); var b = At(right, top); var c = At(left, bottom); var d = At(right, bottom);
		var lower = Vector2.Min(Vector2.Min(a, b), Vector2.Min(c, d));
		var upper = Vector2.Max(Vector2.Max(a, b), Vector2.Max(c, d));
		return new(lower.X, lower.Y, upper.X, upper.Y);
	}
}
