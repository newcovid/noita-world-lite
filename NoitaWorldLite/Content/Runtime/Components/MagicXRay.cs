using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Rendering;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.Graphics.Light;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

/// <summary>Native MagicXRayComponent, including Terraria map support and an independent exploration-fog sweep.</summary>
public sealed class MagicXRayBehaviour() : NoitaComponent("MagicXRayComponent"), IEntityDrawable
{
	public bool Glow => false;
	public float WorldRadius => Math.Clamp(I("radius", 256) * NoitaScale.Px, 0, XRayVision.MaxRadius);
	public override void Update()
	{
		int radius = I("radius", 256), steps = I("steps_per_frame", 10);
		int start = I("mStep");
		int end = Math.Max(start, Math.Min(radius, unchecked(I("mRadius") + steps)));
		if (Main.netMode == NetmodeID.SinglePlayer)
			XRayVision.SubmitSweep(Entity.Id, NoitaScale.ToWorld(Entity), WorldRadius, start, end);
		// The native pass writes the new radius until its sweep reaches the authored outer radius.
		if (end >= radius) World.RequestLuaRemoval(Entity);
		else Set("mRadius", end);
	}
	public void Draw(IDrawTarget target, float intensity)
	{
		if (target.Remote && WorldRadius > 0) target.XRay(NoitaScale.ToWorld(Entity), WorldRadius);
	}
}

/// <summary>Display-only work shared by local entities and server projections; never loads tiles or writes world state.</summary>
public sealed class XRayVision : ModSystem
{
	public const float MaxRadius = 4096;
	public const int MapVisitBudget = 2048, LightBudget = 1024;
	private const int FogStepBudget = 64;
	private const int PerkSourceId = int.MinValue;
	private sealed class Source
	{
		public Vector2 At;
		public float Radius;
		public ulong Seen, NextScan;
		public XRayScan Scan;
		public Rectangle? View;
		public bool Changed;
		public Vector2 FogAt;
		public int FogSteps, FogProgress, FogGeneration;
		public (int Start, int End)? FogSweep;
	}
	private static readonly Dictionary<int, Source> Sources = new();
	private static int _cursor;
	public static long VisitedTiles, RevealedTiles, LightSamples;
	public static int ActiveSources => Sources.Count;

	public override void Load() => On_TileLightScanner.ExportTo += ApplyXRayFloor;
	public override void Unload() => On_TileLightScanner.ExportTo -= ApplyXRayFloor;

	public static void Submit(int id, Vector2 at, float radius) => Register(id, at, radius, 8);

	internal static void SubmitSweep(int id, Vector2 at, float radius, int start, int end)
	{
		if (Register(id, at, radius, 0) is not { } source) return;
		int limit = (int)(source.Radius / NoitaScale.Px);
		start = Math.Clamp(start, 0, limit);
		source.FogSweep = (start, Math.Clamp(end, start, limit));
	}

	private static Source Register(int id, Vector2 at, float radius, int stepsPerFrame)
	{
		if (Main.dedServ || !float.IsFinite(at.X) || !float.IsFinite(at.Y) || !float.IsFinite(radius) || radius <= 0) return null;
		radius = Math.Min(radius, MaxRadius);
		if (!Sources.TryGetValue(id, out Source s)) {
			if (Sources.Count >= 128) return null;
			Sources.Add(id, s = new Source());
		}
		if (s.Radius != radius)
			s.FogProgress = 0;
		s.FogAt = at;
		s.FogSteps = Math.Clamp(stepsPerFrame, 0, FogStepBudget);
		float rescanMoveThreshold = id == PerkSourceId ? 64f : 16f;
		if (s.Scan == null || Vector2.DistanceSquared(s.At, at) >= rescanMoveThreshold * rescanMoveThreshold || s.Radius != radius) {
			s.At = at; s.Radius = radius;
			s.Scan = new XRayScan(at.X / 16, at.Y / 16, radius / 16, Main.maxTilesX, Main.maxTilesY);
		}
		s.Seen = Main.GameUpdateCount;
		return s;
	}

	internal static void SubmitPlayerView()
	{
		if (Main.dedServ) return;
		Vector2 viewport = new(Main.screenWidth, Main.screenHeight);
		Vector2 size = viewport / Main.GameViewMatrix.Zoom;
		Vector2 at = Main.screenPosition + viewport * .5f;
		Vector2 from = (at - size * .5f) / 16;
		Vector2 to = (at + size * .5f) / 16;
		int left = (int)MathF.Floor(from.X), top = (int)MathF.Floor(from.Y);
		// The perk writes Noita exploration through the camera window. This source projects host light and map only.
		if (Register(PerkSourceId, at, size.Length() * .5f + 16, stepsPerFrame: 0) is { } source)
			source.View = new Rectangle(left, top, (int)MathF.Ceiling(to.X) - left, (int)MathF.Ceiling(to.Y) - top);
	}

