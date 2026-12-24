using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using NoitaWorld.Core.Lite;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime;

/// <summary>Local evidence for a custody transition. The caller verifies the native snapshots and grants any permission.</summary>
internal static class PotionCustodyJournal
{
	internal enum Scope : byte { Role = 1, World }
	internal enum ReadState { Missing, Valid, Conflict, Unknown }
	internal enum Stage : byte
	{
		WorldThrowPrepared = 1, WorldThrowHeld, WorldThrowFinished,
		WorldOfferReserved, WorldOfferPaid, WorldCanceled,
		RoleOutbound, RoleOutboundSettled, RoleIncomingStaged, RolePublished, RoleReclaimed,
		WorldStoragePrepared, WorldStorageCommitted, WorldStorageCanceled,
		RoleStoragePrepared, RoleStorageStaged, RoleStorageSettled, RoleStoragePublished, RoleStorageReturned, RoleStorageAbandoned,
		WorldCorePrepared, WorldCoreCommitted, WorldCoreCanceled, RoleCorePrepared, RoleCoreSettled, RoleCoreReturned,
	}

	private const uint Magic = 0x3150434e; // NCP1
	private const ushort Format = 1;
	private const int MaxFileBytes = 4 * 1024 * 1024;
	private const int MaxActiveBytes = 60 * 1024;
	private const int MaxCoreActiveBytes = 72 * 1024;
	private const int MaxEntries = 8192;
	private const int MaxLeafBytes = 1024;
	private const int MinimumBytes = sizeof(uint) + sizeof(ushort) + sizeof(byte) + 16 + sizeof(ushort) + 1 +
		sizeof(long) + sizeof(int) + sizeof(uint);
	private static readonly UTF8Encoding Utf8 = new(false, throwOnInvalidBytes: true);
	private static readonly uint[] CrcTable = MakeCrcTable();
	private static readonly object LocalWriter = new();
	private sealed record CachedRead(Binding Binding, long Length, DateTime LastWriteUtc, DateTime CreationUtc, Result Result);
	private static readonly object CacheGate = new();
	private static readonly Dictionary<string, CachedRead> ReadCache =
		new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

	internal sealed record Binding
	{
		internal Scope Scope { get; }
		internal string NativePath { get; }
		internal Guid Identity { get; }
		internal bool MagicCore { get; }
		internal string Path { get; }
		internal string NativeLeaf { get; }

