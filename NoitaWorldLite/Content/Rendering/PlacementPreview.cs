using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.DataStructures;
using Terraria.Graphics.Capture;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Rendering;

/// <summary>Draw the current object preview once in world space, outside the rotating tile caches.</summary>
public sealed class PlacementPreview : ModSystem
{
	private bool _drawing;
	public override bool IsLoadingEnabled(Mod mod) => !Main.dedServ;
	public override void Load() => On_TileObject.DrawPreview += SkipCachedPreview;
	public override void Unload() => On_TileObject.DrawPreview -= SkipCachedPreview;

	private void SkipCachedPreview(On_TileObject.orig_DrawPreview original, SpriteBatch batch, TileObjectPreviewData data, Vector2 origin)
	{
		if (_drawing || !ReferenceEquals(data, TileObject.objectPreview)) original(batch, data, origin);
	}

	public override void PostDrawTiles()
	{
		if (!TileObject.objectPreview.Active || !Main.LocalPlayer.cursorItemIconEnabled || !Main.placementPreview ||
			CaptureManager.Instance.Active) return;
		Main.instance.LoadTiles(TileObject.objectPreview.Type);
		var batch = Main.spriteBatch;
		batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, Main.DefaultSamplerState, DepthStencilState.None,
			Main.Rasterizer, null, Main.Transform);
		_drawing = true;
		try { TileObject.DrawPreview(batch, TileObject.objectPreview, Main.Camera.UnscaledPosition); }
		finally { _drawing = false; batch.End(); }
	}
}
