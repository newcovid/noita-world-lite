using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;

namespace NoitaWorld.Content.Runtime;

public sealed partial class ParticleEmission
{
	internal partial struct State
	{
		internal Dictionary<string, object> CaptureTransfer()
		{
			var state = new Dictionary<string, object> { ["timer"] = Timer, ["last"] = new Vec2(Last.X, Last.Y),
				["hasLast"] = HasLast, ["imageLoaded"] = ImageLoaded, ["imageTime"] = Time };
			if (Occlusion?.Capture() is { Length: > 0 } occlusion) state["occlusion"] = occlusion;
			return state;
		}

		internal void RestoreTransfer(Dictionary<string, object> s, EntityTransferSnapshot.RestoreContext c, string file)
		{
			Timer = (int)s["timer"]; var v = (Vec2)s["last"]; Last = new(v.X + c.OffsetX * NoitaScale.Px, v.Y + c.OffsetY * NoitaScale.Px);
			HasLast = (bool)s["hasLast"]; ImageLoaded = (bool)s["imageLoaded"];
			Image = ImageLoaded && !string.IsNullOrEmpty(file) ? ImageAnimation.Load(file) : null;
			Time = (float)s["imageTime"];
			Occlusion = s.TryGetValue("occlusion", out object packed) && packed is byte[] bytes
				? Core.Cells.ImageEmitterOcclusion.Restore(bytes) : null;
		}

		internal void UpdateCreatedCells(SpellWorld world, ParticleEmitterBehaviour emitter, EmitterSpec spec, ushort material)
		{
			PrepareImage(spec);
			if (WaitForNextPulse(stopAfterImage: false))
				return;
			ref uint random = ref world.MaterialEffectRandom;
			float[] v = spec.Values;
			Timer = NoitaRandom.EngineRange(ref random, (int)v[EmitterSpec.P.IntervalMin], (int)v[EmitterSpec.P.IntervalMax]) - 1;
			int rolled = NoitaRandom.EngineRange(ref random, emitter.I("count_min", 1), emitter.I("count_max", 3));
			if (rolled < 1) return;

			var entity = emitter.Entity;
			Vec2 origin = new(entity.X, entity.Y);
			Vec2 stride = default;
			int first = 0, count = 0;
			if (Image == null) {
				var plan = EmitterCount.Plan(rolled, (spec.Flags & EmitterSpec.P.Trail) != 0 && HasLast,
					Last.X / NoitaScale.Px, Last.Y / NoitaScale.Px, origin.X, origin.Y, v[EmitterSpec.P.TrailGap]);
				origin = new(plan.x0, plan.y0);
				stride = new(plan.stepX, plan.stepY);
				count = plan.count;
				if (count > 0) StartTrail(NoitaScale.ToWorld(entity));
			}
			else if (Time >= 0) {
				var (start, end) = EmitterImageClock.Advance(ref Time, v[EmitterSpec.P.Speed], Image.LastFrame,
					(spec.Flags & EmitterSpec.P.Loop) != 0);
				if (start >= 0 && start <= end) {
					first = Image.First[start];
					count = Image.First[end + 1] - first;
				}
			}

			var pulse = new GridEmitterPulse(GridShape(emitter, spec), entity.Rotation, ref random);
			var occlusion = Image != null && (spec.Flags & EmitterSpec.P.Raytrace) != 0 ? Occlusion ??= new() : null;
			var center = new Point((int)entity.X, (int)entity.Y);
			bool overGasAndFire = !emitter.CollideWithGasAndFire;
			bool noIgnition = emitter.NoIgnition;
			bool magicCreation = emitter.MagicCreation;
			for (int i = first; i < first + count; i++) {
				var point = Image == null ? default : Image.Points[i];
				if (!pulse.Next(ref random, ref origin, stride, Image != null, point, out Vec2 position))
					continue;
				// Native casts coordinates towards zero. Negative world pixels beyond the Terraria grid stay outside it.
				if (position.X < 0 || position.Y < 0) continue;
				if (Matter.WriteFromEmitter((int)position.X, (int)position.Y, material, overGasAndFire, occlusion, center,
					magicCreation, noIgnition))
					ParticleEmitterBehaviour.Emitted?.Invoke(emitter, NoitaScale.ToWorld(position.X, position.Y));
			}
		}
	}

