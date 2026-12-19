using System;
using System.IO;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>Unmirrored reference-pose mapping from a stock sprite's UV atlas into its owner's stain grid.</summary>
internal readonly record struct SpriteStainLayout(int X, int Y, int Width, int Height, float AnchorX, float AnchorY, float HitboxX, float HitboxY, bool Fade)
{
	internal const int MaxSide = 128;

	internal bool IsSendable => X is >= 0 and <= short.MaxValue && Y is >= 0 and <= short.MaxValue &&
		Width is >= 1 and <= MaxSide && Height is >= 1 and <= MaxSide &&
		Math.Abs(AnchorX) <= 1024f && Math.Abs(AnchorY) <= 1024f && HitboxX is > 0f and <= 1024f && HitboxY is > 0f and <= 1024f;

	internal void Write(BinaryWriter writer)
	{
		writer.Write((short)X); writer.Write((short)Y); writer.Write((byte)Width); writer.Write((byte)Height);
		writer.Write(AnchorX); writer.Write(AnchorY); writer.Write(HitboxX); writer.Write(HitboxY); writer.Write(Fade);
	}

	internal static SpriteStainLayout Read(BinaryReader reader)
	{
		var layout = new SpriteStainLayout(reader.ReadInt16(), reader.ReadInt16(), reader.ReadByte(), reader.ReadByte(),
			reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadByte() switch {
				0 => false, 1 => true, _ => throw new InvalidDataException("stain fade")
			});
		if (!layout.IsSendable)
			throw new InvalidDataException("stain layout");
		return layout;
	}
}

internal enum WormStainFamily : byte { None, SmallWorm, MeatMaggot, OrdinaryWorm, BigWorm }

