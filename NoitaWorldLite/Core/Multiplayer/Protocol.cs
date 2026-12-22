using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace NoitaWorld.Core.Multiplayer;

public readonly record struct WorldKey(Guid MainWorld, int Index, uint RunEpoch);
public readonly record struct WorldIdentity(Guid RunId, WorldKey Key, Guid Session);
public readonly record struct EntityKey(Guid WorldSession, int Id, uint Generation);
public enum PeerRole { SinglePlayer, Server, Client }
public enum PacketKind : byte
{
	Hello = 1, Welcome, CatalogStats, Biomes, Begin, Matter, Terrain, Commit, Applied,
	CastResult, Entities, Damage, DamageAck, Aim, TestCommand, TestReport, Reject, Recover, Probe, ProbeReply, Dig, Cosmetics,
	PickupHints, Pickup, Lore, LoreState, WandEdit, WandLayout, Throw,
	// MP S5: travel between the worlds of a run and its New Game+
	TravelStatus, Travel, Arrived, RunNotice,
	// MP S3: electricity on clients
	Sparks,
	// the pixel scenes' background images (the inside of the mountain) for clients' backdrops
	SceneBackdrops,
	Stains, StainUpload,
	// the max life each player's hearts gave, for every client; a client's acknowledgement of a receipt; the Noita effects
	// on a character and the max life its scripts set, for its client
	HeartLives, LoreAck, CharacterEffects,
	PolymorphResume, PolymorphResumeResult, Viewport, WandTrigger, CarryIdentity,
	SpellMoveResult, SpellMoveFinish, SpellMoveFinished, OwnerCast, GroundClear,
	PerkUse, PerkUseResult, PerkUseFinish, PerkUseFinished, PerkMotion, ReservedPerkToggle, PerkCharacter, PerkFlight,
	PerkVitalityUpload, PerkVitalitySync, PerkVitalityTrigger, ReservedPerkShopRequest, ReservedPerkShopReply,
	PerkSatiety = 68,
	EntitySpriteFlash = 69, EntitySpriteStains, MatterFlight, PortalFlash, MinaAppearance, BiomeAtmosphere, WandShotFlash,
	FungalProfiles, FungalProfilesApplied, FungalIcon, FungalCue, ImportantNotice, WandPickupFx, SpellRefreshPickup,
	LateSprites, LateSpriteHits, NativeWalletPrepare, NativeWalletAck, RuntimeImages, ProjectionPreparation, KickPose, NativeLoopDelta,
	PotionToClient, PotionToServer,
	PotionThrowToClient, PotionThrowToServer,
	PotionStorageToClient, PotionStorageToServer,
	MagicCoreToClient, MagicCoreToServer, NativeFood,
	CastAttemptResult, CastEntityBindings, CastCheckpoint, CastCheckpointRequest, CastRecoilCheck, PredictionTerrain, CastFeedback, CastFlightEnds,
	CastMatterReceipt,
	CastIsland = CastMatterReceipt + 1, IslandApplied = CastMatterReceipt + 2,
	CastActorSample = CastMatterReceipt + 3,
	CastTrajectorySample = CastMatterReceipt + 4,
	CastViewports = CastMatterReceipt + 5, CastScriptState = CastMatterReceipt + 6, CastHandleException = CastMatterReceipt + 7,
	MatterCursor = CastMatterReceipt + 8, ProjectileOrder = CastMatterReceipt + 9,
	CastObserverMotion = CastMatterReceipt + 10,
	CastOwnerGround = CastMatterReceipt + 11,
	OwnerPosition = CastMatterReceipt + 12,
	OwnerMovementEpoch = CastMatterReceipt + 13,
	CastMatterFrontier = CastMatterReceipt + 14,
	BlastWandDig = CastMatterReceipt + 15,
	TileBreakSounds = CastMatterReceipt + 16,
	GroundWandToServer, GroundWandToClient, CastOwnerGroundReply, HookPull,
	BossSummonToServer, BossSummonToClient,
	TabletThrowToServer, TabletThrowToClient, DpsCredit,
	PerkPouchAction, PerkPouchResult,
}