	internal static void AdvanceAuthoredPulseRng(ref uint random, int particles, int chance, bool radial, uint preambleSteps)
	{
		if (particles <= 0) {
			if (preambleSteps > 0) random = NoitaRandom.EngineAdvanceSteps(random, preambleSteps);
			return;
		}
		if (!radial && chance >= 100) {
			random = NoitaRandom.EngineAdvanceSteps(random, preambleSteps + (uint)particles * 6u);
			return;
		}
		uint r = preambleSteps > 0 ? NoitaRandom.EngineAdvanceSteps(random, preambleSteps) : random;
		uint tailSteps = radial ? 5u : 3u;
		for (int i = 0; i < particles; i++) {
			r = NoitaRandom.EngineAdvanceSteps(r, 2u);
			if (NoitaRandom.EngineRoll15(ref r) % 100 + 1 > chance)
				continue;
			r = NoitaRandom.EngineAdvanceSteps(r, tailSteps);
		}
		random = r;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static void ComputeEmitPad(EmitterSpec spec, out float offsetLen, out float staticPad)
	{
		float[] v = spec.Values;
		float ox = v[EmitterSpec.P.OffsetX], oy = v[EmitterSpec.P.OffsetY];
		offsetLen = MathF.Sqrt(ox * ox + oy * oy);
		float posPad = MathF.Max(MathF.Abs(v[EmitterSpec.P.PosXMin]), MathF.Abs(v[EmitterSpec.P.PosXMax])) +
			MathF.Max(MathF.Abs(v[EmitterSpec.P.PosYMin]), MathF.Abs(v[EmitterSpec.P.PosYMax]));
		staticPad = posPad + MathF.Max(0f, v[EmitterSpec.P.AreaMax]) + 2f;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static bool IsOffscreenNoita(Rectangle view, float originX, float originY, bool hasTrail, float lastX, float lastY, float pad)
	{
		float minX = originX, maxX = originX, minY = originY, maxY = originY;
		if (hasTrail) {
			if (lastX < minX) minX = lastX; else if (lastX > maxX) maxX = lastX;
			if (lastY < minY) minY = lastY; else if (lastY > maxY) maxY = lastY;
		}
		return maxX + pad < view.Left || minX - pad > view.Right || maxY + pad < view.Top || minY - pad > view.Bottom;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static float AdvanceUnitConstant(ref uint state, float value)
	{
		state = NoitaRandom.EngineAdvanceSteps(state, 1u);
		return value;
	}

	internal partial struct State
	{
		internal void StepSaturatedRememberedCell(EmitterSpec spec, float originX, float originY, int count, ref uint random,
			float rotation = 0f, float scaleX = 1f, float scaleY = 1f, float areaCircleSectorDeg = 360f, bool advanceRng = true)
	{
		float[] v = spec.Values;
		bool trail = (spec.Flags & EmitterSpec.P.Trail) != 0;
		var plan = EmitterCount.Plan(count, trail && HasLast, Last.X / NoitaScale.Px, Last.Y / NoitaScale.Px,
			originX, originY, v[EmitterSpec.P.TrailGap]);
		if (trail && plan.count > 0) StartTrail(NoitaScale.ToWorld(originX, originY));
		if (plan.count <= 0) return;

		if (v[EmitterSpec.P.AreaMax] <= 0f) {
			float atX = plan.x0, atY = plan.y0, strideX = plan.stepX, strideY = plan.stepY;
			float offX = v[EmitterSpec.P.OffsetX], offY = v[EmitterSpec.P.OffsetY];
			float posMinX = v[EmitterSpec.P.PosXMin], posMaxX = v[EmitterSpec.P.PosXMax];
			float posMinY = v[EmitterSpec.P.PosYMin], posMaxY = v[EmitterSpec.P.PosYMax];
			int chance = (int)v[EmitterSpec.P.Chance];
			if (chance >= 100 && offX == 0f && offY == 0f && posMinX == 0f && posMaxX == 0f && posMinY == 0f && posMaxY == 0f) {
				if (advanceRng) {
					uint accepted = 0;
					for (int i = 0; i < plan.count; i++) {
						if (LastGridTrailCell.Advance(new Vec2(atX, atY)))
							accepted++;
						atX += strideX;
						atY += strideY;
					}
					random = NoitaRandom.EngineAdvanceSteps(random, 2u + (uint)plan.count * 3u + accepted * 3u);
				}
				else {
					for (int i = 0; i < plan.count; i++) {
						LastGridTrailCell.Advance(new Vec2(atX, atY));
						atX += strideX;
						atY += strideY;
					}
				}
				return;
			}
			float cos = rotation == 0f ? 1f : (float)Math.Cos(rotation);
			float sin = rotation == 0f ? 0f : (float)Math.Sin(rotation);
			float baseX = offX * scaleX, baseY = offY * scaleY;
			float posSpanX = posMaxX - posMinX, posSpanY = posMaxY - posMinY;
			if (!advanceRng && chance >= 100 && posSpanX == 0f && posSpanY == 0f) {
				float lx = baseX + posMinX, ly = baseY + posMinY;
				float rx = cos * lx - sin * ly, ry = cos * ly + sin * lx;
				for (int i = 0; i < plan.count; i++) {
					LastGridTrailCell.Advance(new Vec2(atX + rx, atY + ry));
					atX += strideX;
					atY += strideY;
				}
				return;
			}
			random = NoitaRandom.EngineAdvanceSteps(random, 2u);
			for (int i = 0; i < plan.count; i++) {
				float jx = posSpanX == 0f ? AdvanceUnitConstant(ref random, posMinX) : posSpanX * NoitaRandom.EngineUnit(ref random) + posMinX;
				float jy = posSpanY == 0f ? AdvanceUnitConstant(ref random, posMinY) : posSpanY * NoitaRandom.EngineUnit(ref random) + posMinY;
				if (chance >= 100)
					random = NoitaRandom.EngineAdvanceSteps(random, 1u);
				else if (NoitaRandom.EngineRoll15(ref random) % 100 + 1 > chance)
					continue;
				float lx = baseX + jx, ly = baseY + jy;
				var pos = new Vec2(atX + (cos * lx - sin * ly), atY + (cos * ly + sin * lx));
				atX += strideX;
				atY += strideY;
				if (LastGridTrailCell.Advance(pos) && advanceRng)
					random = NoitaRandom.EngineAdvanceSteps(random, 3u);
			}
			return;
		}
		Vec2 at = new(plan.x0, plan.y0), stride = new(plan.stepX, plan.stepY);
		var shape = new GridEmitterShape(
			new Vec2(v[EmitterSpec.P.OffsetX] * scaleX, v[EmitterSpec.P.OffsetY] * scaleY),
			new Vec2(v[EmitterSpec.P.PosXMin], v[EmitterSpec.P.PosXMax]), new Vec2(v[EmitterSpec.P.PosYMin], v[EmitterSpec.P.PosYMax]),
			new Vec2(v[EmitterSpec.P.AreaMin], v[EmitterSpec.P.AreaMax]), areaCircleSectorDeg,
			(int)v[EmitterSpec.P.Chance], v[EmitterSpec.P.Probability], (spec.Flags & EmitterSpec.P.UseRotation) != 0);
		var pulse = new GridEmitterPulse(shape, rotation, ref random);
		for (int i = 0; i < plan.count; i++) {
			if (!pulse.NextPosition(ref random, ref at, stride, false, default, out Vec2 position)) continue;
			if (LastGridTrailCell.Advance(position) && advanceRng)
				random = NoitaRandom.EngineAdvanceSteps(random, 3u);
		}
	}

	internal void EmitAuthoredToStaging(
		EmitterSpec spec, float originX, float originY, float rotation, float scaleX, float scaleY,
		float directionRandomDeg, float areaCircleSectorDeg, int rolled, bool rememberCell,
		bool checkView, Rectangle emissionView, bool keepBirthFrame,
		int maxCount, System.Collections.Generic.List<Particles.P> staging,
		ref uint random, ref double particleRandom, out int added)
	{
		added = 0;
		float[] v = spec.Values;
		bool trail = (spec.Flags & EmitterSpec.P.Trail) != 0;
		float trailGap = v[EmitterSpec.P.TrailGap];
		var plan = EmitterCount.Plan(rolled, trail && HasLast, Last.X / NoitaScale.Px, Last.Y / NoitaScale.Px,
			originX, originY, trailGap);
		if (trail && plan.count > 0) StartTrail(NoitaScale.ToWorld(originX, originY));
		if (plan.count <= 0) return;

		if (maxCount <= 0) {
			if (rememberCell) {
				if (v[EmitterSpec.P.AreaMax] <= 0f) {
					float atX = plan.x0, atY = plan.y0, strideX = plan.stepX, strideY = plan.stepY;
					float offX = v[EmitterSpec.P.OffsetX], offY = v[EmitterSpec.P.OffsetY];
					float posMinX = v[EmitterSpec.P.PosXMin], posMaxX = v[EmitterSpec.P.PosXMax];
					float posMinY = v[EmitterSpec.P.PosYMin], posMaxY = v[EmitterSpec.P.PosYMax];
					int chance = (int)v[EmitterSpec.P.Chance];
					if (chance >= 100 && offX == 0f && offY == 0f && posMinX == 0f && posMaxX == 0f && posMinY == 0f && posMaxY == 0f) {
						for (int i = 0; i < plan.count; i++) {
							LastGridTrailCell.Advance(new Vec2(atX, atY));
							atX += strideX;
							atY += strideY;
						}
						return;
					}
					float cos = rotation == 0f ? 1f : (float)Math.Cos(rotation);
					float sin = rotation == 0f ? 0f : (float)Math.Sin(rotation);
					float baseX = offX * scaleX, baseY = offY * scaleY;
					float posSpanX = posMaxX - posMinX, posSpanY = posMaxY - posMinY;
					random = NoitaRandom.EngineAdvanceSteps(random, 2u);
					for (int i = 0; i < plan.count; i++) {
						float jx = posSpanX == 0f ? AdvanceUnitConstant(ref random, posMinX) : posSpanX * NoitaRandom.EngineUnit(ref random) + posMinX;
						float jy = posSpanY == 0f ? AdvanceUnitConstant(ref random, posMinY) : posSpanY * NoitaRandom.EngineUnit(ref random) + posMinY;
						if (chance >= 100)
							random = NoitaRandom.EngineAdvanceSteps(random, 1u);
						else if (NoitaRandom.EngineRoll15(ref random) % 100 + 1 > chance)
							continue;
						float lx = baseX + jx, ly = baseY + jy;
						var pos = new Vec2(atX + (cos * lx - sin * ly), atY + (cos * ly + sin * lx));
						atX += strideX;
						atY += strideY;
						LastGridTrailCell.Advance(pos);
					}
					return;
				}
				Vec2 satAt = new(plan.x0, plan.y0), satStride = new(plan.stepX, plan.stepY);
				var satShape = new GridEmitterShape(
					new Vec2(v[EmitterSpec.P.OffsetX] * scaleX, v[EmitterSpec.P.OffsetY] * scaleY),
					new Vec2(v[EmitterSpec.P.PosXMin], v[EmitterSpec.P.PosXMax]), new Vec2(v[EmitterSpec.P.PosYMin], v[EmitterSpec.P.PosYMax]),
					new Vec2(v[EmitterSpec.P.AreaMin], v[EmitterSpec.P.AreaMax]), areaCircleSectorDeg,
					(int)v[EmitterSpec.P.Chance], v[EmitterSpec.P.Probability], (spec.Flags & EmitterSpec.P.UseRotation) != 0);
				var satPulse = new GridEmitterPulse(satShape, rotation, ref random);
				for (int i = 0; i < plan.count; i++) {
					if (!satPulse.NextPosition(ref random, ref satAt, satStride, false, default, out Vec2 position)) continue;
					LastGridTrailCell.Advance(position);
				}
			}
			return;
		}

		Vec2 at = new(plan.x0, plan.y0), stride = new(plan.stepX, plan.stepY);
		Vec2 min = new(v[EmitterSpec.P.VelXMin], v[EmitterSpec.P.VelYMin]);
		Vec2 max = new(v[EmitterSpec.P.VelXMax], v[EmitterSpec.P.VelYMax]);
		Vec2 scale = new(scaleX, scaleY);
		float away = v[EmitterSpec.P.Away];
		var shape = new GridEmitterShape(
			new Vec2(v[EmitterSpec.P.OffsetX] * scaleX, v[EmitterSpec.P.OffsetY] * scaleY),
			new Vec2(v[EmitterSpec.P.PosXMin], v[EmitterSpec.P.PosXMax]), new Vec2(v[EmitterSpec.P.PosYMin], v[EmitterSpec.P.PosYMax]),
			new Vec2(v[EmitterSpec.P.AreaMin], v[EmitterSpec.P.AreaMax]), areaCircleSectorDeg,
			(int)v[EmitterSpec.P.Chance], v[EmitterSpec.P.Probability], (spec.Flags & EmitterSpec.P.UseRotation) != 0);
		var pulse = new GridEmitterPulse(shape, rotation, ref random);
		float velMinX = MathF.Min(min.X, max.X), velMaxX = MathF.Max(min.X, max.X);
		float velMinY = MathF.Min(min.Y, max.Y), velMaxY = MathF.Max(min.Y, max.Y);
		float velSpanX = velMaxX - velMinX, velSpanY = velMaxY - velMinY;
		float baseCos = directionRandomDeg == 0f ? (float)Math.Cos(rotation) : 0f;
		float baseSin = directionRandomDeg == 0f ? (float)Math.Sin(rotation) : 0f;
		for (int i = 0; i < plan.count; i++) {
			if (added >= maxCount) {
				if (!rememberCell) break;
				if (!pulse.NextPosition(ref random, ref at, stride, false, default, out Vec2 remPos)) continue;
				LastGridTrailCell.Advance(remPos);
				continue;
			}
			if (!pulse.NextPosition(ref random, ref at, stride, false, default, out Vec2 position)) continue;
			if (rememberCell && !LastGridTrailCell.Advance(position)) continue;
			float vx, vy;
			if (directionRandomDeg == 0f) {
				float sy = (velSpanY * NoitaRandom.EngineUnit(ref random) + velMinY) * scale.Y;
				float sx = (velSpanX * NoitaRandom.EngineUnit(ref random) + velMinX) * scale.X;
				NoitaRandom.EngineRoll15(ref random);
				vx = sx * baseCos - sy * baseSin;
				vy = sx * baseSin + sy * baseCos;
			}
			else {
				Vec2 sample = pulse.NextVelocity(min, max, scale, directionRandomDeg, ref random);
				vx = sample.X;
				vy = sample.Y;
			}
			if (away != 0f) {
				float dx = position.X - originX, dy = position.Y - originY;
				if (dx != 0f || dy != 0f) {
					float len = MathF.Sqrt(dx * dx + dy * dy);
					vx += dx / len * away;
					vy += dy / len * away;
				}
			}
			if (checkView && !emissionView.Contains((int)position.X, (int)position.Y)) continue;
			Particles.BuildAuthoredStagedParticle(spec, position.X, position.Y, vx, vy, keepBirthFrame, ref particleRandom, out Particles.P particle);
			staging.Add(particle);
			added++;
		}
	}

	internal void UpdateAuthoredCosmeticParticles(SpellWorld world, ParticleEmitterBehaviour emitter, EmitterSpec spec,
		CellWorld cells, short cosmeticPull, bool pulseAlreadyChecked = false)
	{
		if (!ImageLoaded) PrepareImage(spec);
		if (!pulseAlreadyChecked && WaitForNextPulse()) return;
		bool preserveEffectRandom = cells == null && Terraria.Main.netMode == Terraria.ID.NetmodeID.Server && !Matter.Active;
		uint scratchRandom = preserveEffectRandom ? world.MaterialEffectRandom : 0u;
		ref uint random = ref (preserveEffectRandom ? ref scratchRandom : ref world.MaterialEffectRandom);
		float[] v = spec.Values;
		int iMin = (int)v[EmitterSpec.P.IntervalMin], iMax = (int)v[EmitterSpec.P.IntervalMax];
		Timer = (iMin == iMax ? iMin : NoitaRandom.EngineRange(ref random, iMin, iMax)) - 1;
		int cMin = (int)v[EmitterSpec.P.CountMin], cMax = (int)v[EmitterSpec.P.CountMax];
		int rolled = cMin == cMax ? cMin : NoitaRandom.EngineRange(ref random, cMin, cMax);
		if (rolled < 1) return;
		var entity = emitter.Entity;
		bool trail = (spec.Flags & EmitterSpec.P.Trail) != 0;
		var emitted = ParticleEmitterBehaviour.Emitted;
		bool canFastSkip = !world.IsPrivateCast && world.Particles.Forward == null && emitted == null;
		bool saturated = canFastSkip && world.Particles.IsAuthoredCosmeticPoolSaturated(cells, spec.ParticleAppearance);
		int chance = (int)v[EmitterSpec.P.Chance];
		bool radial = v[EmitterSpec.P.AreaMax] > 0f;
		float trailGap = v[EmitterSpec.P.TrailGap];
		bool rememberCell = trail && trailGap >= 1f && (spec.Raster & ParticleShot.DrawOnGrid) != 0;
		if (saturated && !rememberCell) {
			int count;
			if (!trail || !HasLast || trailGap <= 0f) {
				count = Math.Min(rolled, EmitterCount.MaxParticles);
				if (trail && count > 0) {
					Vector2 trailOrigin = world.PreLuaEmissionOrigin(entity) ?? new(entity.X, entity.Y);
					StartTrail(NoitaScale.ToWorld(trailOrigin.X, trailOrigin.Y));
				}
			}
			else {
				Vector2 trailOrigin = world.PreLuaEmissionOrigin(entity) ?? new(entity.X, entity.Y);
				float dx = trailOrigin.X - Last.X / NoitaScale.Px, dy = trailOrigin.Y - Last.Y / NoitaScale.Px;
				count = (int)Math.Min(EmitterCount.MaxParticles, MathF.Ceiling(MathF.Sqrt(dx * dx + dy * dy) / trailGap));
				if (count > 0) StartTrail(NoitaScale.ToWorld(trailOrigin.X, trailOrigin.Y));
				else return;
			}
			if (!preserveEffectRandom)
				AdvanceAuthoredPulseRng(ref random, count, chance, radial, preambleSteps: 2u);
			return;
		}

		Vector2 origin = world.PreLuaEmissionOrigin(entity) ?? new(entity.X, entity.Y);
		if (!Terraria.Main.dedServ && emitted == null && (spec.Flags & EmitterSpec.P.NoCollide) == 0) {
			ComputeEmitPad(spec, out float offLen, out float staticPad);
			float pad = offLen * MathF.Max(MathF.Abs(entity.ScaleX), MathF.Abs(entity.ScaleY)) + staticPad;
			if (IsOffscreenNoita(world.Particles.CurrentEmissionView(), origin.X, origin.Y, trail && HasLast,
				Last.X / NoitaScale.Px, Last.Y / NoitaScale.Px, pad)) {
				if (rememberCell) {
					StepSaturatedRememberedCell(spec, origin.X, origin.Y, rolled, ref random,
						entity.Rotation, entity.ScaleX, entity.ScaleY, emitter.AreaCircleSectorDeg, advanceRng: !preserveEffectRandom);
					return;
				}
				int offCount;
				if (!trail || !HasLast || trailGap <= 0f) {
					offCount = Math.Min(rolled, EmitterCount.MaxParticles);
					if (trail && offCount > 0) StartTrail(NoitaScale.ToWorld(origin.X, origin.Y));
				}
				else {
					float dx = origin.X - Last.X / NoitaScale.Px, dy = origin.Y - Last.Y / NoitaScale.Px;
					offCount = (int)Math.Min(EmitterCount.MaxParticles, MathF.Ceiling(MathF.Sqrt(dx * dx + dy * dy) / trailGap));
					if (offCount > 0) StartTrail(NoitaScale.ToWorld(origin.X, origin.Y));
					else return;
				}
				AdvanceAuthoredPulseRng(ref random, offCount, chance, radial, preambleSteps: 2u);
				return;
			}
		}
		var plan = EmitterCount.Plan(rolled, trail && HasLast, Last.X / NoitaScale.Px, Last.Y / NoitaScale.Px,
			origin.X, origin.Y, trailGap);
		if (trail && plan.count > 0) StartTrail(NoitaScale.ToWorld(origin.X, origin.Y));
		if (plan.count <= 0) return;

		Vec2 at = new(plan.x0, plan.y0), stride = new(plan.stepX, plan.stepY);
		Vec2 min = new(v[EmitterSpec.P.VelXMin], v[EmitterSpec.P.VelYMin]);
		Vec2 max = new(v[EmitterSpec.P.VelXMax], v[EmitterSpec.P.VelYMax]);
		Vec2 scale = new(entity.ScaleX, entity.ScaleY);
		float direction = emitter.DirectionRandomDeg, away = v[EmitterSpec.P.Away];
		var pulse = new GridEmitterPulse(GridShape(emitter, spec), entity.Rotation, ref random);
		var batch = world.Particles.BeginAuthoredCosmeticBatch(cells, spec, cosmeticPull);
		if (batch.RemainingCapacity <= 0 && canFastSkip) {
			if (!rememberCell) {
				AdvanceAuthoredPulseRng(ref random, plan.count, chance, radial, preambleSteps: 0u);
				return;
			}
			for (int i = 0; i < plan.count; i++) {
				if (!pulse.NextPosition(ref random, ref at, stride, false, default, out Vec2 position)) continue;
				if (!LastGridTrailCell.Advance(position)) continue;
				random = NoitaRandom.EngineAdvanceSteps(random, 3u);
			}
			return;
		}
		float velMinX = MathF.Min(min.X, max.X), velMaxX = MathF.Max(min.X, max.X);
		float velMinY = MathF.Min(min.Y, max.Y), velMaxY = MathF.Max(min.Y, max.Y);
		float velSpanX = velMaxX - velMinX, velSpanY = velMaxY - velMinY;
		float baseCos = direction == 0f ? (float)Math.Cos(entity.Rotation) : 0f;
		float baseSin = direction == 0f ? (float)Math.Sin(entity.Rotation) : 0f;
		for (int i = 0; i < plan.count; i++) {
			if (batch.RemainingCapacity <= 0 && canFastSkip && !rememberCell) {
				AdvanceAuthoredPulseRng(ref random, plan.count - i, chance, radial, preambleSteps: 0u);
				return;
			}
			if (!pulse.NextPosition(ref random, ref at, stride, false, default, out Vec2 position)) continue;
			if (rememberCell && !LastGridTrailCell.Advance(position)) continue;
			float vx, vy;
			if (direction == 0f) {
				float sy = (velSpanY * NoitaRandom.EngineUnit(ref random) + velMinY) * scale.Y;
				float sx = (velSpanX * NoitaRandom.EngineUnit(ref random) + velMinX) * scale.X;
				NoitaRandom.EngineRoll15(ref random);
				vx = sx * baseCos - sy * baseSin;
				vy = sx * baseSin + sy * baseCos;
			}
			else {
				Vec2 sample = pulse.NextVelocity(min, max, scale, direction, ref random);
				vx = sample.X;
				vy = sample.Y;
			}
			if (away != 0f) {
				float dx = position.X - origin.X, dy = position.Y - origin.Y;
				if (dx != 0f || dy != 0f) {
					float len = MathF.Sqrt(dx * dx + dy * dy);
					vx += dx / len * away;
					vy += dy / len * away;
				}
			}
			if (emitted != null)
				emitted.Invoke(emitter, NoitaScale.ToWorld(position.X, position.Y));
			batch.EmitNoita(position.X, position.Y, vx, vy);
		}
	}

	internal void UpdateCellParticles(SpellWorld world, ParticleEmitterBehaviour emitter, EmitterSpec spec,
		Action<Vector2, Vector2> emit, Func<int, float> prepare = null, Vector2? emissionOrigin = null) =>
		UpdateCellParticles(world, emitter, spec, (emit, prepare),
			static (ctx, p, v) => ctx.emit(p, v),
			prepare == null ? null : static (ctx, count) => ctx.prepare(count),
			emissionOrigin);

	internal void UpdateCellParticles<TState>(SpellWorld world, ParticleEmitterBehaviour emitter, EmitterSpec spec,
		TState state, Action<TState, Vector2, Vector2> emit, Func<TState, int, float> prepare = null, Vector2? emissionOrigin = null)
	{
		PrepareImage(spec);
		if (WaitForNextPulse()) return;
		ref uint random = ref world.MaterialEffectRandom;
		float[] v = spec.Values;
		Timer = world.RollEngineRange((int)v[EmitterSpec.P.IntervalMin], (int)v[EmitterSpec.P.IntervalMax]) - 1;
		int rolled = world.RollEngineRange((int)v[EmitterSpec.P.CountMin], (int)v[EmitterSpec.P.CountMax]);
		if (rolled < 1) return;
		float speedScale = prepare != null ? prepare(state, rolled) : 1f;
		if (speedScale < 0) return;
		var entity = emitter.Entity;
		Vector2 origin = emissionOrigin ?? new(entity.X, entity.Y);
		bool trail = (spec.Flags & EmitterSpec.P.Trail) != 0;
		var plan = EmitterCount.Plan(rolled, trail && HasLast, Last.X / NoitaScale.Px, Last.Y / NoitaScale.Px,
			origin.X, origin.Y, v[EmitterSpec.P.TrailGap]);
		if (trail && plan.count > 0) StartTrail(NoitaScale.ToWorld(origin.X, origin.Y));

		Vec2 at = new(plan.x0, plan.y0), stride = new(plan.stepX, plan.stepY);
		Vec2 min = new(v[EmitterSpec.P.VelXMin], v[EmitterSpec.P.VelYMin]);
		Vec2 max = new(v[EmitterSpec.P.VelXMax], v[EmitterSpec.P.VelYMax]);
		Vec2 scale = new(entity.ScaleX, entity.ScaleY);
		float direction = emitter.DirectionRandomDeg, away = v[EmitterSpec.P.Away];
		bool rememberCell = trail && v[EmitterSpec.P.TrailGap] >= 1f && (spec.Raster & ParticleShot.DrawOnGrid) != 0;
		var pulse = new GridEmitterPulse(GridShape(emitter, spec), entity.Rotation, ref random);
		for (int i = 0; i < plan.count; i++) {
			if (!pulse.NextPosition(ref random, ref at, stride, false, default, out Vec2 position)) continue;
			if (rememberCell && !LastGridTrailCell.Advance(position)) continue;
			Vec2 sample = pulse.NextVelocity(min, max, scale, direction, ref random);
			Vector2 velocity = new Vector2(sample.X, sample.Y) * speedScale;
			Vector2 delta = new(position.X - origin.X, position.Y - origin.Y);
			if (away != 0 && delta != Vector2.Zero) velocity += Vector2.Normalize(delta) * away;
			emit(state, NoitaScale.ToWorld(position.X, position.Y), velocity);
		}
	}

	private static GridEmitterShape GridShape(ParticleEmitterBehaviour emitter, EmitterSpec spec)
	{
		var entity = emitter.Entity;
		float[] v = spec.Values;
		return new GridEmitterShape(
			new Vec2(v[EmitterSpec.P.OffsetX] * entity.ScaleX, v[EmitterSpec.P.OffsetY] * entity.ScaleY),
			new Vec2(v[EmitterSpec.P.PosXMin], v[EmitterSpec.P.PosYMin]), new Vec2(v[EmitterSpec.P.PosXMax], v[EmitterSpec.P.PosYMax]),
			new Vec2(v[EmitterSpec.P.AreaMin], v[EmitterSpec.P.AreaMax]), emitter.AreaCircleSectorDeg,
			(int)v[EmitterSpec.P.Chance], v[EmitterSpec.P.Probability], (spec.Flags & EmitterSpec.P.UseRotation) != 0);
	}

	private void PrepareImage(EmitterSpec spec)
	{
		if (ImageLoaded) return;
		ImageLoaded = true;
		if (!string.IsNullOrEmpty(spec.File)) {
			Image = ImageAnimation.Load(spec.File);
			if (Image != null)
				Time = spec.Values[EmitterSpec.P.Phase] * Image.LastFrame;
		}
	}
	}
}
