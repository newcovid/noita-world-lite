using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Cells;

internal sealed record MaterialVegetation(string File, int GrowthFrames, bool RandomFlip)
{
	internal const string Animation = "vegetation_growth";

	// The native pass holds each frame for five portions and blends to the next over one portion.
	internal static (int Frame, float Blend) Pose(int frames, int age, int duration)
	{
		if (frames <= 1 || duration <= 0) return (0, 0);
		float portions = (frames * 5f + (frames - 1)) * Math.Clamp(age / (float)duration, 0f, 1f);
		int index = (int)MathF.Floor(portions / 6f);
		return (index, Math.Max(0, portions - index * 6f - 5f));
	}
}

internal abstract record CellGroundDecoration;

internal sealed record CellGroundSprite(string File, string Animation, int Frame, float Rotation, Vec2 Scale,
	Vec2 Anchor, float Alpha, bool Lit, bool Additive, Vec2 Offset, bool Vegetation = false) : CellGroundDecoration
{
	internal bool IsNaturalVegetation => Vegetation ||
		Animation == MaterialVegetation.Animation ||
		File.StartsWith("data/vegetation/", StringComparison.Ordinal);
	internal CellGroundSprite AtCellOrigin() => Offset == default ? this : this with { Offset = default };
}

// A worker queues the live cell, whose location can change before the main thread drains the request.
internal sealed record GroundVegetationBirth(ushort Material) : CellGroundDecoration
{
	internal CellChunk Chunk;
	internal int Index;
}

internal readonly record struct GroundSpriteAt(int X, int Y, CellGroundSprite Appearance, int GrowthFrame = -1, float GrowthBlend = 0);
internal readonly record struct GroundSpriteSlot(int Index, CellGroundSprite Appearance);

public sealed partial class CellChunk
{
	private ConcurrentDictionary<int, CellGroundDecoration> _groundDecorations;
	private int _hasProjectileGroundSprites;
	internal List<GroundVegetationBirth> VegetationBirths;
	internal bool HasGroundSprites => Volatile.Read(ref _groundDecorations) is { IsEmpty: false };
	internal bool HasProjectileGroundSprites => Volatile.Read(ref _hasProjectileGroundSprites) != 0 && HasGroundSprites;

	private CellGroundDecoration GroundDecoration(int index) =>
		Volatile.Read(ref _groundDecorations)?.TryGetValue(index, out var decoration) == true ? decoration : null;

	internal CellGroundSprite GroundSprite(int index) => GroundDecoration(index) as CellGroundSprite;

	private CellGroundDecoration TakeGroundDecoration(int index)
	{
		if (Volatile.Read(ref _groundDecorations)?.TryRemove(index, out var decoration) != true) return null;
		if (decoration is GroundVegetationBirth birth) birth.Chunk = null;
		else ProjectionDirty = true;
		return decoration;
	}

	internal CellGroundSprite TakeGroundSprite(int index) => TakeGroundDecoration(index) as CellGroundSprite;

	internal void SetGroundSprite(int index, CellGroundSprite sprite)
	{
		if (sprite == null) {
			TakeGroundDecoration(index);
			return;
		}
		if (GroundDecoration(index) is GroundVegetationBirth pending) pending.Chunk = null;
		PlaceGroundDecoration(index, sprite);
	}

	private void PlaceGroundDecoration(int index, CellGroundDecoration decoration)
	{
		var decorations = Volatile.Read(ref _groundDecorations);
		if (decorations == null) {
			var fresh = new ConcurrentDictionary<int, CellGroundDecoration>();
			decorations = Interlocked.CompareExchange(ref _groundDecorations, fresh, null) ?? fresh;
		}
		if (decoration is GroundVegetationBirth birth) {
			birth.Chunk = this;
			birth.Index = index;
		}
		else {
			ProjectionDirty = true;
			if (decoration is CellGroundSprite sprite && !sprite.IsNaturalVegetation)
				Volatile.Write(ref _hasProjectileGroundSprites, 1);
		}
		decorations[index] = decoration;
	}

	internal bool HasPendingVegetation(GroundVegetationBirth birth) => ReferenceEquals(GroundDecoration(birth.Index), birth);

	internal void QueueVegetation(CellChunk worker, int index, ushort material)
	{
		if (GroundDecoration(index) != null) return;
		var birth = new GroundVegetationBirth(material);
		PlaceGroundDecoration(index, birth);
		(worker.VegetationBirths ??= new()).Add(birth);
	}

	internal static void SwapGroundDecorations(CellChunk a, int ia, CellChunk b, int ib)
	{
		if (Volatile.Read(ref a._groundDecorations) == null && Volatile.Read(ref b._groundDecorations) == null) return;
		var first = a.TakeGroundDecoration(ia);
		var second = b.TakeGroundDecoration(ib);
		if (second != null) a.PlaceGroundDecoration(ia, second is CellGroundSprite sa ? sa.AtCellOrigin() : second);
		if (first != null) b.PlaceGroundDecoration(ib, first is CellGroundSprite sb ? sb.AtCellOrigin() : first);
	}