public readonly record struct Packet(PacketKind Kind, uint Stream, uint Sequence, byte[] Body, Guid WorldSession = default, uint RunEpoch = 0);

/// <summary>
/// Bounded stream messages; tML adds at most five envelope bytes. Chunk encodings beyond one packet use
/// <see cref="ProjectionPreparation"/> before the ordinary batch commits them.
/// </summary>
public static class Protocol
{
	public const ushort Version = 256;
	public const int MaxPacket = 32 * 1024 - 5, Header = 33, MaxBody = MaxPacket - Header;
	public const int SequenceOffset = sizeof(ushort) + sizeof(byte) + sizeof(uint);
	private const int CompressedBody = 1 << 15, CompressFrom = 1024;
	/// <summary>A world's side in tiles: Terraria's tile store is 16-bit a side (the sky at the x4 scale is 9200×7200).</summary>
	public const int MinWorldWidth = 200, MinWorldHeight = 150, MaxWorldSide = ushort.MaxValue;
	internal static readonly UTF8Encoding Utf8 = new(false, true);

	public static bool ToServer(PacketKind kind) => kind is PacketKind.Hello or PacketKind.Applied
		or PacketKind.DamageAck or PacketKind.Aim or PacketKind.TestReport or PacketKind.Recover or PacketKind.Probe or PacketKind.Dig
		or PacketKind.Pickup or PacketKind.LoreState or PacketKind.WandEdit or PacketKind.Throw or PacketKind.Arrived or PacketKind.StainUpload or PacketKind.LoreAck or PacketKind.PolymorphResume or PacketKind.Viewport or PacketKind.WandTrigger or PacketKind.CarryIdentity or PacketKind.SpellMoveFinish or PacketKind.OwnerCast
		or PacketKind.PerkUse or PacketKind.PerkUseFinish or PacketKind.PerkMotion or PacketKind.PerkCharacter
		or PacketKind.PerkVitalityUpload or PacketKind.PerkVitalityTrigger or PacketKind.NativeFood
		or PacketKind.FungalProfilesApplied or PacketKind.NativeWalletAck or PacketKind.PotionToServer or PacketKind.PotionThrowToServer or PacketKind.PotionStorageToServer or PacketKind.MagicCoreToServer
		or PacketKind.CastCheckpointRequest or PacketKind.CastRecoilCheck or PacketKind.IslandApplied or PacketKind.CastOwnerGround or PacketKind.OwnerPosition
		or PacketKind.CastMatterFrontier or PacketKind.BlastWandDig or PacketKind.GroundWandToServer or PacketKind.BossSummonToServer
		or PacketKind.TabletThrowToServer or PacketKind.PerkPouchAction;

	/// <summary>Kinds a client reads before it has a stream (in the loading screen between worlds).</summary>
	public static bool Sessionless(PacketKind kind) => kind == PacketKind.TravelStatus;

	public static void Direction(PacketKind kind, PeerRole receiver, int sender)
	{
		if (!Enum.IsDefined(kind) || receiver == PeerRole.SinglePlayer ||
			(receiver == PeerRole.Server ? sender is < 0 or >= 255 || !ToServer(kind) : sender != 256 || ToServer(kind)))
			throw new InvalidDataException("packet direction or sender");
	}

	[ThreadStatic] private static MemoryStream _encodeStream;

	public static void WriteGuid(BinaryWriter w, Guid value)
	{
		Span<byte> bytes = stackalloc byte[16];
		value.TryWriteBytes(bytes);
		w.Write(bytes);
	}

