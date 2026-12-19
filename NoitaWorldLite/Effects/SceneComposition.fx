sampler scene : register(s0);
sampler liquid : register(s1);
sampler glow : register(s2);
sampler fog : register(s3);
sampler background : register(s4);
sampler localLight : register(s5);
sampler skyLight : register(s6);
sampler hostLight : register(s7);
sampler dustNoise : register(s8);
sampler ditherNoise : register(s9);
sampler dustGrid : register(s10);
sampler materialLayer : register(s11);
sampler afterMaterial : register(s12);
sampler wallAlbedo : register(s13);
sampler afterWalls : register(s14);
sampler tileAtlas : register(s15);

float4 WavePhase;
float2 WaveStep;
float WaveTime;
bool ScriptUnfilteredGlowEnabled;
float4 ScriptUnfilteredGlowUv;
float4 ScriptUnfilteredGlowBorder;
float4 FogUv;
float FogEnabled;
bool ScriptFogEnabled;
bool ScriptFogDustEnabled;
bool ScriptFogHighQuality;
float4 ScriptFogUv;
float4 ScriptFogBorder;
float ScriptFogGridStep;
float Layered;
bool SmoothGlow;
float4 GlowUv = float4(1.0, 1.0, 0.0, 0.0);
float RestingLavaAtlasInset;
bool ScriptGlowEnabled;
float4 ScriptGlowUv;
float4 ScriptGlowBorder;
float4 SceneSourceGrid;
float Relight;
float4 SkyUv;
bool StockSkyLighting;
bool BackgroundGrainEnabled;
float4 SkyGrainUv;
float4 SkyTextureSize;
bool ScriptSkyLightEnabled;
bool ScriptSkyLightHighQuality;
float4 ScriptSkyLightUv;
float4 ScriptSkyLightBorder;
float4 HostUv;
float2 SkyFogDepth;
float3 SkyColor;
float4 DustUv;
float4 DustGridUv;
float2 DustSettings;
float ManualDust;
float4 WeatherSettings;
float4 Grade;
float4 DrugA;
float2 DrugB;
float3 StatusOverlay;
float4 TeleportOverlay;
float4 ScriptOverlay;
float4 ScriptBlindness;
float4 NoiseBorder;
float4 PerlinBorder;
bool ScriptBackgroundEnabled;
float4 BackgroundBorder;
float4 ForegroundBorder;
bool ScriptLightsEnabled;
float4 ScriptLightsBorder;
float2 StatusOrigin;
float StatusTime;
float3 Exposure;
float4 DitherSettings;
float4 WallUv;
float4 TileCaptureUv;
float2 TilePixelSize;
bool ParticleCoverageEnabled;
bool PackedFrontAlbedo;
bool GridRearLayerEnabled;
bool GasOwnerEnabled;
bool GasSkinBoundary;
float3 GasMaskProjectionX;
float3 GasMaskProjectionY;
float2 SceneMaskScale = float2(1.0, 1.0);
float4 SceneMaskSize;
bool LiquidOwnership;

float3 DitherColor(float3 color, float sample, float levels)
{
	float3 shifted = sqrt(max(0.0, color)) + sample / levels;
	return shifted * shifted;
}

float4 ApplyTextureBorder(float4 value, float2 uv, float4 border, bool legacy)
{
	if (border.z == 0.0) return value;
	float2 coverage = border.w > 0.5 ? saturate(0.5 + min(uv, 1.0 - uv) * border.xy) :
		legacy ? 1.0 : step(0.0, uv) * (1.0 - step(1.0, uv));
	return value * coverage.x * coverage.y;
}

float4 NoiseTap(sampler image, float2 uv, float4 border)
{
	bool legacy = border.z == 1.0;
	if (legacy) uv = saturate(uv);
	return ApplyTextureBorder(tex2D(image, uv), uv, border, legacy);
}

float4 ScriptTextureTap(sampler image, float2 uv, float4 border)
{
	bool legacy = border.z == 1.0;
	if (legacy) uv = saturate(uv);
	float4 value = tex2Dlod(image, float4(uv, 0.0, 0.0));
	return ApplyTextureBorder(value, uv, border, legacy);
}

float4 ScriptSceneTap(sampler image, float2 uv, float4 border)
{
	// The original foreground and background use bottom-up coordinates.
	return ScriptTextureTap(image, float2(uv.x, 1.0 - uv.y), border);
}

float2 GlowAtlasUv(float2 at, float halfOffset)
{
	// Clamp each half to its own texel centers before linear sampling.
	at.x = 0.5 * clamp(at.x, RestingLavaAtlasInset, 1.0 - RestingLavaAtlasInset) + halfOffset;
	return at;
}

float3 GlowTap(float2 at)
{
	if (RestingLavaAtlasInset > 0.0 && !ScriptGlowEnabled)
		at = GlowAtlasUv(at, 0.0);
	return ScriptTextureTap(glow, at, ScriptGlowBorder).rgb;
}

float2 ScriptFogTap(float2 at)
{
	return ScriptTextureTap(scene, at, ScriptFogBorder).rg;
}

