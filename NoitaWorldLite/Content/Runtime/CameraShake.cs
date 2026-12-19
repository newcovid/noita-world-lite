using System;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// Noita's camera shake: a shake of strength s from a point inside the view keeps s; from outside it falls off with
/// f = clamp((d² − (w/2)²) / (2w)², 0, 1) to s·(1 − f²), d the distance from the view's centre and w the view's
/// width, both in Noita px. Each frame above 0.01 it samples Y then X in [−s, s], decays s to 0.9 s, and applies
/// Noita's world-pixel scale ((1280 / 427) × 0.2163 × 0.5 × 0.7 ≈ 0.22694 Noita px, ×4 here). A cast that shoots
/// kicks the camera back from the aim (<see cref="Kick"/>).
/// </summary>
public sealed class CameraShake : ModSystem
{
	private static CameraShakeState _shake;
	private static float _recoil, _recoilTarget;
	private static Vector2 _aim, _kick;

	/// <summary>A fixed shot (the video intro's camera) holds the view still: shakes and recoil are kept but not shown.</summary>
	public static bool Steady;

	internal static float Strength => _shake.Strength;
	internal static Vector2 Offset => new(_shake.WorldOffset.X, _shake.WorldOffset.Y);

	/// <summary>A shake from <paramref name="at"/> (world px) of Noita strength <paramref name="strength"/>, on this screen.</summary>
	public static void Add(Vector2 at, float strength)
	{
		if (Main.dedServ || !NoitaWorldConfig.ScreenShake || Main.gameMenu || !float.IsFinite(strength) || strength <= 0 || strength < _shake.Strength)
			return;
		Vector2 zoom = Main.GameViewMatrix.Zoom;
		Vector2 screen = new(Main.screenWidth, Main.screenHeight);
		Vector2 size = zoom.X > 0 && zoom.Y > 0 ? screen / zoom : screen;
		Vector2 topLeft = Main.screenPosition + (screen - size) * 0.5f;
		_shake.Add(new(at.X, at.Y), strength, new(topLeft.X, topLeft.Y), new(size.X, size.Y));
	}

	/// <summary>
	/// Noita's camera recoil: a cast that shoots sets the recoil's target to 2; each frame the recoil moves 0.15 of
	/// the way to a higher target (CAMERA_RECOIL_ATTACK_SPEED), the camera stands back from the aim by recoil ×
	/// CAMERA_RECOIL_AMOUNT Noita px, and target and recoil fall by CAMERA_RECOIL_RELEASE_SPEED × dt
	/// (data/magic_numbers.xml: 0.15, 1, 15): about 0.3 Noita px for 8 frames.
	/// </summary>
	public static void Kick(Vector2 aim)
	{
		if (Main.dedServ || !NoitaWorldConfig.ScreenShake || aim == Vector2.Zero)
			return;
		_recoilTarget = 2f;
		_aim = Vector2.Normalize(aim);
	}

	private static float Magic(string key, float fallback) =>
		NoitaRuntime.Vfs is { } vfs && float.TryParse(Core.Lua.NoitaApi.MagicNumber(vfs, key), System.Globalization.NumberStyles.Float,
			System.Globalization.CultureInfo.InvariantCulture, out float v) ? v : fallback;

	private static void Recoil()
	{
		if (_recoilTarget <= 0 && _recoil <= 0) {
			_kick = Vector2.Zero;
			return;
		}
		if (_recoil < _recoilTarget)
			_recoil += (_recoilTarget - _recoil) * Magic("CAMERA_RECOIL_ATTACK_SPEED", 0.15f);
		_kick = -_recoil * _aim * Magic("CAMERA_RECOIL_AMOUNT", 1f) * NoitaScale.Px;
		float release = Magic("CAMERA_RECOIL_RELEASE_SPEED", 15f) * NoitaScale.Dt;
		_recoilTarget = Math.Max(0, _recoilTarget - release);
		_recoil = Math.Max(0, _recoil - release);
	}

	internal static Vector2 KickOffset => _kick;

	public override void PostUpdateEverything()
	{
		if (Main.dedServ)
			return;
		if (!NoitaWorldConfig.ScreenShake) {
			Clear();
			return;
		}
		Recoil();
		if (!_shake.Active) {
			_shake.Clear();
			return;
		}
		float y, x;
		if (Main.netMode == NetmodeID.SinglePlayer && TWorld.Instance is { } world) {
			// The native pass uses the shared engine stream, sampling Y before X after the grid update.
			y = world.RollEngineUnit();
			x = world.RollEngineUnit();
		}
		else {
			y = Main.rand.NextFloat();
			x = Main.rand.NextFloat();
		}
		_shake.Step(y, x);
	}

	public override void ModifyScreenPosition()
	{
		if (!Main.gameMenu && NoitaWorldConfig.ScreenShake && !Steady)
			Main.screenPosition += Offset + _kick;
	}

	public override void OnWorldUnload() => Clear();

	/// <summary>Drops pending shake and camera recoil when the setting changes or the world closes.</summary>
	public static void Clear()
	{
		_shake.Clear();
		_recoil = _recoilTarget = 0;
		_kick = Vector2.Zero;
	}
}
