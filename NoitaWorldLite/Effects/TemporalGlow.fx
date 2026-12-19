// Temporal emission at native pixel scale. History is reprojected before diffusion.
// The source pass adds fresh light after diffusion, leaving its core sharp in the current frame.
sampler Image : register(s0);
sampler Matter : register(s1);
sampler Particles : register(s2);
float2 HistoryOrigin;
float2 HistoryX;
float2 HistoryY;
float2 TapStep;
float4 ParticleSampleSize;
float3 SourceWeights;

float4 HorizontalBlur(float2 uv : TEXCOORD0) : COLOR0
{
	float2 previous = HistoryOrigin + HistoryX * uv.x + HistoryY * uv.y;
	float3 sum = 0.0;
	[unroll] for (int tap = -5; tap <= 5; ++tap)
		sum += tex2D(Image, previous + float2(TapStep.x * tap, 0.0)).rgb;
	return float4(sum * 0.1, 0.0);
}

float4 VerticalBlur(float2 uv : TEXCOORD0) : COLOR0
{
	float3 sum = 0.0;
	[unroll] for (int tap = -5; tap <= 5; ++tap)
		sum += tex2D(Image, uv + float2(0.0, TapStep.y * tap)).rgb;

	// The final history pass attenuates the entire old sample at its reprojected coordinate.
	// Match the native vertical edge taking precedence where both edges overlap.
	float2 previous = HistoryOrigin + HistoryX * uv.x + HistoryY * uv.y;
	float2 margins = min(previous, 1.0 - previous);
	float margin = margins.y < 0.05 ? margins.y : margins.x;
	float edge = saturate(1.0 - 2.0 * max(0.05 - margin, 0.0)) * step(0.0, min(margins.x, margins.y));
	return float4(sum * (edge * (0.95 / 12.2)), 0.0);
}

float4 DrawFireQuad(float2 uv : TEXCOORD0, float4 tint : COLOR0) : COLOR0
{
	// Keep the full vertex RGB until blending the quantized lifetime-scaled halo opacity.
	return float4(tex2D(Image, uv).rgb * tint.rgb * tint.a, 0.0);
}

// Composite decayed history (already in current simFrame coordinates) with fresh emission.
float4 CompositePass(float2 uv : TEXCOORD0) : COLOR0
{
	// Resolve the particle texel explicitly when a history center sits on a source texel edge.
	float2 historyPixel = floor(uv * ParticleSampleSize.zw);
	float2 sourcePixel = floor((historyPixel + 0.5) * ParticleSampleSize.xy / ParticleSampleSize.zw);
	float2 sourceUv = (sourcePixel + 0.5) / ParticleSampleSize.xy;
	float3 history = tex2D(Image, uv).rgb;
	float4 matter = tex2D(Matter, uv);
	float3 fresh = matter.rgb * SourceWeights.x + tex2D(Particles, sourceUv).rgb * SourceWeights.y;
	return float4(history + fresh, matter.a * SourceWeights.z);
}

// Subframe reprojection within the same simulation tick: preserve decayed history without blur or decay,
// clip samples outside the first subframe's bounds, and overlay fresh subframe sources.
float4 ReprojectCompositePass(float2 uv : TEXCOORD0) : COLOR0
{
	float2 previous = HistoryOrigin + HistoryX * uv.x + HistoryY * uv.y;
	float2 margins = min(previous, 1.0 - previous);
	float inBounds = step(0.0, min(margins.x, margins.y));
	float2 historyPixel = floor(uv * ParticleSampleSize.zw);
	float2 sourcePixel = floor((historyPixel + 0.5) * ParticleSampleSize.xy / ParticleSampleSize.zw);
	float2 sourceUv = (sourcePixel + 0.5) / ParticleSampleSize.xy;
	float3 history = tex2D(Image, previous).rgb * inBounds;
	float4 matter = tex2D(Matter, uv);
	float3 fresh = matter.rgb * SourceWeights.x + tex2D(Particles, sourceUv).rgb * SourceWeights.y;
	return float4(history + fresh, matter.a * SourceWeights.z);
}

technique Horizontal
{
	pass Diffuse
	{
		PixelShader = compile ps_3_0 HorizontalBlur();
	}
}

technique Vertical
{
	pass Diffuse
	{
		PixelShader = compile ps_3_0 VerticalBlur();
	}
}

technique FireQuads
{
	pass DrawHalo
	{
		PixelShader = compile ps_2_0 DrawFireQuad();
	}
}

technique Composite
{
	pass Composite
	{
		PixelShader = compile ps_3_0 CompositePass();
	}
}

technique ReprojectComposite
{
	pass Reproject
	{
		PixelShader = compile ps_3_0 ReprojectCompositePass();
	}
}
