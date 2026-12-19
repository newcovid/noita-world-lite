using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Rendering;
using NoitaWorld.Core.Entities;
using Terraria;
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
	private static readonly HashSet<(int, int)> Lit = new();
	private static int _cursor;
	public static long VisitedTiles, RevealedTiles, LightSamples;
	public static int ActiveSources => Sources.Count;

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
		if (s.Scan == null || Vector2.DistanceSquared(s.At, at) >= 16 * 16 || s.Radius != radius) {
			s.At = at; s.Radius = radius;
			s.Scan = new XRayScan(at.X / 16, at.Y / 16, radius / 16, Main.maxTilesX, Main.maxTilesY);
		}
		s.Seen = Main.GameUpdateCount;
		return s;
	}

	internal static void SubmitPlayerView()
	{
		if (Main.dedServ) return;
		const int perkSource = int.MinValue;
		Vector2 viewport = new(Main.screenWidth, Main.screenHeight);
		Vector2 size = viewport / Main.GameViewMatrix.Zoom;
		Vector2 at = Main.screenPosition + viewport * .5f;
		Vector2 from = (at - size * .5f) / 16;
		Vector2 to = (at + size * .5f) / 16;
		int left = (int)MathF.Floor(from.X), top = (int)MathF.Floor(from.Y);
		// The perk writes Noita exploration through the camera window. This source projects host light and map only.
		if (Register(perkSource, at, size.Length() * .5f + 16, stepsPerFrame: 0) is { } source)
			source.View = new Rectangle(left, top, (int)MathF.Ceiling(to.X) - left, (int)MathF.Ceiling(to.Y) - top);
	}

	public override void PostUpdateEverything()
	{
		if (Main.dedServ || Main.gameMenu || Sources.Count == 0) return;
		ulong now = Main.GameUpdateCount;
		foreach (var pair in Sources.Where(p => p.Value.Seen + 1 < now).ToArray()) {
			if (pair.Value.Changed) Main.refreshMap = true;
			Sources.Remove(pair.Key);
		}
		Source[] active = Sources.Values.ToArray();
		if (active.Length == 0) return;
		Lit.Clear();
		int budget = MapVisitBudget;
		// Rotate the first source so simultaneous eyes share both map and lighting budgets.
		for (int i = 0; i < active.Length; i++) {
			Source s = active[(_cursor + i) % active.Length];
			Illuminate(s);
			if (!Main.mapEnabled || Main.Map == null || budget <= 0) continue;
			if (s.Scan.Complete && now >= s.NextScan)
				s.Scan = new XRayScan(s.At.X / 16, s.At.Y / 16, s.Radius / 16, Main.maxTilesX, Main.maxTilesY);
			int allowance = Math.Max(1, budget / (active.Length - i));
			int used = s.Scan.Advance(allowance, (x, y) => {
				// Remote worlds can have undisclosed sections; wait for their ordinary section delivery.
				if (s.View is { } view && !view.Contains(x, y) ||
					Main.netMode == NetmodeID.MultiplayerClient && !Main.sectionManager.TileLoaded(x, y)) return;
				if (Main.Map.UpdateLighting(x, y, 255)) { s.Changed = true; RevealedTiles++; }
			});
			budget -= used; VisitedTiles += used;
			if (s.Scan.Complete && used > 0) {
				if (s.Changed) Main.refreshMap = true;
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

	private static void Illuminate(Source s)
	{
		int x0 = Math.Max(1, (int)(Main.screenPosition.X / 16) - 8), y0 = Math.Max(1, (int)(Main.screenPosition.Y / 16) - 8);
		int x1 = Math.Min(Main.maxTilesX - 2, (int)((Main.screenPosition.X + Main.screenWidth) / 16) + 8);
		int y1 = Math.Min(Main.maxTilesY - 2, (int)((Main.screenPosition.Y + Main.screenHeight) / 16) + 8);
		if (s.View is { } view) {
			x0 = Math.Max(1, view.Left); y0 = Math.Max(1, view.Top);
			x1 = Math.Min(Main.maxTilesX - 2, view.Right - 1); y1 = Math.Min(Main.maxTilesY - 2, view.Bottom - 1);
		}
		float r2 = s.Radius * s.Radius;
		for (int y = y0; y <= y1 && Lit.Count < LightBudget; y += 4)
			for (int x = x0; x <= x1 && Lit.Count < LightBudget; x += 4) {
				Vector2 at = new(x * 16 + 8, y * 16 + 8);
				if (Vector2.DistanceSquared(at, s.At) > r2 || !Lit.Add((x, y))) continue;
				Lighting.AddLight(at, 1.2f, 1.2f, 1.2f);
				LightSamples++;
			}
	}

	public static void Clear()
	{
		Sources.Clear(); Lit.Clear(); _cursor = 0;
		VisitedTiles = RevealedTiles = LightSamples = 0;
	}
	public override void OnWorldUnload() => Clear();
}
