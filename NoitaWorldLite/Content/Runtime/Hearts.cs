using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// Noita's hearts take effect on touch, as in Noita: a heart adds 25 to the character's max life, a better or an
/// evil one 50, without healing; the mountain's heart adds 10 and heals in full, the full-health heart only heals.
/// What they add is the character's own, on top of Terraria's life crystals and fruit, and has no cap, as Noita's
/// max hp has none. No item is made.
/// </summary>
public static class NoitaHearts
{
	internal const string GainParticles = "data/entities/particles/image_emitters/heart_effect.xml";
	internal const string GainHeart = "data/entities/particles/heart_out.xml";
	/// <summary>The max life a heart file adds and whether it heals in full; (-1, false): not a heart.</summary>
	public static (int life, bool heal) Of(string file) => Core.Data.WakArchive.Normalize(file ?? "") switch {
		"data/entities/items/pickup/heart.xml" => (25, false),
		"data/entities/items/pickup/heart_better.xml" or "data/entities/items/pickup/heart_evil.xml" => (50, false),
		"data/entities/items/pickup/heart_fullhp.xml" => (0, true),
		"data/entities/items/pickup/heart_fullhp_temple.xml" => (10, true),
		_ => (-1, false),
	};

	public static bool IsHeart(string file) => Of(file).life >= 0;

	public static void HealFull(Player p)
	{
		int heal = p.statLifeMax2 - p.statLife;
		if (heal <= 0)
			return;
		p.statLife = p.statLifeMax2;
		p.HealEffect(heal);
	}

	/// <summary>
	/// A heart picked up: its effect, Noita's sparkle where it was, a line saying what it did; the heart is gone. On a
	/// server the effect goes to the player's client, whose character it is (<see cref="Multiplayer.NetworkStory"/>), and
	/// the server's copy of the character takes the max life at once, for the blows it deals (the heal is the client's).
	/// </summary>
	public static void PickUp(TWorld world, NoitaEntity heart, Player p)
	{
		var (life, heal) = Of(heart.FilePath);
		if (Multiplayer.NetworkStory.Receipt(p) is { } receipt) {
			receipt.HeartLife = (ushort)System.Math.Min(receipt.HeartLife + life, ushort.MaxValue);
			receipt.HealFull |= heal;
			Add(p, life, false);
		}
		else
			Apply(p, life, heal);
		Taken++;
		world.Spawn(GainParticles, heart.X, heart.Y - 12);
		world.Kill(heart);
	}

	/// <summary><paramref name="life"/> more max life (and a full heal) for the character, with the line saying what they did.</summary>
	public static void Apply(Player p, int life, bool heal)
	{
		Add(p, life, heal);
		if (!Main.dedServ && p.whoAmI == Main.myPlayer)
			Main.NewText(life > 0 ? Language.GetTextValue("Mods.NoitaWorldLite.Hearts.Gain", life, p.statLifeMax2) : Language.GetTextValue("Mods.NoitaWorldLite.Hearts.Full"),
				Microsoft.Xna.Framework.Color.Gold);
	}

	private static void Add(Player p, int life, bool heal)
	{
		if (heal)
			HealFull(p);
	}

	/// <summary>Hearts picked up (tests).</summary>
	public static int Taken;
}

/// <summary>The max life Noita's hearts gave the character (<see cref="NoitaHearts"/>), saved with it.</summary>
public sealed class NoitaHeartsPlayer : ModPlayer
{
 public int Life { get => 0; set { } }
 public static int Sendable(int maxLife) => Main.netMode == NetmodeID.SinglePlayer ? maxLife : System.Math.Min(maxLife, short.MaxValue);
}