/// <summary>A full, presentation-only sample for one marked entity part. Entity frames own the part and its visibility.</summary>
internal readonly record struct EntitySpriteStain(int Entity, uint Binding, ushort Image, uint Tick, SpriteStainLayout Layout, SpriteStains Pixels)
{
	internal const int MaxCells = 2048;
	internal const int MaxBindings = 9;
	internal static readonly SpriteStainLayout WormLayout = new(0, 0, 10, 9, 0, 0, 10, 9, false);

	internal static WormStainFamily WormEntity(string file) => file switch {
		"data/entities/animals/worm_tiny.xml" => WormStainFamily.SmallWorm,
		"data/entities/animals/meatmaggot.xml" => WormStainFamily.MeatMaggot,
		"data/entities/animals/worm.xml" => WormStainFamily.OrdinaryWorm,
		"data/entities/animals/worm_big.xml" or "data/entities/misc/worm_big_worm_rain.xml" => WormStainFamily.BigWorm,
		_ => WormStainFamily.None,
	};

	internal static (WormStainFamily Family, int Segment) WormSprite(string image) => image switch {
		"data/enemies_gfx/worm_tiny_head.png" => (WormStainFamily.SmallWorm, 0),
		"data/enemies_gfx/worm_tiny_body.png" => (WormStainFamily.SmallWorm, 1),
		"data/enemies_gfx/worm_tiny_tail.png" => (WormStainFamily.SmallWorm, 2),
		"data/enemies_gfx/meatmaggot_head.png" => (WormStainFamily.MeatMaggot, 0),
		"data/enemies_gfx/meatmaggot_body.png" => (WormStainFamily.MeatMaggot, 1),
		"data/enemies_gfx/meatmaggot_tail.png" => (WormStainFamily.MeatMaggot, 2),
		"data/enemies_gfx/worm_head.png" => (WormStainFamily.OrdinaryWorm, 0),
		"data/enemies_gfx/worm_body.png" => (WormStainFamily.OrdinaryWorm, 1),
		"data/enemies_gfx/worm_tail.png" => (WormStainFamily.OrdinaryWorm, 2),
		"data/enemies_gfx/worm_big_head.png" => (WormStainFamily.BigWorm, 0),
		"data/enemies_gfx/worm_big_body.png" => (WormStainFamily.BigWorm, 1),
		"data/enemies_gfx/worm_big_tail.png" => (WormStainFamily.BigWorm, 2),
		_ => (WormStainFamily.None, -1),
	};

	internal static int WormBodySlots(WormStainFamily family) => family switch {
		WormStainFamily.SmallWorm or WormStainFamily.BigWorm => 5,
		WormStainFamily.MeatMaggot => 7,
		WormStainFamily.OrdinaryWorm => 4,
		_ => 0,
	};

	internal static SpriteStainLayout WormLayoutFor(WormStainFamily family, int segment) => family switch {
		WormStainFamily.OrdinaryWorm when segment == 0 => new(0, 1, 16, 12, 0, 0, 16, 12, false),
		WormStainFamily.OrdinaryWorm => new(0, 0, 14, 12, 0, 0, 14, 12, false),
		WormStainFamily.BigWorm => new(0, segment == 2 ? 0 : 1, 28, 25, 0, 0, 28, 25, false),
		_ => WormLayout,
	};

	// Stand and eat share these stock crops. The big tail uses its full frame without the one-pixel separator.
	internal static (int Count, int Stride) WormFrames(WormStainFamily family, int segment) => family switch {
		WormStainFamily.OrdinaryWorm when segment == 0 => (7, 17),
		WormStainFamily.BigWorm when segment == 2 => (4, 28),
		WormStainFamily.BigWorm => (4, 29),
		_ => (1, 1),
	};

	internal static bool WormCrop(in DrawPart part)
	{
		var (family, segment) = WormSprite(part.Image);
		if (family == WormStainFamily.None)
			return false;
		SpriteStainLayout layout = WormLayoutFor(family, segment);
		var (count, stride) = WormFrames(family, segment);
		return part.SourceY == layout.Y && part.Width == layout.Width && part.Height == layout.Height &&
			part.SourceX >= 0 && part.SourceX % stride == 0 && part.SourceX / stride < count;
	}

	internal bool MatchesWormLayout(WormStainFamily family, int segment) => Layout == WormLayoutFor(family, segment) &&
		Pixels.Width == Layout.Width && Pixels.Height == Layout.Height;
	internal const int MetadataBytes = 14 + 23;
	internal const int GridHeaderBytes = 3;
	internal const int MaxEncodedGrid = GridHeaderBytes + MaxCells * sizeof(ushort);

	internal static bool Supports(SpriteStains stains) => stains.Width <= SpriteStainLayout.MaxSide &&
		stains.Height <= SpriteStainLayout.MaxSide && stains.Width * stains.Height <= MaxCells;

	internal static byte[] EncodeGrid(SpriteStains stains)
	{
		if (!Supports(stains))
			throw new InvalidDataException("stain grid size");
		ReadOnlySpan<ushort> pixels = stains.Pixels;
		int runs = 1;
		for (int i = 1; i < pixels.Length; i++)
			if (pixels[i] != pixels[i - 1])
				runs++;
		bool useRuns = runs * 2 < pixels.Length;
		using var memory = new MemoryStream(GridHeaderBytes + Math.Min(runs * 4, pixels.Length * 2));
		using var writer = new BinaryWriter(memory);
		writer.Write((byte)stains.Width); writer.Write((byte)stains.Height); writer.Write(useRuns);
		if (useRuns) {
			int start = 0;
			for (int i = 1; i <= pixels.Length; i++)
				if (i == pixels.Length || pixels[i] != pixels[start]) {
					writer.Write((ushort)(i - start));
					writer.Write(pixels[start]);
					start = i;
				}
		}
		else
			foreach (ushort material in pixels)
				writer.Write(material);
		return memory.ToArray();
	}

	internal void Write(BinaryWriter writer, byte[] encoded)
	{
		writer.Write(Entity); writer.Write(Binding); writer.Write(Image); writer.Write(Tick);
		Layout.Write(writer);
		writer.Write(encoded);
	}

	internal static EntitySpriteStain Read(BinaryReader reader, int materialCount)
	{
		if (reader.BaseStream.Length - reader.BaseStream.Position > MetadataBytes + MaxEncodedGrid)
			throw new InvalidDataException("stain packet size");
		int entity = reader.ReadInt32();
		uint binding = reader.ReadUInt32();
		ushort image = reader.ReadUInt16();
		uint tick = reader.ReadUInt32();
		if (entity <= 0 || binding == 0 || image == 0)
			throw new InvalidDataException("stain binding");
		SpriteStainLayout layout = SpriteStainLayout.Read(reader);
		return new(entity, binding, image, tick, layout, ReadGrid(reader, materialCount));
	}

	internal static SpriteStains ReadGrid(BinaryReader reader, int materialCount)
	{
		int width = reader.ReadByte(), height = reader.ReadByte(), mode = reader.ReadByte();
		int cells = width * height;
		if (width is < 1 or > SpriteStainLayout.MaxSide || height is < 1 or > SpriteStainLayout.MaxSide || cells > MaxCells || mode > 1)
			throw new InvalidDataException("stain grid size");
		var pixels = new ushort[cells];
		bool stained = false;
		for (int i = 0; i < pixels.Length;) {
			int count = mode == 0 ? 1 : reader.ReadUInt16();
			ushort material = reader.ReadUInt16();
			if (count < 1 || count > pixels.Length - i || material >= materialCount)
				throw new InvalidDataException("stain grid pixels");
			pixels.AsSpan(i, count).Fill(material);
			stained |= material != 0;
			i += count;
		}
		if (!stained)
			throw new InvalidDataException("empty stain grid");
		return SpriteStains.FromPixels(width, height, pixels);
	}
}