float4 ScriptFogProjection(float2 uv : TEXCOORD0) : COLOR0
{
	float2 at = uv * ScriptFogUv.xy + ScriptFogUv.zw;
	float step = ScriptFogGridStep * (ScriptFogHighQuality ? 0.25 : 0.5);
	float2 value = ScriptFogTap(at) +
		ScriptFogTap(at + float2(step, step)) + ScriptFogTap(at + float2(step, -step)) +
		ScriptFogTap(at + float2(-step, step)) + ScriptFogTap(at - float2(step, step));
	[branch]
	if (ScriptFogHighQuality) {
		float outer = ScriptFogGridStep * 0.75;
		value += ScriptFogTap(at + float2(outer, 0.0)) + ScriptFogTap(at - float2(outer, 0.0)) +
			ScriptFogTap(at + float2(0.0, outer)) + ScriptFogTap(at - float2(0.0, outer));
		return float4(value / 9.0, 0.0, 1.0);
	}
	return float4(value / 5.0, 0.0, 1.0);
}

float ScriptSkyLightRed(float2 at)
{
	return ScriptTextureTap(skyLight, at, ScriptSkyLightBorder).r;
}

float2 SkyLightSample(float2 uv, float2 scriptAt)
{
	[branch]
	if (ScriptSkyLightEnabled) {
		float value = ScriptSkyLightRed(scriptAt);
		[branch]
		if (ScriptSkyLightHighQuality) {
			const float step = 1.0 / 32.0;
			value = 0.5 * value + 0.125 * (
				ScriptSkyLightRed(scriptAt + float2(step, 0.0)) + ScriptSkyLightRed(scriptAt - float2(step, 0.0)) +
				ScriptSkyLightRed(scriptAt + float2(0.0, step)) + ScriptSkyLightRed(scriptAt - float2(0.0, step)));
		}
		return float2(value, 1.0);
	}
	return tex2Dlod(skyLight, float4(uv * SkyUv.xy + SkyUv.zw, 0.0, 0.0)).rg;
}

float2 WaveOffset(float2 uv)
{
	float2 phase = uv * WavePhase.xy + WavePhase.zw;
	// The original Y wave uses a bottom-up texture and a negated displacement in screen space.
	return float2(sin(WaveTime + phase.x), -cos(WaveTime + 50.0 - phase.y)) * WaveStep;
}

float4 ScriptRefractionMask(float2 uv : TEXCOORD0) : COLOR0
{
	float2 origin = uv * ScriptUnfilteredGlowUv.xy + ScriptUnfilteredGlowUv.zw;
	float2 candidate = origin + WaveOffset(uv);
	float wet = step(0.99, ScriptTextureTap(scene, origin, ScriptUnfilteredGlowBorder).a);
	float shiftedWet = step(0.99, ScriptTextureTap(scene, candidate, ScriptUnfilteredGlowBorder).a);
	return float4(wet * shiftedWet, 0.0, 0.0, 0.0);
}

technique ProjectScriptRefractionMask
{
	pass P0 { PixelShader = compile ps_3_0 ScriptRefractionMask(); }
}

technique ProjectScriptFog
{
	pass P0 { PixelShader = compile ps_3_0 ScriptFogProjection(); }
}

float2 StatusPixel(float2 seed)
{
	return floor(seed * 427.0) / 427.0;
}

float TripPattern(float2 uv)
{
	float2 p = frac(uv) - 0.5;
	float r = abs(p.x) + abs(p.y);
	float angle = atan2(p.x, p.y) * 4.0;
	float phase = r * (7.0 + 5.0 * sin(StatusTime * 0.05)) + StatusTime;
	return cos(phase + angle) * cos(phase - angle) * smoothstep(0.2, 0.8, r);
}

float3 TripLight(float2 uv, float2 drift, float3 foreground)
{
	float2 seed = uv + StatusOrigin;
	float2 grain = NoiseTap(dustNoise, seed * 0.1 + StatusTime * 0.0001, PerlinBorder).rg - 0.5;
	seed = StatusPixel(seed) + drift * 0.01 + grain * 0.15;
	float2 p = abs(seed * (20.0 - (grain.x + grain.y) * 15.0 * DrugA.w)) - (0.375 + 0.125 * sin(StatusTime * 0.5));
	float inner = TripPattern(p);
	float s, c;
	sincos(0.785, s, c);
	float outer = TripPattern(float2(c * p.x - s * p.y, s * p.x + c * p.y));
	float pattern = (inner + min(2.0, 0.05 / max(abs(inner), 0.0001)))
		* (outer + min(0.9, 0.0075 / max(abs(outer), 0.0001)));
	float3 color = lerp(float3(pattern, 0.4, 0.55 + 0.25 * sin(StatusTime)), float3(0.1, 0.0, 0.3), pattern);
	// The original combines pattern weight 0.2, foreground weight 2 and final gain 2.5.
	return max(0.0, color) * (DrugA.z * sqrt(max(0.0, dot(foreground, 0.333))));
}

float3 Visibility(float revealed, float sky, float skyRoot, float noise)
{
	float3 fogLight = max(0.0, revealed - skyRoot) * float3(1.68, 1.4, 1.26);
	return lerp(float3(1.0, 1.0, 1.0), saturate(max(sky, DitherColor(fogLight, noise, 32.0))), FogEnabled);
}

float2 SceneColorUv(float2 uv)
{
	if (SceneSourceGrid.x == 0.0) return uv;
	float2 texel = min(floor(saturate(uv) * SceneSourceGrid.xy), SceneSourceGrid.xy - 1.0);
	return (texel + 0.5) * SceneSourceGrid.zw;
}

float4 PackTileLayers(float2 uv : TEXCOORD0) : COLOR0
{
	float after = step(0.5, uv.y);
	float2 at = float2(uv.x, uv.y * 2.0 - after);
	if (after > 0.0)
		return tex2D(scene, at);
	float2 rawAt = at * TileCaptureUv.xy + TileCaptureUv.zw;
	float2 covered = step(0.0, rawAt) * (1.0 - step(1.0, rawAt));
	return tex2D(liquid, rawAt) * (covered.x * covered.y);
}

