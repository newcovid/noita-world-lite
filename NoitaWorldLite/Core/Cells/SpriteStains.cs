using System;
using System.Collections.Generic;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Cells;

/// <summary>What Noita's stains read of each material, by material id, and its statuses by status index.</summary>
public sealed class StainRules
{
	/// <summary>liquid_stains: pixels of a creature over a cell of a material with 1 or more take it.</summary>
	public readonly int[] Stains;
	/// <summary>liquid_sprite_stain_shaken_drop_chance / _ignited_drop_chance (percent), _stains_status_threshold.</summary>
	public readonly float[] Shaken, Ignited, Threshold;
	/// <summary>The statuses a material's stain gives, as indices into <see cref="Statuses"/>.</summary>
	public readonly int[][] StatusesOf;
	public readonly IReadOnlyList<StatusInfo> Statuses;
	private readonly Dictionary<string, int> _indexById;
	public readonly int RadioactiveIndex, InvisibilityIndex, OiledIndex;
	public readonly int[] FireProtectingIndices;

	public int IndexOf(string id) => id != null && _indexById.TryGetValue(id, out int i) ? i : -1;

	public StainRules(NoitaMaterials materials, StatusList statuses)
	{
		int n = materials.Defs.Count;
		Stains = new int[n];
		Shaken = new float[n];
		Ignited = new float[n];
		Threshold = new float[n];
		StatusesOf = new int[n][];
		var list = new List<StatusInfo>(statuses.All);
		Statuses = list;
		var index = new Dictionary<string, int>(list.Count, StringComparer.Ordinal);
		var fireProtecting = new List<int>(4);
		for (int i = 0; i < list.Count; i++) {
			index[list[i].Id] = i;
			if (list[i].ProtectsFromFire)
				fireProtecting.Add(i);
		}
		_indexById = index;
		RadioactiveIndex = index.GetValueOrDefault("RADIOACTIVE", -1);
		InvisibilityIndex = index.GetValueOrDefault("INVISIBILITY", -1);
		OiledIndex = index.GetValueOrDefault("OILED", -1);
		FireProtectingIndices = fireProtecting.ToArray();
		for (int m = 1; m < n; m++) {
			MaterialDef d = materials.Defs[m];
			// defaults as Noita's CellData constructor sets them
			Stains[m] = (int)d.F("liquid_stains", 0);
			Shaken[m] = d.F("liquid_sprite_stain_shaken_drop_chance", 1f);
			Ignited[m] = d.F("liquid_sprite_stain_ignited_drop_chance", 10f);
			Threshold[m] = d.F("liquid_sprite_stains_status_threshold", 0.01f);
			var of = new List<int>();
			foreach (string s in d.Stains)
				if (index.TryGetValue(s, out int k))
					of.Add(k);
			StatusesOf[m] = of.ToArray();
		}
	}
}

/// <summary>
/// A creature's stains as Noita keeps them (sprite stains pass): every pixel of its sprite carries the material
/// that stained it. An update shakes stains off a creature that moved (or that fire tried to ignite), stains each
/// pixel over a cell whose material stains, and gives each status the share of the pixels stained by materials that
/// cause it, past each material's threshold; a status is on from 0.15 (<see cref="On"/>).
/// </summary>
public sealed class SpriteStains
{
	/// <summary>A status's stain value from which it is on (status effect data pass).</summary>
	public const float On = 0.15f;

	public readonly int Width, Height;
	private readonly ushort[] _pixels;
	private PngImage _reference;
	private int _referenceX, _referenceY, _surface;
	internal ReadOnlySpan<ushort> Pixels => _pixels;
	internal uint Revision { get; private set; }

	public SpriteStains(int width, int height)
	{
		Width = Math.Max(1, width);
		Height = Math.Max(1, height);
		_pixels = new ushort[Width * Height];
		_surface = _pixels.Length;
	}

	/// <summary>The native pass counts only the nontransparent pixels of the first sprite reference pose.</summary>
	internal void SetReference(PngImage image, int x, int y)
	{
		ArgumentNullException.ThrowIfNull(image);
		if (x < 0 || y < 0 || x + Width > image.Width || y + Height > image.Height)
			throw new ArgumentOutOfRangeException(nameof(image));
		_reference = image;
		_referenceX = x;
		_referenceY = y;
		_surface = 0;
		for (int ly = 0; ly < Height; ly++)
			for (int lx = 0; lx < Width; lx++)
				if (OnSurface(lx, ly)) _surface++;
	}

	private bool OnSurface(int x, int y) => _reference == null || _reference.Alpha(_referenceX + x, _referenceY + y) != 0;

	public ushort this[int lx, int ly] => _pixels[ly * Width + lx];

	internal static SpriteStains FromPixels(int width, int height, ReadOnlySpan<ushort> pixels)
	{
		var stains = new SpriteStains(width, height);
		pixels.CopyTo(stains._pixels);
		return stains;
	}

	/// <summary>Maps a stable sprite pixel onto a resized hitbox without changing its stained share.</summary>
	public (int x, int y) MapTo(int x, int y, int width, int height) =>
		((int)((x + 0.5) * Math.Max(1, width) / Width), (int)((y + 0.5) * Math.Max(1, height) / Height));

	/// <summary>Names keep a saved sprite independent of the runtime material table.</summary>
	public string[] Save(Func<ushort, string> name)
	{
		var saved = new string[_pixels.Length];
		for (int i = 0; i < saved.Length; i++)
			saved[i] = _pixels[i] == 0 ? "" : name(_pixels[i]);
		return saved;
	}

