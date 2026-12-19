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

	private static CellGroundSprite ReadSavedGroundSprite(TagCompound item)
	{
		if (!item.ContainsKey("groundSprite")) return null;
		using var input = Protocol.Reader(item.GetByteArray("groundSprite"));
		var sprite = GroundSpriteCodec.Read(input);
		Protocol.End(input);
		return sprite;
	}

	private static void RestoreGroundSprites(CellWorld world, int cx, int cy, byte[] encoded)
	{
		var chunk = world.GetChunk(cx, cy) ?? throw new InvalidDataException("saved ground sprites have no matter chunk");
		using var source = Protocol.Reader(encoded);
		var sprites = GroundSpriteCodec.ReadSlots(source, chunk.ReadMaterials()) ?? throw new InvalidDataException("saved ground sprites are empty");
		Protocol.End(source);
		foreach (var sprite in sprites)
			if (!world.IsGroundSpriteMaterial(chunk.ReadMaterial(sprite.Index))) throw new InvalidDataException("saved sprite has no plant cell");
		chunk.ApplyGroundSprites(sprites);
	}
}