float2 MaskBand(float2 uv, float band)
{
	[branch]
	if (all(SceneMaskScale == 1.0))
		return uv;
	float2 halfPixel = 0.5 * SceneMaskSize.zw;
	uv = clamp(uv, halfPixel, 1.0 - halfPixel);
	float2 offset = SceneMaskScale.x < 1.0 ? float2(fmod(band, 2.0), floor(band * 0.5)) : float2(0.0, band);
	return (uv + offset) * SceneMaskScale;
}

float2 SceneMaskPointUv(float2 uv)
{
	return (floor(uv * SceneMaskSize.xy) + 0.5) * SceneMaskSize.zw;
}

float WetAt(float2 uv)
{
	// The same target is bilinear for sprite coverage. Water still samples the nearest mask texel.
	[branch]
	if (ParticleCoverageEnabled)
		uv = (floor(uv * SceneMaskSize.xy) + 0.5) * SceneMaskSize.zw;
	return tex2Dlod(liquid, float4(MaskBand(uv, 0.0), 0.0, 0.0)).r;
}

float2 SpriteCoverageDelta(float2 uv, float coverage)
{
	[branch]
	if (!ParticleCoverageEnabled)
		return 0.0;
	float2 mask = tex2Dlod(liquid, float4(MaskBand(uv, 0.0), 0.0, 0.0)).ga;
	if (coverage >= 1.0 || mask.y >= 1.0 || (mask.x == 0.0 && mask.y == 0.0))
		return 0.0;
	// Remove the ordinary sprites' alpha-over union before approximating the remaining host coverage.
	float host = saturate((coverage - mask.y) / (1.0 - mask.y));
	float raw = saturate(host * host + mask.x);
	return float2(sqrt(raw), raw) - coverage;
}

float4 GasOver(float4 source, float4 destination, float code)
{
	float percent = fmod(code, 128.0) - 1.0;
	float4 src = floor(source * 255.0 + 0.5);
	float4 dst = floor(destination * 255.0 + 0.5);
	float factor = floor(src.a * percent / 100.0 + 0.00001);
	float4 raw = floor((src * factor + dst * (255.0 - factor)) / 256.0 + 0.00001) / 255.0;
	return float4(raw.rgb * raw.a, raw.a);
}

float4 EraseGasCoverage(float2 uv : TEXCOORD0) : COLOR0
{
	float code = floor(tex2D(scene, uv).b * 255.0 + 0.5);
	float skin = step(128.0, code);
	float match = step(0.5, code) * (GasSkinBoundary ? skin : 1.0 - skin);
	float3 coordinate = float3(uv, 1.0);
	float2 screenUv = float2(dot(coordinate, GasMaskProjectionX), dot(coordinate, GasMaskProjectionY));
	float4 owner = tex2D(glow, screenUv);
	float2 rawAt = screenUv * TileCaptureUv.xy + TileCaptureUv.zw;
	float2 covered = step(0.0, rawAt) * (1.0 - step(1.0, rawAt));
	float host = tex2D(liquid, rawAt).a * covered.x * covered.y;
	float take = match * step(0.99999, max(owner.a, GasSkinBoundary ? 0.0 : host));
	return float4(0.0, 0.0, 0.0, take);
}

