using System;

namespace NoitaWorld.Core.Audio;

/// <summary>The installed ambience event's twelve biome controls, in worker command order.</summary>
internal sealed class AmbienceMix
{
	private static readonly string[] Names = [
		"vault", "wandcave", "cave", "crypt", "temple", "desert", "hills",
		"snowcastle", "snowcave", "rainforest", "excavationsite", "fungicave",
	];
	private readonly float[] _layers = new float[Names.Length];

	internal ReadOnlySpan<float> Layers => _layers;
	internal float Gain(string name) => Array.IndexOf(Names, name) is var index && index >= 0 ? _layers[index] : 0;
	internal float SkyLight { get; private set; }
	internal float Altitude { get; private set; }
	internal float Rain { get; private set; }
	internal float RainPan { get; private set; }

	internal bool Update(string baseLayer, string surfaceLayer, float sky, float altitude, float rain, float pan)
	{
		float light = Math.Clamp(sky, 0f, 1f);
		float height = Math.Clamp(altitude, -1f, 1f);
		float drizzle = Math.Clamp(rain, 0f, 1f) * MathF.Sqrt(MathF.Sqrt(light));
		float panning = Math.Clamp(pan, -1f, 1f);
		bool changed = (SkyLight, Altitude, Rain, RainPan) != (light, height, drizzle, panning);
		(SkyLight, Altitude, Rain, RainPan) = (light, height, drizzle, panning);
		float surface = MathF.Pow(light, .75f), cover = light * light * light;
		for (int i = 0; i < Names.Length; i++) {
			float target = (Names[i] == baseLayer ? 1f : 0f) + (Names[i] == surfaceLayer ? surface : -cover);
			float previous = _layers[i];
			float next = target >= previous ? Math.Min(target, previous + .9f / WorldScale.TicksPerSecondF)
				: Math.Max(target, previous - .5f / WorldScale.TicksPerSecondF);
			_layers[i] = next;
			changed |= next != previous;
		}
		return changed;
	}
}
