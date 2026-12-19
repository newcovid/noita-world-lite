using System.Collections.Generic;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>The actual foreground queries a branch made in one Terraria tile before its flight was sealed.</summary>
internal struct CastGroundReads
{
	// A tile can have many readers while its foreground stays the same. Each sample
	// carries the actual snapshot it saw, even after another local or remote edit.
	internal sealed record TileState(PredictedTerrainTile Raw, PredictedTerrainTile Expected);

	internal readonly record struct Sample(int Age, TileState Tile, ushort Rays, bool Whole, bool Presence = false, long Order = 0)
	{
		internal PredictedTerrainTile Raw => Tile.Raw;
		internal PredictedTerrainTile Expected => Tile.Expected;

		internal bool Changed(PredictedTerrainTile actual, bool external, ushort cut, PredictedTerrainTile? overlayBeforeReceipt)
		{
			if (overlayBeforeReceipt is { } before) {
				if (Whole && Expected.SameForeground(before) && !Expected.SameForeground(actual)) return true;
				if (Presence && Expected.BlocksRay == before.BlocksRay && Expected.BlocksRay != actual.BlocksRay) return true;
				return ((before.RayPixels ^ actual.RayPixels) & (Expected.RayPixels ^ actual.RayPixels) & Rays) != 0;
			}
			if (cut != 0) {
				if (Whole && ((Expected.Pixels ^ actual.Pixels) & cut) != 0) return true;
				return ((Expected.RayPixels ^ actual.RayPixels) & Rays & cut) != 0;
			}
			if (Whole && !Expected.SameForeground(actual) && (external || !Raw.SameForeground(actual))) return true;
			if (Presence && Expected.BlocksRay != actual.BlocksRay && (external || Raw.BlocksRay != actual.BlocksRay)) return true;
			int difference = (Expected.RayPixels ^ actual.RayPixels) & Rays;
			return (external ? difference : difference & (Raw.RayPixels ^ actual.RayPixels)) != 0;
		}
	}

	private Sample _last;
	private List<Sample> _earlier;

	internal void Observe(Sample sample, int sealedThrough)
	{
		if (_last.Whole || _last.Rays != 0 || _last.Presence) {
			if (_last.Tile == sample.Tile) {
				if (_last.Age == sample.Age && _last.Order == sample.Order) {
					_last = sample with { Rays = (ushort)(_last.Rays | sample.Rays), Whole = _last.Whole || sample.Whole,
						Presence = _last.Presence || sample.Presence };
					return;
				}
				if (sample.Order != 0 && _last.Age == sample.Age) {
					// A persistent non-projectile may touch different pixels of one tile on later steps.
					// Remember when each newly consulted part first became a dependency.
					sample = Remaining(sample, _last);
					if (_earlier != null) foreach (var prior in _earlier)
						if (prior.Age == sample.Age && prior.Tile == sample.Tile)
							sample = Remaining(sample, prior);
					if (sample.Rays == 0 && !sample.Presence && !sample.Whole) return;
				}
				else if (_last.Whole == sample.Whole && _last.Rays == sample.Rays && _last.Presence == sample.Presence) { _last = sample; return; }
			}
			if (_last.Age > sealedThrough) {
				_earlier ??= new();
				if (_earlier.Count > 0 && _earlier[0].Age <= sealedThrough) {
					int n = 0;
					while (n < _earlier.Count && _earlier[n].Age <= sealedThrough) n++;
					_earlier.RemoveRange(0, n);
				}
				_earlier.Add(_last);
			}
		}
		_last = sample;
	}

	private static Sample Remaining(Sample now, Sample previous) => now with {
		Rays = (ushort)(now.Rays & ~previous.Rays), Presence = now.Presence && !previous.Presence, Whole = now.Whole && !previous.Whole };

	internal bool Changed(PredictedTerrainTile actual, bool external, int sealedThrough, out Sample result,
		ushort cut = 0, PredictedTerrainTile? overlayBeforeReceipt = null)
	{
		if (_earlier != null)
			foreach (var read in _earlier)
				if (read.Age > sealedThrough && read.Changed(actual, external, cut, overlayBeforeReceipt)) { result = read; return true; }
		result = _last;
		return _last.Tile != null && _last.Age > sealedThrough && _last.Changed(actual, external, cut, overlayBeforeReceipt);
	}
}
