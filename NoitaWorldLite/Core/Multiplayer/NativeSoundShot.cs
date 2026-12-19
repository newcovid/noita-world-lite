using System;
using System.IO;

namespace NoitaWorld.Core.Multiplayer;

public enum NativeSoundKind : byte { Event, Explosion, Material }
public enum NativeSoundFallback : byte { None, ScriptMapped, CastMapped, Instrument }

/// <summary>A transient original event at a fixed world position, in Noita pixels.</summary>
/// <remarks>Explosion carries radius and liquid amount, material impact carries intensity and size.</remarks>
public readonly record struct NativeSoundShot(NativeSoundKind Kind, string Bank, string EventPath, float X, float Y,
	float First = 0, float Second = 0, NativeSoundFallback Fallback = NativeSoundFallback.None, bool VisibleOnly = false, float? Intensity = null,
	float? CameraRadius = null)
{
	public CastStamp Stamp { get; init; }
	public const string BankDirectory = "data/audio/Desktop/";
	public const string EventPrefix = "event:/";
	public const int MaxBankLength = 64, MaxEventLength = 384;
	public const float MaxCoordinate = 1_000_000;
	public const float MaxCameraRadius = MaxCoordinate;
	private const byte VisibilityFlag = 0x10, IntensityFlag = 0x20, CameraRadiusFlag = 0x40, AllowedFlags = 0x7F;

	internal int Bytes => 1 + sizeof(ushort) + EventPath.Length + 2 * sizeof(float) +
		(Kind == NativeSoundKind.Event ? sizeof(ushort) + Bank.Length + (Intensity.HasValue ? sizeof(float) : 0) +
			(CameraRadius.HasValue ? sizeof(float) : 0) : 2 * sizeof(float));

	public bool Valid => ValidEvent(EventPath) && InBounds(X) && InBounds(Y) && (Kind switch {
		NativeSoundKind.Event => ValidBank(Bank) && First == 0 && Second == 0 &&
			(Intensity is not { } value || Nonnegative(value)) && (CameraRadius is not { } radius || ValidRadius(radius)) && Fallback is
			NativeSoundFallback.None or NativeSoundFallback.ScriptMapped or NativeSoundFallback.CastMapped or NativeSoundFallback.Instrument,
		NativeSoundKind.Explosion or NativeSoundKind.Material => Bank == "" && Fallback == NativeSoundFallback.None &&
			!VisibleOnly && !Intensity.HasValue && !CameraRadius.HasValue && Nonnegative(First) && Nonnegative(Second),
		_ => false,
	});

	public void Write(BinaryWriter writer)
	{
		if (!Valid)
			throw new InvalidDataException("native cosmetic sound");
		writer.Write((byte)((byte)Kind | (byte)Fallback << 2 | (VisibleOnly ? VisibilityFlag : 0) |
			(Intensity.HasValue ? IntensityFlag : 0) | (CameraRadius.HasValue ? CameraRadiusFlag : 0)));
		if (Kind == NativeSoundKind.Event)
			Protocol.Text(writer, Bank, MaxBankLength);
		Protocol.Text(writer, EventPath, MaxEventLength);
		writer.Write(X);
		writer.Write(Y);
		if (Kind != NativeSoundKind.Event) {
			writer.Write(First);
			writer.Write(Second);
		}
		else {
			if (Intensity is { } intensity)
				writer.Write(intensity);
			if (CameraRadius is { } radius)
				writer.Write(radius);
		}
	}

	public static NativeSoundShot Read(BinaryReader reader)
	{
		byte flags = reader.ReadByte();
		var kind = (NativeSoundKind)(flags & 3);
		bool hasIntensity = (flags & IntensityFlag) != 0, hasCameraRadius = (flags & CameraRadiusFlag) != 0;
		if ((flags & ~AllowedFlags) != 0 || (byte)kind > (byte)NativeSoundKind.Material ||
			(hasIntensity || hasCameraRadius) && kind != NativeSoundKind.Event)
			throw new InvalidDataException("native cosmetic sound flags");
		string bank = kind == NativeSoundKind.Event ? Protocol.Text(reader, MaxBankLength) : "";
		string path = Protocol.Text(reader, MaxEventLength);
		float x = Protocol.Finite(reader, MaxCoordinate), y = Protocol.Finite(reader, MaxCoordinate);
		float first = 0, second = 0;
		if (kind != NativeSoundKind.Event) {
			first = Protocol.Finite(reader, float.MaxValue);
			second = Protocol.Finite(reader, float.MaxValue);
		}
		var cue = new NativeSoundShot(kind, bank, path, x, y, first, second, (NativeSoundFallback)((flags >> 2) & 3),
			(flags & VisibilityFlag) != 0, hasIntensity ? Protocol.Finite(reader, float.MaxValue) : null,
			hasCameraRadius ? Protocol.Finite(reader, MaxCameraRadius) : null);
		return cue.Valid ? cue : throw new InvalidDataException("native cosmetic sound");
	}

	internal bool InCameraRange(float x, float y)
	{
		if (CameraRadius is not { } radius)
			return true;
		float dx = x - X, dy = y - Y;
		return dx * dx + dy * dy <= radius * radius;
	}

	internal static string BankName(string file)
	{
		string path = file?.Replace('\\', '/');
		if (path == null || !path.StartsWith(BankDirectory, StringComparison.OrdinalIgnoreCase))
			return null;
		string bank = path[BankDirectory.Length..];
		return bank.EndsWith(".snd", StringComparison.OrdinalIgnoreCase) ? bank[..^4] + ".bank" : bank;
	}

	internal static string NormalizeEvent(string path) => string.IsNullOrEmpty(path) || path.Length > MaxEventLength
		? null : path.StartsWith(EventPrefix, StringComparison.Ordinal) ? path : EventPrefix + path;

	private static bool Nonnegative(float value) => float.IsFinite(value) && value >= 0;

	private static bool ValidRadius(float radius) => Nonnegative(radius) && radius <= MaxCameraRadius;
	private static bool InBounds(float coordinate) => float.IsFinite(coordinate) && Math.Abs(coordinate) <= MaxCoordinate;

	private static bool ValidBank(string bank)
	{
		if (bank is null || bank.Length is <= 5 or > MaxBankLength || !bank.EndsWith(".bank", StringComparison.OrdinalIgnoreCase))
			return false;
		foreach (char c in bank)
			if (c is < ' ' or > '~' or '/' or '\\' or ':')
				return false;
		return true;
	}

	private static bool ValidEvent(string path)
	{
		if (path is null || path.Length <= EventPrefix.Length || path.Length > MaxEventLength ||
			!path.StartsWith(EventPrefix, StringComparison.Ordinal))
			return false;
		int start = EventPrefix.Length;
		for (int i = start; i <= path.Length; i++) {
			if (i == path.Length || path[i] == '/') {
				ReadOnlySpan<char> segment = path.AsSpan(start, i - start);
				if (segment.IsEmpty || segment.SequenceEqual(".") || segment.SequenceEqual(".."))
					return false;
				start = i + 1;
			}
			else if (path[i] is < ' ' or > '~' or '\\' or ':')
				return false;
		}
		return true;
	}
}