// Split visible premultiplied contributions at each sample before refracting or blending optical taps.
float4 Foreground(float2 uv, uniform bool spatialDust, uniform bool material, uniform bool walls, uniform bool tiles,
	out float4 owned, out float2 coverageDelta)
{
	uv = SceneColorUv(uv);
	float4 host = tex2Dlod(scene, float4(uv, 0.0, 0.0));
	owned = 0.0;
	float code = 0.0, hostGas = 0.0;
	float4 gasSource = 0.0, gasOwner = 0.0;
	float2 pointUv = SceneMaskPointUv(uv);
	[branch]
	if (GasOwnerEnabled || LiquidOwnership)
		code = floor(tex2Dlod(liquid, float4(MaskBand(pointUv, 0.0), 0.0, 0.0)).b * 255.0 + 0.5);
	[branch]
	if (GasOwnerEnabled && code > 0.0 && code < 255.0) {
		gasSource = tex2Dlod(liquid, float4(MaskBand(pointUv, 4.0), 0.0, 0.0));
		gasOwner = tex2Dlod(liquid, float4(MaskBand(pointUv, 5.0), 0.0, 0.0));
	}
	if (walls) {
		float2 wallAt = uv * WallUv.xy + WallUv.zw;
		float2 covered = step(0.0, wallAt) * (1.0 - step(1.0, wallAt));
		float4 wall = tex2Dlod(wallAlbedo, float4(wallAt, 0.0, 0.0));
		float4 above = tex2Dlod(afterWalls, float4(uv, 0.0, 0.0));
		// Opaque neutral walls can replace the stock wall and everything behind it at this pixel.
		float take = step(0.99999, wall.a) * covered.x * covered.y;
		owned = wall * (take * (1.0 - above.a));
		host = above + host * ((1.0 - take) * (1.0 - above.a));
	}
	[branch]
	if (GridRearLayerEnabled) {
		float4 rear = tex2Dlod(liquid, float4(MaskBand(uv, 2.0), 0.0, 0.0));
		float4 above = tex2Dlod(liquid, float4(MaskBand(uv, 3.0), 0.0, 0.0));
		owned = (rear + owned * (1.0 - rear.a)) * (1.0 - above.a);
		host = above + host * ((1.0 - rear.a) * (1.0 - above.a));
	}
	if (tiles) {
		float2 halfPixel = TilePixelSize * 0.5;
		float2 safeUv = clamp(uv, halfPixel, 1.0 - halfPixel);
		float2 pointUv = (floor(safeUv / TilePixelSize) + 0.5) * TilePixelSize;
		float4 raw, above;
		if (spatialDust) {
			raw = tex2Dlod(tileAtlas, float4(pointUv.x, pointUv.y * 0.5, 0.0, 0.0));
			above = tex2Dlod(tileAtlas, float4(safeUv.x, safeUv.y * 0.5 + 0.5, 0.0, 0.0));
		}
		else {
			float2 rawAt = pointUv * TileCaptureUv.xy + TileCaptureUv.zw;
			float2 covered = step(0.0, rawAt) * (1.0 - step(1.0, rawAt));
			raw = tex2Dlod(tileAtlas, float4(rawAt, 0.0, 0.0)) * (covered.x * covered.y);
			above = tex2Dlod(dustGrid, float4(safeUv, 0.0, 0.0));
		}
		if (code > 0.0 && code < 128.0 && gasOwner.a >= 0.99999) raw = gasOwner;
		float take = step(0.99999, raw.a);
		if (code > 0.0 && code < 128.0 && take > 0.0) {
			raw = GasOver(gasSource, raw, code);
			hostGas = 1.0;
		}
		owned = (raw * take + owned * (1.0 - take)) * (1.0 - above.a);
		host = above + host * ((1.0 - take) * (1.0 - above.a));
	}
	if (material) {
		float4 albedo = tex2Dlod(materialLayer, float4(uv, 0.0, 0.0));
		float4 above = tex2Dlod(afterMaterial, float4(uv, 0.0, 0.0));
		albedo *= 1.0 - hostGas;
		float cover = albedo.a;
		if (code >= 128.0 && gasOwner.a >= 0.99999) {
			albedo = GasOver(gasSource, gasOwner, code);
			cover = 1.0;
		}
		owned = (albedo + owned * (1.0 - cover)) * (1.0 - above.a);
		host = above + host * ((1.0 - above.a) * (1.0 - cover));
	}
	[branch]
	if (PackedFrontAlbedo) {
		float4 front = tex2Dlod(liquid, float4(MaskBand(uv, 1.0), 0.0, 0.0));
		host *= 1.0 - front.a;
		owned = front + owned * (1.0 - front.a);
	}
	coverageDelta = SpriteCoverageDelta(uv, host.a + owned.a);
	return host;
}