		internal Binding(Scope scope, string nativePath, Guid identity, bool magicCore)
		{
			string extension = scope switch {
				Scope.Role => ".plr",
				Scope.World => ".wld",
				_ => throw new ArgumentOutOfRangeException(nameof(scope)),
			};
			if (identity == Guid.Empty || string.IsNullOrEmpty(nativePath) || !System.IO.Path.IsPathFullyQualified(nativePath))
				throw new ArgumentException("A custody scope needs an absolute native file and its nonempty identity.");
			string full = System.IO.Path.GetFullPath(nativePath);
			string leaf = System.IO.Path.GetFileName(full);
			if (!System.IO.Path.GetExtension(leaf).Equals(extension, StringComparison.OrdinalIgnoreCase) ||
				Utf8.GetByteCount(leaf) > MaxLeafBytes)
				throw new ArgumentException("The native file has the wrong extension or filename.", nameof(nativePath));
			(Scope, NativePath, Identity, NativeLeaf, MagicCore) = (scope, full, identity, leaf, magicCore);
			Path = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(full), ModIdentity.ModName, magicCore ? "MagicCoreCustody" : "PotionCustody",
				identity.ToString("N") + (scope == Scope.Role ? ".role" : ".world"));
		}
	}

	internal sealed record Entry(Guid Action, Guid World, Guid Owner, Guid Container, Guid BeforeEpoch, Guid AfterEpoch,
		Stage Stage, string Payload, TagCompound Active = null);

	internal sealed record Snapshot(long Revision, IReadOnlyList<Entry> Entries)
	{
		internal Entry Find(Guid action) => Entries.FirstOrDefault(entry => entry.Action == action);
	}

	internal sealed record Result(ReadState State, string Sha256 = null, Snapshot Snapshot = null, string Detail = null);

	internal static Binding Bind(Scope scope, string nativePath, Guid identity) => new(scope, nativePath, identity, magicCore: false);
	internal static Binding BindMagicCore(Scope scope, string nativePath, Guid identity) => new(scope, nativePath, identity, magicCore: true);

	internal static bool SameTransaction(Entry a, Entry b) =>
		SameBase(a, b) && a.AfterEpoch == b.AfterEpoch;

	internal static void InvalidateCache(string path = null)
	{
		lock (CacheGate) {
			if (path == null) ReadCache.Clear();
			else ReadCache.Remove(path);
		}
	}

	internal static bool TryReadCached(Binding binding, out Result cached)
	{
		cached = null;
		try {
			var info = new FileInfo(binding.Path);
			if (!info.Exists) return false;
			lock (CacheGate) {
				if (ReadCache.TryGetValue(binding.Path, out var entry) &&
					entry.Binding == binding &&
					entry.Length == info.Length &&
					entry.LastWriteUtc == info.LastWriteTimeUtc &&
					entry.CreationUtc == info.CreationTimeUtc) {
					cached = entry.Result;
					return true;
				}
			}
		}
		catch (Exception error) when (DiskFailure(error)) { }
		return false;
	}

	internal static Result Read(Binding binding, bool bypassCache = false)
	{
		FileInfo beforeMeta = null;
		if (!bypassCache) {
			try {
				beforeMeta = new FileInfo(binding.Path);
				if (beforeMeta.Exists) {
					lock (CacheGate) {
						if (ReadCache.TryGetValue(binding.Path, out var cached) &&
							cached.Binding == binding &&
							cached.Length == beforeMeta.Length &&
							cached.LastWriteUtc == beforeMeta.LastWriteTimeUtc &&
							cached.CreationUtc == beforeMeta.CreationTimeUtc)
							return cached.Result;
					}
				}
			}
			catch (Exception error) when (DiskFailure(error)) { beforeMeta = null; }
		}
		else {
			try { beforeMeta = new FileInfo(binding.Path); }
			catch (Exception error) when (DiskFailure(error)) { beforeMeta = null; }
		}

		long beforeLen = beforeMeta is { Exists: true } ? beforeMeta.Length : -1;
		DateTime beforeWrite = beforeMeta is { Exists: true } ? beforeMeta.LastWriteTimeUtc : default;
		DateTime beforeCreate = beforeMeta is { Exists: true } ? beforeMeta.CreationTimeUtc : default;

		byte[] bytes;
		using (FileStream reader = OpenForRead(binding.Path, out Result failure)) {
			if (reader == null)
				return failure;

			try {
				long length = reader.Length;
				if (length is < MinimumBytes or > MaxFileBytes)
					return Conflict("The custody file is outside its encoded size bounds.");
				bytes = new byte[(int)length];
				reader.ReadExactly(bytes);
				if (reader.ReadByte() != -1)
					return Unknown("The custody file grew while being read.");
			}
			catch (Exception error) when (DiskFailure(error)) {
				return Unknown("Could not read the custody file.", error);
			}
		}

		try {
			Snapshot snapshot = Decode(binding, bytes);
			var result = new Result(ReadState.Valid, Hash(bytes), snapshot);
			try {
				var afterMeta = new FileInfo(binding.Path);
				if (afterMeta.Exists && afterMeta.Length == bytes.Length &&
					(beforeLen < 0 || (beforeLen == afterMeta.Length && beforeWrite == afterMeta.LastWriteTimeUtc &&
						beforeCreate == afterMeta.CreationTimeUtc))) {
					lock (CacheGate)
						ReadCache[binding.Path] = new(binding, afterMeta.Length, afterMeta.LastWriteTimeUtc, afterMeta.CreationTimeUtc, result);
				}
			}
			catch (Exception error) when (DiskFailure(error)) { }
			return result;
		}
		catch (Exception error) when (EncodingFailure(error)) {
			return Conflict("The custody format, file binding or action record is invalid.", error);
		}
	}

	internal static Result Initialize(Binding binding) => Update(binding, initialize: true, expected: null, actions: null);

	internal static Result Commit(Binding binding, Result expected, Entry next)
	{
		if (!Verified(expected))
			return Conflict("A mutation requires the previously verified custody file.");
		if (!Valid(binding, next))
			return Conflict("The next action lacks a valid scoped tuple, stage or payload digest.");
		return Update(binding, initialize: false, expected, [next]);
	}

	/// <summary>Commit an entire set of action legs against one verified current snapshot.</summary>
	internal static Result CommitBatch(Binding binding, Result expected, IReadOnlyList<Entry> next)
	{
		if (!Verified(expected))
			return Conflict("A mutation requires the previously verified custody file.");
		if (next is not { Count: 1 or 2 })
			return Conflict("A custody batch must contain one or two actions.");
		Entry first = next[0];
		if (next.Count == 1)
			return Commit(binding, expected, first);
		Entry second = next[1];
		if (!Valid(binding, first) || !Valid(binding, second) || first.Action == second.Action)
			return Conflict("A custody batch requires distinct valid scoped actions.");
		return Update(binding, initialize: false, expected, [first, second]);
	}

	private static bool Verified(Result expected) =>
		expected is { State: ReadState.Valid, Snapshot: not null } && Digest(expected.Sha256);

	private static Result Update(Binding binding, bool initialize, Result expected, Entry[] actions)
	{
		lock (LocalWriter) {
			string temporary = binding.Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
			try {
				Directory.CreateDirectory(System.IO.Path.GetDirectoryName(binding.Path));
				// This handle is shared by cooperating local writers across replacement and readback.
				using var writer = new FileStream(binding.Path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
				Result current = Read(binding, bypassCache: true);
				if (initialize) {
					if (current.State != ReadState.Missing)
						return current;
					return Write(binding, temporary, new(0, Array.Empty<Entry>()), overwrite: false);
				}
				if (current.State == ReadState.Missing)
					return Conflict("The verified custody file disappeared before the mutation.");
				if (current.State != ReadState.Valid)
					return current;
				if (!string.Equals(current.Sha256, expected.Sha256, StringComparison.OrdinalIgnoreCase))
					return Conflict("The custody file changed since the verified read.");
				return UpdateCurrent(binding, temporary, current, actions);
			}
			catch (Exception error) when (DiskFailure(error)) {
				return Unknown("The custody file mutation or verified replacement failed.", error);
			}
			finally {
				DeleteTemporary(temporary);
			}
		}
	}

	private static Result UpdateCurrent(Binding binding, string temporary, Result current, Entry[] actions)
	{
		Snapshot snapshot = current.Snapshot;
		int newActions = 0;
		int unchanged = 0;
		foreach (Entry next in actions) {
			Entry previous = snapshot.Find(next.Action);
			if (previous == null) {
				if (!Initial(next.Stage))
					return Conflict("The action cannot start at this stage, or its scope is full.");
				newActions++;
			}
			else if (previous.Stage == next.Stage) {
				bool sameBody = SameActive(previous, next) ||
					IsCompactableTerminalStorage(previous.Stage) && (previous.Active == null || next.Active == null);
				if (!SameTransaction(previous, next) || !sameBody)
					return Conflict("The same action stage has a different tuple or encoded data.");
				unchanged++;
			}
			else if (!CanAdvance(previous, next))
				return Conflict("The action tuple, epoch or stage conflicted with its verified predecessor.");
		}
		if (unchanged == actions.Length)
			return current;
		if (unchanged != 0)
			return Conflict("A custody batch cannot mix completed actions with actions that still need to advance.");
		if (snapshot.Entries.Count > MaxEntries - newActions)
			return Conflict("The action cannot start at this stage, or its scope is full.");
		if (snapshot.Revision > long.MaxValue - actions.Length)
			return Conflict("The custody revision counter is full.");

		var records = snapshot.Entries
			.Where(entry => !actions.Any(next => next.Action == entry.Action)).Concat(actions).ToArray();
		CompactTerminalStorageEntries(binding, records);
		Array.Sort(records, (a, b) => a.Action.CompareTo(b.Action));
		// The existing format counts action mutations, even when two advance in one replacement.
		return Write(binding, temporary, new(snapshot.Revision + actions.Length, records),
			overwrite: true, validateCandidate: actions.Length > 1);
	}

	private static Result Write(Binding binding, string temporary, Snapshot snapshot, bool overwrite, bool validateCandidate = false)
	{
		byte[] bytes;
		try {
			bytes = Encode(binding, snapshot);
			if (validateCandidate)
				Decode(binding, bytes);
		}
		catch (Exception error) when (EncodingFailure(error)) {
			return Conflict("The candidate custody state has an invalid encoded representation.", error);
		}
		using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
			output.Write(bytes);
			output.Flush(flushToDisk: true);
		}
		File.Move(temporary, binding.Path, overwrite);
		InvalidateCache(binding.Path);
		Result readback = Read(binding, bypassCache: true);
		if (readback.State != ReadState.Valid)
			return readback.State == ReadState.Conflict ? readback : Unknown("The replacement could not be proved by reading it back.");
		return string.Equals(readback.Sha256, Hash(bytes), StringComparison.Ordinal)
			? readback : Conflict("The readback did not match the exact custody bytes flushed by this writer.");
	}

	private static byte[] Encode(Binding binding, Snapshot snapshot)
	{
		using var body = new MemoryStream();
		using var output = new BinaryWriter(body, Utf8, leaveOpen: true);
		output.Write(Magic);
		output.Write(Format);
		output.Write((byte)binding.Scope);
		output.Write(binding.Identity.ToByteArray());
		byte[] leaf = Utf8.GetBytes(binding.NativeLeaf);
		output.Write((ushort)leaf.Length);
		output.Write(leaf);
		output.Write(snapshot.Revision);
		output.Write(snapshot.Entries.Count);
		foreach (Entry entry in snapshot.Entries) {
			output.Write(entry.Action.ToByteArray());
			output.Write(entry.World.ToByteArray());
			output.Write(entry.Owner.ToByteArray());
			output.Write(entry.Container.ToByteArray());
			output.Write(entry.BeforeEpoch.ToByteArray());
			output.Write(entry.AfterEpoch.ToByteArray());
			output.Write((byte)entry.Stage);
			output.Write(Convert.FromHexString(entry.Payload));
			byte[] active = EncodeActive(entry.Active, entry.Stage);
			output.Write(active.Length);
			output.Write(active);
			if (body.Length > MaxFileBytes - sizeof(uint))
				throw new InvalidDataException("The custody scope exceeds the maximum encoded file size.");
		}
		output.Write(Crc(body.GetBuffer().AsSpan(0, (int)body.Length)));
		return body.ToArray();
	}

	private static Snapshot Decode(Binding binding, byte[] bytes)
	{
		int bodyLength = bytes.Length - sizeof(uint);
		if (Crc(bytes.AsSpan(0, bodyLength)) != BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(bodyLength)))
			throw new InvalidDataException("Custody CRC mismatch.");
		using var body = new MemoryStream(bytes, 0, bodyLength, writable: false);
		using var input = new BinaryReader(body, Utf8);
		if (input.ReadUInt32() != Magic || input.ReadUInt16() != Format || input.ReadByte() != (byte)binding.Scope ||
			ReadGuid(input) != binding.Identity)
			throw new InvalidDataException("Custody format, scope or native identity mismatch.");
		int leafLength = input.ReadUInt16();
		if (leafLength is < 1 or > MaxLeafBytes || Utf8.GetString(Exact(input, leafLength)) != binding.NativeLeaf)
			throw new InvalidDataException("Custody native filename mismatch.");

		long revision = input.ReadInt64();
		int count = input.ReadInt32();
		if (revision < 0 || count is < 0 or > MaxEntries || count > revision ||
			(count == 0) != (revision == 0))
			throw new InvalidDataException("Custody revision or count is invalid.");
		var entries = new Entry[count];
		for (int index = 0; index < count; index++) {
			Entry entry = DecodeEntry(input);
			if (!Valid(binding, entry) || (index != 0 && entries[index - 1].Action.CompareTo(entry.Action) >= 0))
				throw new InvalidDataException("Custody action is invalid or not unique.");
			entries[index] = entry;
		}
		if (body.Position != body.Length)
			throw new InvalidDataException("Unexpected trailing custody bytes.");
		return new(revision, Array.AsReadOnly(entries));
	}

	private static Entry DecodeEntry(BinaryReader input)
	{
		Guid action = ReadGuid(input), world = ReadGuid(input), owner = ReadGuid(input), container = ReadGuid(input);
		Guid before = ReadGuid(input), after = ReadGuid(input);
		Stage stage = (Stage)input.ReadByte();
		string digest = Convert.ToHexString(Exact(input, 32));
		int length = input.ReadInt32();
		if (length < 0 || length > ActiveLimit(stage) || (length != 0 && !AllowsActive(stage)))
			throw new InvalidDataException("The custody stage may not hold these active bytes.");
		return new(action, world, owner, container, before, after, stage, digest, DecodeActive(input, length));
	}

	private static TagCompound DecodeActive(BinaryReader input, int length)
	{
		if (length == 0) return null;
		using var memory = new MemoryStream(Exact(input, length), writable: false);
		TagCompound active = TagIO.FromStream(memory, compressed: false);
		if (active == null || memory.Position != memory.Length)
			throw new InvalidDataException("The active tag is invalid or has trailing data.");
		return active;
	}

	private static byte[] EncodeActive(TagCompound active, Stage stage)
	{
		if (active == null)
			return Array.Empty<byte>();
		using var memory = new MemoryStream();
		TagIO.ToStream(active, memory, compress: false);
		if (memory.Length > ActiveLimit(stage))
			throw new InvalidDataException("An active custody payload exceeds its size limit.");
		return memory.ToArray();
	}

	private static bool SameActive(Entry a, Entry b)
	{
		try {
			return EncodeActive(a.Active, a.Stage).AsSpan().SequenceEqual(EncodeActive(b.Active, b.Stage));
		}
		catch (Exception error) when (EncodingFailure(error)) {
			return false;
		}
	}

	private static bool SameBase(Entry a, Entry b) =>
		a != null && b != null && a.Action == b.Action && a.World == b.World && a.Owner == b.Owner &&
		a.Container == b.Container && a.BeforeEpoch == b.BeforeEpoch &&
		string.Equals(a.Payload, b.Payload, StringComparison.OrdinalIgnoreCase);

	private static bool Initial(Stage stage) => stage is Stage.WorldThrowPrepared or Stage.WorldOfferReserved or
		Stage.RoleOutbound or Stage.RoleIncomingStaged or Stage.WorldStoragePrepared or Stage.WorldStorageCanceled or Stage.RoleStoragePrepared or
		Stage.WorldCorePrepared or Stage.WorldCoreCanceled or Stage.RoleCorePrepared;

	private static bool CanAdvance(Entry previous, Entry next)
	{
		if (!SameBase(previous, next))
			return false;
		if (previous.AfterEpoch != next.AfterEpoch && next.Stage != Stage.RoleStorageReturned &&
			(previous.AfterEpoch != Guid.Empty || next.AfterEpoch == Guid.Empty ||
			next.Stage is not (Stage.WorldOfferPaid or Stage.WorldCanceled or Stage.RoleReclaimed)))
			return false;
		return previous.Stage switch {
			Stage.WorldThrowPrepared => next.Stage is Stage.WorldThrowHeld or Stage.WorldCanceled,
			Stage.WorldThrowHeld => next.Stage is Stage.WorldThrowFinished or Stage.WorldCanceled,
			Stage.WorldOfferReserved => next.Stage is Stage.WorldOfferPaid,
			Stage.RoleOutbound => next.Stage is Stage.RoleOutboundSettled or Stage.RoleReclaimed,
			Stage.RoleIncomingStaged => next.Stage is Stage.RolePublished,
			Stage.WorldStoragePrepared => next.Stage is Stage.WorldStorageCommitted or Stage.WorldStorageCanceled,
			Stage.WorldCorePrepared => next.Stage is Stage.WorldCoreCommitted or Stage.WorldCoreCanceled,
			Stage.RoleCorePrepared => next.Stage is Stage.RoleCoreSettled or Stage.RoleCoreReturned,
			Stage.RoleStoragePrepared => next.Stage is Stage.RoleStorageStaged or Stage.RoleStorageSettled or Stage.RoleStoragePublished or Stage.RoleStorageReturned or Stage.RoleStorageAbandoned,
			Stage.RoleStorageStaged => next.Stage is Stage.RoleStorageSettled or Stage.RoleStoragePublished or Stage.RoleStorageReturned or Stage.RoleStorageAbandoned,
			_ => false,
		};
	}

	private static bool Valid(Binding binding, Entry entry) =>
		entry != null && entry.Action != Guid.Empty && entry.World != Guid.Empty && entry.Owner != Guid.Empty &&
		entry.Container != Guid.Empty && entry.BeforeEpoch != Guid.Empty && entry.AfterEpoch != entry.BeforeEpoch &&
		Digest(entry.Payload) && StageScope(entry.Stage) == binding.Scope &&
		binding.MagicCore == (entry.Stage >= Stage.WorldCorePrepared) &&
		(binding.Scope == Scope.Role ? entry.Owner : entry.World) == binding.Identity &&
		(entry.Active == null || AllowsActive(entry.Stage)) &&
		(entry.Stage < Stage.WorldStoragePrepared || entry.AfterEpoch != Guid.Empty &&
			(entry.Active != null || IsCompactableTerminalStorage(entry.Stage))) &&
		(entry.AfterEpoch != Guid.Empty || entry.Stage is not (Stage.WorldOfferPaid or Stage.WorldCanceled or
			Stage.RoleIncomingStaged or Stage.RolePublished or Stage.RoleReclaimed));

	private static Scope StageScope(Stage stage) => stage switch {
		>= Stage.WorldThrowPrepared and <= Stage.WorldCanceled => Scope.World,
		>= Stage.RoleOutbound and <= Stage.RoleReclaimed => Scope.Role,
		>= Stage.WorldStoragePrepared and <= Stage.WorldStorageCanceled => Scope.World,
		>= Stage.RoleStoragePrepared and <= Stage.RoleStorageAbandoned => Scope.Role,
		>= Stage.WorldCorePrepared and <= Stage.WorldCoreCanceled => Scope.World,
		>= Stage.RoleCorePrepared and <= Stage.RoleCoreReturned => Scope.Role,
		_ => 0,
	};

	private static int ActiveLimit(Stage stage) => stage >= Stage.WorldCorePrepared ? MaxCoreActiveBytes : MaxActiveBytes;

	private static bool IsCompactableTerminalStorage(Stage stage) => stage is
		Stage.WorldStorageCommitted or Stage.WorldStorageCanceled or
		Stage.RoleStorageSettled or Stage.RoleStoragePublished or Stage.RoleStorageReturned or Stage.RoleStorageAbandoned;

	private static void CompactTerminalStorageEntries(Binding binding, Entry[] records)
	{
		if (binding.MagicCore || records.Length == 0) return;
		if (binding.Scope == Scope.Role) {
			for (int i = 0; i < records.Length; i++) {
				var e = records[i];
				if (e.Active != null && e.Stage is Stage.RoleStorageSettled or Stage.RoleStoragePublished or
					Stage.RoleStorageReturned or Stage.RoleStorageAbandoned)
					records[i] = e with { Active = null };
			}
			return;
		}
		var metas = new PotionJournalCompaction.EntryMeta[records.Length];
		for (int i = 0; i < records.Length; i++) {
			var e = records[i];
			metas[i] = new(e.Action, e.Owner, e.Container, e.BeforeEpoch, e.AfterEpoch,
				IsWorldCommitted: e.Stage == Stage.WorldStorageCommitted,
				IsWorldCanceled: e.Stage == Stage.WorldStorageCanceled,
				IsRoleTerminalStorage: false);
		}
		var compactable = PotionJournalCompaction.ComputeCompactedWorldActions(metas);
		if (compactable.Count == 0) return;
		for (int i = 0; i < records.Length; i++) {
			var e = records[i];
			if (e.Active != null && compactable.Contains(e.Action))
				records[i] = e with { Active = null };
		}
	}

	private static bool AllowsActive(Stage stage) => stage is Stage.WorldThrowPrepared or Stage.WorldThrowHeld or
		Stage.WorldOfferReserved or Stage.RoleOutbound or Stage.RoleIncomingStaged or
		>= Stage.WorldStoragePrepared and <= Stage.RoleCoreReturned;

	private static byte[] Exact(BinaryReader input, int length)
	{
		byte[] bytes = input.ReadBytes(length);
		if (bytes.Length != length)
			throw new EndOfStreamException("Incomplete custody record.");
		return bytes;
	}

	private static Guid ReadGuid(BinaryReader input) => new(Exact(input, 16));
	private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
	private static bool Digest(string value) => value?.Length == 64 && value.All(Uri.IsHexDigit);

	private static uint[] MakeCrcTable()
	{
		var values = new uint[256];
		for (uint n = 0; n < values.Length; n++) {
			uint value = n;
			for (int i = 0; i < 8; i++)
				value = (value >> 1) ^ ((value & 1) == 0 ? 0u : 0xedb88320u);
			values[n] = value;
		}
		return values;
	}

	private static uint Crc(ReadOnlySpan<byte> buffer)
	{
		uint crc = uint.MaxValue;
		foreach (byte value in buffer)
			crc = CrcTable[(crc ^ value) & 0xff] ^ (crc >> 8);
		return ~crc;
	}

	private static FileStream OpenForRead(string path, out Result failure)
	{
		if (string.IsNullOrEmpty(path) || !File.Exists(path)) {
			failure = new(ReadState.Missing, Detail: "The bound custody file does not exist.");
			return null;
		}
		try {
			failure = null;
			return File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
		}
		catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) {
			failure = new(ReadState.Missing, Detail: "The bound custody file does not exist.");
		}
		catch (Exception error) when (DiskFailure(error)) {
			failure = Unknown("The bound custody file could not be opened.", error);
		}
		return null;
	}

	private static bool DiskFailure(Exception error) => error is IOException or UnauthorizedAccessException;
	private static bool EncodingFailure(Exception error) => error is InvalidDataException or IOException or ArgumentException or
		InvalidOperationException or KeyNotFoundException or NotSupportedException or OverflowException;
	private static Result Conflict(string message, Exception error = null) =>
		new(ReadState.Conflict, Detail: Detail(message, error));
	private static Result Unknown(string message, Exception error = null) =>
		new(ReadState.Unknown, Detail: Detail(message, error));
	private static string Detail(string message, Exception error) =>
		error == null ? message : $"{message} {error.GetType().Name} (0x{error.HResult:X8}).";

	private static void DeleteTemporary(string temporary)
	{
		try {
			File.Delete(temporary);
		}
		catch (Exception error) when (DiskFailure(error)) {
			// An orphaned private temp is never a read candidate.
		}
	}
}
