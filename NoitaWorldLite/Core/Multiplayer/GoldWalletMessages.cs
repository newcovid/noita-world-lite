using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace NoitaWorld.Core.Multiplayer;

public enum NativeWalletStage : byte
{
	Withdraw = 0,
	Committed = 1,
	Refund = 2,
	RecoverWithdraw = 3,
}

public enum NativeWalletAckOutcome : byte
{
	Rejected = 0,
	WithdrawSaved = 1,
	RefundSaved = 2,
	RefundGroundFallback = 3,
	RefundRejected = 4,
}

/// <summary>Server-approved wallet preparation, commit notice, recovery probe, or unused-balance refund.</summary>
public readonly record struct NativeWalletPreparation(
	long Sequence,
	Guid Transaction,
	Guid Character,
	long Copper,
	ulong WalletHash,
	NativeWalletStage Stage = NativeWalletStage.Withdraw,
	long BankCopper = 0)
{
	public NativeWalletPreparation(long sequence, Guid transaction, Guid character, long copper, ulong walletHash, bool committed)
		: this(sequence, transaction, character, copper, walletHash, committed ? NativeWalletStage.Committed : NativeWalletStage.Withdraw, 0) { }

	public bool Committed => Stage == NativeWalletStage.Committed;
	public bool IsRefund => Stage == NativeWalletStage.Refund;
	public bool RecoverOnly => Stage == NativeWalletStage.RecoverWithdraw;

	public static NativeWalletPreparation CreateRefund(long sequence, Guid transaction, Guid character, long carriedCopper, long bankCopper) =>
		new(sequence, transaction, character, carriedCopper, 0, NativeWalletStage.Refund, bankCopper);

	public void Write(BinaryWriter writer)
	{
		Validate();
		writer.Write((byte)Stage);
		writer.Write(Sequence);
		writer.Write(Transaction.ToByteArray());
		if (Stage == NativeWalletStage.Committed) return;
		writer.Write(Character.ToByteArray());
		writer.Write(Copper);
		if (Stage == NativeWalletStage.Refund) writer.Write(BankCopper);
		else writer.Write(WalletHash);
	}

	public static NativeWalletPreparation Read(BinaryReader reader)
	{
		byte rawStage = reader.ReadByte();
		if (rawStage > (byte)NativeWalletStage.RecoverWithdraw) throw new InvalidDataException("native wallet stage");
		var stage = (NativeWalletStage)rawStage;
		long sequence = reader.ReadInt64();
		Guid transaction = Protocol.Guid(reader);
		var value = stage switch {
			NativeWalletStage.Committed => new NativeWalletPreparation(sequence, transaction, Guid.Empty, 0, 0, NativeWalletStage.Committed),
			NativeWalletStage.Refund => new NativeWalletPreparation(sequence, transaction, Protocol.Guid(reader), reader.ReadInt64(), 0, NativeWalletStage.Refund, reader.ReadInt64()),
			_ => new NativeWalletPreparation(sequence, transaction, Protocol.Guid(reader), reader.ReadInt64(), reader.ReadUInt64(), stage),
		};
		value.Validate();
		return value;
	}

	private void Validate()
	{
		if (!Enum.IsDefined(Stage) || Sequence <= 0 || Transaction == Guid.Empty)
			throw new InvalidDataException("native wallet preparation");
		switch (Stage) {
			case NativeWalletStage.Committed:
				if (Character != Guid.Empty || Copper != 0 || WalletHash != 0 || BankCopper != 0)
					throw new InvalidDataException("native wallet commit payload");
				break;
			case NativeWalletStage.Refund:
				if (Character == Guid.Empty || Copper < 0 || BankCopper < 0 || WalletHash != 0)
					throw new InvalidDataException("native wallet refund payload");
				break;
			default:
				if (Character == Guid.Empty || Copper <= 0 || BankCopper != 0)
					throw new InvalidDataException("native wallet preparation");
				break;
		}
	}
}