float4 ComposeScene(float2 uv, uniform bool opticalStatus, uniform bool spatialDust, uniform bool material, uniform bool walls, uniform bool tiles, uniform bool scriptedForeground)
{
	float4 noise = lerp(0.5, NoiseTap(ditherNoise, uv * DitherSettings.xy + DitherSettings.w, NoiseBorder) * 2.0 - 0.5, DitherSettings.z);
	float2 shifted = uv + WaveOffset(uv);
	float water = WetAt(uv);
	[branch]
	if (!ScriptUnfilteredGlowEnabled) {
		float inside = step(0.0, shifted.x) * step(0.0, shifted.y) * step(shifted.x, 1.0) * step(shifted.y, 1.0);
		water *= WetAt(shifted) * inside;
	}
	float2 refracted = lerp(uv, shifted, water);
	float2 at = refracted;
	float4 color = 0.0, owned = 0.0;
	float2 coverageDelta = 0.0;
	if (!scriptedForeground) {
		color = Foreground(uv, spatialDust, material, walls, tiles, owned, coverageDelta);
		[branch]
		if (water > 0.0) {
			float4 ownedShifted;
			float2 coverageShifted;
			float4 there = Foreground(shifted, spatialDust, material, walls, tiles, ownedShifted, coverageShifted);
			color = lerp(color, there, water);
			owned = lerp(owned, ownedShifted, water);
			coverageDelta = lerp(coverageDelta, coverageShifted, water);
		}
	}
	float2 ghost = 0.0, drift = 0.0;
	float warpEnabled = 0.0, ghostWeight = 0.0;
	if (opticalStatus) {
		// Noita's scene textures use bottom-up UVs. Convert both optical Y displacements.
		ghost = 0.005 * DrugB.y * float2(cos(StatusTime * 0.5), -sin(StatusTime * 0.5));
		ghostWeight = 0.5 * step(0.000001, DrugB.y);
		warpEnabled = step(0.000001, DrugA.x);
		float2 seed = StatusPixel(uv + StatusOrigin);
		drift = NoiseTap(dustNoise, seed * 0.1 + StatusTime * 0.01, PerlinBorder).rg
			+ NoiseTap(dustNoise, seed * 0.3 + StatusTime * 0.005, PerlinBorder).rg - 1.0;
		float2 center = (at - 0.5) * (1.0 - 0.1 * saturate(1.5 * DrugA.x));
		at = 0.5 + center + float2(drift.x, -drift.y) * (0.2 * length(center) * DrugA.x);
		if (!scriptedForeground) {
			[branch]
			if (warpEnabled > 0.0)
				color = Foreground(at, spatialDust, material, walls, tiles, owned, coverageDelta);
			[branch]
			if (ghostWeight > 0.0) {
				float4 ownedGhost;
				float2 coverageGhost;
				float4 ghosted = Foreground(at + ghost, spatialDust, material, walls, tiles, ownedGhost, coverageGhost);
				color = lerp(color, ghosted, ghostWeight);
				owned = lerp(owned, ownedGhost, ghostWeight);
				coverageDelta = lerp(coverageDelta, coverageGhost, ghostWeight);
			}
		}
	}
	if (scriptedForeground) {
		color = ScriptSceneTap(scene, at, ForegroundBorder);
		if (opticalStatus)
			color = lerp(color, ScriptSceneTap(scene, at + ghost, ForegroundBorder), ghostWeight);
	}
	float edge = 0.0;
	if (DrugB.x > 0.0 || StatusOverlay.x > 0.0 || StatusOverlay.z > 0.0 || ScriptBlindness.a > 0.0)
		edge = saturate(2.0 * length(at - 0.5));
	float night = DrugB.x * (1.0 - edge);
	float2 opticalUv = Layered > 0.5 ? at : uv;
	float4 light;
	[branch]
	if (ScriptLightsEnabled)
		light = ScriptSceneTap(localLight, at, ScriptLightsBorder);
	else
		light = tex2Dlod(localLight, float4(opticalUv, 0.0, 0.0));
	// Refraction moves the optical buffers. Noita supplies sky and fog in separate world coordinates.
	float2 fogAt = ScriptFogEnabled ? uv : uv * FogUv.xy + FogUv.zw;
	float2 fogSample = tex2D(fog, fogAt).rg;
	float revealed = ScriptFogEnabled ? 1.0 - fogSample.r : fogSample.r;
	revealed = lerp(revealed, 1.0, saturate(light.a));
	// Script glow uses its padded, top-down atlas and the liquid displacement before scene distortion.
	float2 glowAt = ScriptGlowEnabled ? uv * ScriptGlowUv.xy + ScriptGlowUv.zw + (refracted - uv) :
		opticalUv * GlowUv.xy + GlowUv.zw;
	float foreground = Layered > 0.5 ? saturate(color.a + owned.a + coverageDelta.y) : 1.0;
	float3 glowColor = GlowTap(glowAt);
	[branch]
	if (SmoothGlow) {
		float3 average = glowColor;
		average += GlowTap(glowAt + float2(0.0, 0.00125));
		average += GlowTap(glowAt - float2(0.0, 0.00125));
		average += GlowTap(glowAt + float2(0.0, 0.002));
		average += GlowTap(glowAt - float2(0.0, 0.002));
		// The native high quality path counts the same two horizontal taps twice.
		average += 2.0 * GlowTap(glowAt + float2(0.002, 0.0));
		average += 2.0 * GlowTap(glowAt - float2(0.002, 0.0));
		average /= 9.0;
		// Noita reads raw foreground coverage for glow smoothing before taking its square root for compositing.
		float amount = saturate(1.0 - dot(average, float3(0.3333, 0.3333, 0.3333))) * foreground;
		glowColor = DitherColor(lerp(glowColor, average, amount), noise.r, 128.0);
	}
	float3 host = 0.0;
	[branch]
	if (Layered > 0.5) {
		// Keep the host light map anchored to terrain when water moves the optical buffers.
		float2 hostAt = (at - (refracted - uv)) * HostUv.xy + HostUv.zw;
		host = tex2Dlod(hostLight, float4(hostAt, 0.0, 0.0)).rgb;
		[branch]
		if (RestingLavaAtlasInset > 0.0 && !ScriptGlowEnabled) {
			float4 lava = tex2Dlod(glow, float4(GlowAtlasUv(glowAt, 0.5), 0.0, 0.0));
			float hostStrength = max(host.r, max(host.g, host.b));
			// The source's current coverage keeps its surface bright. Only the other foreground is host-lit.
			float otherForeground = saturate(foreground - lava.a);
			glowColor = saturate(glowColor + lava.rgb * lerp(1.0, hostStrength, otherForeground));
		}
	}
	float3 emission = max(0.0, glowColor - 0.008);
	if (opticalStatus && DrugA.z > 0.0)
		emission += TripLight(at, drift, color.rgb + owned.rgb);
	float3 visibility = Visibility(revealed, 0.0, 0.0, noise.b);
	if (Layered > 0.5) {
		float2 scriptSkyAt = uv * ScriptSkyLightUv.xy + ScriptSkyLightUv.zw;
		float2 sky = SkyLightSample(uv, scriptSkyAt);
		float ambient = sky.r * sky.r;
		float skyExposure = StockSkyLighting || ScriptSkyLightEnabled ? ambient : 0.0;
		float skyFog = skyExposure * saturate(1.0 - (uv.y * SkyFogDepth.x + SkyFogDepth.y));
		visibility = Visibility(revealed, skyFog, sqrt(skyFog), noise.b);
		float3 local = pow(max(0.0, light.rgb * 0.8), 1.5);
		float3 skyContribution = SkyColor * skyExposure * (scriptedForeground ? 1.0 : lerp(0.50, 1.0, sky.g));
		float3 lighting = pow(saturate(max(local + emission, skyContribution)), 1.0 / 2.2);
		lighting = DitherColor(lighting, noise.g, 128.0);
		float darkFill = max(0.35 - skyFog, 0.0);

		// Separate recoverable host-lit energy from the remaining prelit contribution.
		float skyStrength = skyExposure * dot(SkyColor, float3(0.299, 0.587, 0.114));
		float occludedSky = saturate(skyStrength - max(local.r, max(local.g, local.b))) * (1.0 - sky.g);
		float shadow = 1.0 - 0.24 * occludedSky;
		float3 hostReference = max(host, 0.125);
		float3 recoverable = min(color.rgb, color.a * hostReference);
		float3 albedoLight = host;
		float hostExposure = smoothstep(0.0, 0.125, max(host.r, max(host.g, host.b)));
		float3 beforeNight = lighting * visibility + darkFill * DitherColor(visibility, noise.b, 128.0);
		float3 illuminated = beforeNight + night;
		bool scriptLighting = ScriptLightsEnabled || ScriptSkyLightEnabled || ScriptGlowEnabled;
		if (scriptedForeground) {
			// Divide by the recovered coverage, clamp straight RGB, then premultiply again.
			color.a = sqrt(saturate(color.a));
			color.rgb = min(saturate(color.rgb), color.a) * lerp(visibility, illuminated, Relight);
		}
		else {
			if ((PackedFrontAlbedo || GridRearLayerEnabled) && all(color == 0.0))
				owned.rgb = min(owned.rgb, saturate(owned.a + coverageDelta.x));
			[branch]
			if (scriptLighting && Relight > 0.5) {
				// Apply script light to captured albedo and recover the measurable part of prelit surfaces.
				float3 source = min(color.rgb, color.a * host);
				float3 albedo = source / max(host, 1.0 / 255.0);
				color.rgb = (color.rgb - source) * shadow * visibility + (albedo + owned.rgb) * illuminated;
				color.a += owned.a;
			}
			else {
				// Host light gates the optional skylight. Local light, glow and night vision can still reach dark surfaces.
				float3 localLighting = pow(saturate(local + emission), 1.0 / 2.2);
				float3 hostDesired = saturate(lerp(localLighting, lighting, hostExposure) + night);
				float3 targetLight = max(hostDesired, lerp(hostReference, hostDesired, occludedSky));
				float3 relit = (color.rgb - recoverable) * shadow + recoverable * (targetLight / hostReference);
				color.rgb = lerp(color.rgb, relit, Relight);
				color.rgb += 0.35 * night * (1.0 - Relight) * max(0.0, color.a - color.rgb);
				albedoLight = max(hostDesired, lerp(host, hostDesired, occludedSky));
				if (material || walls || tiles || PackedFrontAlbedo || GridRearLayerEnabled)
					color += float4(owned.rgb * albedoLight, owned.a);
				color.rgb *= visibility;
			}
			color.a += coverageDelta.x;
		}
		float weather = WeatherSettings.x * saturate(1.0 - (uv.y * WeatherSettings.z + WeatherSettings.w));
		float biomeDust = DustSettings.x;
		if (ScriptFogDustEnabled)
			biomeDust = fogSample.g;
		else if (spatialDust)
			biomeDust = tex2D(dustGrid, uv * DustGridUv.xy + DustGridUv.zw).r;
		float dust = max(ManualDust, biomeDust);
		// Coarse skylight can spread under a roof. Host terrain needs direct exposure and host light for rain haze.
		float weatherExposure = ambient;
		if (!ScriptSkyLightEnabled && !scriptedForeground)
			weatherExposure *= sky.g * hostExposure;
		float nativeFog = biomeDust * (1.0 - ambient) + weather * weatherExposure;
		// Manual dust is a client floor. It retains its independent response to daylight and weather.
		float manualFog = ManualDust + max(0.0, weather - ManualDust) * weatherExposure;
		float foregroundFog = max(nativeFog, manualFog);
		bool scriptGrain = ScriptSkyLightEnabled || ScriptFogDustEnabled;
		float backgroundGrain = 0.0;
		if (foregroundFog > 0.0) {
			float2 grain = NoiseTap(dustNoise, uv * DustUv.xy + DustUv.zw, PerlinBorder).rg;
			float3 illumination = scriptedForeground || scriptLighting && Relight > 0.5
				? illuminated : lerp(host, albedoLight, Relight) * visibility;
			[branch]
			if (BackgroundGrainEnabled) {
				float2 grainOffset = (grain - 0.5) * 0.05;
				float2 stockAt = uv * SkyGrainUv.xy + SkyGrainUv.zw + grainOffset * 32.0 * SkyTextureSize.zw;
				float skyGrain = ScriptSkyLightEnabled ? ScriptSkyLightRed(scriptSkyAt + grainOffset) :
					tex2Dlod(skyLight, float4(stockAt, 0.0, 0.0)).b;
				backgroundGrain = foregroundFog * DitherColor(max(skyGrain, dust), noise.b, 64.0).r;
			}
			if (scriptGrain && (scriptedForeground || Relight > 0.5))
				illumination = beforeNight;
			float luminous = sqrt(saturate(dot(illumination, float3(0.299, 0.587, 0.114))));
			// The floor used to recover prelit RGB is not scene light. Coarse skylight also needs
			// host illumination before it can scatter through dust in the ordinary foreground.
			float ambientLight = scriptGrain || scriptedForeground ? ambient : ambient * hostExposure;
			float amount = foregroundFog * max(ambientLight, dust * luminous * saturate(2.0 * grain.r * grain.r));
			float fogNight = ScriptSkyLightEnabled ? WeatherSettings.y :
				lerp(WeatherSettings.y, DustSettings.y, ManualDust / foregroundFog);
			float fogGrey = lerp(0.6, 0.2, max(fogNight, 1.0 - ambient));
			float fogColor = color.a * fogGrey;
			if (!scriptGrain && !scriptedForeground && weather > 0.0) {
				// Rain may mute an already lit surface, but its neutral tint cannot brighten it.
				float clearFog = max(biomeDust * (1.0 - ambient), ManualDust);
				float sceneLuma = dot(color.rgb, float3(0.299, 0.587, 0.114));
				fogColor = lerp(min(fogColor, sceneLuma), fogColor, saturate(clearFog / foregroundFog));
			}
			color.rgb = lerp(color.rgb, fogColor, amount);
		}
		float4 behind;
		[branch]
		if (ScriptBackgroundEnabled) {
			float3 scripted = ScriptSceneTap(background, at, BackgroundBorder).rgb;
			if (opticalStatus)
				scripted = lerp(scripted, ScriptSceneTap(background, at + ghost, BackgroundBorder).rgb, ghostWeight);
			behind = float4(scripted, 1.0);
		}
		else {
			behind = lerp(tex2Dlod(background, float4(SceneColorUv(uv), 0.0, 0.0)),
				tex2Dlod(background, float4(SceneColorUv(shifted), 0.0, 0.0)), water);
			if (opticalStatus) {
				behind = lerp(behind, tex2Dlod(background, float4(SceneColorUv(at), 0.0, 0.0)), warpEnabled);
				behind = lerp(behind, tex2Dlod(background, float4(SceneColorUv(at + ghost), 0.0, 0.0)), ghostWeight);
			}
		}
		float backgroundLight = max(behind.r, max(behind.g, behind.b));
		if (weather > 0.0) {
			float fogGrey = lerp(0.7, 0.2, WeatherSettings.y);
			float fogColor = behind.a * fogGrey;
			// The host background includes opaque black fill and underground scenery.
			if (!ScriptBackgroundEnabled)
				fogColor = min(fogColor, backgroundLight);
			behind.rgb = lerp(behind.rgb, fogColor, weather);
		}
		if ((ScriptBackgroundEnabled || backgroundLight > 0.0) && (weather > 0.0 || backgroundGrain > 0.0)) {
			// Apply the A-channel perturbation to straight color and retain the premultiplied coverage.
			float3 shiftedFog = sqrt(max(0.0, behind.rgb)) + sqrt(behind.a) * (noise.a / 64.0);
			float grainAmount = saturate(BackgroundGrainEnabled ? backgroundGrain : weather * ambient * DitherColor(sky.r, noise.b, 64.0).r);
			behind.rgb = lerp(behind.rgb, shiftedFog * shiftedFog, grainAmount);
		}
		if (LiquidOwnership && !ScriptBackgroundEnabled && hostExposure < 1.0) {
			// An unlit host pool can still have a sky background behind its translucent material layer.
			float2 waterAt = SceneMaskPointUv(SceneColorUv(refracted));
			float liquidCode = tex2Dlod(liquid, float4(MaskBand(waterAt, 0.0), 0.0, 0.0)).b;
			behind.rgb *= lerp(1.0, hostExposure, step(254.5 / 255.0, liquidCode));
		}
		color.rgb += behind.rgb * (1.0 - color.a);
		color.a = color.a + behind.a * (1.0 - color.a);

		float grey = dot(color.rgb, float3(0.3333333, 0.3333333, 0.3333333));
		color.rgb = lerp(color.rgb, grey, Grade.a) * Grade.rgb;
		float3 halo = emission * visibility;
		if (Relight > 0.5 && any(halo > 0.0)) {
			// Original final-pass screen mix and its independent light-subtracted highlight.
			float3 skyModulation = max(1.0 - skyExposure, SkyColor);
			float3 screen = saturate(color.rgb + halo - color.rgb * skyModulation * halo);
			color.rgb = max(color.rgb + 0.6 * (halo - illuminated), screen);
		}
		else
			color.rgb += saturate(emission) * visibility * (1.0 - color.rgb);
	}
	else {
		color.rgb += 0.35 * night * max(0.0, color.a - color.rgb);
		color.rgb = (color.rgb + saturate(emission) * (1.0 - color.rgb)) * visibility;
		float grey = dot(color.rgb, float3(0.3333333, 0.3333333, 0.3333333));
		color.rgb = lerp(color.rgb, grey, Grade.a) * Grade.rgb;
	}
	color.rgb = lerp(color.rgb, float3(1.0, 0.0, 0.0), StatusOverlay.z * edge * 0.7);
	if (DrugA.y > 0.0) {
		float brightest = max(color.r, max(color.g, color.b));
		color.g = lerp(color.g, brightest * color.g * (1.0 + sin(StatusTime * 1.5)) + noise.b / 64.0, DrugA.y);
	}
	color.rgb = lerp(color.rgb, TeleportOverlay.rgb, TeleportOverlay.a);
	if (Exposure.x != 0.0 || Exposure.y != 1.0 || Exposure.z != 1.0)
		color.rgb = pow(max(0.0, (color.rgb + Exposure.x - 0.5) * Exposure.y + 0.5), Exposure.z);
	color.rgb = saturate(color.rgb);
	color.rgb = lerp(color.rgb, ScriptOverlay.rgb, ScriptOverlay.a);
	float blindnessWeight = 0.5 + 40.0 * edge * edge;
	color.rgb *= 1.0 - saturate(StatusOverlay.x * blindnessWeight);
	color.rgb = lerp(color.rgb, ScriptBlindness.rgb, ScriptBlindness.a * blindnessWeight);
	if (StatusOverlay.y > 0.0) {
		float lowEdge = 1.69 * dot(at - 0.5, at - 0.5);
		color.rgb += float3(0.7, 0.1, 0.0) * (StatusOverlay.y * lowEdge * lowEdge);
	}
	return color;
}