	public static byte[] Encode(PacketKind kind, uint stream, uint sequence, Action<BinaryWriter> body, WorldIdentity? world = null)
	{
		var ms = _encodeStream;
		if (ms != null) {
			_encodeStream = null;
			ms.SetLength(0);
		}
		else {
			ms = new MemoryStream(1024);
		}
		try {
			using var w = new BinaryWriter(ms, Utf8, true);
			w.Write(Version); w.Write((byte)kind); w.Write(stream); w.Write(sequence);
			WriteGuid(w, world?.Session ?? System.Guid.Empty); w.Write(world?.Key.RunEpoch ?? 0); w.Write((ushort)0);
			body(w);
			if (ms.Length > MaxPacket) throw new InvalidDataException("packet limit");
			int length = (int)ms.Length - Header;
			if (length >= CompressFrom && PacksBody(kind) && TryPackBody(ms.GetBuffer().AsSpan(0, (int)ms.Length)) is { } packed)
				return packed;
			ms.Position = Header - 2;
			w.Write((ushort)length);
			return ms.ToArray();
		}
		finally {
			if (ms.Capacity <= 65536) {
				ms.SetLength(0);
				_encodeStream = ms;
			}
		}
	}

	public static Packet Decode(BinaryReader r, int available)
	{
		if (available < Header || available > MaxPacket) throw new InvalidDataException("packet length");
		if (r.ReadUInt16() != Version) throw new InvalidDataException("protocol version");
		var kind = (PacketKind)r.ReadByte();
		if (!Enum.IsDefined(kind)) throw new InvalidDataException("packet kind");
		uint stream = r.ReadUInt32(), sequence = r.ReadUInt32();
		Guid session = Guid(r); uint epoch = r.ReadUInt32();
		int flags = r.ReadUInt16();
		bool packed = (flags & CompressedBody) != 0;
		int length = flags & ~CompressedBody;
		if (length != available - Header || packed && !PacksBody(kind)) throw new InvalidDataException("body length");
		byte[] payload = Bytes(r, length);
		return new Packet(kind, stream, sequence, packed ? UnpackBody(payload) : payload, session, epoch);
	}

	// Independent envelopes keep the normal packet order and can be decoded during any join or recovery.
	private static bool PacksBody(PacketKind kind) => kind is PacketKind.Cosmetics or PacketKind.CastActorSample
		or PacketKind.CastEntityBindings or PacketKind.LateSprites;

	private static byte[] TryPackBody(ReadOnlySpan<byte> packet)
	{
		var body = packet[Header..];
		int capacity = body.Length - sizeof(ushort) - 1;
		byte[] buffer = ArrayPool<byte>.Shared.Rent(capacity);
		try {
			if (!BrotliEncoder.TryCompress(body, buffer.AsSpan(0, capacity), out int count, quality: 1, window: 16))
				return null;
			int length = sizeof(ushort) + count;
			var packed = GC.AllocateUninitializedArray<byte>(Header + length);
			packet[..Header].CopyTo(packed);
			BinaryPrimitives.WriteUInt16LittleEndian(packed.AsSpan(Header - 2), (ushort)(CompressedBody | length));
			BinaryPrimitives.WriteUInt16LittleEndian(packed.AsSpan(Header), (ushort)body.Length);
			buffer.AsSpan(0, count).CopyTo(packed.AsSpan(Header + sizeof(ushort)));
			return packed;
		}
		finally { ArrayPool<byte>.Shared.Return(buffer); }
	}

	private static byte[] UnpackBody(ReadOnlySpan<byte> body)
	{
		if (body.Length <= sizeof(ushort)) throw new InvalidDataException("compressed body header");
		int length = BinaryPrimitives.ReadUInt16LittleEndian(body);
		if (length is < CompressFrom or > MaxBody || length <= body.Length)
			throw new InvalidDataException("compressed body length");
		var payload = GC.AllocateUninitializedArray<byte>(length);
		using var decoder = new BrotliDecoder();
		var compressed = body[sizeof(ushort)..];
		if (decoder.Decompress(compressed, payload, out int consumed, out int written) != OperationStatus.Done ||
			consumed != compressed.Length || written != length)
			throw new InvalidDataException("compressed body data");
		return payload;
	}

