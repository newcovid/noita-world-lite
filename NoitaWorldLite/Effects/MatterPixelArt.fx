sampler image : register(s0);
float2 TextureSize;

float4 Filter(float2 uv : TEXCOORD0, float4 tint : COLOR0) : COLOR0
{
	// Matter pixels keep their centers. Linear sampling only mixes neighbors in the narrow pixel rim.
	const float rim = 0.06;
	float2 texel = uv * TextureSize;
	float2 centerOffset = frac(texel) - 0.5;
	float2 mixOffset = sign(centerOffset) * max(abs(centerOffset) - (0.5 - rim), 0.0) / (2.0 * rim);
	float4 color = tex2D(image, (floor(texel) + 0.5 + mixOffset) / TextureSize);
	// Interpolate coverage and expanded straight color separately, then match the host's premultiplied blend.
	color.rgb *= color.a;
	return color * tint;
}

technique MatterPixelArt
{
	pass MatterPixelArt
	{
		PixelShader = compile ps_2_0 Filter();
	}
}
