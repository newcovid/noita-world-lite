using System.IO;
using System.IO.Compression;

namespace NoitaWorld.Core.WorldGen;

/// <summary>Lossless deferred scene overlay. Terrain is composited immediately; only stamped non-None pixels
/// must survive until every biome's terrain is present. Air pixels are retained because scenes can erase ground.</summary>
internal sealed class RegionSceneLayer(int x, int y, int width, GenerationBuffer pixels)
{
	internal long StoredBytes => pixels.Length;
	internal static RegionSceneLayer Capture(NoitaRegion region)
	{
		if (region.Stamped == null) return null;
		var bytes = new GenerationBuffer();
		using (var zip = new DeflateStream(bytes, CompressionLevel.Fastest, leaveOpen: true))
		using (var writer = new BinaryWriter(zip)) {
			int previousEnd = 0;
			for (int i = 0; i < region.Kind.Length;) {
				if (!region.Stamped[i] || region.Kind[i] == GenCell.None) { i++; continue; }
				GenCell kind = region.Kind[i]; ushort material = region.Mat[i]; uint visual = region.Visual[i];
				int end = i + 1;
				while (end < region.Kind.Length && region.Stamped[end] && region.Kind[end] == kind && region.Mat[end] == material && region.Visual[end] == visual) end++;
				writer.Write7BitEncodedInt(i - previousEnd); writer.Write7BitEncodedInt(end - i);
				writer.Write((byte)kind); writer.Write(material); writer.Write(visual);
				previousEnd = end; i = end;
			}
			writer.Write7BitEncodedInt(0); writer.Write7BitEncodedInt(0);
		}
		return new(region.X0, region.Y0, region.Width, bytes);
	}

	internal void Apply(NoitaRegion target)
	{
		using var bytes = pixels.OpenRead();
		using var zip = new DeflateStream(bytes, CompressionMode.Decompress);
		using var reader = new BinaryReader(zip);
		int previousEnd = 0;
		while (true) {
			int gap = reader.Read7BitEncodedInt(), count = reader.Read7BitEncodedInt();
			if (count == 0) break;
			int start = previousEnd + gap;
			GenCell kind = (GenCell)reader.ReadByte(); ushort material = reader.ReadUInt16(); uint visual = reader.ReadUInt32();
			for (int i = start; i < start + count; i++) {
				int at = (y + i / width - target.Y0) * target.Width + x + i % width - target.X0;
				target.Kind[at] = kind; target.Mat[at] = material; target.Visual[at] = visual;
			}
			previousEnd = start + count;
		}
	}
}