	// Projections and saves only contain finished sprites. A private grid step can be interrupted by a missing page.
	internal GroundSpriteSlot[] CaptureGroundSprites()
	{
		var decorations = Volatile.Read(ref _groundDecorations);
		if (decorations == null || decorations.IsEmpty) return null;
		var slots = new GroundSpriteSlot[decorations.Count];
		int at = 0;
		foreach (var (index, decoration) in decorations)
			if (decoration is CellGroundSprite sprite)
				slots[at++] = new(index, sprite);
		if (at == 0) return null;
		if (at != slots.Length) Array.Resize(ref slots, at);
		Array.Sort(slots, static (a, b) => a.Index.CompareTo(b.Index));
		return slots;
	}

	internal void ApplyGroundSprites(ReadOnlySpan<GroundSpriteSlot> slots)
	{
		var decorations = slots.IsEmpty ? null : new ConcurrentDictionary<int, CellGroundDecoration>();
		bool hasProjectile = false;
		foreach (var slot in slots) {
			decorations[slot.Index] = slot.Appearance;
			if (!slot.Appearance.IsNaturalVegetation) hasProjectile = true;
		}
		Volatile.Write(ref _groundDecorations, decorations);
		Volatile.Write(ref _hasProjectileGroundSprites, hasProjectile ? 1 : 0);
	}

	internal void CollectExpiredProjectileGroundSprites(long frame, int maxAgeFrames, List<(int X, int Y)> expired)
	{
		var decorations = Volatile.Read(ref _groundDecorations);
		if (decorations == null || decorations.IsEmpty) {
			Volatile.Write(ref _hasProjectileGroundSprites, 0);
			return;
		}
		bool anyRemaining = false;
		foreach (var (index, decoration) in decorations) {
			if (decoration is not CellGroundSprite sprite || sprite.IsNaturalVegetation)
				continue;
			if (ReadMaterial(index) == 0)
				continue;
			int age = unchecked((int)((uint)frame - Born[index]));
			if (AutoDespawnRules.ShouldExpireGroundSpriteFrames(false, age, maxAgeFrames))
				expired.Add(((CX << Bits) + (index & Mask), (CY << Bits) + (index >> Bits)));
			else
				anyRemaining = true;
		}
		if (!anyRemaining)
			Volatile.Write(ref _hasProjectileGroundSprites, 0);
	}

	internal IEnumerable<GroundSpriteAt> GroundSprites()
	{
		var decorations = Volatile.Read(ref _groundDecorations);
		if (decorations == null) yield break;
		foreach (var (index, decoration) in decorations)
			if (decoration is CellGroundSprite sprite)
				yield return GroundSpriteAt(index, sprite);
	}

	internal GroundSpriteAt GroundSpriteAt(int index, CellGroundSprite sprite) =>
		new((CX << Bits) + (index & Mask), (CY << Bits) + (index >> Bits), sprite);
}

public sealed partial class CellWorld
{
	private ConcurrentQueue<GroundSpriteAt> _groundSpriteRetirements;
	private List<(int X, int Y, bool Replaced)> _groundSpriteBirths;
	private List<(int X, int Y)> _expiredGroundSprites;
	private bool _deferGroundSpriteRetirements, _queuedVegetation;
	internal Action<GroundSpriteAt> GroundSpriteRetired;
	internal bool IsGroundSpriteMaterial(ushort material) => material != 0 && Rules != null &&
		(Rules.Vegetation[material] != null || Rules.SourceOf(material) == Rules.Id("plant_material"));

	internal void QueueGroundVegetation(CellChunk worker, CellChunk chunk, int index, ushort material)
	{
		// The native pass adds the request to the visiting worker's list without drawing from its random stream.
		chunk.QueueVegetation(worker, index, material);
		Volatile.Write(ref _queuedVegetation, true);
	}

	private void CommitGroundVegetation(CellChunk worker, ref uint engineRandom)
	{
		if (worker.VegetationBirths is not { Count: > 0 } pending) return;
		foreach (var birth in pending) {
			if (birth.Chunk is not { } chunk || !chunk.HasPendingVegetation(birth)) continue;
			int index = birth.Index;
			chunk.TakeGroundSprite(index);
			if (chunk.Mat[index] != birth.Material || Rules.Vegetation[birth.Material] is not { } plant ||
				Rules.LoadVegetation(plant.File) is not { } sprite) continue;
			// The native pass uses the resource stream for the file variant and the shared engine stream for flipping.
			float scaleX = plant.RandomFlip && NoitaRandom.EngineRoll15(ref engineRandom) % 100 >= 50 ? -1f : 1f;
			chunk.SetGroundSprite(index, new(sprite.File, sprite.DefaultAnimation, 0, 0, new(scaleX, 1),
				new(sprite.OffsetX, sprite.OffsetY), 1, !sprite.Emissive && !sprite.Additive, sprite.Additive, default, Vegetation: true));
		}
		pending.Clear();
	}

