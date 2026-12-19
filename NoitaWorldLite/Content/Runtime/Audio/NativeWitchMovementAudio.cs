using System;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime.Audio;

internal sealed class NativeWitchMovementAudio : ModSystem
{
	private static string _bank, _root, _material;

	public override bool IsLoadingEnabled(Mod mod) => !Main.dedServ;

	public override void PostSetupContent()
	{
		var audio = NoitaRuntime.Factory?.Xml.Load(WitchSprite.EntityFile)?.Components.FirstOrDefault(c => c.Type == "AudioComponent");
		_bank = audio?.Attr("file");
		_root = audio?.Attr("event_root");
		_material = audio?.Attr("audio_physics_material");
	}

	internal static void Update(Player player, SpriteDef sprite, in WitchPose pose, WitchAnimator animation, bool frameChanged, bool falling)
	{
		if (!NativeAudioSystem.Ready || string.IsNullOrEmpty(_root) || player.dead || player.ghost || pose.Seat != WitchSeat.Free)
			return;
		Vector2 at = InheritTransformBehaviour.NativePlayerPosition(player);
		if (falling && pose.OnGround && !pose.Swimming && FootSuffix(player) is { } landed)
			Play("land_" + landed, at);

		if (!frameChanged || sprite.Get(animation.Animation) is not { } current || current.Events.Count == 0)
			return;
		Vector2 camera = NoitaScale.FromWorld(Main.screenPosition + new Vector2(Main.screenWidth, Main.screenHeight) * .5f);
		float distance = Vector2.DistanceSquared(at, camera);
		foreach (SpriteFrameEvent cue in current.Events) {
			if (cue.Frame != animation.Frame || cue.OnFinished || distance > cue.MaxDistance * cue.MaxDistance)
				continue;
			if (cue is { Name: "step", CheckPhysicsMaterial: true } && pose.OnGround && FootSuffix(player) is { } floor)
				Play("step_" + floor, at);
			else if (cue is { Name: "swim", CheckPhysicsMaterial: false } && pose.Swimming && current.Name == "swim_move")
				Play(cue.Name, at);
		}
	}

	private static void Play(string leaf, Vector2 at) => NativeAudioSystem.TryPlay(_bank, $"{_root}/{leaf}", at.X, at.Y, null);

	private static string FootSuffix(Player player)
	{
		CellWorld cells = MatterSystem.World ?? ClientMatter.World;
		if (string.IsNullOrEmpty(_material) || cells?.Rules is not { } rules || NoitaRuntime.MaterialAudio is not { } relations)
			return null;
		float gravity = player.gravDir;
		Vector2 foot = NoitaScale.FromWorld(gravity < 0 ? player.Top : player.Bottom);
		int x = (int)MathF.Round(foot.X), y = (int)MathF.Round(foot.Y) - 2 * Math.Sign(gravity);
		int wet = 0;
		string firstSolid = null;
		// The original material event takes three downward probes, up to eight cells each.
		for (int offset = 0; offset < 8; offset++) {
			int sampleY = y + offset * Math.Sign(gravity);
			ushort material = BodyCells.TryCell(x, sampleY, out _, out ushort body) ? body : cells.MaterialAtWithLiveHost(x, sampleY);
			if (rules.LiquidCell[material] && !rules.Sand[material]) {
				wet++;
				continue;
			}
			if (rules.Defs[material] is not { } definition)
				continue;
			string value = definition.S("audio_physics_material_event");
			if (value.Length == 0) value = definition.S("audio_physics_material_solid");
			if (value.Length > 0) {
				firstSolid = value;
				break;
			}
		}
		string target = wet > 0 ? "liquid" : firstSolid;
		return target == null ? null : relations.Between(target, _material);
	}

	public override void Unload() => _bank = _root = _material = null;
}