	public static BinaryReader Reader(byte[] body) => new(new MemoryStream(body, false), Utf8);
	public static void End(BinaryReader r)
	{
		if (r.BaseStream.Position != r.BaseStream.Length) throw new InvalidDataException("trailing payload");
	}
	public static byte[] Bytes(BinaryReader r, int count)
	{
		if (count < 0 || count > MaxBody || count > r.BaseStream.Length - r.BaseStream.Position)
			throw new InvalidDataException("truncated payload");
		return r.ReadBytes(count);
	}
	public static void Text(BinaryWriter w, string s, int max = 512)
	{
		s ??= "";
		int maxPossible = Utf8.GetMaxByteCount(s.Length);
		if (maxPossible <= 512) {
			Span<byte> buf = stackalloc byte[512];
			int len = Utf8.GetBytes(s.AsSpan(), buf);
			if (len > max) throw new InvalidDataException("text limit");
			w.Write((ushort)len);
			w.Write(buf[..len]);
			return;
		}
		byte[] b = Utf8.GetBytes(s);
		if (b.Length > max) throw new InvalidDataException("text limit");
		w.Write((ushort)b.Length); w.Write(b);
	}
	public static string Text(BinaryReader r, int max = 512)
	{
		int n = r.ReadUInt16();
		if (n > max) throw new InvalidDataException("text limit");
		if (n == 0) return "";
		if (n > MaxBody || n > r.BaseStream.Length - r.BaseStream.Position)
			throw new InvalidDataException("truncated payload");
		if (n <= 512) {
			Span<byte> buf = stackalloc byte[512];
			Span<byte> slice = buf[..n];
			if (r.Read(slice) != n) throw new InvalidDataException("truncated payload");
			return Utf8.GetString(slice);
		}
		return Utf8.GetString(Bytes(r, n));
	}
	public static Guid Guid(BinaryReader r)
	{
		if (16 > r.BaseStream.Length - r.BaseStream.Position)
			throw new InvalidDataException("truncated payload");
		Span<byte> bytes = stackalloc byte[16];
		if (r.Read(bytes) != 16)
			throw new InvalidDataException("truncated payload");
		return new Guid(bytes);
	}
	public static float Finite(BinaryReader r, float max = 2_000_000)
	{
		float v = r.ReadSingle();
		if (!float.IsFinite(v) || Math.Abs(v) > max) throw new InvalidDataException("nonfinite or excessive coordinate");
		return v;
	}
	public static uint Next(uint sequence) => sequence < uint.MaxValue - 1 ? sequence + 1 : throw new InvalidDataException("stream exhausted");
	public static ulong Hash(ReadOnlySpan<byte> bytes, ulong hash = NoitaHashing.Fnv64OffsetBasis) =>
		NoitaHashing.Fnv1a64Step(hash, bytes);
}

/// <summary>A connection owns its stream; player slot claims in a payload never select the actor.</summary>
public sealed class StreamGuard(int sender, uint stream, uint actorSession, WorldIdentity world)
{
	public int Sender { get; } = sender;
	public uint Stream { get; } = stream != 0 ? stream : throw new ArgumentException("zero stream");
	public uint ActorSession { get; } = actorSession != 0 ? actorSession : throw new ArgumentException("zero actor session");
	public WorldIdentity World { get; } = world;
	public uint Received { get; private set; }
	public bool Ready { get; set; }
	public bool Matches(Packet packet) => packet.Stream == Stream && packet.WorldSession == World.Session && packet.RunEpoch == World.Key.RunEpoch;

	public bool Accept(Packet packet, int actualSender, WorldIdentity current)
	{
		if (actualSender != Sender || !Matches(packet) || current != World || packet.Sequence == 0)
			throw new InvalidDataException("stream identity");
		if (packet.Sequence <= Received) return false;
		if (packet.Sequence != Protocol.Next(Received)) throw new InvalidDataException("stream sequence gap");
		Received = packet.Sequence;
		return true;
	}
}
