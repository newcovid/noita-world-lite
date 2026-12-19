using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Audio;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// Recognizes the original instrument notes and synthesizes their host fallback when native playback is unavailable.
/// </summary>
public static class Instruments
{
	private const int Rate = 44100;

	/// <summary>The kantele's five strings (D, D♯, E, G, A).</summary>
	public static readonly Dictionary<string, float> Kantele = new() {
		["d"] = 293.66f, ["dis"] = 311.13f, ["e"] = 329.63f, ["g"] = 392.00f, ["a"] = 440.00f,
	};

	/// <summary>The ocarina's eight holes (A harmonic minor: A B C D E F G♯ and the A above).</summary>
	public static readonly Dictionary<string, float> Ocarina = new() {
		["a"] = 440.00f, ["b"] = 493.88f, ["c"] = 523.25f, ["d"] = 587.33f, ["e"] = 659.26f, ["f"] = 698.46f, ["gsharp"] = 830.61f, ["a2"] = 880.00f,
	};

	/// <summary>The notes played lately, as "kantele/a" (tests listen to them).</summary>
	public static readonly List<string> Played = new();

	private static readonly Dictionary<string, SoundEffect> Sounds = new();
	private static bool _warned;
	internal static Action<string> FallbackObserved { get; set; }
	internal readonly record struct Note(string Key, float Hertz, bool Plucked);

	/// <summary>
	/// A note's sound event (player_projectiles/kantele/a, player_projectiles/ocarina/gsharp) played at a world position.
	/// False when the event is not a note.
	/// </summary>
	public static bool Play(string eventRoot, Vector2 world)
	{
		if (!TryRecord(eventRoot, out Note note))
			return false;
		PlayFallback(note, world);
		return true;
	}

	internal static bool TryRecord(string eventRoot, out Note note)
	{
		if (!TryIdentify(eventRoot, out note))
			return false;
		Record(note);
		return true;
	}

	internal static bool TryIdentify(string eventRoot, out Note note)
	{
		note = default;
		if (eventRoot.StartsWith("event:/", StringComparison.Ordinal))
			eventRoot = eventRoot["event:/".Length..];
		string[] p = eventRoot.ToLowerInvariant().Split('/');
		if (p.Length < 3 || p[0] != "player_projectiles")
			return false;
		Dictionary<string, float> scale = p[1] switch { "kantele" => Kantele, "ocarina" => Ocarina, _ => null };
		if (scale == null || !scale.TryGetValue(p[2], out float hz))
			return false;
		note = new Note(p[1] + "/" + p[2], hz, p[1] == "kantele");
		return true;
	}

	internal static void Record(Note note)
	{
		Played.Add(note.Key);
		if (Played.Count > 64)
			Played.RemoveAt(0);
	}

	internal static void PlayFallback(Note note, Vector2 world)
	{
		if (Main.dedServ || Main.soundVolume <= 0)
			return;
		FallbackObserved?.Invoke(note.Key);
		try {
			if (!Sounds.TryGetValue(note.Key, out SoundEffect fx))
				Sounds[note.Key] = fx = new SoundEffect(note.Plucked ? Pluck(note.Hertz) : Blow(note.Hertz), Rate, AudioChannels.Mono);
			// as Terraria's sounds: quieter with distance from the screen's centre, panned to its side
			Vector2 centre = Main.screenPosition + new Vector2(Main.screenWidth, Main.screenHeight) / 2;
			float volume = Math.Clamp(1 - Vector2.Distance(world, centre) / 1600f, 0, 1) * Main.soundVolume * 0.7f;
			float pan = Math.Clamp((world.X - centre.X) / Math.Max(1, Main.screenWidth / 2f), -1, 1) * 0.6f;
			if (volume > 0.01f)
				fx.Play(volume, 0, pan);
		}
		catch (Exception ex) {
			// no sound device, too many voices: the note is still played (its song goes on), once noted in the log
			if (!_warned)
				NoitaWorldMod.Instance?.Logger.Warn("Instruments: " + ex.Message);
			_warned = true;
		}
	}

	/// <summary>A plucked string: a burst of noise in a delay line one period long, averaged as it goes round (Karplus–Strong).</summary>
	private static byte[] Pluck(float hz)
	{
		var s = new float[(int)(Rate * 2.2f)];
		// the averaging delays by half a sample: the line is that much shorter
		int period = Math.Max(2, (int)MathF.Round(Rate / hz - 0.5f));
		var line = new float[period];
		var rng = new Random((int)hz);
		for (int i = 0; i < period; i++)
			line[i] = (float)(rng.NextDouble() * 2 - 1);
		// a finger, not a pick: the burst softened first
		for (int pass = 0; pass < 2; pass++)
			for (int i = 0; i < period; i++)
				line[i] = 0.5f * (line[i] + line[(i + 1) % period]);
		for (int i = 0, at = 0; i < s.Length; i++) {
			int next = (at + 1) % period;
			s[i] = line[at];
			line[at] = 0.4985f * (line[at] + line[next]);
			at = next;
		}
		return Pcm(s);
	}

	/// <summary>A flute's tone: a soft fundamental with a little of its overtones, breath at the start, vibrato coming in.</summary>
	private static byte[] Blow(float hz)
	{
		const float length = 0.9f;
		var s = new float[(int)(Rate * length)];
		var rng = new Random((int)hz);
		float phase = 0, breath = 0;
		for (int i = 0; i < s.Length; i++) {
			float t = i / (float)Rate;
			float envelope = Math.Min(1, t / 0.05f) * Math.Min(1, (length - t) / 0.3f);
			float vibrato = 1 + 0.004f * MathF.Sin(2 * MathF.PI * 5.5f * t) * Math.Min(1, t / 0.25f);
			phase += 2 * MathF.PI * hz * vibrato / Rate;
			breath = 0.9f * breath + 0.1f * (float)(rng.NextDouble() * 2 - 1);
			float air = breath * (0.25f * Math.Max(0, 1 - t / 0.12f) + 0.04f);
			s[i] = envelope * (0.8f * MathF.Sin(phase) + 0.1f * MathF.Sin(2 * phase) + 0.04f * MathF.Sin(3 * phase) + air);
		}
		return Pcm(s);
	}

	/// <summary>16-bit mono PCM, the loudest sample at 80 %.</summary>
	private static byte[] Pcm(float[] s)
	{
		float peak = 1e-6f;
		foreach (float v in s)
			peak = Math.Max(peak, Math.Abs(v));
		float k = 0.8f / peak * short.MaxValue;
		var bytes = new byte[s.Length * 2];
		for (int i = 0; i < s.Length; i++) {
			short v = (short)Math.Clamp(s[i] * k, short.MinValue, short.MaxValue);
			bytes[2 * i] = (byte)v;
			bytes[2 * i + 1] = (byte)(v >> 8);
		}
		return bytes;
	}
}
