using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.UI;
using ReLogic.Content;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.GameContent;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

/// <summary>A runtime status icon loaded from the user's Noita installation.</summary>
public abstract class NoitaGift : ModBuff
{
	private Asset<Texture2D> _icon;

	/// <summary>A vanilla icon until Noita's is read from the player's install (the repo holds no Noita images).</summary>
	public override string Texture => "Terraria/Images/Buff_" + BuffID.Tipsy;

	protected abstract string NoitaIcon { get; }

	public override void SetStaticDefaults()
	{
		Main.buffNoTimeDisplay[Type] = true;
		Main.buffNoSave[Type] = true;
		BuffID.Sets.NurseCannotRemoveDebuff[Type] = true;
		if (!Main.dedServ && NoitaRuntime.Texture2x(NoitaIcon) is { } tex) {
			_icon = tex;
			TextureAssets.Buff[Type] = tex;
		}
	}

	protected virtual (Texture2D Texture, float Amount)? HudFill(Player player, Texture2D icon) => null;
	protected virtual int HudTexelScale => 1;

	internal static int HudDimRows(Rectangle source, int textureHeight, float amount, int texelScale = 1)
	{
		// imgui_status_icon.frag places the brightness cut between UV .2 and .8. Apply it at texel centers.
		float cutoff = 0.8f - 0.6f * Math.Max(0.1f, amount);
		int dim = (int)MathF.Ceiling(cutoff * (textureHeight / texelScale) - 0.5f) * texelScale;
		return Math.Clamp(dim - source.Y, 0, source.Height);
	}

	public override bool PreDraw(SpriteBatch spriteBatch, int buffIndex, ref BuffDrawParams drawParams)
	{
		if (_icon is not { IsLoaded: true } || drawParams.Texture != _icon.Value ||
			HudFill(Main.LocalPlayer, drawParams.Texture) is not { } fill || fill.Texture.Bounds != drawParams.Texture.Bounds)
			return true;

		DrawHudFill(spriteBatch, fill.Texture, drawParams.SourceRectangle, drawParams.Position, drawParams.DrawColor, fill.Amount, HudTexelScale);
		return false;
	}

	internal static void DrawHudFill(SpriteBatch spriteBatch, Texture2D texture, Rectangle source, Vector2 position, Color color, float amount, int texelScale)
	{
		int rows = HudDimRows(source, texture.Height, amount, texelScale);
		if (rows > 0) {
			var dim = new Color((int)MathF.Round(color.R * 0.55f), (int)MathF.Round(color.G * 0.55f), (int)MathF.Round(color.B * 0.55f), color.A);
			spriteBatch.Draw(texture, position, new Rectangle(source.X, source.Y, source.Width, rows), dim);
		}
		if (rows < source.Height) {
			var lit = new Rectangle(source.X, source.Y + rows, source.Width, source.Height - rows);
			spriteBatch.Draw(texture, position + new Vector2(0, rows), lit, color);
		}
	}
}

public sealed class NativeStainBuffDraw : GlobalBuff
{
	public override bool PreDraw(SpriteBatch spriteBatch, int type, int buffIndex, ref BuffDrawParams drawParams)
	{
		Player player = Main.LocalPlayer;
		if (type == BuffID.Wet && StainIndicatorLayer.ReplacesContactWet(player)) {
			drawParams.MouseRectangle = Rectangle.Empty;
			return false;
		}
		string status = type switch {
			BuffID.Wet => "WET", BuffID.Oiled => "OILED", BuffID.Slimed => "SLIMY", BuffID.Confused => StainToolbar.ConfusedStatus(player),
			BuffID.Invisibility => "INVISIBILITY", BuffID.ManaRegeneration => "MANA_REGENERATION", _ => null,
		};
		if (status == null || NativeStatusSidebar.Shows(player, status) || Stains.DelayedHudFill(player, status) is not { } amount ||
			NoitaRuntime.Statuses?[status]?.UiIcon is not { Length: > 0 } path ||
			NoitaRuntime.Texture2x(path) is not { IsLoaded: true, Value: { IsDisposed: false } texture })
			return true;
		Vector2 offset = new((drawParams.SourceRectangle.Width - texture.Width) / 2,
			(drawParams.SourceRectangle.Height - texture.Height) / 2);
		NoitaGift.DrawHudFill(spriteBatch, texture, texture.Bounds, drawParams.Position + offset, drawParams.DrawColor, amount, 2);
		return false;
	}
}

public abstract class NativeStainStatusBuff : NativeStatusIcon
{
	protected override string NoitaIcon => NoitaRuntime.Statuses?[Status]?.UiIcon ?? base.NoitaIcon;
	protected override int HudTexelScale => 2;
	internal override float? Amount(Player player) => Stains.DelayedHudFill(player, Status);

	public override void SetStaticDefaults()
	{
		base.SetStaticDefaults();
		Main.debuff[Type] = NoitaRuntime.Statuses?[Status]?.Harmful == true;
	}

	internal static void Refresh<T>(Player player, bool shownInHostSlot = false) where T : NativeStainStatusBuff
	{
		T buff = ModContent.GetInstance<T>();
		int slot = player.FindBuffIndex(buff.Type);
		if (!shownInHostSlot && !NativeStatusSidebar.Shows(player, buff.Status) && buff.Amount(player).HasValue) {
			if (slot >= 0 || Array.IndexOf(player.buffType, 0) >= 0)
				player.AddBuff(buff.Type, 2, quiet: true);
		}
		else if (slot >= 0)
			player.DelBuff(slot);
	}
}

public sealed class NativeBloodyStatusBuff : NativeStainStatusBuff
{
	protected override string Status => "BLOODY";
}

public sealed class NativeJarateStatusBuff : NativeStainStatusBuff
{
	protected override string Status => "JARATE";
}

public sealed class NativeAlcoholicStatusBuff : NativeStainStatusBuff
{
	protected override string Status => "ALCOHOLIC";
}

public sealed class NativeMovementStatusBuff : NativeStainStatusBuff
{
	protected override string Status => "MOVEMENT_FASTER_2X";
	protected override string NativeName => "movement_faster";
}

public sealed class NativeLevitationStatusBuff : NativeStainStatusBuff
{
	protected override string Status => "FASTER_LEVITATION";
}