	private void CancelGroundVegetation()
	{
		if (!_queuedVegetation) return;
		foreach (var worker in _active) {
			if (worker.VegetationBirths is not { Count: > 0 } pending) continue;
			foreach (var birth in pending)
				if (birth.Chunk is { } chunk && chunk.HasPendingVegetation(birth))
					chunk.TakeGroundSprite(birth.Index);
			pending.Clear();
		}
		_queuedVegetation = false;
	}

	internal GroundSpriteAt GroundGrowth(CellChunk chunk, GroundSpriteAt at, SpriteDef resource = null)
	{
		int index = (at.Y & CellChunk.Mask) * CellChunk.Size + (at.X & CellChunk.Mask);
		if (at.Appearance.Animation != MaterialVegetation.Animation ||
			Rules?.Vegetation[chunk.ReadMaterial(index)] is not { GrowthFrames: > 0 } plant ||
			(resource ?? Rules.LoadVegetation(at.Appearance.File))?.Get(MaterialVegetation.Animation) is not { FrameCount: > 1 } animation)
			return at;
		int age = unchecked((int)((uint)Frame - chunk.Born[index]));
		var (frame, blend) = MaterialVegetation.Pose(animation.FrameCount, age, plant.GrowthFrames);
		return at with { GrowthFrame = frame, GrowthBlend = blend };
	}

	// The native pass writes the real cell even without a SpriteComponent. The native grid has already run for the frame.
	internal bool PlaceGroundSpriteCell(int x, int y, ushort material, CellGroundSprite sprite)
	{
		if (material == 0) return false;
		bool replaced = Get(x, y) != 0;
		if (!Set(x, y, material, overwriteSolids: false, marks: false, wake: false)) return false;
		var chunk = GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		int index = (y & CellChunk.Mask) << CellChunk.Bits | x & CellChunk.Mask;
		chunk.Stamp[index] = (ushort)((Frame + 1) % 65535 + 1);
		if (sprite != null) chunk.SetGroundSprite(index, sprite);
		(_groundSpriteBirths ??= new()).Add((x, y, replaced));
		return true;
	}

	private void WakeGroundSpriteBirths()
	{
		if (_groundSpriteBirths == null) return;
		foreach (var (x, y, replaced) in _groundSpriteBirths) {
			WakeAround(x, y);
			MarkForced(x - 1, y - (replaced ? 2 : 1), x + 1, y + 1);
		}
		_groundSpriteBirths.Clear();
	}

	// The native pass queues the sprite while the cell workers run and executes on the world thread.
	internal void RetireGroundSprite(CellChunk chunk, int index)
	{
		if (chunk.TakeGroundSprite(index) is { } sprite) RetireGroundSprite(GroundGrowth(chunk, chunk.GroundSpriteAt(index, sprite)));
	}

	private void RetireGroundSprite(GroundSpriteAt sprite)
	{
		if (GroundSpriteRetired == null) return;
		if (!_deferGroundSpriteRetirements) {
			GroundSpriteRetired(sprite);
			return;
		}
		var queue = Volatile.Read(ref _groundSpriteRetirements);
		if (queue == null) {
			var fresh = new ConcurrentQueue<GroundSpriteAt>();
			queue = Interlocked.CompareExchange(ref _groundSpriteRetirements, fresh, null) ?? fresh;
		}
		queue.Enqueue(sprite);
	}

	private void PublishGroundSpriteRetirements()
	{
		if (_groundSpriteRetirements == null) return;
		while (_groundSpriteRetirements.TryDequeue(out var sprite)) GroundSpriteRetired?.Invoke(sprite);
	}

	internal int ExpireProjectileGroundSprites(int maxAgeFrames)
	{
		if (maxAgeFrames <= 0)
			return 0;
		var expired = _expiredGroundSprites ??= new();
		expired.Clear();
		foreach (var chunk in _chunks.Values)
			if (chunk.HasProjectileGroundSprites)
				chunk.CollectExpiredProjectileGroundSprites(Frame, maxAgeFrames, expired);
		if (expired.Count == 0)
			return 0;
		int retired = 0;
		for (int i = 0; i < expired.Count; i++) {
			var (x, y) = expired[i];
			if (Set(x, y, 0, overwriteSolids: true))
				retired++;
		}
		expired.Clear();
		return retired;
	}
}
