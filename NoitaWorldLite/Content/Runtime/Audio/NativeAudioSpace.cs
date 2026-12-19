using System;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Rendering;
using NoitaWorld.Core;
using NoitaWorld.Core.Physics;
using Terraria;
using Terraria.ID;
using WorldVector = System.Numerics.Vector2;

namespace NoitaWorld.Content.Runtime.Audio;

internal sealed partial class NativeAudioSystem
{
	private float? GetLoopLowpass(float x, float y, float? radius)
	{
		if (radius is not float range || _listener is not { } listener)
			return null;
		Vector2 source = new(x, y);
		// The native pass uses the event description's XY distance gate and the four-pixel coarse material ray.
		if (Vector2.DistanceSquared(source, listener) > range * range)
			return null;
		WorldVector from = new(x, y), to = new(listener.X, listener.Y);
		if (Main.netMode == NetmodeID.MultiplayerClient) {
			if (ClientMatter.World is not { } cells) return 0;
			bool blocked = false;
			// Check the whole ray for an applied baseline even after a blocker, so partial geometry keeps the filter neutral.
			var ray = PathGridRay.Trace(from, to, point => {
				blocked |= !blocked && FlightPathGrid.DisplayFullSolid(cells, point);
				return false;
			}, point => ClientMatter.HasDisplayedGeometry(point.X, point.Y));
			if (!ray.Clear || !blocked) return 0;
		}
		else {
			if (TWorld.Instance?.FlightGrid is not { } grid) return null;
			if (PathGridRay.Trace(from, to, grid.FullSolid, AudioRayAvailable).Clear) return 0;
		}

		Vector2 screenCenter = new(Main.screenWidth / 2f, Main.screenHeight / 2f);
		Matrix inverse = Matrix.Invert(Main.GameViewMatrix.TransformationMatrix);
		Vector2 cameraCenter = NoitaScale.FromWorld(Main.screenPosition + Vector2.Transform(screenCenter, inverse));
		float cameraHalfWidth = Main.screenWidth / MathF.Abs(Main.GameViewMatrix.Zoom.X) / (2 * NoitaScale.Px);
		float distance = Math.Clamp((Vector2.Distance(cameraCenter, source) + cameraHalfWidth) / 64, 0, 1);
		int fog = unchecked((byte)ScenePostEffects.AudioFogOpacity(NoitaScale.ToWorld(x, y)));
		float value = Math.Min(distance, fog / 255f);
		return value * value;
	}

	private static bool AudioRayAvailable(FlyingPathSearch.Point point) => point.X >= 0 && point.Y >= 0 &&
		point.X < Main.maxTilesX * WorldScale.NoitaPixelsPerTile && point.Y < Main.maxTilesY * WorldScale.NoitaPixelsPerTile;
}
