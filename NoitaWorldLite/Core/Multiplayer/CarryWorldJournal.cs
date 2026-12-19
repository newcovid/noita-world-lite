using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>The source's graph and replay exclusions commit in one small atomic file, independently of terrain saves.</summary>
public static class CarryWorldJournal
{
	public sealed record Entry(EntityTransferAuthority.State State, Guid[] Acquired);
	public const int MaxAcquired = 65536, MaxBytes = TransferPages.MaxBytes + MaxAcquired * 16 + 128;
	private const int Magic = 0x4E57434A;
	public static Entry Advance(Entry previous, EntityTransferAuthority.State state)
	{
		if (previous != null && previous.State.Record.Owner != state.Record.Owner) throw new InvalidDataException("carry journal owner changed");
		// Restored graphs and newly attached children can appear in an environment checkpoint while their write
		// is pending, too. Every retained graph needs exclusions, not just the first acquisition in its source.
		Guid[] ids = (previous?.Acquired ?? Array.Empty<Guid>()).Union(EntityTransferCodec.Decode(state.Record.Snapshot).Nodes.Select(n => n.Id)).ToArray();
		Validate(ids); return new(state, ids);
	}
	public static Entry Read(string path)
	{
		if (!File.Exists(path)) return null;
		using var file = File.OpenRead(path); using var r = new BinaryReader(file);
		if (file.Length > MaxBytes) throw new InvalidDataException("carry world journal size");
		int magic = r.ReadInt32();
		if (magic == 0x4E574D54) return new(EntityTransferAuthority.Open(path).Current, Array.Empty<Guid>());
		if (magic != Magic || r.ReadInt32() != 1) throw new InvalidDataException("carry world journal version");
		byte[] hash = r.ReadBytes(32), payload = r.ReadBytes(checked((int)(file.Length - file.Position)));
		if (!CryptographicOperations.FixedTimeEquals(hash, SHA256.HashData(payload))) throw new InvalidDataException("carry world journal checksum");
		using var input = Protocol.Reader(payload);
		var state = EntityTransferAuthority.Read(input);
		int count = input.ReadInt32();
		if (count < 0 || count > MaxAcquired || input.BaseStream.Length - input.BaseStream.Position != count * 16L) throw new InvalidDataException("carry exclusion count");
		var ids = new Guid[count]; for (int i = 0; i < count; i++) ids[i] = Protocol.Guid(input);
		Validate(ids); return new(state, ids);
	}
	private static void Validate(Guid[] ids)
	{
		if (ids.Length > MaxAcquired || ids.Contains(Guid.Empty) || ids.Distinct().Count() != ids.Length) throw new InvalidDataException("carry replay identities");
	}
	public static void Save(string path, Entry entry)
	{
		Validate(entry.Acquired);
		using var payload = new MemoryStream();
		using (var w = new BinaryWriter(payload, System.Text.Encoding.UTF8, true)) {
			EntityTransferAuthority.Write(w, entry.State); w.Write(entry.Acquired.Length); foreach (var id in entry.Acquired) w.Write(id.ToByteArray());
		}
		byte[] bytes = payload.ToArray();
		if (bytes.Length + 40 > MaxBytes) throw new InvalidDataException("carry world journal size");
		Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
		string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
		try {
			using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.WriteThrough)) {
				using var w = new BinaryWriter(output); w.Write(Magic); w.Write(1); w.Write(SHA256.HashData(bytes)); w.Write(bytes); w.Flush(); output.Flush(true);
			}
			File.Move(temp, path, true);
		}
		finally { if (File.Exists(temp)) File.Delete(temp); }
	}
}
