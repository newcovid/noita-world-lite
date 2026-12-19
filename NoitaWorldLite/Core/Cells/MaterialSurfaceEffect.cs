using System;
using System.Globalization;
using System.Xml.Linq;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Cells;

/// <summary>Installed CosmeticParticleConfig attached to a material's exposed top.</summary>
internal sealed class MaterialSurfaceEffect
{
	internal readonly float Probability, MinLife, MaxLife, Drag, AirForce, AirScale;
	internal readonly Vec2 Velocity, VelocityMin, VelocityMax, Gravity;
	internal readonly bool ForceCreate, RenderBack, DrawOnGrid, DrawLong, Fade;
	private readonly int _minCount, _maxCount;

	internal MaterialSurfaceEffect(XElement element)
	{
		// The native pass constructs the defaults before the material's ParticleEffect is read.
		Probability = F("probability", 1);
		MinLife = F("lifetime.min", .5f);
		MaxLife = F("lifetime.max", 1);
		Drag = F("friction");
		AirForce = F("airflow_force");
		AirScale = F("airflow_scale");
		Velocity = new(F("vel.x"), F("vel.y"));
		VelocityMin = new(F("vel_random.min_x"), F("vel_random.min_y"));
		VelocityMax = new(F("vel_random.max_x"), F("vel_random.max_y"));
		Gravity = new(F("gravity.x"), F("gravity.y", 100));
		ForceCreate = B("cosmetic_force_create");
		RenderBack = B("render_back");
		DrawOnGrid = B("render_on_grid");
		DrawLong = B("draw_as_long");
		Fade = B("fade_based_on_lifetime", true);
		_minCount = I("count.min");
		_maxCount = I("count.max");

		float F(string name, float fallback = 0) => float.TryParse((string)element.Attribute(name), NumberStyles.Float,
			CultureInfo.InvariantCulture, out float value) && float.IsFinite(value) ? value : fallback;
		int I(string name) => int.TryParse((string)element.Attribute(name), NumberStyles.Integer,
			CultureInfo.InvariantCulture, out int value) ? value : 1;
		bool B(string name, bool fallback = false) => (string)element.Attribute(name) switch {
			"1" or "true" => true,
			"0" or "false" => false,
			_ => fallback,
		};
	}

	internal int Count(ref uint engineRandom) => NoitaRandom.EngineRange(ref engineRandom, _minCount, _maxCount);

	internal bool TryVelocity(ref uint engineRandom, ref double particleRandom, out Vec2 velocity)
	{
		// The chance uses the particle stream. The Y and X offsets then use the shared engine stream.
		if (NoitaRandom.RangeF(ref particleRandom, 0, 1) > Probability) {
			velocity = default;
			return false;
		}
		float y = Offset(ref engineRandom, VelocityMin.Y, VelocityMax.Y);
		float x = Offset(ref engineRandom, VelocityMin.X, VelocityMax.X);
		velocity = new(Velocity.X + x, Velocity.Y + y);
		return true;
	}

	internal float AllocatedLifetime(ref double particleRandom)
	{
		NoitaRandom.Step(ref particleRandom); // The native pass allocates a cosmetic slot.
		float life = NoitaRandom.RangeF(ref particleRandom, MinLife, MaxLife);
		NoitaRandom.Range(ref particleRandom, 0, 100); // The native pass replaces the constructor's raster draw with render_on_grid.
		return life;
	}

	private static float Offset(ref uint random, float a, float b)
	{
		float min = Math.Min(a, b), max = Math.Max(a, b);
		return min + NoitaRandom.EngineUnit(ref random) * (max - min);
	}
}