float4 Compose(float2 uv : TEXCOORD0, uniform bool optical, uniform bool dust, uniform bool material, uniform bool walls, uniform bool tiles) : COLOR0
{
	return ComposeScene(uv, optical, dust, material, walls, tiles, false);
}

float4 ComposeScriptForeground(float2 uv : TEXCOORD0, uniform bool optical, uniform bool dust) : COLOR0
{
	return ComposeScene(uv, optical, dust, false, false, false, true);
}

#define SCRIPT_FOREGROUND_TECHNIQUE(NAME, OPTICAL, DUST) \
technique NAME { pass P0 { PixelShader = compile ps_3_0 ComposeScriptForeground(OPTICAL, DUST); } }
SCRIPT_FOREGROUND_TECHNIQUE(ScriptForeground, false, false)
SCRIPT_FOREGROUND_TECHNIQUE(OpticalScriptForeground, true, false)
SCRIPT_FOREGROUND_TECHNIQUE(ScriptForegroundDust, false, true)
SCRIPT_FOREGROUND_TECHNIQUE(OpticalScriptForegroundDust, true, true)

technique WorldComposition
{
	pass WorldComposition
	{
		PixelShader = compile ps_3_0 Compose(false, false, false, false, false);
	}
}

technique OpticalStatus
{
	pass OpticalStatus
	{
		PixelShader = compile ps_3_0 Compose(true, false, false, false, false);
	}
}