public readonly record struct NativeWalletAcknowledgement(long Sequence, Guid Transaction, NativeWalletAckOutcome Outcome)
{
	public NativeWalletAcknowledgement(long sequence, Guid transaction, bool saved)
		: this(sequence, transaction, saved ? NativeWalletAckOutcome.WithdrawSaved : NativeWalletAckOutcome.Rejected) { }

	public bool Saved => Outcome is NativeWalletAckOutcome.WithdrawSaved or NativeWalletAckOutcome.RefundSaved or NativeWalletAckOutcome.RefundGroundFallback;
	public bool IsRefund => Outcome is NativeWalletAckOutcome.RefundSaved or NativeWalletAckOutcome.RefundGroundFallback or NativeWalletAckOutcome.RefundRejected;
	public bool GroundFallback => Outcome == NativeWalletAckOutcome.RefundGroundFallback;

	public void Write(BinaryWriter writer)
	{
		Validate();
		writer.Write(Sequence);
		writer.Write(Transaction.ToByteArray());
		writer.Write((byte)Outcome);
	}

	public static NativeWalletAcknowledgement Read(BinaryReader reader)
	{
		long sequence = reader.ReadInt64();
		Guid transaction = Protocol.Guid(reader);
		byte raw = reader.ReadByte();
		if (raw > (byte)NativeWalletAckOutcome.RefundRejected) throw new InvalidDataException("native wallet ack outcome");
		var value = new NativeWalletAcknowledgement(sequence, transaction, (NativeWalletAckOutcome)raw);
		value.Validate();
		return value;
	}

	private void Validate()
	{
		if (!Enum.IsDefined(Outcome) || Sequence <= 0 || Transaction == Guid.Empty)
			throw new InvalidDataException("native wallet identity");
	}
}

public enum WalletEscrowStage : byte
{
	Proposed = 1,
	Active = 2,
	Refunding = 3,
	GroundCredit = 4,
	Settled = 5,
}

public readonly record struct WalletEscrowRecord(
	Guid Transaction,
	Guid Owner,
	long Sequence,
	ulong Revision,
	long Deposit,
	long CarriedDeposit,
	long BankDeposit,
	long Balance,
	ulong Hash,
	ulong CoinHash,
	Guid Wand,
	WalletEscrowStage Stage)
{
	public void Validate(long maxSequence)
	{
		if (!Enum.IsDefined(Stage) || Transaction == Guid.Empty || Owner == Guid.Empty ||
			Sequence <= 0 || Sequence > maxSequence || Revision == 0 ||
			Deposit <= 0 || CarriedDeposit < 0 || BankDeposit < 0 || checked(CarriedDeposit + BankDeposit) != Deposit ||
			Balance < 0)
			throw new InvalidDataException("wallet escrow record");
	}
}

public sealed record WalletJournalSnapshot(
	Guid World,
	long Sequence,
	IReadOnlyList<WalletEscrowRecord> Records,
	IReadOnlyList<(Guid Owner, long Copper)> Credits,
	IReadOnlyDictionary<Guid, long> Spending,
	Guid SaveGeneration = default,
	bool HasPreviousSaveGeneration = false,
	Guid PreviousSaveGeneration = default)
{
	public static WalletJournalSnapshot Empty(Guid world, Guid saveGeneration = default) =>
		new(world, 0, Array.Empty<WalletEscrowRecord>(), Array.Empty<(Guid, long)>(), new Dictionary<Guid, long>(), saveGeneration);
}

/// <summary>
/// Atomic write-ahead journal paired with the world file so an abnormal server termination between a saved
/// client withdrawal and the next world save neither evaporates nor duplicates escrowed copper on reopen.
/// </summary>
public static class WalletEscrowJournal
{
	private const uint Magic = 0x3147574E; // NWG1
	private const ushort Format = 2;
	public const int MaxRetainedSettled = 512;
	private const int MaxRecords = 4096;
	private static readonly uint[] CrcTable = BuildCrcTable();
	private static readonly object Sync = new();

