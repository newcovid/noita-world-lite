using System.Globalization;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime.Audio;

internal sealed class NativePlayerDamageAudio : ModSystem
{
	private static (int BuoyancyY, string Bank, string Path)? _hurtSwim;

	public override void PostSetupContent()
	{
		if (NoitaRuntime.Factory?.Xml.Load("data/entities/player_base.xml") is not { } player || NoitaRuntime.Vfs == null)
			return;
		var data = player.Components.FirstOrDefault(c => c.Type == "CharacterDataComponent");
		var audio = player.Components.FirstOrDefault(c => c.Type == "AudioComponent");
		if (!int.TryParse(data?.Attr("buoyancy_check_offset_y"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int buoyancyY) ||
			audio?.Attr("file") is not { Length: > 0 } bank || audio.Attr("event_root") is not { Length: > 0 } root)
			return;
		var anim = SpriteDef.Load(NoitaRuntime.Vfs, WitchSprite.BodyFile);
		if (anim?.Animations.TryGetValue("hurt_swim", out var hurt) != true ||
			!hurt.Events.Any(cue => cue.Name == "swim" && cue.Frame == 0 && !cue.CheckPhysicsMaterial && !cue.OnFinished && cue.Probability == 1))
			return;
		_hurtSwim = (buoyancyY, bank, root + "/swim");
	}

	internal static Vector2? SampleHurtSwim(Player player)
	{
		if (_hurtSwim is not { } cue || !NativeAudioSystem.CanPublish || MatterSystem.World is not { Rules: { } rules } cells ||
			player is not { active: true, dead: false, ghost: false } || PlayerCessation.IsAbsent(player) || PlayerPolymorph.ShapeOf(player) >= 0)
			return null;
		// CharacterPlatforming updates mFramesSwimming from one cell above the actor's feet-aligned origin.
		Vector2 origin = InheritTransformBehaviour.NativePlayerPosition(player);
		if (!float.IsFinite(origin.X) || !float.IsFinite(origin.Y)) return null;
		int y = (int)origin.Y + (player.gravDir < 0 ? -cue.BuoyancyY : cue.BuoyancyY);
		ushort material = cells.MaterialAtWithLiveHost((int)origin.X, y);
		return rules.LiquidCell[material] && !rules.Sand[material] ? origin : null;
	}

	internal static void PlayHurtSwim(Vector2? source)
	{
		if (source is { } at && _hurtSwim is { } cue)
			NativeAudioSystem.TryPlay(cue.Bank, cue.Path, at.X, at.Y, fallback: null);
	}

	public override void Unload() => _hurtSwim = null;
}