	public override void PostUpdateEverything()
	{
		if (Main.dedServ || Main.gameMenu || Sources.Count == 0) return;
		ulong now = Main.GameUpdateCount;
		foreach (var pair in Sources.Where(p => p.Value.Seen + 1 < now).ToArray())
			Sources.Remove(pair.Key);
		Source[] active = Sources.Values.ToArray();
		if (active.Length == 0) return;
		int budget = MapVisitBudget;
		// Rotate the first source so simultaneous eyes share the map reveal budget.
		for (int i = 0; i < active.Length; i++) {
			Source s = active[(_cursor + i) % active.Length];
			if (!Main.mapEnabled || Main.Map == null || budget <= 0) continue;
			if (s.Scan.Complete && now >= s.NextScan)
				s.Scan = new XRayScan(s.At.X / 16, s.At.Y / 16, s.Radius / 16, Main.maxTilesX, Main.maxTilesY);
			int allowance = Math.Max(1, budget / (active.Length - i));
			int used = s.Scan.Advance(allowance, (x, y) => {
				// Remote worlds can have undisclosed sections; wait for their ordinary section delivery.
				if (s.View is { } view && !view.Contains(x, y) ||
					Main.netMode == NetmodeID.MultiplayerClient && !Main.sectionManager.TileLoaded(x, y)) return;
				// Skip MapTile rebuilds on tiles already at maximum map brightness (255), and queue newly brightened tiles incrementally.
				if (Main.Map[x, y].Light >= 255) return;
				if (Main.Map.UpdateLighting(x, y, 255)) {
					s.Changed = true;
					RevealedTiles++;
					WorldGen.UpdateMapTile(x, y);
				}
			});
			budget -= used; VisitedTiles += used;
			if (s.Scan.Complete && used > 0) {
				s.Changed = false;
				s.NextScan = now + 120;
			}
		}
		_cursor = (_cursor + 1) % active.Length;
	}

	internal static void AdvanceFog(NoitaFog fog, ulong now)
	{
		if (Sources.Count == 0)
			return;
		fog.BeginMagicSweep();
		Source[] active = Sources.Values.ToArray();
		int budget = FogStepBudget;
		for (int i = 0; i < active.Length; i++) {
			Source source = active[(_cursor + i) % active.Length];
			if (source.Seen + 1 < now)
				continue;
			if (source.FogSweep is { } sweep) {
				source.FogSweep = null;
				// The native pass revisits from mStep, including cells revealed on earlier updates.
				for (int ring = sweep.Start; ring < sweep.End; ring++)
					fog.RevealMagicRing(source.FogAt, ring);
				continue;
			}
			if (budget == 0 || source.FogSteps == 0)
				continue;
			if (source.FogGeneration != fog.MagicGeneration) {
				source.FogGeneration = fog.MagicGeneration;
				source.FogProgress = 0;
			}
			int radius = (int)(source.Radius / NoitaScale.Px);
			int limit = Math.Min(radius, source.FogProgress + Math.Min(source.FogSteps, budget));
			while (source.FogProgress < limit) {
				budget--;
				if (!fog.RevealMagicRing(source.FogAt, source.FogProgress))
					break;
				source.FogProgress++;
			}
		}
	}

	private static void ApplyXRayFloor(On_TileLightScanner.orig_ExportTo orig, TileLightScanner self,
		Rectangle area, LightMap outputMap, TileLightScannerOptions options)
	{
		orig(self, area, outputMap, options);
		if (Main.dedServ || Main.gameMenu || Sources.Count == 0 || outputMap == null)
			return;
		int width = Math.Min(area.Width, outputMap.Width);
		int height = Math.Min(area.Height, outputMap.Height);
		if (width <= 0 || height <= 0)
			return;
		int areaRight = area.X + width - 1;
		int areaBottom = area.Y + height - 1;
		ulong now = Main.GameUpdateCount;
		bool viewApplied = false;
		foreach (Source s in Sources.Values) {
			if (s.Seen + 1 < now)
				continue;
			if (s.View.HasValue) {
				if (viewApplied) continue;
				viewApplied = true;
				// Clip to the live zoom-adjusted camera viewport + offScreenRange + 4-tile blur margin so we avoid
				// lighting 28–45 tile offscreen rings outside the tile/wall render targets while keeping pans seamless.
				Vector2 zoom = Main.GameViewMatrix.Zoom;
				XRayLightRules.ComputeViewportTileBounds(
					Main.screenPosition.X, Main.screenPosition.Y, Main.screenWidth, Main.screenHeight,
					zoom.X, zoom.Y, Main.offScreenRange,
					area.X, area.Y, width, height,
					out int lx0, out int ly0, out int lx1, out int ly1);
				if (lx0 <= lx1 && ly0 <= ly1) {
					const float floor = XRayLightRules.BrightnessFloor;
					for (int lx = lx0; lx <= lx1; lx++) {
						for (int ly = ly0; ly <= ly1; ly++) {
							Vector3 cur = outputMap[lx, ly];
							if (cur.X < floor || cur.Y < floor || cur.Z < floor)
								outputMap[lx, ly] = new Vector3(MathF.Max(cur.X, floor), MathF.Max(cur.Y, floor), MathF.Max(cur.Z, floor));
						}
					}
					LightSamples += (long)(lx1 - lx0 + 1) * (ly1 - ly0 + 1);
				}
				continue;
			}
			XRayLightRules.ComputeCircleTileBounds(s.At.X, s.At.Y, s.Radius, area.X, area.Y, areaRight, areaBottom,
				out int cx0, out int cy0, out int cx1, out int cy1);
			if (cx0 > cx1 || cy0 > cy1)
				continue;
			for (int tx = cx0; tx <= cx1; tx++) {
				int lx = tx - area.X;
				float wx = tx * 16f + 8f;
				for (int ty = cy0; ty <= cy1; ty++) {
					float floor = XRayLightRules.CircleFloor(wx, ty * 16f + 8f, s.At.X, s.At.Y, s.Radius);
					if (!(floor > 0f))
						continue;
					int ly = ty - area.Y;
					Vector3 cur = outputMap[lx, ly];
					if (cur.X < floor || cur.Y < floor || cur.Z < floor)
						outputMap[lx, ly] = new Vector3(MathF.Max(cur.X, floor), MathF.Max(cur.Y, floor), MathF.Max(cur.Z, floor));
					LightSamples++;
				}
			}
		}
	}

	public static void Clear()
	{
		Sources.Clear(); _cursor = 0;
		VisitedTiles = RevealedTiles = LightSamples = 0;
	}
	public override void OnWorldUnload() => Clear();
}
