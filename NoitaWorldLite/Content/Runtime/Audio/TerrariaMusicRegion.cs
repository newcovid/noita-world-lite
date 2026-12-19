using System;
using System.Collections.Generic;
using System.IO;
using System.Xml;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Rendering;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;

namespace NoitaWorld.Content.Runtime.Audio;

/// <summary>Ordinary exploration topology and immediate danger from the local scene.</summary>
internal static class TerrariaMusicRegion
{
	internal readonly record struct RegionSample(string Topology, string Pool, bool ImmediateDanger, float EnergyTarget,
		float EnergyRiseMultiplier, bool NearbyPursuit, bool VisibleFlyingPursuit, int AuthoredQuietFrames, bool SuppressQuiet);
	private readonly record struct MusicTopology(string Pool, int QuietFrames, bool SuppressQuiet, float EnergyCoefficient);
	internal const string DangerComponent = "MusicEnergyAffectorComponent";
	private const float CameraMargin = 32f, AffectorSearchMargin = 1024f;

	private static readonly Dictionary<string, MusicTopology> Topologies = new(StringComparer.Ordinal);
	private static NoitaVfs _vfs;

	internal static RegionSample Sample(Player listener)
	{
		string topology = Topology(listener);
		if (topology == null)
			return default;

		MusicTopology music = ReadTopology(topology);
		var (immediate, target, riseMultiplier, pursuit, flyingPursuit) = SampleScene(listener);
		return new(topology, music.Pool, immediate, Math.Clamp(target * music.EnergyCoefficient, 0, 1), riseMultiplier,
			pursuit, flyingPursuit, music.QuietFrames, music.SuppressQuiet);
	}

	internal static string Topology(Player listener)
	{
		if (Main.gameMenu || Main.dedServ || listener is not { active: true, dead: false, ghost: false } ||
			PlayerCessation.IsAbsent(listener) || Main.screenWidth <= 0 || Main.screenHeight <= 0)
			return null;

		return BiomeRegionScan.FromPlayer(listener) switch {
			BiomeRegion.CoalMine => "coalmine",
			BiomeRegion.ExcavationSite => "excavationsite",
			BiomeRegion.WinterCaves => "winter_caves",
			BiomeRegion.FungiCave => "fungicave",
			BiomeRegion.Rainforest => "rainforest",
			_ => null,
		};
	}

	private static MusicTopology ReadTopology(string topology)
	{
		NoitaVfs vfs = NoitaRuntime.Vfs;
		if (vfs == null)
			return default;
		if (!ReferenceEquals(vfs, _vfs)) {
			_vfs = vfs;
			Topologies.Clear();
		}
		if (Topologies.TryGetValue(topology, out var cached))
			return cached;

		string file = $"data/biome/{topology}.xml";
		string pool = null;
		int quietFrames = 0;
		bool suppressQuiet = false;
		float energyCoefficient = 1;
		try {
			var attributes = EntityXml.ParseXml(vfs.ReadText(file))?.Element("Topology");
			string authored = attributes?.Attribute("audio_music_2")?.Value.Trim();
			float coefficient = NoitaComponent.ToFloat(attributes?.Attribute("audio_music_energy_coeff")?.Value, 1);
			if (float.IsFinite(coefficient))
				energyCoefficient = coefficient;
			string quietSeconds = attributes?.Attribute("audio_music_forced_quietness_duration_seconds")?.Value;
			quietFrames = int.TryParse(quietSeconds, out int seconds) && seconds > 0 && seconds <= int.MaxValue / 60 ? seconds * 60 : 0;
			suppressQuiet = attributes?.Attribute("audio_music_no_forced_quietness")?.Value is "1" or "true";
			if (authored is { Length: > 0 and <= 64 }) {
				pool = authored;
				foreach (char c in authored)
					if (c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '_')) {
						pool = null;
						break;
					}
			}
		}
		catch (Exception error) when (error is IOException or XmlException) {
			NoitaWorldMod.Instance?.Logger.Warn($"Could not read exploration music topology {file}.", error);
		}
		var music = new MusicTopology(pool, quietFrames, suppressQuiet, energyCoefficient);
		Topologies.Add(topology, music);
		return music;
	}

	internal static bool QualifiesForCombatMusic(NpcProxy source) =>
		source?.First("GenomeDataComponent") != null && source.First("DamageModelComponent") != null &&
		NativeDamage.MaxHp(source) > (double).18f;

	private static (bool Immediate, float EnergyTarget, float EnergyRiseMultiplier, bool Pursuit, bool FlyingPursuit) SampleScene(Player listener)
	{
		Matrix view = Main.GameViewMatrix.TransformationMatrix;
		Vector2 scale = new(MathF.Abs(view.M11) * NoitaScale.Px, MathF.Abs(view.M22) * NoitaScale.Px);
		Vector2 size = new(Main.screenWidth, Main.screenHeight);
		Vector2 camera = NoitaScale.FromWorld(Main.screenPosition + size * .5f);
		Vector2 at = NoitaScale.FromWorld(listener.Center);
		bool immediate = false, pursuit = false, flyingPursuit = false;
		float target = 0, riseMultiplier = 1;
		foreach (NPC npc in Main.ActiveNPCs) {
			if (NativeMusicNpc.Read(npc) is not { } source)
				continue;

			Vector2 position = NoitaScale.FromWorld(npc.Center) + source.Offset;
			Vector2 world = NoitaScale.ToWorld(position.X, position.Y);
			Vector2 screen = Vector2.Transform(world - Main.screenPosition, view);
			const float CameraPursuitRadius = 427f * .5f * 1.2f, ListenerPursuitRadius = 427f * .5f * .9f;
			if (source.Pursuit && (!pursuit || !flyingPursuit) && screen.X >= 0 && screen.X <= size.X && screen.Y >= 0 && screen.Y <= size.Y &&
				Vector2.DistanceSquared(position, camera) < CameraPursuitRadius * CameraPursuitRadius &&
				Vector2.DistanceSquared(position, at) < ListenerPursuitRadius * ListenerPursuitRadius) {
				pursuit = true;
				flyingPursuit |= source.Flying && ScenePostEffects.AudioFogOpacity(world) <= 230;
			}
			foreach (var energy in source.Energy) {
				// ORs the trigger flag within the broad camera query when fade_range is positive.
				Vector2 margin = scale * (energy.Range > 0 ? AffectorSearchMargin : CameraMargin);
				if (!(screen.X >= -margin.X && screen.X <= size.X + margin.X &&
					screen.Y >= -margin.Y && screen.Y <= size.Y + margin.Y) || ScenePostEffects.AudioFogOpacity(world) > energy.FogThreshold)
					continue;
				immediate |= energy.Immediate;
				float contribution = energy.Range > 0 ? energy.Target * (1 - Vector2.Distance(at, position) / energy.Range) : energy.Target;
				if (float.IsFinite(contribution))
					target = Math.Max(target, contribution);
				riseMultiplier = Math.Max(riseMultiplier, energy.Rise);
			}
		}
		return (immediate, target, riseMultiplier, pursuit, flyingPursuit);
	}
}