	public static SpriteStains Load(int width, int height, IList<string> saved, Func<string, ushort> id)
	{
		if (width < 1 || height < 1 || (long)width * height > 65536 || (long)width * height != saved.Count)
			throw new ArgumentException("Invalid stain grid");
		var result = new SpriteStains(width, height);
		for (int i = 0; i < saved.Count; i++)
			result._pixels[i] = string.IsNullOrEmpty(saved[i]) ? (ushort)0 : id(saved[i]);
		return result;
	}

	public int Stained
	{
		get {
			int n = 0;
			foreach (ushort p in _pixels)
				if (p != 0)
					n++;
			return n;
		}
	}

	/// <summary>The native pass adds every third frame for the player to the shared entity phase.</summary>
	public static bool Due(bool player, uint frame, int id) => player && frame % 3 == 0 || ((frame ^ (uint)id) & 15) == 0;

	/// <summary>
	/// One update. <paramref name="cellAt"/> gives the material under pixel (lx, ly); <paramref name="moved"/>: 1 to 99
	/// Noita px since the last frame; <paramref name="ignited"/>: fire tried to ignite it. Dropped stains go to
	/// <paramref name="dropped"/> (pixel, material and launch angle).
	/// </summary>
	public void Update(StainRules rules, Func<int, int, ushort> cellAt, bool player, bool moved, bool ignited, ref uint rng,
		List<(int lx, int ly, ushort material, float angle)> dropped = null, float movementShake = 1f)
	{
		bool shake = moved || ignited;
		int chance = player ? 50 : 100;
		bool changed = false;
		for (int ly = 0; ly < Height; ly++)
			for (int lx = 0; lx < Width; lx++) {
				int i = ly * Width + lx;
				ushort m = _pixels[i];
				bool mayShake = shake && Next(ref rng) % 100 + 1 <= chance;
				if (!OnSurface(lx, ly)) continue;
				if (mayShake && m != 0 &&
					(Unit(ref rng) < rules.Shaken[m] / 100f * (moved ? movementShake : 1f) || ignited && Unit(ref rng) < rules.Ignited[m] / 100f)) {
					// The native pass draws the launch angle before processing the next stain pixel.
					float angle = Next(ref rng) / NoitaRandom.LcgScale * .1f - .05f;
					_pixels[i] = 0;
					dropped?.Add((lx, ly, m, angle));
				}
				ushort under = cellAt(lx, ly);
				if (under != 0 && under < rules.Stains.Length && rules.Stains[under] >= 1) {
					_pixels[i] = under;
					if (_reference != null) {
						int mode = rules.Stains[under];
						if ((mode & 2) != 0) {
							Next(ref rng); Next(ref rng); Next(ref rng); Next(ref rng);
						}
						if ((mode & 5) != 0) { Next(ref rng); Next(ref rng); }
					}
				}
				changed |= _pixels[i] != m;
			}
		if (changed) Revision++;
	}

	/// <summary>Each status's stain value: the share of the pixels a material stains, past its threshold, for its statuses.</summary>
	public void Effects(StainRules rules, float[] effects)
	{
		Array.Clear(effects);
		if (_surface == 0) return;
		var byMaterial = new Dictionary<ushort, int>();
		for (int i = 0; i < _pixels.Length; i++) {
			ushort p = _pixels[i];
			if (p != 0 && (_reference == null || OnSurface(i % Width, i / Width)))
				byMaterial[p] = byMaterial.GetValueOrDefault(p) + 1;
		}
		foreach (var (m, n) in byMaterial) {
			float share = (float)n / _surface;
			if (share <= rules.Threshold[m])
				continue;
			foreach (int s in rules.StatusesOf[m])
				if (s < effects.Length)
					effects[s] += share;
		}
	}

	/// <summary>The native pass gives each requested stain ten attempts. The two shading draws for modes 1 and 4 precede the next position.</summary>
	public void Add(ushort material, int n, ref uint rng, int stainMode = 0)
	{
		bool changed = false;
		for (int k = 0; k < n; k++)
			for (int tries = 0; tries < 10; tries++) {
				int lx = (int)(Next(ref rng) % (uint)Width), ly = (int)(Next(ref rng) % (uint)Height);
				if (!OnSurface(lx, ly) || _pixels[ly * Width + lx] == material)
					continue;
				if (stainMode is 1 or 4) {
					Next(ref rng);
					Next(ref rng);
				}
				_pixels[ly * Width + lx] = material;
				changed = true;
				break;
			}
		if (changed) Revision++;
	}

	/// <summary>Cleans every pixel stained by a material that causes status <paramref name="status"/> (a polymorph starting).</summary>
	public void Wipe(StainRules rules, int status)
	{
		bool changed = false;
		for (int i = 0; i < _pixels.Length; i++)
			if (_pixels[i] != 0 && Array.IndexOf(rules.StatusesOf[_pixels[i]], status) >= 0) {
				_pixels[i] = 0;
				changed = true;
			}
		if (changed) Revision++;
	}

	public void Clear()
	{
		Array.Clear(_pixels);
		Revision++;
	}

	private static uint Next(ref uint rng) => (uint)NoitaRandom.EngineRoll15(ref rng);

	private static float Unit(ref uint rng) => Next(ref rng) / NoitaRandom.LcgScale * 0.9999999f;
}
