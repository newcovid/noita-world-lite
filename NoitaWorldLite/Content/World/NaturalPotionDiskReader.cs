#nullable enable

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using NoitaWorld.Core.WorldGen;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.World;

internal static class NaturalPotionDiskReader
{
	internal const string ClaimsKey = "naturalPotionClaims";
	private const string PotionBiome = "@cave_potion";
	private const string StashBiome = "@stash";
	private const string Bottle = NaturalPropCatalog.PotionFile;
	private static readonly uint[] SidecarCrc = BuildSidecarCrcTable();

	internal enum State { Unknown, ProvedOld, ProvedNew }
	internal enum Stage { Reserved, MayDeliver, Paid }
	internal enum SourceForm { Unreplayed, Finished, Stashed }

	internal readonly record struct Claim(Guid World, Guid Source, Guid Owner, Guid Id, Stage Stage, string Payload, Guid Container, Guid BeforeEpoch)
	{
		internal Guid ContainerKey => Container == Guid.Empty ? Source : Container;
		internal Guid PublicationEpoch => NaturalPotionClaim.DeliveryEpoch(Id);
	}
	// Must be captured from an already verified pre-attempt current sidecar of the same active world.
	internal readonly record struct Prior(string SidecarSha256, SourceForm Source, Claim? Claim);
	internal readonly record struct Result(State State, string Detail, string? SidecarSha256 = null,
		long? CaptureFrame = null, Prior? RecoverablePrior = null);

