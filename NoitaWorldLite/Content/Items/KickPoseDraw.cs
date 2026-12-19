using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.Graphics;
using Terraria.Graphics.Renderers;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Items;

/// <summary>The native kick frames for Mina and an articulated pose for the host's leg equipment.</summary>
public sealed class KickPoseDraw : ModSystem
{
	private const float NativeFrameWait = .11f;
	private const int LegFrameWidth = 40, LegFrameHeight = 56, StrideFrame = 9, FrontEdge = 22;
	private const float MinLift = .06f;
	private static readonly Vector2 Hip = new(22, 41), Knee = new(25, 46);
	private static readonly float[] ThighBend = [0f, .11f, .65f, .92f, .35f, .08f, 0f];
	private static readonly float[] KneeBend = [0f, .72f, 1.13f, .14f, .78f, .42f, 0f];
	private static readonly float[] BodyLean = [0f, -.04f, .12f, .16f, .06f, 0f, 0f];
	private static readonly float[] ArmSweep = [0f, -.15f, .32f, .65f, .28f, .07f, 0f];

	public override bool IsLoadingEnabled(Mod mod) => !Main.dedServ;

	public override void Load()
	{
		On_LegacyPlayerRenderer.DrawPlayerInternal += DrawKick;
		On_PlayerDrawLayers.DrawPlayer_TransformDrawData += PoseLegs;
	}

	public override void Unload()
	{
		On_LegacyPlayerRenderer.DrawPlayerInternal -= DrawKick;
		On_PlayerDrawLayers.DrawPlayer_TransformDrawData -= PoseLegs;
	}

	internal static bool TryFrame(WitchSprite witch, Player player, out RectAnimation animation, out int frame)
	{
		animation = null;
		frame = 0;
		if (!player.GetModPlayer<LitePerkMovement>().KickPose(out byte pose, out uint age)) return false;
		animation = WitchSprite.KickAnimation(witch?.Body, pose);
		if (animation is not { FrameCount: > 0, FrameWait: > 0f }) return false;
		frame = (int)(age * NoitaScale.Dt / animation.FrameWait);
		return frame < animation.FrameCount;
	}

	private static void DrawKick(On_LegacyPlayerRenderer.orig_DrawPlayerInternal orig, LegacyPlayerRenderer renderer,
		Camera camera, Player player, Vector2 position, float rotation, Vector2 origin, float shadow, float alpha, float scale, bool headOnly)
	{
		if (headOnly || !TryPhase(player, out byte pose, out float phase)) {
			orig(renderer, camera, player, position, rotation, origin, shadow, alpha, scale, headOnly);
			return;
		}

		int facing = player.direction;
		Rectangle legFrame = player.legFrame;
		float bodyRotation = player.bodyRotation;
		Vector2 headPosition = player.headPosition;
		var frontArm = player.compositeFrontArm;
		try {
			player.direction = (pose & 4) != 0 ? -1 : 1;
			if (!player.mount.Active && !WitchCostume.Showing(player)) {
				float lean = Sample(BodyLean, phase) * player.direction;
				player.bodyRotation += lean * player.gravDir;
				player.headPosition.X -= 11f * lean;
				if (CanArticulate(player) && Sample(ThighBend, phase) > MinLift)
					player.legFrame.Y = player.wearsRobe ? 0 : StrideFrame * LegFrameHeight;
				if (player.itemAnimation == 0 && !frontArm.enabled) {
					float arm = Sample(ArmSweep, phase) * player.direction * player.gravDir;
					if (Math.Abs(arm) > .08f) player.SetCompositeArmFront(true, Player.CompositeArmStretchAmount.Full, arm);
				}
			}
			orig(renderer, camera, player, position, rotation, origin, shadow, alpha, scale, headOnly);
		}
		finally {
			player.direction = facing;
			player.legFrame = legFrame;
			player.bodyRotation = bodyRotation;
			player.headPosition = headPosition;
			player.compositeFrontArm = frontArm;
		}
	}

	private static bool TryPhase(Player player, out byte pose, out float phase)
	{
		pose = 0;
		phase = 0;
		if (!player.TryGetModPlayer(out LitePerkMovement movement) || !movement.KickPose(out pose, out uint age)) return false;
		RectAnimation animation = WitchSprite.KickAnimation(WitchCostume.Sprite?.Body, pose);
		phase = age * NoitaScale.Dt / Math.Max(.001f, animation?.FrameWait ?? NativeFrameWait);
		return phase < Math.Min(animation?.FrameCount ?? 6, ThighBend.Length - 1);
	}

	private static float Sample(float[] frames, float phase)
	{
		int index = (int)phase;
		return MathHelper.Lerp(frames[index], frames[index + 1], phase - index);
	}

