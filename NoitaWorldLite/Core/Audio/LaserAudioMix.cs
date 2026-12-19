using System;
using System.Collections.Generic;
using System.Numerics;

namespace NoitaWorld.Core.Audio;

internal readonly record struct LaserAudioBeam(Vector2 Source, Vector2 End, bool Blocked, bool Audio, bool HitAlways);

internal readonly record struct LaserAudioVoice(Vector2 Position, float Strength)
{
	internal bool Audible => Strength >= .001f;
}

/// <summary>A channel starts a new loop after silence or a source-capacity rejection.</summary>
internal struct LaserAudioActivation
{
	private (uint Id, long Born) _active;

	internal (uint Id, long Born) Admit(bool audible, bool hasCapacity, long frame, Func<uint> next)
	{
		if (!audible || !hasCapacity)
			_active = default;
		else if (_active.Id == 0)
			_active = (next(), frame);
		return _active;
	}
}

/// <summary>One listener's three native material mixer channels.</summary>
internal struct LaserAudioMix
{
	private Channel _source, _beam, _hit;
	internal LaserAudioVoice Source => _source.Voice;
	internal LaserAudioVoice Beam => _beam.Voice;
	internal LaserAudioVoice Hit => _hit.Voice;
	internal bool Audible => Source.Audible || Beam.Audible || Hit.Audible;

	internal void Step(IEnumerable<LaserAudioBeam> beams, Vector2 listener)
	{
		Contribution source = default, beam = default, hit = default;
		foreach (var sample in beams) {
			if (!Finite(sample.Source) || !Finite(sample.End)) continue;
			if (sample.Audio) {
				source.Add(sample.Source, listener, fadeDistance: 350f, gain: 1f);
				beam.Add(Project(sample.Source, sample.End, listener), listener, fadeDistance: 250f, gain: 1f);
			}
			if (sample.Blocked && (sample.Audio || sample.HitAlways))
				hit.Add(sample.End, listener, fadeDistance: 250f, gain: sample.Audio ? 1f : .3f);
		}
		_source.Step(source);
		_beam.Step(beam);
		_hit.Step(hit);
	}

	internal static Vector2 Project(Vector2 source, Vector2 end, Vector2 listener)
	{
		Vector2 span = end - source;
		float lengthSquared = span.LengthSquared();
		if (!(lengthSquared > 0) || !float.IsFinite(lengthSquared)) return source;
		return source + span * Math.Clamp(Vector2.Dot(listener - source, span) / lengthSquared, 0f, 1f);
	}

	private static bool Finite(Vector2 value) => float.IsFinite(value.X) && float.IsFinite(value.Y);

	private struct Contribution
	{
		internal Vector2 Sum;
		internal float Weight, Peak;

		internal void Add(Vector2 position, Vector2 listener, float fadeDistance, float gain)
		{
			float distance = Vector2.Distance(position, listener);
			if (!float.IsFinite(distance)) return;
			float strength = gain * (1f - Math.Clamp((distance - 50f) / fadeDistance, 0f, 1f));
			float squared = strength * strength;
			Sum += position * squared;
			Weight += squared;
			Peak = Math.Max(Peak, strength);
		}
	}

	private struct Channel
	{
		private Vector2 _target, _position;
		private float _strength;
		internal LaserAudioVoice Voice => new(_position, _strength);

		internal void Step(Contribution contribution)
		{
			if (contribution.Weight > 0) {
				_target = contribution.Sum / contribution.Weight;
				// Begin at the real source rather than moving an unplayed voice from world origin.
				if (!Voice.Audible) _position = _target;
			}
			_strength += (contribution.Peak - _strength) * .75f;
			_position += (_target - _position) * (.2f * MathF.Min(.5f, MathF.Sqrt(_strength * 5f)));
		}
	}
}