technique WorldCompositionDust
{
	pass WorldCompositionDust
	{
		PixelShader = compile ps_3_0 Compose(false, true, false, false, false);
	}
}

technique OpticalStatusDust
{
	pass OpticalStatusDust
	{
		PixelShader = compile ps_3_0 Compose(true, true, false, false, false);
	}
}

technique WorldMaterial
{
	pass WorldMaterial
	{
		PixelShader = compile ps_3_0 Compose(false, false, true, false, false);
	}
}

technique OpticalMaterial
{
	pass OpticalMaterial
	{
		PixelShader = compile ps_3_0 Compose(true, false, true, false, false);
	}
}

technique WorldMaterialDust
{
	pass WorldMaterialDust
	{
		PixelShader = compile ps_3_0 Compose(false, true, true, false, false);
	}
}

technique OpticalMaterialDust
{
	pass OpticalMaterialDust
	{
		PixelShader = compile ps_3_0 Compose(true, true, true, false, false);
	}
}

technique WorldCompositionWalls
{
	pass WorldCompositionWalls
	{
		PixelShader = compile ps_3_0 Compose(false, false, false, true, false);
	}
}

technique OpticalStatusWalls
{
	pass OpticalStatusWalls
	{
		PixelShader = compile ps_3_0 Compose(true, false, false, true, false);
	}
}

