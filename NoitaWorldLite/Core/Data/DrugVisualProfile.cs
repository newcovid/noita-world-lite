using System.Collections.Generic;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Data;

/// <summary>Display parameters of an installed Noita effect entity's fx_add object.</summary>
public readonly record struct DrugVisualProfile(float Distortion, float Color, float Fractals, float FractalsSize,
	float NightVision, float DoubleVision)
{
	public static DrugVisualProfile operator +(DrugVisualProfile left, DrugVisualProfile right) =>
		new(left.Distortion + right.Distortion, left.Color + right.Color, left.Fractals + right.Fractals,
			left.FractalsSize + right.FractalsSize, left.NightVision + right.NightVision, left.DoubleVision + right.DoubleVision);

	internal DrugVisualProfile Scale(int count) =>
		new(Distortion * count, Color * count, Fractals * count, FractalsSize * count, NightVision * count, DoubleVision * count);

	internal static float FractalSizeUniform(float size)
	{
		float edge = size < .5f ? size : size - 1f;
		return (size < .5f ? 0f : 1f) + 4f * edge * edge * edge;
	}

	public static DrugVisualProfile Read(EntityDef definition)
	{
		if (definition == null)
			return default;
		foreach (ComponentDef component in definition.Components) {
			if (component.Type != "DrugEffectModifierComponent" || component.Attr("_enabled") == "0" ||
				!component.Objects.TryGetValue("fx_add", out var fields))
				continue;
			float Value(string key)
			{
				float value = NoitaComponent.ToFloat(fields.GetValueOrDefault(key));
				return float.IsFinite(value) ? value : 0;
			}
			return new DrugVisualProfile(Value("distortion_amount"), Value("color_amount"), Value("fractals_amount"),
				Value("fractals_size"), Value("nightvision_amount"), Value("doublevision_amount"));
		}
		return default;
	}
}
