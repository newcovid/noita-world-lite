// GPU quad-batched particle halo shader for TemporalGlow's particle source target.
// Kept in a separate Effect so TemporalGlow.fx stays pixel-shader-only for SpriteBatch filter passes.
sampler Image : register(s0);
float4x4 MatrixTransform;

struct FireQuadVertex
{
	float4 Position : POSITION0;
	float4 Tint : COLOR0;
	float2 UV : TEXCOORD0;
};

struct FireQuadVaryings
{
	float4 Position : POSITION0;
	float4 Tint : COLOR0;
	float2 UV : TEXCOORD0;
};

FireQuadVaryings TransformFireQuad(FireQuadVertex vertex)
{
	FireQuadVaryings result;
	result.Position = mul(vertex.Position, MatrixTransform);
	result.Tint = vertex.Tint;
	result.UV = vertex.UV;
	return result;
}

float4 DrawFireQuadGpu(FireQuadVaryings input) : COLOR0
{
	// Keep the full vertex RGB until blending the quantized lifetime-scaled halo opacity.
	return float4(tex2D(Image, input.UV).rgb * input.Tint.rgb * input.Tint.a, 0.0);
}

technique FireQuadsGpu
{
	pass DrawHalo
	{
		VertexShader = compile vs_3_0 TransformFireQuad();
		PixelShader = compile ps_3_0 DrawFireQuadGpu();
	}
}