technique WorldCompositionDustWalls
{
	pass WorldCompositionDustWalls
	{
		PixelShader = compile ps_3_0 Compose(false, true, false, true, false);
	}
}

technique OpticalStatusDustWalls
{
	pass OpticalStatusDustWalls
	{
		PixelShader = compile ps_3_0 Compose(true, true, false, true, false);
	}
}

technique WorldMaterialWalls
{
	pass WorldMaterialWalls
	{
		PixelShader = compile ps_3_0 Compose(false, false, true, true, false);
	}
}

technique OpticalMaterialWalls
{
	pass OpticalMaterialWalls
	{
		PixelShader = compile ps_3_0 Compose(true, false, true, true, false);
	}
}

technique WorldMaterialDustWalls
{
	pass WorldMaterialDustWalls
	{
		PixelShader = compile ps_3_0 Compose(false, true, true, true, false);
	}
}

technique OpticalMaterialDustWalls
{
	pass OpticalMaterialDustWalls
	{
		PixelShader = compile ps_3_0 Compose(true, true, true, true, false);
	}
}

technique PackHostTiles
{
	pass P0
	{
		PixelShader = compile ps_3_0 PackTileLayers();
	}
}

technique GasCoverageErase
{
	pass P0 { PixelShader = compile ps_3_0 EraseGasCoverage(); }
}

#define TILE_TECHNIQUE(NAME, OPTICAL, DUST, MATERIAL, WALLS) \
technique NAME { pass P0 { PixelShader = compile ps_3_0 Compose(OPTICAL, DUST, MATERIAL, WALLS, true); } }
TILE_TECHNIQUE(WorldCompositionTiles, false, false, false, false)
TILE_TECHNIQUE(OpticalStatusTiles, true, false, false, false)
TILE_TECHNIQUE(WorldCompositionDustTiles, false, true, false, false)
TILE_TECHNIQUE(OpticalStatusDustTiles, true, true, false, false)
TILE_TECHNIQUE(WorldMaterialTiles, false, false, true, false)
TILE_TECHNIQUE(OpticalMaterialTiles, true, false, true, false)
TILE_TECHNIQUE(WorldMaterialDustTiles, false, true, true, false)
TILE_TECHNIQUE(OpticalMaterialDustTiles, true, true, true, false)
TILE_TECHNIQUE(WorldCompositionWallsTiles, false, false, false, true)
TILE_TECHNIQUE(OpticalStatusWallsTiles, true, false, false, true)
TILE_TECHNIQUE(WorldCompositionDustWallsTiles, false, true, false, true)
TILE_TECHNIQUE(OpticalStatusDustWallsTiles, true, true, false, true)
TILE_TECHNIQUE(WorldMaterialWallsTiles, false, false, true, true)
TILE_TECHNIQUE(OpticalMaterialWallsTiles, true, false, true, true)
TILE_TECHNIQUE(WorldMaterialDustWallsTiles, false, true, true, true)
TILE_TECHNIQUE(OpticalMaterialDustWallsTiles, true, true, true, true)
