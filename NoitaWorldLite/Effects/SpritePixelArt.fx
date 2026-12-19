sampler image : register(s0);
float4x4 MatrixTransform;

struct SpriteVertex
{
	float4 Position : POSITION0;
	float4 Tint : COLOR0;
	float2 UV : TEXCOORD0;
};

struct SpriteVaryings
{
	float4 Position : POSITION0;
	float4 Tint : COLOR0;
	float2 UV : TEXCOORD0;
	float3 Size : TEXCOORD1;
};

SpriteVaryings TransformSprite(SpriteVertex vertex)
{
	SpriteVaryings result;
	// The deferred batch carries the texture dimensions in depth.
	float depth = vertex.Position.z;
	float authored = max(-depth, 0.0);
	float authoredSize = floor(authored);
	bool smooth = authored > authoredSize;
	bool pixelSprite = depth >= 16777216.0;
	bool flash = !pixelSprite && depth >= 8388608.0;
	bool special = depth > 1.0;
	float packed = pixelSprite ? (depth - 16777216.0) * 0.5 : flash ? depth - 8388608.0 : special ? depth : authoredSize;
	float width = floor(packed / 4096.0);
	result.Size = float3(width, packed - width * 4096.0, smooth ? 4.0 : pixelSprite ? 3.0 : flash ? 2.0 : special ? 1.0 : 0.0);
	vertex.Position.z = saturate(special ? 0.0 : depth);
	result.Position = mul(vertex.Position, MatrixTransform);
	result.Tint = vertex.Tint;
	result.UV = vertex.UV;
	return result;
}

float4 FilterSprite(SpriteVaryings sprite) : COLOR0
{
	float2 size = floor(sprite.Size.xy + 0.5);
	bool body = sprite.Size.z > 0.5 && sprite.Size.z < 1.5;
	bool pixelSprite = sprite.Size.z > 2.5 && sprite.Size.z < 3.5;
	bool smooth = sprite.Size.z > 3.5;
	float4 color;
	[branch]
	if (size.x < 1.0) {
		color = tex2D(image, sprite.UV);
	} else {
		float2 texel = sprite.UV * size;
		float2 sub = frac(texel);
		// Body pictures use the final cell-grid rim. Sprites use the 0.08 rim.
		float centerLimit = body ? 0.44 : 0.42;
		[branch]
		if (!smooth && all(abs(sub - 0.5) <= centerLimit)) {
			color = tex2D(image, sprite.UV);
		} else {
			float rate = body ? 8.3333333 : 6.25;
			float2 remapped = smooth ? sub : clamp(rate * sub, 0.0, 0.5) + clamp(rate * (sub - 1.0) + 0.5, 0.0, 0.5);
			float2 samplePoint = floor(texel) + remapped - 0.5;
			float2 weight = frac(samplePoint);
			float2 center = (floor(samplePoint) + 0.5) / size;
			float2 step = 1.0 / size;
			// Reconstruct bilinear RGBA with the point sampler shared by the rest of the sprite batch.
			float4 top = lerp(tex2Dlod(image, float4(center, 0.0, 0.0)),
				tex2Dlod(image, float4(center + float2(step.x, 0.0), 0.0, 0.0)), weight.x);
			float4 bottom = lerp(tex2Dlod(image, float4(center + float2(0.0, step.y), 0.0, 0.0)),
				tex2Dlod(image, float4(center + step, 0.0, 0.0)), weight.x);
			color = lerp(top, bottom, weight.y);
		}
	}
	if (pixelSprite) {
		// Native program 2 uses the filtered alpha and replaces RGB only along a translucent edge.
		[branch]
		if (color.a > 0.0 && color.a < 1.0) {
			float2 center = (floor(sprite.UV * size) + 0.5) / size;
			float2 stepUV = 1.0 / size;
			float4 pixel = tex2Dlod(image, float4(center, 0.0, 0.0));
			color.rgb = pixel.rgb * step(0.1, pixel.a);
			[branch]
			if (pixel.a == 0.0) {
				float4 left = tex2Dlod(image, float4(center - float2(stepUV.x, 0.0), 0.0, 0.0));
				float4 right = tex2Dlod(image, float4(center + float2(stepUV.x, 0.0), 0.0, 0.0));
				float4 up = tex2Dlod(image, float4(center - float2(0.0, stepUV.y), 0.0, 0.0));
				float4 down = tex2Dlod(image, float4(center + float2(0.0, stepUV.y), 0.0, 0.0));
				float4 sum = left * left.a + right * right.a + up * up.a + down * down.a;
				color.rgb = sum.rgb / max(left.a + right.a + up.a + down.a, 0.00001);
			}
		}
		color.rgb *= color.a;
	} else if (sprite.Size.z > 0.5 && !smooth)
		color.rgb = color.a * (body ? color.rgb : float3(1.0, 1.0, 1.0));
	return color * sprite.Tint;
}

float4 FilterSpriteCoverage(SpriteVaryings sprite) : COLOR0
{
	float a = FilterSprite(sprite).a;
	return float4(0.0, a * a, 0.0, a * (1.0 - sprite.Tint.r));
}

technique SpritePixelArt
{
	pass SpritePixelArt
	{
		VertexShader = compile vs_3_0 TransformSprite();
		PixelShader = compile ps_3_0 FilterSprite();
	}
}

technique SpriteCoverage
{
	pass SpriteCoverage
	{
		VertexShader = compile vs_3_0 TransformSprite();
		PixelShader = compile ps_3_0 FilterSpriteCoverage();
	}
}