	/// <summary>Read only the active local world pair. This result is evidence for the caller's save attempt, not a grant.</summary>
	internal static Result Read(string worldPath, Claim expected, long captureFrame, Prior? prior = null)
	{
		string? digest = null;
		long? seenFrame = null;
		try {
			if (string.IsNullOrWhiteSpace(worldPath) || !Path.IsPathFullyQualified(worldPath) ||
				!string.Equals(Path.GetExtension(worldPath), ".wld", StringComparison.OrdinalIgnoreCase) ||
				!ValidClaim(expected) || captureFrame < 0 || !ValidPrior(prior, expected))
				return new(State.Unknown, "Invalid expected local path, claim, frame or prior evidence");

			// On Windows these handles exclude interruption by a concurrent writer or file replacement.
			using var main = File.Open(worldPath, FileMode.Open, FileAccess.Read, FileShare.Read);
			using var sidecar = File.Open(Path.ChangeExtension(worldPath, ".twld"), FileMode.Open, FileAccess.Read, FileShare.Read);
			if (ReadNativeWorld(main) != expected.World)
				return new(State.Unknown, "The active native world identity does not match the claim");

			digest = Convert.ToHexString(SHA256.HashData(sidecar));
			sidecar.Position = 0;
			TagCompound spawns = ReadSpawns(ReadCompleteSidecar(sidecar));
			if (!spawns.TryGet("entityFrame", out long savedFrame) || savedFrame < 0)
				return new(State.Unknown, "The current sidecar has no valid NoitaSpawns capture frame", digest);
			seenFrame = savedFrame;

			var claims = ReadClaims(spawns, expected.World);
			claims.TryGetValue(expected.Source, out Claim? actual);
			SourceForm source = ReadSource(spawns, expected);

			if (savedFrame == captureFrame && source == SourceForm.Finished && Matches(actual, expected))
				return new(State.ProvedNew, "The current capture contains the expected claim and only its finished source", digest, savedFrame);
			if (prior is { } old && string.Equals(digest, old.SidecarSha256, StringComparison.OrdinalIgnoreCase) &&
				source == old.Source && Matches(actual, old.Claim))
				return new(State.ProvedOld, "The current canonical pair retains the independently known prior sidecar", digest, savedFrame, old);
			var observed = new Prior(digest, source, actual);
			bool liveOrReserved = actual == null ? source is SourceForm.Unreplayed or SourceForm.Stashed : actual.Value.Stage == Stage.Reserved;
			return new(State.Unknown, "Current capture does not establish the expected state", digest, savedFrame,
				liveOrReserved && ValidPrior(observed, expected) ? observed : null);
		}
		catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
			ArgumentException or InvalidOperationException or IndexOutOfRangeException or FormatException or OverflowException or
			NotSupportedException or System.Security.SecurityException) {
			return new(State.Unknown, $"{ex.GetType().Name}: {ex.Message}", digest, seenFrame);
		}
	}

	private static bool ValidClaim(Claim claim) =>
		claim.World != Guid.Empty && claim.Source != Guid.Empty && claim.Owner != Guid.Empty && claim.Id != Guid.Empty &&
		Enum.IsDefined(claim.Stage) && IsDigest(claim.Payload) && claim.Container != claim.Source && claim.BeforeEpoch == NaturalPotionClaim.SourceEpoch(claim.Source, claim.Container);

	private static bool ValidPrior(Prior? prior, Claim expected)
	{
		if (prior is not { } old)
			return true;
		if (!IsDigest(old.SidecarSha256) || !Enum.IsDefined(old.Source))
			return false;
		return old.Claim is not { } claim || ValidClaim(claim) && claim.World == expected.World &&
			claim.Source == expected.Source && claim.Id == expected.Id && claim.Owner == expected.Owner && claim.Container == expected.Container && claim.BeforeEpoch == expected.BeforeEpoch &&
			claim.Stage < expected.Stage && old.Source == SourceForm.Finished &&
			string.Equals(claim.Payload, expected.Payload, StringComparison.OrdinalIgnoreCase);
	}

	private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

	private static bool Matches(Claim? left, Claim? right) =>
		left is { } a && right is { } b ?
			a.World == b.World && a.Source == b.Source && a.Owner == b.Owner && a.Id == b.Id && a.Stage == b.Stage && a.Container == b.Container && a.BeforeEpoch == b.BeforeEpoch &&
			string.Equals(a.Payload, b.Payload, StringComparison.OrdinalIgnoreCase) :
			left == right;

	internal static TagCompound ReadCompleteSidecar(Stream sidecar)
	{
		if (sidecar.Length < 18)
			throw new InvalidDataException("Incomplete gzip save sidecar");
		Span<byte> trailer = stackalloc byte[8];
		sidecar.Seek(-trailer.Length, SeekOrigin.End);
		sidecar.ReadExactly(trailer);
		sidecar.Position = 0;

		using var contents = new MemoryStream();
		using (var gzip = new GZipStream(sidecar, CompressionMode.Decompress, leaveOpen: true))
			gzip.CopyTo(contents);
		uint crc = uint.MaxValue;
		foreach (byte value in contents.GetBuffer().AsSpan(0, (int)contents.Length))
			crc = SidecarCrc[(crc ^ value) & 0xff] ^ (crc >> 8);
		if (~crc != BinaryPrimitives.ReadUInt32LittleEndian(trailer) ||
			(uint)contents.Length != BinaryPrimitives.ReadUInt32LittleEndian(trailer[4..]))
			throw new InvalidDataException("Save sidecar gzip trailer failed integrity verification");
		contents.Position = 0;
		return TagIO.FromStream(contents, compressed: false);
	}

	private static uint[] BuildSidecarCrcTable()
	{
		var table = new uint[256];
		for (uint i = 0; i < table.Length; i++) {
			uint crc = i;
			for (int bit = 0; bit < 8; bit++)
				crc = (crc & 1) != 0 ? 0xedb88320u ^ (crc >> 1) : crc >> 1;
			table[i] = crc;
		}
		return table;
	}

	internal static TagCompound ReadSpawns(TagCompound root)
	{
		if (!root.TryGet("modData", out List<TagCompound> data))
			throw new InvalidDataException("Missing tML world modData");
		var rows = data.Where(row => row.GetString("mod") == ModIdentity.ModName && row.GetString("name") == "NoitaSpawns").ToArray();
		if (rows.Length != 1 || !rows[0].TryGet("data", out TagCompound spawns))
			throw new InvalidDataException("Missing, malformed or duplicate NoitaSpawns section");
		return spawns;
	}

	private static Dictionary<Guid, Claim?> ReadClaims(TagCompound spawns, Guid world)
	{
		var claims = new Dictionary<Guid, Claim?>();
		if (!spawns.TryGet(ClaimsKey, out List<TagCompound> rows))
			return claims; // An absent table is allowed only when exact prior evidence later proves the old file.

		var ids = new HashSet<Guid>();
		foreach (TagCompound row in rows) {
			var saved = NaturalPotionClaim.Read(row);
			var claim = new Claim(saved.World, saved.Source, saved.Owner, saved.Transaction, saved.Stage switch {
				NaturalPotionDeliveryStage.Reserved => Stage.Reserved,
				NaturalPotionDeliveryStage.MayDeliver => Stage.MayDeliver,
				NaturalPotionDeliveryStage.Paid => Stage.Paid,
				_ => throw new InvalidDataException("Invalid natural potion stage"),
			}, saved.Payload, saved.Container, saved.BeforeEpoch);
			if (claim.World != world || !ids.Add(claim.Id) || !claims.TryAdd(claim.Source, claim))
				throw new InvalidDataException("Natural potion claim world mismatch or repeated source or transaction");
		}
		return claims;
	}

	private static SourceForm ReadSource(TagCompound spawns, Claim expected)
	{
		if (!spawns.TryGet("names", out List<string> names) || !spawns.TryGet("calls", out int[] calls) ||
			!spawns.TryGet("identities", out byte[] ids) || !spawns.TryGet("bodies", out List<TagCompound> bodies) ||
			calls.Length % 7 != 0 || ids.LongLength != calls.Length / 7L * 16L)
			throw new InvalidDataException("Malformed NoitaSpawns call tables");

		int natural = -1, stash = -1;
		for (int i = 0; i < calls.Length / 7; ++i) {
			int offset = i * 7, packed = calls[offset], flags = calls[offset + 5];
			int biome = packed & 0xffff, function = (int)((uint)packed >> 16);
			if (biome >= names.Count || function >= names.Count || (flags & ~3) != 0)
				throw new InvalidDataException("A NoitaSpawns call has an invalid name index or flags");
			if (new Guid(ids.AsSpan(i * 16, 16)) != expected.Source)
				continue;
			if (names[function] != Bottle)
				throw new InvalidDataException("The claim source identity appears on another entity file");
			if (names[biome] == PotionBiome && natural < 0 &&
				NaturalPotionCatalog.IsValidSourceCall(expected.World, expected.Source,
					calls[offset + 1], calls[offset + 2], calls[offset + 3], calls[offset + 4], calls[offset + 6])) {
				natural = i;
			}
			else if (names[biome] == StashBiome && stash < 0 && flags == 0) {
				stash = i;
			}
			else {
				throw new InvalidDataException("Duplicate or invalid same-identity source call");
			}
		}
		var seenBodies = new HashSet<int>();
		foreach (TagCompound row in bodies)
			if (!row.TryGet("call", out int index) || index < 0 || index >= calls.Length / 7 || !seenBodies.Add(index) || index == natural)
				throw new InvalidDataException("Invalid retained body row or a live attachment on the natural source record");

		if (expected.Container != Guid.Empty) {
			var returned = PotionThrowWorldEscrow.FindOnDisk(spawns, PotionThrowWorldEscrow.ReturnedField, expected.Source);
			var physical = PotionThrowWorldEscrow.FindOnDisk(spawns, PotionThrowWorldEscrow.BodyField, expected.Source);
			if (natural == -1 && stash == -1 && physical == null &&
				returned is { Role: var transferred } && transferred.World == expected.World && transferred.Container == expected.Container)
				return SourceForm.Finished;
			if (natural == -1 && stash >= 0 && returned == null && seenBodies.Contains(stash) &&
				physical is { Role: var held } && held.World == expected.World && held.Container == expected.Container)
				return SourceForm.Stashed;
			throw new InvalidDataException("The exact return or physical predecessor was not found.");
		}
		if (natural < 0)
			throw new InvalidDataException("The natural potion registration is missing");

		bool done = (calls[natural * 7 + 5] & 2) != 0;
		if (stash < 0)
			return done ? SourceForm.Finished : SourceForm.Unreplayed;
		if (done && seenBodies.Contains(stash))
			return SourceForm.Stashed;
		throw new InvalidDataException("The same-identity stash is missing its state or duplicates an unreplayed source");
	}

	/// <summary>Verify the installed v279 native envelope and GUID without touching Main or the host loader's global state.</summary>
	internal static Guid ReadNativeWorld(Stream stream) => ReadNativeWorld(stream, out _);

	internal static Guid ReadNativeWorld(Stream stream, out int[] sections)
	{
		using var reader = new BinaryReader(stream, new UTF8Encoding(false, true), leaveOpen: true);
		if (reader.ReadInt32() != 279 || !reader.ReadBytes(7).AsSpan().SequenceEqual("relogic"u8) || reader.ReadByte() != 2)
			throw new InvalidDataException("The active primary is not an installed v279 Terraria world");
		reader.ReadUInt32(); // file revision
		reader.ReadUInt64(); // favorite flags
		if (reader.ReadInt16() != 11)
			throw new InvalidDataException("Unexpected native world section count");
		sections = new int[11];
		for (int i = 0; i < sections.Length; i++) {
			sections[i] = reader.ReadInt32();
			if (sections[i] <= 0 || sections[i] >= stream.Length || i > 0 && sections[i] < sections[i - 1])
				throw new InvalidDataException("Invalid v279 native world section offsets");
		}
		int framedTypes = reader.ReadUInt16();
		if (stream.Position + (framedTypes + 7) / 8 != sections[0] || sections[0] >= sections[1] || sections[1] >= sections[2])
			throw new InvalidDataException("Invalid native header and tile section positions");

		stream.Position = sections[0];
		string name = reader.ReadString();
		reader.ReadString(); // seed
		reader.ReadUInt64(); // world generation version
		var world = new Guid(reader.ReadBytes(16));
		int worldId = reader.ReadInt32();
		if (world == Guid.Empty || stream.Position >= sections[1])
			throw new InvalidDataException("Invalid native world GUID or header");
		stream.Position = sections[^1];
		if (reader.ReadByte() != 1 || reader.ReadString() != name || reader.ReadInt32() != worldId || stream.Position != stream.Length)
			throw new InvalidDataException("Current native world footer does not match its header");
		return world;
	}
}
