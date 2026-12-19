using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Entities;
using ReLogic.Content;
using Terraria;
using Terraria.GameContent.UI.BigProgressBar;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Creatures;

/// <summary>Terraria's bar and native body icon; health remains the host's bounded fraction.</summary>
[Autoload(false)]
public sealed class KolmiBossBar : ModBossBar
{
	public override Asset<Texture2D> GetIconTexture(ref Rectangle? iconFrame)
	{
		SpriteDef sprite = SpriteDef.Load(NoitaRuntime.Vfs, "data/entities/animals/boss_centipede/body.xml");
		var anim = sprite?.Get("stand");
		if (anim != null) {
			var (x, y, w, h) = anim.Frame(0);
			iconFrame = new Rectangle(x, y, w, h);
		}
		return sprite == null ? null : NoitaRuntime.Texture1x(sprite.ImageFile);
	}

	public override bool? ModifyInfo(ref BigProgressBarInfo info, ref float life, ref float lifeMax, ref float shield, ref float shieldMax)
	{
		if (info.npcIndexToAimAt < 0 || info.npcIndexToAimAt >= Main.maxNPCs ||
			Main.npc[info.npcIndexToAimAt] is not { active: true, ModNPC: PhysicsCreature { IsKolmi: true } host } ||
			!host.NPC.boss || host.Health == null) return false;
		life = host.Health.BarLife;
		lifeMax = host.Health.BarMax;
		shield = shieldMax = 0;
		return true;
	}
}
