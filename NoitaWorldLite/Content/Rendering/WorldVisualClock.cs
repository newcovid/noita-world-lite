using System.IO;
using NoitaWorld.Core.Physics;
using Terraria;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Rendering;

/// <summary>World-owned display time; menus and paused draws do not advance it.</summary>
public sealed class WorldVisualClock : ModSystem
{
	internal static NormalImageClock Clock { get; } = new();
	internal static float Seconds => Clock.Seconds;

	public override void ClearWorld() => Clock.TryRestore(0);

	public override void PreUpdateEntities()
	{
		// FIRE motion and the later normal-image sweep read the same world instant.
		if (!Main.gameMenu && !Main.gamePaused) Clock.Tick();
	}

	public override void SaveWorldData(TagCompound tag)
	{
		if (Runtime.NativeGoldSaving.CopySnapshot<WorldVisualClock>(tag)) return;
		Runtime.NativeGoldSaving.Capture(() => tag["seconds"] = Seconds);
	}

	public override void LoadWorldData(TagCompound tag)
	{
		if (!Clock.TryRestore(tag.GetFloat("seconds"))) {
			Clock.TryRestore(0);
			Mod.Logger.Warn("The saved Noita display clock was invalid; starting it at zero.");
		}
	}

	public override void NetSend(BinaryWriter writer) => writer.Write(Seconds);

	public override void NetReceive(BinaryReader reader)
	{
		if (!Clock.TryRestore(reader.ReadSingle())) throw new InvalidDataException("Invalid Noita display clock.");
	}
}
