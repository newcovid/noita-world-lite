using System;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Cells;
using Terraria;
using NVector = System.Numerics.Vector2;

namespace NoitaWorld.Content.Runtime.Audio;

internal sealed partial class NativeAudioSystem
{
	internal static void PrepareMatterSounds(CellWorld world)
	{
		if (_current == null)
			return;
		Vector2 camera = NoitaScale.FromWorld(Main.screenPosition + new Vector2(Main.screenWidth, Main.screenHeight) * .5f);
		world.Particles.SoundListener = new NVector(camera.X, camera.Y);
	}

	internal static void PresentMatterSounds(CellWorld world)
	{
		SampleMatterSounds(world);
		SendMatterSounds(world);
	}

	internal static void SampleMatterSounds(CellWorld world, bool stepped = true)
	{
		if (_current is not { } current)
			return;
		var position = NoitaScale.FromWorld(Main.LocalPlayer.Center);
		var listener = new NVector(position.X, position.Y);
		var empty = Array.Empty<MaterialSoundRegion>();
		if (world.TrackChemicalSound && !current._chemicalUnavailable)
			current._chemicalMix.Step(stepped ? world.ChemicalSound : empty, listener);
		if (world.TrackGrainSound && !current._grainUnavailable)
			current._grainMix.Step(stepped ? world.GrainSound : empty, listener, gain: 10f,
				landings: stepped ? world.Particles.GrainLandings : default);
		if (world.TrackLiquidFlowSound) {
			var liquidListener = world.Particles.SoundListener;
			current._liquidFlowMix.Step(stepped ? world.LiquidFlowSound : empty, liquidListener, gain: 3f,
				landings: stepped ? world.Particles.LiquidLandings : default);
			// The native pass uses the game update counter, which keeps advancing when grid snapshots are reset.
			if (stepped && current._liquidDropletMix.Step(world.LiquidDropletSound, liquidListener, (long)Main.GameUpdateCount,
				current._liquidFlowMix.Raw, current._liquidFlowMix.Desired) is { } target) {
				// The original droplet enters the same pitch and volume selection as authored entity sounds.
				TWorld.Instance?.AccountVoiceStart(LiquidDropletEvent, new Vector2(target.X, target.Y));
				current.TryPlayAt(BankDirectory + "materials.bank", LiquidDropletEvent, target.X, target.Y, null);
			}
		}
		if (world.TrackFireSound && Ready)
			current.SampleGridFireSound(stepped ? world.WoodFireSound : empty, stepped ? world.GasFireSound : empty, listener);
	}

	internal static void SendMatterSounds(CellWorld world)
	{
		if (_current is not { } current || !Ready)
			return;
		current.UpdateSettings();
		if (world.TrackChemicalSound) current.SendChemicalSound();
		if (world.TrackGrainSound) current.SendGrainSound();
		if (world.TrackLiquidFlowSound) current.SendLiquidFlowSound();
		if (world.TrackFireSound) {
			current.SendFireVoice(current._woodFire);
			current.SendFireVoice(current._gasFire);
		}
	}
}