	private static bool CanArticulate(Player player) =>
		!player.mount.Active && !player.sitting.isSitting &&
		player.legFrame is { Width: LegFrameWidth, Height: LegFrameHeight };

	private static void PoseLegs(On_PlayerDrawLayers.orig_DrawPlayer_TransformDrawData orig, ref PlayerDrawSet info)
	{
		Player player = info.drawPlayer;
		if (TryPhase(player, out _, out float phase) && CanArticulate(player) && !WitchCostume.Showing(player)) {
			float lift = Sample(ThighBend, phase);
			float thigh = lift * -player.direction * player.gravDir;
			float shin = thigh + Sample(KneeBend, phase) * player.direction * player.gravDir;
			if (lift > MinLift) {
				// The stock stride frame separates the two boots. Its gap is at x=22, ahead of the
				// supporting boot. The standing frame overlaps at that cut and would lift parts of both.
				Vector2 knee = Hip + (Knee - Hip).RotatedBy(-lift);
				int frontWidth = LegFrameWidth - FrontEdge;
				for (int i = info.DrawDataCache.Count - 1; i >= 0; i--) {
					DrawData legs = info.DrawDataCache[i];
					if (legs.useDestinationRectangle || legs.sourceRect != player.legFrame || !IsLegTexture(ref info, legs.texture))
						continue;
					if (player.wearsRobe) {
						PoseRobe(ref info, i, legs, lift, thigh);
						continue;
					}
					info.DrawDataCache[i] = Crop(legs, new Rectangle(0, 0, FrontEdge, LegFrameHeight));
					info.DrawDataCache.Insert(i + 1, Crop(legs, new Rectangle(FrontEdge, 0, frontWidth, 41)));
					info.DrawDataCache.Insert(i + 2, Bent(legs, new Rectangle(FrontEdge, 40, frontWidth, 7), Hip, Hip, thigh));
					info.DrawDataCache.Insert(i + 3, Bent(legs, new Rectangle(FrontEdge, 46, frontWidth, 10), Knee, knee, shin));
				}
			}
		}
		orig(ref info);
	}

	private static void PoseRobe(ref PlayerDrawSet info, int index, DrawData robe, float lift, float thigh)
	{
		// The lower hem swings as one piece while the waist stays with the torso.
		Vector2 pivot = new(LegFrameWidth / 2, 37);
		Vector2 target = pivot - Vector2.UnitY * lift;
		info.DrawDataCache[index] = Crop(robe, new Rectangle(0, 0, LegFrameWidth, 39));
		info.DrawDataCache.Insert(index + 1, Bent(robe, new Rectangle(0, 36, LegFrameWidth, 20), pivot, target, thigh * .22f));
	}

	private static bool IsLegTexture(ref PlayerDrawSet info, Texture2D texture)
	{
		var player = info.drawPlayer;
		return ReferenceEquals(texture, TextureAssets.Players[info.skinVar, 10].Value) ||
			ReferenceEquals(texture, TextureAssets.Players[info.skinVar, 11].Value) ||
			ReferenceEquals(texture, TextureAssets.Players[info.skinVar, 12].Value) ||
			(player.legs > 0 && ReferenceEquals(texture, TextureAssets.ArmorLeg[player.legs].Value)) ||
			(player.shoe > 0 && ReferenceEquals(texture, TextureAssets.AccShoes[player.shoe].Value)) ||
			(info.legsGlowMask >= 0 && ReferenceEquals(texture, TextureAssets.GlowMask[info.legsGlowMask].Value));
	}

	private static DrawData Crop(DrawData data, Rectangle piece)
	{
		Rectangle source = data.sourceRect.Value;
		data.origin -= FacingPoint(data.effect, source, piece.Location.ToVector2(), new Vector2(piece.Width, piece.Height));
		piece.Offset(source.Location);
		data.sourceRect = piece;
		return data;
	}

	private static DrawData Bent(DrawData data, Rectangle piece, Vector2 pivot, Vector2 target, float angle)
	{
		Rectangle source = data.sourceRect.Value;
		pivot = FacingPoint(data.effect, source, pivot, Vector2.Zero);
		target = FacingPoint(data.effect, source, target, Vector2.Zero);
		Vector2 offset = (target - data.origin) * data.scale;
		data.position += offset.RotatedBy(data.rotation);
		data.origin = pivot;
		data.rotation += angle;
		return Crop(data, piece);
	}

	private static Vector2 FacingPoint(SpriteEffects effect, Rectangle frame, Vector2 point, Vector2 size)
	{
		if ((effect & SpriteEffects.FlipHorizontally) != 0) point.X = frame.Width - point.X - size.X;
		if ((effect & SpriteEffects.FlipVertically) != 0) point.Y = frame.Height - point.Y - size.Y;
		return point;
	}
}
