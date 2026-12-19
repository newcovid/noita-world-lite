using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Core.Audio;
using NoitaWorld.Core.Multiplayer;

namespace NoitaWorld.Content.Runtime.Audio;

internal static class RobotLaserAudio
{
	private const string Boss = "data/entities/animals/boss_robot/boss_robot.xml";
	private const string Bank = "materials.bank";
	private static readonly string[] Paths = ["event:/materials/laser_source", "event:/materials/laser_beam", "event:/materials/laser_hit"];
	private sealed class FrameBeams
	{
		internal long Frame = -1;
		internal readonly Dictionary<LaserEmitterBehaviour, LaserAudioBeam> Samples = new();
	}
	private static readonly ConditionalWeakTable<TWorld, FrameBeams> Worlds = new();

	private static bool IsActiveRobotBeam(LaserEmitterBehaviour component) => component.Enabled &&
		component.Entity?.Root is PhysicsCreatureProxy { FilePath: Boss, Alive: true, Dying: false } root &&
		root.Npc.active && !Polymorph.IsMorphed(root.Npc);

	internal static void Observe(LaserEmitterBehaviour component, Vector2 start, Vector2 end, bool blocked)
	{
		if (component.World is not TWorld world || !IsActiveRobotBeam(component) || !NativeAudioSystem.CanPublish) return;
		bool audio = component.OB("laser", "audio_enabled"), hitAlways = component.OB("laser", "audio_hit_always_enabled");
		if (!audio && !(hitAlways && blocked)) { Forget(component); return; }
		var beams = Worlds.GetOrCreateValue(world);
		if (beams.Frame != world.Frame) {
			beams.Frame = world.Frame;
			beams.Samples.Clear();
		}
		beams.Samples[component] = new(start, end, blocked, audio, hitAlways);
	}

	internal static void Forget(LaserEmitterBehaviour component)
	{
		if (component.World is TWorld world && Worlds.TryGetValue(world, out var beams)) beams.Samples.Remove(component);
	}

	internal static bool Matches(NativeLoopAttach attach) => attach.Bank == Bank && Array.IndexOf(Paths, attach.EventPath) >= 0;
	internal static bool HasBeams(TWorld world, long frame) => world != null && Worlds.TryGetValue(world, out var beams) &&
		beams.Frame == frame && beams.Samples.Count > 0;

	private static IEnumerable<LaserAudioBeam> ActiveSamples(FrameBeams beams)
	{
		foreach (var (component, sample) in beams.Samples)
			if (IsActiveRobotBeam(component)) yield return sample;
	}

	internal sealed class Listener
	{
		private long _frame = -1;
		private LaserAudioMix _mix;
		private readonly LaserAudioActivation[] _voices = new LaserAudioActivation[Paths.Length];
		private readonly uint[] _staged = new uint[Paths.Length];

		internal void Stage(TWorld world, Vector2 listener, long frame, SortedDictionary<uint, NativeLoopSource> sources,
			int maxSources, Func<uint> next)
		{
			if (_frame != frame) {
				_frame = frame;
				IEnumerable<LaserAudioBeam> samples = world != null && Worlds.TryGetValue(world, out var beams) && beams.Frame == frame
					? ActiveSamples(beams) : Array.Empty<LaserAudioBeam>();
				_mix.Step(samples, listener);
			}
			Add(0, _mix.Source);
			Add(1, _mix.Beam);
			Add(2, _mix.Hit);

			void Add(int index, LaserAudioVoice voice)
			{
				var (id, born) = _voices[index].Admit(voice.Audible, sources.Count < maxSources, frame, next);
				if (id == 0) return;
				var sample = new NativeLoopSample(frame, voice.Position.X, voice.Position.Y, 1f, voice.Strength, null, null);
				var attach = new NativeLoopAttach(id, Bank, Paths[index], false, false, sample);
				if (!attach.Valid) return;
				sources.Add(id, new(attach, born));
				_staged[index] = id;
			}
		}

		internal void Unstage(SortedDictionary<uint, NativeLoopSource> sources)
		{
			for (int i = 0; i < _staged.Length; i++) {
				if (_staged[i] == 0) continue;
				sources.Remove(_staged[i]);
				_staged[i] = 0;
			}
		}
	}
}
