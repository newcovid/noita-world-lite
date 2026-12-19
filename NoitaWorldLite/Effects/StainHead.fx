sampler image : register(s0);
float4x4 MatrixTransform;

struct GlyphVertex
{
	float4 Position : POSITION0;
	float4 Tint : COLOR0;
	float2 UV : TEXCOORD0;
};

struct GlyphVaryings
{
	float4 Position : POSITION0;
	float4 Tint : COLOR0;
	float2 UV : TEXCOORD0;
	float2 Status : TEXCOORD1;
};

GlyphVaryings TransformGlyph(GlyphVertex vertex)
{
	GlyphVaryings glyph;
	// Deferred sprites use depth only to carry fill. The 9px child glyphs add 2 to their fill.
	float depth = vertex.Position.z;
	glyph.Status = depth >= 2.0 ? float2(depth - 2.0, 9.0) : float2(depth, 12.0);
	vertex.Position.z = 0.0;
	glyph.Position = mul(vertex.Position, MatrixTransform);
	glyph.Tint = vertex.Tint;
	glyph.UV = vertex.UV;
	return glyph;
}

float2 GlyphUV(GlyphVaryings glyph)
{
	float2 texel = glyph.UV * glyph.Status.y;
	float2 sub = frac(texel);
	float2 remapped = clamp(6.25 * sub, 0.0, 0.5) + clamp(6.25 * (sub - 1.0) + 0.5, 0.0, 0.5);
	return (floor(texel) + remapped) / glyph.Status.y;
}

float4 FilterGlyph(GlyphVaryings glyph) : COLOR0
{
	float2 uv = GlyphUV(glyph);
	float4 color = tex2D(image, uv);
	float cutoff = 0.8 - 0.6 * max(0.1, glyph.Status.x);
	// The stock shader dims RGB only. Straight RGBA is interpolated before premultiplying for FNA.
	color.rgb *= color.a * (uv.y < cutoff ? 0.55 : 1.0);
	return color * glyph.Tint;
}

float4 FilterGlyphCoverage(GlyphVaryings glyph) : COLOR0
{
	float alpha = tex2D(image, GlyphUV(glyph)).a * glyph.Tint.a;
	// Preserve ordinary over in alpha while reconstructing native additive squared alpha in green.
	return float4(0.0, alpha * alpha, 0.0, alpha);
}

technique StainHead
{
	pass StainHead
	{
		VertexShader = compile vs_3_0 TransformGlyph();
		PixelShader = compile ps_3_0 FilterGlyph();
	}
}

technique SpriteCoverage
{
	pass SpriteCoverage
	{
		VertexShader = compile vs_3_0 TransformGlyph();
		PixelShader = compile ps_3_0 FilterGlyphCoverage();
	}
}
