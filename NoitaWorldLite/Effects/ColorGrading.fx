// Noita's final pass (post_final.frag) as far as the mod draws it, on the world's picture under the interface:
// - dust (a biome modifier's dust_amount): the picture mixed toward the night fog grey 0.2 by
//   dust * dust * luminosity * min(1, perlin^2 * 2), dust from a map of one texel per 32 Noita px (uImage1, filtered),
//   perlin from Noita's noise_perlin.png (uImage2) at the Noita position * 0.0004, drifting by time * 0.005;
// - colour grading: mixed toward its grey (r + g + b) / 3 by grayscale (uIntensity), then multiplied by r, g, b (uColor).
// uTargetPosition is the dust map's top-left (world px, Terraria's offset taken off as from uScreenPosition) and
// uDirection the same corner unshifted; uSecondaryColor.x is a map texel in world px, .y the Noita px per world px
// (NoitaScale). Built with tools/build_effects.ps1.
sampler uImage0 : register(s0);
sampler uImage1 : register(s1);
sampler uImage2 : register(s2);
float3 uColor;
float3 uSecondaryColor;
float uIntensity;
float uTime;
float2 uScreenPosition;
float2 uScreenResolution;
float2 uTargetPosition;
float2 uDirection;
float2 uImageSize1;

float4 Grade(float2 coords : TEXCOORD0) : COLOR0
{
	float4 c = tex2D(uImage0, coords);
	float2 fromMap = uScreenPosition - uTargetPosition + coords * uScreenResolution;
	float dust = tex2D(uImage1, fromMap / (uImageSize1 * uSecondaryColor.x)).g;
	float2 noita = (uDirection + fromMap) * uSecondaryColor.y;
	float perlin = tex2D(uImage2, noita * 0.0004 + float2(0.0, fmod(uTime, 1000.0) * 0.005)).r;
	float luminosity = sqrt(min(1.0, dot(c.rgb, float3(0.299, 0.587, 0.114))));
	c.rgb = lerp(c.rgb, float3(0.2, 0.2, 0.2), dust * dust * luminosity * min(1.0, perlin * perlin * 2.0));
	float grey = (c.r + c.g + c.b) * 0.3333;
	c.rgb = lerp(c.rgb, float3(grey, grey, grey), uIntensity) * uColor;
	return c;
}

technique Technique1
{
	pass ColorGrading
	{
		PixelShader = compile ps_2_0 Grade();
	}
}