	public static string PathForWorld(string worldPath, Guid worldId)
	{
		if (worldId == Guid.Empty || string.IsNullOrWhiteSpace(worldPath) || !Path.IsPathFullyQualified(worldPath))
			return null;
		string full = Path.GetFullPath(worldPath);
		string dir = Path.GetDirectoryName(full);
		return string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, ModIdentity.ModName, "GoldWallet", worldId.ToString("N") + ".wallet");
	}

	public static byte[] Encode(WalletJournalSnapshot snapshot)
	{
		if (snapshot == null || snapshot.World == Guid.Empty || snapshot.Sequence < 0 ||
			(!snapshot.HasPreviousSaveGeneration && snapshot.PreviousSaveGeneration != Guid.Empty) ||
			snapshot.Records.Count > MaxRecords || snapshot.Credits.Count > MaxRecords || snapshot.Spending.Count > MaxRecords)
			throw new InvalidDataException("wallet journal header");

		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream, Protocol.Utf8, leaveOpen: true);
		writer.Write(Magic);
		writer.Write(Format);
		writer.Write(snapshot.World.ToByteArray());
		writer.Write(snapshot.SaveGeneration.ToByteArray());
		writer.Write(snapshot.HasPreviousSaveGeneration);
		writer.Write((snapshot.HasPreviousSaveGeneration ? snapshot.PreviousSaveGeneration : Guid.Empty).ToByteArray());
		writer.Write(snapshot.Sequence);

		var orderedRecords = snapshot.Records.OrderBy(r => r.Sequence).ThenBy(r => r.Transaction).ToArray();
		writer.Write(orderedRecords.Length);
		var seenTransactions = new HashSet<Guid>();
		foreach (var r in orderedRecords) {
			r.Validate(snapshot.Sequence);
			if (!seenTransactions.Add(r.Transaction))
				throw new InvalidDataException("duplicate wallet escrow transaction");
			writer.Write(r.Transaction.ToByteArray());
			writer.Write(r.Owner.ToByteArray());
			writer.Write(r.Sequence);
			writer.Write(r.Revision);
			writer.Write(r.Deposit);
			writer.Write(r.CarriedDeposit);
			writer.Write(r.BankDeposit);
			writer.Write(r.Balance);
			writer.Write(r.Hash);
			writer.Write(r.CoinHash);
			writer.Write(r.Wand.ToByteArray());
			writer.Write((byte)r.Stage);
		}

		writer.Write(snapshot.Credits.Count);
		foreach (var (owner, copper) in snapshot.Credits) {
			if (owner == Guid.Empty || copper <= 0) throw new InvalidDataException("wallet journal credit");
			writer.Write(owner.ToByteArray());
			writer.Write(copper);
		}

		var orderedSpending = snapshot.Spending.OrderBy(p => p.Key).ToArray();
		writer.Write(orderedSpending.Length);
		foreach (var (owner, gold) in orderedSpending) {
			if (owner == Guid.Empty || gold < 0) throw new InvalidDataException("wallet journal spending");
			writer.Write(owner.ToByteArray());
			writer.Write(gold);
		}

		uint crc = ComputeCrc(stream.GetBuffer().AsSpan(0, (int)stream.Length));
		writer.Write(crc);
		return stream.ToArray();
	}

	public static WalletJournalSnapshot Decode(ReadOnlySpan<byte> bytes, Guid expectedWorld = default)
	{
		if (bytes.Length < sizeof(uint) + sizeof(ushort) + 16 * 3 + 1 + sizeof(long) + sizeof(int) * 3 + sizeof(uint))
			throw new InvalidDataException("truncated wallet journal");
		int bodyLen = bytes.Length - sizeof(uint);
		if (ComputeCrc(bytes[..bodyLen]) != BinaryPrimitives.ReadUInt32LittleEndian(bytes[bodyLen..]))
			throw new InvalidDataException("wallet journal crc mismatch");

		using var stream = new MemoryStream(bytes[..bodyLen].ToArray(), writable: false);
		using var reader = new BinaryReader(stream, Protocol.Utf8);
		if (reader.ReadUInt32() != Magic || reader.ReadUInt16() != Format)
			throw new InvalidDataException("wallet journal format");
		Guid world = Protocol.Guid(reader);
		if (world == Guid.Empty || expectedWorld != Guid.Empty && world != expectedWorld)
			throw new InvalidDataException("wallet journal world mismatch");
		Guid saveGeneration = Protocol.Guid(reader);
		bool hasPreviousSaveGeneration = reader.ReadBoolean();
		Guid previousSaveGeneration = Protocol.Guid(reader);
		if (!hasPreviousSaveGeneration && previousSaveGeneration != Guid.Empty)
			throw new InvalidDataException("wallet journal previous generation");
		long sequence = reader.ReadInt64();
		if (sequence < 0) throw new InvalidDataException("wallet journal sequence");

		int recordCount = reader.ReadInt32();
		if (recordCount is < 0 or > MaxRecords) throw new InvalidDataException("wallet journal record count");
		var records = new WalletEscrowRecord[recordCount];
		var seen = new HashSet<Guid>();
		for (int i = 0; i < recordCount; i++) {
			var r = new WalletEscrowRecord(
				Protocol.Guid(reader),
				Protocol.Guid(reader),
				reader.ReadInt64(),
				reader.ReadUInt64(),
				reader.ReadInt64(),
				reader.ReadInt64(),
				reader.ReadInt64(),
				reader.ReadInt64(),
				reader.ReadUInt64(),
				reader.ReadUInt64(),
				Protocol.Guid(reader),
				(WalletEscrowStage)reader.ReadByte());
			r.Validate(sequence);
			if (!seen.Add(r.Transaction)) throw new InvalidDataException("duplicate wallet escrow transaction");
			records[i] = r;
		}

		int creditCount = reader.ReadInt32();
		if (creditCount is < 0 or > MaxRecords) throw new InvalidDataException("wallet journal credit count");
		var credits = new (Guid Owner, long Copper)[creditCount];
		for (int i = 0; i < creditCount; i++) {
			Guid owner = Protocol.Guid(reader);
			long copper = reader.ReadInt64();
			if (owner == Guid.Empty || copper <= 0) throw new InvalidDataException("wallet journal credit");
			credits[i] = (owner, copper);
		}

		int spendCount = reader.ReadInt32();
		if (spendCount is < 0 or > MaxRecords) throw new InvalidDataException("wallet journal spend count");
		var spending = new Dictionary<Guid, long>(spendCount);
		for (int i = 0; i < spendCount; i++) {
			Guid owner = Protocol.Guid(reader);
			long gold = reader.ReadInt64();
			if (owner == Guid.Empty || gold < 0 || !spending.TryAdd(owner, gold))
				throw new InvalidDataException("wallet journal spending");
		}

		Protocol.End(reader);
		return new WalletJournalSnapshot(world, sequence, records, credits, spending,
			saveGeneration, hasPreviousSaveGeneration, previousSaveGeneration);
	}

	public static void WriteAtomic(string path, WalletJournalSnapshot snapshot)
	{
		if (string.IsNullOrEmpty(path)) return;
		byte[] bytes = Encode(snapshot);
		lock (Sync) {
			string dir = Path.GetDirectoryName(path);
			if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
			string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
			try {
				using var gate = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
				using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
					output.Write(bytes);
					output.Flush(flushToDisk: true);
				}
				File.Move(temp, path, overwrite: true);
			}
			finally {
				if (File.Exists(temp)) {
					try { File.Delete(temp); }
					catch (IOException) { }
					catch (UnauthorizedAccessException) { }
				}
			}
		}
	}

	public static bool TryRead(string path, Guid expectedWorld, out WalletJournalSnapshot snapshot)
	{
		snapshot = null;
		if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
		lock (Sync) {
			byte[] bytes = File.ReadAllBytes(path);
			snapshot = Decode(bytes, expectedWorld);
			return true;
		}
	}

	/// <summary>
	/// Returns true only when <paramref name="journal"/> was recorded on top of the exact completed world save
	/// generation in <paramref name="worldSaved"/> (or its in-flight predecessor during an interrupted background save).
	/// </summary>
	public static bool MatchesWorldSave(WalletJournalSnapshot worldSaved, WalletJournalSnapshot journal)
	{
		if (worldSaved == null || journal == null) return false;
		if (worldSaved.World != Guid.Empty && journal.World != worldSaved.World) return false;
		if (worldSaved.SaveGeneration == journal.SaveGeneration) return true;
		return journal.HasPreviousSaveGeneration && worldSaved.SaveGeneration == journal.PreviousSaveGeneration;
	}

	/// <summary>
	/// Reconciles the world's saved tag state with a newer write-ahead journal after an abnormal server stop,
	/// while isolating stale future journals if the world file was overwritten with an older backup.
	/// </summary>
	public static WalletJournalSnapshot Reconcile(WalletJournalSnapshot worldSaved, WalletJournalSnapshot journal)
	{
		if (worldSaved == null) throw new ArgumentNullException(nameof(worldSaved));
		if (journal == null) return TrimSettled(worldSaved with { HasPreviousSaveGeneration = false, PreviousSaveGeneration = Guid.Empty });
		if (worldSaved.World != Guid.Empty && journal.World != worldSaved.World)
			throw new InvalidDataException("wallet journal world mismatch");
		if (!MatchesWorldSave(worldSaved, journal))
			return TrimSettled(worldSaved with { HasPreviousSaveGeneration = false, PreviousSaveGeneration = Guid.Empty });

		Guid world = worldSaved.World != Guid.Empty ? worldSaved.World : journal.World;
		long sequence = Math.Max(worldSaved.Sequence, journal.Sequence);

		var byTx = new Dictionary<Guid, WalletEscrowRecord>();
		foreach (var r in worldSaved.Records) byTx[r.Transaction] = r;
		foreach (var r in journal.Records) {
			if (!byTx.TryGetValue(r.Transaction, out var existing) || IsNewer(r, existing))
				byTx[r.Transaction] = r;
		}

		// Each owner can hold at most one unsettled account (the highest-sequence one); older superseded entries settle.
		var unsettledByOwner = new Dictionary<Guid, WalletEscrowRecord>();
		foreach (var r in byTx.Values.Where(r => r.Stage != WalletEscrowStage.Settled && r.Stage != WalletEscrowStage.GroundCredit)) {
			if (!unsettledByOwner.TryGetValue(r.Owner, out var prev) || r.Sequence > prev.Sequence)
				unsettledByOwner[r.Owner] = r;
		}

		var finalRecords = new List<WalletEscrowRecord>(byTx.Count);
		foreach (var r in byTx.Values.OrderBy(r => r.Sequence)) {
			if (r.Stage is WalletEscrowStage.Settled or WalletEscrowStage.GroundCredit) {
				finalRecords.Add(r);
			}
			else if (unsettledByOwner.TryGetValue(r.Owner, out var winner) && winner.Transaction == r.Transaction) {
				finalRecords.Add(r);
			}
			else {
				finalRecords.Add(r with { Stage = WalletEscrowStage.Settled, Balance = 0, Revision = r.Revision + 1 });
			}
		}

		// If the journal progressed beyond the world save, journal.Credits reflects post-save ground credit state;
		// plus any GroundCredit stage record not yet materialized in worldSaved.
		bool journalNewer = journal.Sequence > worldSaved.Sequence ||
			journal.Records.Any(jr => !worldSaved.Records.Any(wr => wr.Transaction == jr.Transaction && wr.Stage == jr.Stage && wr.Revision >= jr.Revision));
		var credits = (journalNewer ? journal.Credits : worldSaved.Credits).ToList();

		var spending = new Dictionary<Guid, long>(worldSaved.Spending);
		foreach (var (owner, gold) in journal.Spending)
			spending[owner] = Math.Max(spending.GetValueOrDefault(owner), gold);

		return TrimSettled(new WalletJournalSnapshot(world, sequence, finalRecords, credits, spending,
			worldSaved.SaveGeneration, HasPreviousSaveGeneration: false, PreviousSaveGeneration: Guid.Empty));
	}

	public static WalletJournalSnapshot TrimSettled(WalletJournalSnapshot snapshot)
	{
		var settled = snapshot.Records.Where(r => r.Stage == WalletEscrowStage.Settled).OrderBy(r => r.Sequence).ToArray();
		if (settled.Length <= MaxRetainedSettled) return snapshot;
		var drop = settled.Take(settled.Length - MaxRetainedSettled).Select(r => r.Transaction).ToHashSet();
		var kept = snapshot.Records.Where(r => !drop.Contains(r.Transaction)).ToArray();
		return snapshot with { Records = kept };
	}

	private static bool IsNewer(WalletEscrowRecord candidate, WalletEscrowRecord baseline) =>
		candidate.Stage != baseline.Stage ? candidate.Stage > baseline.Stage :
		candidate.Revision != baseline.Revision ? candidate.Revision > baseline.Revision :
		candidate.Balance < baseline.Balance;

	private static uint[] BuildCrcTable()
	{
		var values = new uint[256];
		for (uint n = 0; n < values.Length; n++) {
			uint v = n;
			for (int i = 0; i < 8; i++)
				v = (v >> 1) ^ ((v & 1) == 0 ? 0u : 0xEDB88320u);
			values[n] = v;
		}
		return values;
	}

	private static uint ComputeCrc(ReadOnlySpan<byte> data)
	{
		uint crc = uint.MaxValue;
		foreach (byte b in data)
			crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
		return ~crc;
	}
}

