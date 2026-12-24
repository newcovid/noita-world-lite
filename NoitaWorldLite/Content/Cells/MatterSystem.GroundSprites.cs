using System;
using System.IO;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Cells;

public sealed partial class MatterSystem
{
	private static byte[] EncodeSavedGroundSprite(CellGroundSprite sprite)
	{
		using var buffer = new MemoryStream();
		using (var writer = new BinaryWriter(buffer, Protocol.Utf8, leaveOpen: true)) GroundSpriteCodec.Write(writer, sprite);
		return buffer.ToArray();
	}

	private static CellGroundSprite ReadSavedGroundSprite(TagCompound item, ref int discarded)
	{
		if (!item.ContainsKey("groundSprite")) return null;
		byte[] bytes = item.GetByteArray("groundSprite");
		if (bytes == null || bytes.Length == 0) {
			discarded++;
			return null;
		}
		try {
			using var input = Protocol.Reader(bytes);
			var sprite = GroundSpriteCodec.Read(input);
			Protocol.End(input);
			return sprite;
		}
		catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or IOException or ArgumentException) {
			discarded++;
			return null;
		}
	}

	private static void RestoreGroundSprites(CellWorld world, int cx, int cy, byte[] encoded, ref int discarded)
	{
		if (encoded == null || encoded.Length == 0) {
			discarded++;
			return;
		}
		if (world.GetChunk(cx, cy) is not { } chunk) {
			discarded++;
			return;
		}
		try {
			using var source = Protocol.Reader(encoded);
			var sprites = GroundSpriteCodec.ReadSavedSlots(source, chunk.ReadMaterials(), world.IsGroundSpriteMaterial, out int skipped);
			discarded += skipped;
			if (sprites is { Length: > 0 })
				chunk.ApplyGroundSprites(sprites);
		}
		catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or IOException or ArgumentException) {
			discarded++;
		}
	}
}
