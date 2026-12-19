sampler coverage : register(s0);

float4 DrawGlyph(float4 tint : COLOR0, float2 uv : TEXCOORD0) : COLOR0
{
	// Alpha8 carries Noita's grayscale coverage. Restore the batch tint to straight RGB for native blending.
	return float4(tint.rgb / max(tint.a, 1.0 / 255.0), tint.a * tex2D(coverage, uv).a);
}

technique GeneratedText
{
	pass GeneratedText
	{
		PixelShader = compile ps_2_0 DrawGlyph();
	}
}