/// <summary>Portable character-side wallet receipt table distinguishing active escrows from settled transactions.</summary>
public sealed class RoleWalletLedger
{
	private readonly Dictionary<Guid, HashSet<Guid>> _escrowed = new();
	private readonly Dictionary<Guid, HashSet<Guid>> _settled = new();

	public IReadOnlyCollection<Guid> Escrowed(Guid world) =>
		_escrowed.TryGetValue(world, out var set) ? set : Array.Empty<Guid>();

	public IReadOnlyCollection<Guid> Settled(Guid world) =>
		_settled.TryGetValue(world, out var set) ? set : Array.Empty<Guid>();

	public int TotalRecordedCount(Guid world) => Escrowed(world).Count + Settled(world).Count;

	public bool IsEscrowed(Guid world, Guid transaction) =>
		_escrowed.TryGetValue(world, out var set) && set.Contains(transaction);

	public bool IsSettled(Guid world, Guid transaction) =>
		_settled.TryGetValue(world, out var set) && set.Contains(transaction);

	public bool HasSeen(Guid world, Guid transaction) =>
		IsEscrowed(world, transaction) || IsSettled(world, transaction);

	public void RecordWithdraw(Guid world, Guid transaction)
	{
		if (world == Guid.Empty || transaction == Guid.Empty) throw new ArgumentException("Invalid wallet identity.");
		if (IsSettled(world, transaction)) throw new InvalidOperationException("Cannot re-escrow a settled transaction.");
		For(_escrowed, world).Add(transaction);
	}

	public void RollbackWithdraw(Guid world, Guid transaction)
	{
		if (_escrowed.TryGetValue(world, out var set)) set.Remove(transaction);
	}

	public void RecordSettled(Guid world, Guid transaction)
	{
		if (world == Guid.Empty || transaction == Guid.Empty) throw new ArgumentException("Invalid wallet identity.");
		if (_escrowed.TryGetValue(world, out var escrowed)) escrowed.Remove(transaction);
		var settled = For(_settled, world);
		settled.Add(transaction);
	}

	public void RollbackSettled(Guid world, Guid transaction, bool wasEscrowed)
	{
		if (_settled.TryGetValue(world, out var settled)) settled.Remove(transaction);
		if (wasEscrowed) For(_escrowed, world).Add(transaction);
	}

	public void Clear()
	{
		_escrowed.Clear();
		_settled.Clear();
	}

	public IEnumerable<(Guid World, Guid[] Escrowed, Guid[] Settled)> Export()
	{
		foreach (Guid world in _escrowed.Keys.Union(_settled.Keys).OrderBy(id => id)) {
			Guid[] esc = Escrowed(world).OrderBy(id => id).ToArray();
			Guid[] set = Settled(world).OrderBy(id => id).ToArray();
			if (esc.Length > 0 || set.Length > 0)
				yield return (world, esc, set);
		}
	}

	public void Import(Guid world, IEnumerable<Guid> escrowed, IEnumerable<Guid> settled)
	{
		if (world == Guid.Empty) throw new InvalidDataException("wallet receipt world");
		var set = For(_settled, world);
		foreach (Guid id in settled) {
			if (id == Guid.Empty) throw new InvalidDataException("wallet settled transaction");
			set.Add(id);
		}
		var esc = For(_escrowed, world);
		foreach (Guid id in escrowed) {
			if (id == Guid.Empty) throw new InvalidDataException("wallet escrowed transaction");
			if (!set.Contains(id)) esc.Add(id);
		}
	}

	private static HashSet<Guid> For(Dictionary<Guid, HashSet<Guid>> map, Guid world)
	{
		if (!map.TryGetValue(world, out var set)) map[world] = set = new();
		return set;
	}
}
