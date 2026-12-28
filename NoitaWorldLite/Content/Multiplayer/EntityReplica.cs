using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Rendering;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>
/// What clients see of the server's Noita entities (MP S3): creatures, props, pickups, projectiles, bodies, ropes. The
/// server records what its entity drawing would put on the screen (<see cref="PartRecorder"/>) for the entities around
/// each player and sends only what changed since that client's last frame (<see cref="EntityDeltaTracker"/>), within the
/// traffic budget. A client draws the pieces as they are, moving each between its last two frames; no entity factory,
/// scripts, collision or death callbacks run there. Pictures the server made at run time (ground falling as a body) go
/// once with their pixels. A cosmetic particle or sprite emitter goes as its numbers, and the client runs it at the entity
/// (<see cref="ParticleEmission"/>, <see cref="SpriteEmission"/>). The client's player stands on the pieces of dynamic
/// rigid bodies (<see cref="SolidBoxesNear"/>) where they are shown.
/// </summary>
public sealed partial class EntityReplica : ModSystem
{
	private sealed class Remote
	{
		public EntityLook Prev, Cur;
		/// <summary>The server tick of the frame <see cref="Cur"/> came in.</summary>
		public uint Tick;
		public long At;
		public LightBlinkPlayback Blink;
		public LightBlinkPhase BlinkPhase;
		public uint FirstTick, FlashTick, FlashFirstFrame;
		public int FlashAge;
		public SpriteHitColor FlashColor;
		public ReceivedStain[] Stains = Array.Empty<ReceivedStain>();

		public SpriteHitColor CurrentFlash(uint now) =>
			unchecked(now - FlashFirstFrame) < EntitySpriteFlashBatch.Lifetime - FlashAge ? FlashColor : SpriteHitColor.None;
		/// <summary>The pieces and emitter origin shown this update (drawn, lit and stood on), and the pieces the update before.</summary>
		public int Id;
		private DrawPart[] _shown;
		public DrawPart[] Shown
		{
			get => _shown;
			set {
				_shown = value;
				UpdateNormalBodyIndex(Id, value);
			}
		}
		public DrawPart[] Before;
		public Vector2 Origin;
		public float Rotation;
		public bool ColourPresented;
		/// <summary>The client's own run of each emitter (<see cref="ParticleEmission"/> or <see cref="SpriteEmission"/>).</summary>
		public object[] Runs = Array.Empty<object>();
	}

	private readonly record struct ColorPart(int EntityId, Remote Entity, int PartIndex, FungalEyePose? Eye = null, LateSpriteClient.Sprite Managed = null)
	{
		public DrawPart Part => Managed?.Part ?? Entity.Shown[PartIndex];
		public float Depth => Eye?.Depth ?? Part.Depth;
		public int SortKey => Eye?.SortKey ?? Part.SortKey;
	}

	private sealed class ColorPartOrder : IComparer<ColorPart>
	{
		public int Compare(ColorPart a, ColorPart b)
		{
			int order = EntityDrawOrder.Compare(a.Depth, a.SortKey, b.Depth, b.SortKey);
			if (order != 0) return order;
			order = a.EntityId.CompareTo(b.EntityId);
			return order != 0 ? order : a.PartIndex.CompareTo(b.PartIndex);
		}
	}

	private static readonly Dictionary<int, Remote> Shown = new();
	private static readonly HashSet<int> NormalBodyIds = new();
	private static void UpdateNormalBodyIndex(int id, DrawPart[] parts)
	{
		if (id == 0) return;
		if (parts != null) {
			for (int i = 0; i < parts.Length; i++) {
				if (parts[i].Picture == DrawPictureKind.NormalBody) {
					NormalBodyIds.Add(id);
					return;
				}
			}
		}
		NormalBodyIds.Remove(id);
	}
	private static readonly List<ColorPart> ColorParts = new();
	private static readonly ColorPartOrder ColorOrder = new();
	private static readonly Dictionary<ushort, string> Images = new();
	private static readonly Dictionary<string, RuntimePixels> Runtime = new(StringComparer.Ordinal);
	private static readonly Dictionary<(string Path, bool Body), Texture2D> RuntimeTextures = new();
	private static readonly Dictionary<string, NormalImageDisplay> NormalDisplays = new(StringComparer.Ordinal);
	private static TransferPages EntityPages = new();
	private static readonly RuntimeImagePreparation PreparedImages = new();
	private const int MaxAuthoredPixelSpriteTextures = 64, MaxAuthoredPixelSpritePixels = 4 * 1024 * 1024;
	private static readonly Dictionary<string, Texture2D> AuthoredPixelSpriteTextures = new(StringComparer.Ordinal);
	private static int _authoredPixelSpritePixels;
	private static readonly Dictionary<(string, short, short, ushort, ushort), List<(int x, int y, int w, int h)>> SolidCache = new();
	private static readonly Dictionary<(string, short, short, ushort, ushort, NormalBodyVisibility), List<System.Numerics.Vector2[]>> PolygonCache = new();
	private static readonly PartRecorder Recorder = new();
	private static readonly List<(Vector2 At, int Id, EntityLook Look)> Looks = new();
	private static readonly Dictionary<string, byte[]> TickPixels = new(StringComparer.Ordinal);
	private readonly record struct PendingFlash(NpcProxy Target, uint Tick, SpriteHitColor Color);
	private static List<PendingFlash> _queuedFlashes = new(), _tickFlashes = new();
	private static uint _looksTick = uint.MaxValue, _lastTick, _poseTick = uint.MaxValue;
	private static ulong _gridRearSerial = ulong.MaxValue;
	private static ulong _frontDrawSerial = ulong.MaxValue;
	private static long _lastAt;
	private static float _interval = 33;
	public static long Frames, Deferred, ReceivedLooks;
	/// <summary>Client: emitter updates it ran, and run-time pictures it received (tests).</summary>
	public static long ClientEmitterRuns, RuntimeImagesReceived, RuntimeImagesPrepared, RuntimeImagePagesReceived, EntityPagesReceived;
	public static int PreparedImageBytes => PreparedImages.Bytes;

	/// <summary>
	/// Server: cosmetic emitters go to clients as their numbers and their particles are not sent (MP S3). Off, the server
	/// sends every particle and sprite they make with its other cosmetics (tests compare the traffic).
	/// </summary>
	public static bool ClientEmitters = true;

	public static int Visible => Shown.Count;

	/// <summary>Tests: the entities this client sees that are not projectiles (at most 255).</summary>
	public static int[] ThingIds() => Shown.Where(e => e.Value.Cur.Kind == EntityLook.Thing).Select(e => e.Key).Take(255).ToArray();

	/// <summary>Tests: every entity this client sees, with the first image it is drawn with.</summary>
	public static IEnumerable<(int Id, string Image)> Seen() =>
		Shown.Select(e => (e.Key, e.Value.Cur.Parts.FirstOrDefault(p => p.Image != null).Image ?? ""));

	/// <summary>Every entity this client sees, with its <see cref="EntityLook.Kind"/> and first drawn image.</summary>
	internal static IEnumerable<(int Id, byte Kind, string Image)> SeenWithKind() =>
		Shown.Select(e => (e.Key, e.Value.Cur.Kind, e.Value.Cur.Parts is { Length: > 0 } parts
			? parts.FirstOrDefault(p => p.Image != null).Image ?? ""
			: ""));

	/// <summary>Tests: the pieces this client shows of an entity this update (null when it shows none).</summary>
	public static DrawPart[] PiecesOf(int id) => Shown.TryGetValue(id, out Remote e) ? e.Shown : null;

	/// <summary>Tests: the server tick of the last frame, and of the frame an entity's pose came in with that pose (its first piece).</summary>
	public static uint LastFrameTick => _lastTick;
	public static (uint Tick, float X, float Y, float Rotation) Received(int id) =>
		Shown.TryGetValue(id, out Remote e) && e.Cur.Parts.Length > 0 ? (e.Tick, e.Cur.Parts[0].X, e.Cur.Parts[0].Y, e.Cur.Parts[0].Rotation) : (0, float.NaN, float.NaN, float.NaN);

	/// <summary>Tests: run-time pictures this client holds, and emitters it runs.</summary>
	public static int RuntimeHeld => Runtime.Count;
	public static int EmittersRunning => Shown.Values.Sum(e => e.Runs.Length);

	public override void Load()
	{
		if (!Main.dedServ)
			On_Main.DrawProjectiles += Draw;
	}

	public override void Unload()
	{
		if (!Main.dedServ)
			On_Main.DrawProjectiles -= Draw;
		Clear();
	}

	public static void Clear()
	{
		ParticleBodyCells.Clear();
		_particleBodyFrame = ulong.MaxValue;
		XRayVision.Clear();
		foreach (Remote remote in Shown.Values)
			ForgetStains(remote);
		Shown.Clear();
		NormalBodyIds.Clear();
		ColorParts.Clear();
		Images.Clear();
		Runtime.Clear();
		EntityPages = new(); PreparedImages.Clear();
		foreach (Texture2D t in RuntimeTextures.Values)
			Main.QueueMainThreadAction(t.Dispose);
		RuntimeTextures.Clear();
		foreach (var display in NormalDisplays.Values) display.Dispose();
		NormalDisplays.Clear();
		foreach (Texture2D t in AuthoredPixelSpriteTextures.Values)
			Main.QueueMainThreadAction(t.Dispose);
		AuthoredPixelSpriteTextures.Clear();
		_authoredPixelSpritePixels = 0;
		SolidCache.Clear();
		PolygonCache.Clear();
		Recorder.PickTier = RigidPickTier.None;
		Looks.Clear();
		TickPixels.Clear();
		StainSources.Clear();
		StainCandidates.Clear();
		_stainBinding = 0;
		_queuedFlashes.Clear();
		_tickFlashes.Clear();
		_looksTick = _poseTick = uint.MaxValue;
		_gridRearSerial = ulong.MaxValue;
		_frontDrawSerial = ulong.MaxValue;
		_lastTick = 0;
		_lastAt = 0;
	}

	// ---- server ----------------------------------------------------------------------------------------------------

	/// <summary>Every live entity's look this tick, recorded once for all peers (and the pixels of its run-time pictures).</summary>
	private static List<(Vector2 At, int Id, EntityLook Look)> LooksNow(TWorld w)
	{
		if (_looksTick == Main.GameUpdateCount)
			return Looks;
		_looksTick = (uint)Main.GameUpdateCount;
		Looks.Clear();
		TickPixels.Clear();
		var emitters = new List<EmitterSpec>();
		foreach (NoitaEntity e in w.Live) {
			if (!e.Alive || ReferenceEquals(e, FungalShiftRuntime.AttachedEye))
				continue;
			Recorder.Parts.Clear();
			Recorder.StainParts.Clear();
			emitters.Clear();
			foreach (NoitaComponent c in e.Components) {
				if (c is IEntityDrawable d && c.Enabled &&
					c is not SpriteBehaviour { MuzzleBirthForwarded: true } &&
					!(c is SpriteBehaviour { HasLateColourOwnership: true } && !c.B("fog_of_war_hole"))) {
					int first = Recorder.Parts.Count;
					Recorder.Glow = d.Glow;
					Recorder.PickTier = Cells.LooseDigging.ReplicaPickTierOf(c);
					try { d.Draw(Recorder, 1f); }
					finally { Recorder.PickTier = RigidPickTier.None; }
					float depth = d.Depth;
					for (int i = first; i < Recorder.Parts.Count; i++)
						Recorder.Parts[i] = Recorder.Parts[i] with { Depth = depth, SortKey = c.Id };
				}
				if (!ClientEmitters || emitters.Count >= EmitterSpec.MaxEmitters)
					continue;
				EmitterSpec spec = c switch {
					ParticleEmitterBehaviour p => p.Remote,
					SpriteParticleEmitterBehaviour s => s.Remote,
					_ => null,
				};
				if (spec != null)
					emitters.Add(spec);
			}
			if (Recorder.Parts.Count == 0 && emitters.Count == 0)
				continue;
			foreach (DrawPart p in Recorder.Parts)
				if (p.Image != null && RuntimeImages.Is(p.Image) && !TickPixels.ContainsKey(p.Image) && RuntimeImage.Find(p.Image)?.Encoded is { } px)
					TickPixels[p.Image] = px;
			byte kind = e.First<ProjectileBehaviour>() != null || e.Root.First<ProjectileBehaviour>() != null ? EntityLook.Projectile : EntityLook.Thing;
			Vector2 at = NoitaScale.ToWorld(e);
			if (kind == EntityLook.Thing && e is CreatureProxy creature)
				RecordStains(creature, at);
			EntityLimb? limb = e.First<IKLimbBehaviour>(includeDisabled: true)?.ReplicaLimb(Recorder.Parts);
			Looks.Add((at, e.Id, emitters.Count == 0
				? new(kind, Recorder.Parts.ToArray(), SourceClearance: e.First<FallingGround>()?.SourceClearance, Limb: limb)
				: new(kind, Recorder.Parts.ToArray(), emitters.ToArray(), at.X, at.Y, e.Rotation, e.First<FallingGround>()?.SourceClearance, limb)));
		}
		PruneStains();
		FadingLights.AppendRemoteLooks(w, Looks);
		return Looks;
	}

	private static (Vector2 Center, float HalfWidth, float HalfHeight) Interest(NetworkPeer peer) =>
		(Main.player[peer.Guard.Sender].Center, Math.Clamp(peer.ViewWidth / 2f + 640, 1200, 2600), Math.Clamp(peer.ViewHeight / 2f + 480, 800, 1800));

	internal static void QueueSpriteFlash(NpcProxy target, uint tick, SpriteHitColor color)
	{
		if (_queuedFlashes.Count < EntitySpriteFlashBatch.MaxHits)
			_queuedFlashes.Add(new(target, tick, color));
	}

	internal static void CollectSpriteFlashes()
	{
		(_queuedFlashes, _tickFlashes) = (_tickFlashes, _queuedFlashes);
		_queuedFlashes.Clear();
	}

	internal static void SendSpriteFlashes(NetworkPeer peer)
	{
		if (_tickFlashes.Count == 0)
			return;
		uint tick = Main.GameUpdateCount;
		long now = Environment.TickCount64;
		var batch = new EntitySpriteFlashBatch(tick, now);
		var (center, hx, hy) = Interest(peer);
		foreach (PendingFlash hit in _tickFlashes) {
			uint age = unchecked(tick - hit.Tick);
			if (age >= EntitySpriteFlashBatch.Lifetime || hit.Target is not { Alive: true, Npc.active: true, Npc.life: > 0 } ||
				!peer.Entities.Knows(hit.Target.Id))
				continue;
			Vector2 at = NoitaScale.ToWorld(hit.Target);
			if (Math.Abs(at.X - center.X) <= hx && Math.Abs(at.Y - center.Y) <= hy)
				batch.Hits.Add(new(hit.Target.Id, (byte)age, hit.Color));
		}
		int bytes = batch.Bytes + Protocol.Header + NetworkSession.EnvelopeBytes;
		if (batch.Hits.Count != 0 && bytes <= Math.Min(peer.Budget.Available(now), ReplicationTraffic.Server.Available(now)) - 4096)
			NetworkSession.Send(peer, PacketKind.EntitySpriteFlash, batch.Write);
	}

	/// <summary>Server: the change to what this peer sees, if the budget allows it now (else it is worked out again next time).</summary>
	public static void Send(NetworkPeer peer)
	{
		if (TWorld.Instance is not { } w)
			return;
		FlushImagePage(peer);
		if (peer.Entities.Delivery.Pending) { FlushEntityPages(peer); return; }
		var (center, hx, hy) = Interest(peer);
		float fadeX = Math.Clamp(peer.ViewWidth / 2f + 480, 1100, 2400), fadeY = Math.Clamp(peer.ViewHeight / 2f + 360, 700, 1600);
		int fadesLeft = 64;
		var now = new Dictionary<int, EntityLook>();
		var wantedImages = new HashSet<string>(StringComparer.Ordinal);
		foreach (var (at, id, look) in LooksNow(w)) {
			bool inView = Math.Abs(at.X - center.X) <= hx && Math.Abs(at.Y - center.Y) <= hy;
			if (FadingLights.IsRemoteLook(look)) {
				if (!inView || fadesLeft == 0)
					continue;
				// The detached light is still subject to both the entity and legacy cosmetic light areas of interest.
				DrawPart[] parts = look.Parts.Where(p => Math.Abs(p.X - center.X) <= fadeX && Math.Abs(p.Y - center.Y) <= fadeY)
					.Take(fadesLeft).ToArray();
				if (parts.Length > 0) {
					now[id] = look with { Parts = parts };
					fadesLeft -= parts.Length;
				}
				continue;
			}
			if ((inView || look.Parts.Any(p => (p.Picture is DrawPictureKind.Body or DrawPictureKind.NormalBody || (p.Flags & DrawPart.Solid) != 0) &&
				SolidParts.IntersectsView(p, center.X, center.Y, hx, hy)) ||
				look.Parts.Any(p => (p.Flags & DrawPart.XRay) != 0 && Math.Abs(p.X - center.X) <= hx + p.ScaleX &&
					Math.Abs(p.Y - center.Y) <= hy + p.ScaleX))) {
				if (Pictured(peer, look, wantedImages)) now[id] = look;
				else if (peer.Entities.TryLook(id, out EntityLook previous)) now[id] = previous;
			}
		}
		DiscardUnusedImages(peer, wantedImages);
		EntityFrame f = peer.Entities.Diff((uint)Main.GameUpdateCount, now);
		if (f == null)
			return;
		foreach (var (_, path) in f.Images)
			if (RuntimeImages.Is(path)) {
				if (peer.Entities.ImageTransfers.IsPrepared(path)) f.PreparedImages.Add(path);
				else f.Pixels[path] = TickPixels[path];
			}
		long start = System.Diagnostics.Stopwatch.GetTimestamp();
		List<byte[]> pages = f.Encode(EntityFrameDelivery.MaxPageBytes, peer.Entities.Ids(f));
		peer.Entities.Delivery.Stage(f, pages);
		ReplicationTraffic.LastEncodeMs += System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
		FlushEntityPages(peer);
	}

	/// <summary>Keep the previous complete look while an unknown large image is prepared on the other channel.</summary>
	private static bool Pictured(NetworkPeer peer, EntityLook look, ISet<string> wanted)
	{
		bool ready = true;
		foreach (DrawPart p in look.Parts)
			if (p.Image != null && RuntimeImages.Is(p.Image)) {
				wanted.Add(p.Image);
				if (!TickPixels.TryGetValue(p.Image, out byte[] bytes)) { ready = false; continue; }
				if (bytes.Length > RuntimeImages.InlineBytes && !peer.Entities.KnowsImage(p.Image)) {
					long start = System.Diagnostics.Stopwatch.GetTimestamp();
					ready &= peer.Entities.ImageTransfers.Request(p.Image, bytes);
					ReplicationTraffic.LastEncodeMs += System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
				}
			}
		return ready;
	}

	private static void FlushImagePage(NetworkPeer peer)
	{
		long now = Environment.TickCount64;
		peer.Entities.ImageTransfers.TrySendNext(peer.Budget.Available(now), ReplicationTraffic.Server.Available(now), 4096,
			Protocol.Header + NetworkSession.EnvelopeBytes + 1, page => {
				NetworkSession.Send(peer, PacketKind.RuntimeImages, writer => { writer.Write((byte)0); page.Write(writer); }); return true;
			});
	}

	private static void DiscardUnusedImages(NetworkPeer peer, ISet<string> wanted)
	{
		string[] unused = peer.Entities.ImageTransfers.Unused(wanted);
		if (unused.Length == 0) return;
		int bytes = Protocol.Header + NetworkSession.EnvelopeBytes + 3 + unused.Sum(path => 2 + Protocol.Utf8.GetByteCount(path));
		long now = Environment.TickCount64;
		if (bytes > Math.Min(peer.Budget.Available(now), ReplicationTraffic.Server.Available(now)) - 2048) return;
		NetworkSession.Send(peer, PacketKind.RuntimeImages, writer => {
			writer.Write((byte)1); writer.Write((ushort)unused.Length); foreach (string path in unused) Protocol.Text(writer, path, 32);
		});
		peer.Entities.ImageTransfers.Consume(unused);
	}

	private static void FlushEntityPages(NetworkPeer peer)
	{
		var delivery = peer.Entities.Delivery;
		while (delivery.Pending) {
			long start = System.Diagnostics.Stopwatch.GetTimestamp(); delivery.PrepareNextPage();
			ReplicationTraffic.LastEncodeMs += System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
			long now = Environment.TickCount64;
			if (!delivery.TrySendNext(peer.Budget.Available(now), ReplicationTraffic.Server.Available(now), 2048,
				Protocol.Header + NetworkSession.EnvelopeBytes, page => { NetworkSession.Send(peer, PacketKind.Entities, page.Write); return true; }, out EntityFrame completed)) {
				Deferred++; return;
			}
			if (completed == null) continue;
			peer.Entities.Sent(completed); peer.Entities.ImageTransfers.Consume(completed.PreparedImages);
			ReconcileSentStains(peer, completed); Frames++;
		}
	}

	// ---- client ----------------------------------------------------------------------------------------------------

	public static void ReceiveRuntimeImage(BinaryReader r)
	{
		byte operation = r.ReadByte();
		if (operation == 0) {
			TransferPages.Page page = TransferPages.Page.Read(r); Protocol.End(r);
			RuntimeImagePagesReceived++;
			if (PreparedImages.Accept(page, Environment.TickCount64)) RuntimeImagesPrepared++;
			return;
		}
		if (operation != 1) throw new InvalidDataException("runtime image operation");
		int count = r.ReadUInt16();
		if (count is < 1 or > RuntimeImagePreparation.MaxImages) throw new InvalidDataException("runtime image releases");
		var paths = new HashSet<string>(StringComparer.Ordinal);
		for (int i = 0; i < count; i++) {
			string path = Protocol.Text(r, 32);
			if (!RuntimeImages.Is(path) || !paths.Add(path)) throw new InvalidDataException("runtime image release path");
		}
		Protocol.End(r); PreparedImages.Consume(paths);
	}

	public static void Receive(BinaryReader r)
	{
		TransferPages.Page page = TransferPages.Page.Read(r);
		Protocol.End(r);
		EntityPagesReceived++;
		byte[] packed = EntityPages.Accept(page, Environment.TickCount64);
		if (packed == null) return;
		using var input = new MemoryStream(EntityFrameDelivery.Unpack(packed), false);
		using var reader = new BinaryReader(input);
		var nextImages = new Dictionary<ushort, string>(Images);
		var nextRuntime = new Dictionary<string, RuntimePixels>(Runtime, StringComparer.Ordinal);
		EntityFrame f = EntityFrame.Read(reader, nextImages, nextRuntime, PreparedImages.Ready);
		Protocol.End(reader);
		if (f.Tick < _lastTick)
			throw new InvalidDataException("entity frame order");
		foreach (var (_, path) in f.Images)
			if (!RuntimeImages.Is(path) && NoitaRuntime.Texture1x(path) is { IsLoaded: false } image) image.Wait?.Invoke();
		Images.Clear(); foreach (var pair in nextImages) Images.Add(pair.Key, pair.Value);
		Runtime.Clear(); foreach (var pair in nextRuntime) Runtime.Add(pair.Key, pair.Value);
		PreparedImages.Consume(f.PreparedImages);
		foreach (var (_, path) in f.Images) {
			if (RuntimeImages.Is(path)) {
				RuntimeImagesReceived++;
				Forget(path);
			}
		}
		foreach (string path in f.ReleasedPaths)
			Forget(path);
		long now = Environment.TickCount64;
		if (f.Tick != _lastTick) {
			if (_lastAt != 0)
				_interval = Math.Clamp(now - _lastAt, 16, 200);
			_lastAt = now;
			_lastTick = f.Tick;
		}
		foreach (var (id, received) in f.Shown) {
			EntityLook look = received;
			bool had = Shown.TryGetValue(id, out Remote e);
			bool fade = FadingLights.IsRemoteLook(look);
			int blinkSamples = 0;
			bool terminalBlink = false;
			uint blinkEnd = f.Tick;
			foreach (DrawPart part in look.Parts) {
				if (part.Picture != DrawPictureKind.BlinkingLight)
					continue;
				blinkSamples = Math.Max(blinkSamples, part.Width);
				if (part.IsTerminalBlink) {
					terminalBlink = true;
					blinkEnd = part.BlinkEnd(f.Tick);
				}
			}
			if (fade && (!had || !FadingLights.IsRemoteLook(e.Cur)))
				CastPredictionBridge.Gone(id);
			EmitterSpec[] before = had ? e.Cur.Emitters : null;
			if (ReferenceEquals(look.Emitters, EntityLook.Kept))
				look = look with { Emitters = before };
			if (had) {
				bool emitterStarted = !e.Cur.HasEmitters && look.HasEmitters;
				if (!fade && Matches(e.Cur, look)) {
					var (parts, origin, rotation) = Current(e, now);
					// The old pose has no emitter origin until the old look actually contained emitters.
					e.Prev = e.Cur with { Parts = parts, X = origin.X, Y = origin.Y, Rotation = rotation };
				}
				else
					e.Prev = look;
				e.Cur = look;
				e.At = now;
				e.Tick = f.Tick;
				// A delayed emitter can start after this update's presentation pose has already been sampled.
				if (emitterStarted) {
					e.Origin = new Vector2(look.X, look.Y);
					e.Rotation = look.Rotation;
				}
				if (fade) {
					// The terminal parts and their playback phase become visible together in Pose.
					if (!terminalBlink) e.Shown = look.Parts;
				}
			}
			else
				Shown[id] = e = new Remote { Id = id, Prev = look, Cur = look, At = now, Tick = f.Tick, FirstTick = f.Tick,
					Shown = terminalBlink || !ClientMatter.CanShow(look.SourceClearance) ? Array.Empty<DrawPart>() : look.Parts, Origin = new(look.X, look.Y), Rotation = look.Rotation };
			if (terminalBlink)
				(e.Blink ??= new()).ReceiveTerminal(blinkEnd, blinkSamples, f.Tick, Main.GameUpdateCount);
			else if (blinkSamples != 0)
				(e.Blink ??= new()).Receive(f.Tick, blinkSamples, Main.GameUpdateCount);
			else
				e.Blink = null;
			CheckStainBindings(e, look);
			Runs(e, before, f.Tick);
			ReceivedLooks++;
			if (look.Kind == EntityLook.Projectile)
				ShotReplica.ReceivedShots++;
		}
		foreach (int id in f.Gone) {
			NormalBodyIds.Remove(id);
			if (Shown.Remove(id, out Remote gone))
				ForgetStains(gone);
			CastPredictionBridge.Gone(id);
		}
		// A frame can retire an old body image after this update's pose has already been sampled.
		// Refresh affected visuals from the complete received frame while keeping their previous contact pose.
		if (f.ReleasedPaths.Count > 0 && _poseTick == Main.GameUpdateCount) {
			foreach (var (id, e) in Shown)
				if (Array.Exists(e.Shown, part => RuntimeImages.Is(part.Image) && !Runtime.ContainsKey(part.Image)))
					SamplePose(id, e, now);
		}
		_particleBodyFrame = ulong.MaxValue;
	}

	/// <summary>A run-time picture's texture and boxes (released, or about to be replaced).</summary>
	private static void Forget(string path)
	{
		if (NormalDisplays.Remove(path, out var display)) display.Dispose();
		if (RuntimeTextures.Remove((path, false), out Texture2D texture))
			Main.QueueMainThreadAction(texture.Dispose);
		if (RuntimeTextures.Remove((path, true), out Texture2D bodyTexture))
			Main.QueueMainThreadAction(bodyTexture.Dispose);
		foreach (var key in SolidCache.Keys.Where(k => k.Item1 == path).ToArray())
			SolidCache.Remove(key);
		foreach (var key in PolygonCache.Keys.Where(k => k.Item1 == path).ToArray())
			PolygonCache.Remove(key);
	}

	/// <summary>The client's run of each emitter of the entity: kept while the emitter stays the same kind, file and clock.</summary>
	private static void Runs(Remote e, EmitterSpec[] before, uint tick)
	{
		EmitterSpec[] specs = e.Cur.Emitters ?? Array.Empty<EmitterSpec>();
		if (specs.Length == 0) {
			e.Runs = Array.Empty<object>();
			return;
		}
		before ??= Array.Empty<EmitterSpec>();
		var runs = new object[specs.Length];
		for (int i = 0; i < specs.Length; i++) {
			EmitterSpec s = specs[i];
			if (i < e.Runs.Length && i < before.Length && before[i].Kind == s.Kind && before[i].File == s.File && before[i].Clock == s.Clock)
				runs[i] = e.Runs[i];
			else if (s.Kind != EmitterSpec.Sprite) {
				var run = new ParticleEmission();
				run.Join(s, (long)tick - s.Clock);
				runs[i] = run;
			}
			else
				runs[i] = new SpriteEmission();
		}
		e.Runs = runs;
	}

	internal static void ReceiveSpriteFlashes(BinaryReader reader)
	{
		EntitySpriteFlashBatch batch = EntitySpriteFlashBatch.Read(reader);
		Protocol.End(reader);
		if (!WorldReplication.HasClockSample)
			return;
		double elapsed = WorldReplication.EstimatedAge(batch.SentAt);
		foreach (EntitySpriteHit hit in batch.Hits) {
			uint tick = batch.Tick - hit.Age;
			if (!EntitySpriteFlashBatch.IsFreshOnArrival(hit.Age, elapsed) || !Shown.TryGetValue(hit.Entity, out Remote remote) ||
				remote.Cur.Kind != EntityLook.Thing || tick < remote.FirstTick ||
				(remote.FlashColor != SpriteHitColor.None && tick <= remote.FlashTick))
				continue;
			remote.FlashTick = tick;
			// The host processes network messages before advancing the world frame for this draw.
			remote.FlashFirstFrame = unchecked(Main.GameUpdateCount + 1);
			remote.FlashAge = hit.Age;
			remote.FlashColor = hit.Color;
		}
	}

	private static bool EnemySprite(string file) => file != null && file.StartsWith("data/enemies_gfx/", StringComparison.Ordinal);

	/// <summary>The same pieces with compatible sampled grids; other looks switch as one current snapshot.</summary>
	private static bool Matches(EntityLook a, EntityLook b)
	{
		if (a.Parts.Length != b.Parts.Length || a.Limb != b.Limb)
			return false;
		for (int i = 0; i < a.Parts.Length; i++)
			if (a.Parts[i].Image != b.Parts[i].Image || a.Parts[i].Picture != b.Parts[i].Picture ||
				!b.Parts[i].CanInterpolateNormalGrid(a.Parts[i]))
				return false;
		return b.Limb is not { } limb || limb.Matches(a.Parts, b.Parts);
	}

	/// <summary>Where the pieces and the emitters' origin are at <paramref name="now"/>: on the way from the previous frame to the last.</summary>
	private static (DrawPart[] Parts, Vector2 Origin, float Rotation) Current(Remote e, long now)
	{
		if (!ClientMatter.CanShow(e.Cur.SourceClearance))
			return (Array.Empty<DrawPart>(), new(e.Cur.X, e.Cur.Y), e.Cur.Rotation);
		float t = Math.Clamp((now - e.At) / _interval, 0, 1);
		var to = new Vector2(e.Cur.X, e.Cur.Y);
		if (t >= 1 || FadingLights.IsRemoteLook(e.Cur) || !Matches(e.Prev, e.Cur))
			return (e.Cur.Parts, to, e.Cur.Rotation);
		var parts = new DrawPart[e.Cur.Parts.Length];
		for (int i = 0; i < parts.Length; i++) {
			DrawPart a = e.Prev.Parts[i], b = e.Cur.Parts[i];
			parts[i] = b with {
				X = MathHelper.Lerp(a.X, b.X, t), Y = MathHelper.Lerp(a.Y, b.Y, t),
				Rotation = a.Rotation + MathHelper.WrapAngle(b.Rotation - a.Rotation) * t,
				ScaleX = b.Picture == DrawPictureKind.FogAperture ? MathHelper.Lerp(a.ScaleX, b.ScaleX, t) : b.ScaleX,
				ScaleY = b.Picture == DrawPictureKind.FogAperture ? MathHelper.Lerp(a.ScaleY, b.ScaleY, t) : b.ScaleY,
				NormalStyle = a.NormalStyle.Pose is { } ap && b.NormalStyle.Pose is { } bp
					? b.NormalStyle with { Pose = NormalBodyPose.Lerp(ap, bp, t) } : b.NormalStyle,
			};
		}
		if (e.Cur.Limb is { } limb)
			limb.Pose(e.Prev.Parts, e.Cur.Parts, parts, t);
		if (!e.Prev.HasEmitters || !e.Cur.HasEmitters)
			return (parts, to, e.Cur.Rotation);
		return (parts, Vector2.Lerp(new Vector2(e.Prev.X, e.Prev.Y), to, t), e.Prev.Rotation + MathHelper.WrapAngle(e.Cur.Rotation - e.Prev.Rotation) * t);
	}

	/// <summary>
	/// Once an update, before the players move: where every remote entity is shown this update. The local player's contacts,
	/// the lights, the emitters and the drawing all take these poses, so a body and the player standing on it move together.
	/// </summary>
	private static void Pose()
	{
		if (_poseTick == Main.GameUpdateCount || Main.netMode != NetmodeID.MultiplayerClient)
			return;
		_poseTick = (uint)Main.GameUpdateCount;
		long now = Environment.TickCount64;
		foreach (var (id, e) in Shown) {
			e.Before = e.Shown;
			SamplePose(id, e, now);
		}
	}

	private static void SamplePose(int id, Remote e, long now)
	{
		(e.Shown, e.Origin, e.Rotation) = Current(e, now);
		if (!e.ColourPresented) {
			int colour = Array.FindIndex(e.Shown, ColourCanDraw);
			if (colour >= 0) {
				e.ColourPresented = true;
				var part = e.Shown[colour];
				CastPredictionBridge.Arrived(id, new Vector2(part.X, part.Y));
			}
		}
		e.BlinkPhase = e.Blink?.ShowPhase(Main.GameUpdateCount) ?? default;

	}

	private static bool IsColourPart(DrawPart part) =>
		(part.Flags & (DrawPart.Light | DrawPart.XRay)) == 0 && part.Picture != DrawPictureKind.FogAperture;
	private static bool ColourCanDraw(DrawPart part)
	{
		if (!IsColourPart(part) || (part.Tint >> 24) == 0 || part.ScaleX == 0 || part.ScaleY == 0) return false;
		if (part.Image == null) return true;
		if (RuntimeImages.Is(part.Image)) return Runtime.ContainsKey(part.Image);
		return NoitaRuntime.Texture1x(part.Image) is { IsLoaded: true } texture &&
			texture.Value.Bounds.Contains(new Rectangle(part.SourceX, part.SourceY, part.Width, part.Height));
	}
	internal static bool HasColour(int entity) => Shown.TryGetValue(entity, out var remote) &&
		remote.ColourPresented && remote.Shown.Any(IsColourPart);
	internal static bool BodyColourReady(int entity, uint tick) => Shown.TryGetValue(entity, out var remote) &&
		remote.Tick >= tick && Environment.TickCount64 - remote.At >= _interval &&
		remote.Shown.Any(part => part.Picture is DrawPictureKind.Body or DrawPictureKind.NormalBody && ColourCanDraw(part));

	public override void PreUpdatePlayers()
	{
		Pose();
		if (Main.netMode == NetmodeID.MultiplayerClient)
			PrepareParticleBodyCells(Main.GameUpdateCount);
	}

	/// <summary>
	/// Client: the boxes of the shown dynamic bodies overlapping a box (world px), each with how far its piece moved since
	/// the update before (world px): what the local player stands on.
	/// </summary>
	public static List<(float X0, float Y0, float X1, float Y1, Vector2 Moved)> SolidBoxesNear(Rectangle near, Func<int,bool> include = null)
	{
		Pose();
		var found = new List<(float, float, float, float, Vector2)>();
		foreach (var (id, e) in Shown)
			if (include == null || include(id)) SolidBoxes(e, near, found);
		return found;
	}

	/// <summary>Tests: the shown dynamic bodies' boxes overlapping a box (world px), with their entity and image.</summary>
	public static List<(int Id, string Image, float X0, float Y0, float X1, float Y1)> SolidNear(Rectangle near)
	{
		Pose();
		var found = new List<(int, string, float, float, float, float)>();
		foreach (var (id, e) in Shown) {
			var boxes = new List<(float, float, float, float, Vector2)>();
			SolidBoxes(e, near, boxes);
			foreach (var (x0, y0, x1, y1, _) in boxes)
				found.Add((id, e.Shown.FirstOrDefault(p => p.Image != null).Image, x0, y0, x1, y1));
		}
		return found;
	}

	/// <summary>Tests: the boxes of one entity's shown dynamic bodies (world px).</summary>
	public static List<(float X0, float Y0, float X1, float Y1, Vector2 Moved)> SolidBoxesOf(int id)
	{
		Pose();
		var found = new List<(float, float, float, float, Vector2)>();
		if (Shown.TryGetValue(id, out Remote e))
			SolidBoxes(e, new Rectangle(int.MinValue / 2, int.MinValue / 2, int.MaxValue, int.MaxValue), found);
		return found;
	}

	private static void SolidBoxes(Remote e, Rectangle near, List<(float, float, float, float, Vector2)> found)
	{
		DrawPart[] parts = e.Shown;
		for (int i = 0; i < parts.Length; i++) {
			DrawPart p = parts[i];
			if ((p.Flags & DrawPart.Solid) == 0 || p.Image == null || p.Width == 0 || p.Height == 0)
				continue;
			// how far the piece can reach from where it is drawn
			float reach = (p.Width + Math.Abs(p.OriginX)) * Math.Abs(p.ScaleX) + (p.Height + Math.Abs(p.OriginY)) * Math.Abs(p.ScaleY);
			if (p.X + reach < near.Left || p.X - reach > near.Right || p.Y + reach < near.Top || p.Y - reach > near.Bottom)
				continue;
			Vector2 moved = e.Before is { } before && before.Length == parts.Length && before[i].Image == p.Image
				? new Vector2(p.X - before[i].X, p.Y - before[i].Y) : Vector2.Zero;
			foreach (var polygon in LocalPolygons(p)) {
				var (x0, y0, x1, y1) = SolidParts.Place(p, polygon);
				if (x1 > near.Left && x0 < near.Right && y1 > near.Top && y0 < near.Bottom)
					found.Add((x0, y0, x1, y1, moved));
			}
		}
	}

	private static readonly List<(CellChunk Chunk, int Row, ulong Bit, int Version)> Walls = new();
	private static readonly Dictionary<long, ushort> ParticleBodyCells = new();
	private static ulong _particleBodyFrame = ulong.MaxValue;

	/// <summary>Main-thread pre-pass materializing <see cref="ParticleBodyCells"/> before parallel client particle reads.</summary>
	internal static void PrepareParticleBodyCells(uint gameUpdateCount)
	{
		if (_particleBodyFrame == gameUpdateCount)
			return;
		_particleBodyFrame = gameUpdateCount;
		ParticleBodyCells.Clear();
		Pose();
		if (Shown.Count == 0)
			return;
		foreach (Remote e in Shown.Values)
			foreach (DrawPart p in e.Shown) {
				if ((p.Flags & DrawPart.Solid) == 0 || p.Image == null || p.Width == 0 || p.Height == 0) continue;
				foreach (var (bx, by, bw, bh) in LocalBoxes(p))
					for (int iy = by; iy < by + bh; iy++)
						for (int ix = bx; ix < bx + bw; ix++) {
							var (wx, wy) = SolidParts.PixelCentre(p, ix, iy);
							int cx = (int)MathF.Floor(wx / WorldScale.WorldPixelsPerNoitaPixel), cy = (int)MathF.Floor(wy / WorldScale.WorldPixelsPerNoitaPixel);
							long key = (long)(cx >> WorldScale.TileBits) << 32 | (uint)(cy >> WorldScale.TileBits);
							int bit = (cy & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (cx & WorldScale.TileMask);
							ParticleBodyCells.TryGetValue(key, out ushort mask);
							ParticleBodyCells[key] = (ushort)(mask | 1 << bit);
						}
			}
	}

	/// <summary>The shown solid bodies, cached by host tile for ordinary cosmetic grid contact (read-only after <see cref="PrepareParticleBodyCells"/>).</summary>
	internal static bool HasParticleBodyCell(int x, int y)
	{
		if (ParticleBodyCells.Count == 0)
			return false;
		long tile = (long)(x >> WorldScale.TileBits) << 32 | (uint)(y >> WorldScale.TileBits);
		int pixel = (y & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (x & WorldScale.TileMask);
		return ParticleBodyCells.TryGetValue(tile, out ushort found) && (found >> pixel & 1) != 0;
	}

	/// <summary>Client: whether any replicated pickaxeable rigid-body image overlaps host tile (tileX, tileY) for <paramref name="pick"/>.</summary>
	internal static bool HasBodyInTile(int tileX, int tileY, int pick) =>
		InspectBodyInTile(tileX, tileY, pick).AnyDiggable;

	/// <summary>
	/// Client: inspects replicated pickaxeable rigid-body pixels overlapping host tile (tileX, tileY) at <paramref name="pick"/>,
	/// returning whether any pixel is diggable, whether any diggable pixel carries/blocks characters, and how many tile cells are covered.
	/// </summary>
	internal static (bool AnyDiggable, bool AnyBlocking, int DiggableCells) InspectBodyInTile(int tileX, int tileY, int pick)
	{
		if (Shown.Count == 0)
			return (false, false, 0);
		Pose();
		var tileRect = new Rectangle(tileX * WorldScale.TileWorldPixels, tileY * WorldScale.TileWorldPixels,
			WorldScale.TileWorldPixels, WorldScale.TileWorldPixels);
		float px = WorldScale.WorldPixelsPerNoitaPixel;
		ushort cellMask = 0;
		bool anyBlocking = false;
		foreach (Remote e in Shown.Values)
			foreach (DrawPart rawPart in e.Shown) {
				if (!rawPart.CanPickaxe(pick) || rawPart.Image == null || rawPart.Width == 0 || rawPart.Height == 0)
					continue;
				DrawPart p = rawPart.Picture == DrawPictureKind.NormalBody && rawPart.NormalStyle.Pose is { } pose
					? rawPart with {
						X = rawPart.X + (float)pose.OffsetX * px,
						Y = rawPart.Y + (float)pose.OffsetY * px,
						Rotation = (float)pose.Angle,
					}
					: rawPart;
				float reach = (p.Width + Math.Abs(p.OriginX)) * Math.Abs(p.ScaleX) + (p.Height + Math.Abs(p.OriginY)) * Math.Abs(p.ScaleY);
				if (p.X + reach < tileRect.Left || p.X - reach > tileRect.Right || p.Y + reach < tileRect.Top || p.Y - reach > tileRect.Bottom)
					continue;
				var vis = p.NormalStyle.Visibility;
				var fire = p.NormalStyle.Fire;
				var chars = p.NormalStyle.Characters;
				bool solidPart = (p.Flags & DrawPart.Solid) != 0;
				foreach (var (bx, by, bw, bh) in LocalBoxes(p))
					for (int iy = by; iy < by + bh; iy++)
						for (int ix = bx; ix < bx + bw; ix++) {
							int idx = iy * p.Width + ix;
							if (vis != null && !vis.Contains(idx))
								continue;
							if (fire != null && fire.Row(idx) >= 0)
								continue;
							var (wx, wy) = SolidParts.PixelCentre(p, ix, iy);
							int cx = (int)MathF.Floor(wx / px), cy = (int)MathF.Floor(wy / px);
							if (cx >> WorldScale.TileBits != tileX || cy >> WorldScale.TileBits != tileY)
								continue;
							int bit = (cy & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (cx & WorldScale.TileMask);
							cellMask |= (ushort)(1 << bit);
							if (solidPart && (chars?.Contains(idx) ?? true))
								anyBlocking = true;
						}
			}
		int count = System.Numerics.BitOperations.PopCount(cellMask);
		return (count > 0, anyBlocking, count);
	}

	/// <summary>Client: finds the closest replicated solid rigid-body part hit by a grappling hook sweep/probe.</summary>
	internal static bool TryFindGrapplePart(Vector2 fromWorld, Vector2 toWorld, Func<int, bool> include,
		out int entityId, out int partIndex, out GrapplePartHit hit)
	{
		entityId = 0;
		partIndex = -1;
		hit = default;
		if (Shown.Count == 0)
			return false;
		Pose();
		bool found = false;
		float bestDistSq = float.PositiveInfinity;
		foreach (var (id, e) in Shown) {
			if (include != null && !include(id))
				continue;
			DrawPart[] parts = e.Shown;
			for (int i = 0; i < parts.Length; i++) {
				DrawPart part = parts[i];
				if ((part.Flags & DrawPart.Solid) == 0 || part.Image == null || part.Width == 0 || part.Height == 0)
					continue;
				if (OpaquePredicate(part) is not { } opaque)
					continue;
				if (!GrappleSupport.TryFindDrawPartLatch(part, opaque, fromWorld.X, fromWorld.Y, toWorld.X, toWorld.Y, out var candidate))
					continue;
				if (candidate.DistanceSquared < bestDistSq) {
					bestDistSq = candidate.DistanceSquared;
					entityId = id;
					partIndex = i;
					hit = candidate;
					found = true;
				}
			}
		}
		return found;
	}

	/// <summary>Client: tracks a grappling hook anchored to a replicated solid rigid-body part.</summary>
	internal static bool TryFollowGrapplePart(int entityId, int partIndex, float localX, float localY,
		out Vector2 worldCenter, out bool entityPresent)
	{
		worldCenter = default;
		entityPresent = false;
		if (entityId == 0 || Shown.Count == 0)
			return false;
		Pose();
		if (!Shown.TryGetValue(entityId, out Remote e))
			return false;
		entityPresent = true;
		DrawPart[] parts = e.Shown;
		if ((uint)partIndex < (uint)parts.Length) {
			DrawPart part = parts[partIndex];
			if ((part.Flags & DrawPart.Solid) != 0 && OpaquePredicate(part) is { } opaque &&
				GrappleSupport.TryFollowDrawPart(part, opaque, localX, localY, out float wx, out float wy)) {
				worldCenter = new Vector2(wx, wy);
				return true;
			}
		}
		for (int i = 0; i < parts.Length; i++) {
			if (i == partIndex)
				continue;
			DrawPart part = parts[i];
			if ((part.Flags & DrawPart.Solid) == 0 || OpaquePredicate(part) is not { } opaque)
				continue;
			if (GrappleSupport.TryFollowDrawPart(part, opaque, localX, localY, out float wx, out float wy)) {
				worldCenter = new Vector2(wx, wy);
				return true;
			}
		}
		return false;
	}

	private static Func<int, int, bool> OpaquePredicate(in DrawPart p)
	{
		if (p.Image == null || p.Width == 0 || p.Height == 0)
			return null;
		int sx = p.SourceX, sy = p.SourceY, w = p.Width, h = p.Height;
		if (RuntimeImages.Is(p.Image)) {
			if (!Runtime.TryGetValue(p.Image, out RuntimePixels px) || sx < 0 || sy < 0 || sx + w > px.Width || sy + h > px.Height)
				return null;
			return (x, y) => px.Opaque(sx + x, sy + y);
		}
		if (NoitaRuntime.Image(p.Image) is { } img && sx >= 0 && sy >= 0 && sx + w <= img.Width && sy + h <= img.Height)
			return (x, y) => img.Alpha(sx + x, sy + y) > 0;
		return null;
	}

	/// <summary>
	/// Client, before each step of the matter's display copy: the shown dynamic bodies' pixels as walls of the copy's
	/// grid, each in the cell its centre is drawn over and where nothing is (the server's <see cref="Cells.BodyCells"/>
	/// does so before its step), so the copy's falling sand piles on a cart and its water goes round it between the
	/// server's snapshots. The bodies are where they are shown now.
	/// </summary>
	public static void StampBodies(CellWorld w) => StampBodies(w, null);

	internal static void StampBodies(CellWorld w, Func<int, int, bool> includes)
	{
		Walls.Clear();
		if (w == null || Shown.Count == 0)
			return;
		Pose();
		float px = (float)WorldScale.WorldPixelsPerNoitaPixel;
		foreach (Remote e in Shown.Values)
			foreach (DrawPart p in e.Shown) {
				if ((p.Flags & DrawPart.Solid) == 0 || p.Image == null || p.Width == 0 || p.Height == 0)
					continue;
				foreach (var (bx, by, bw, bh) in LocalBoxes(p))
					for (int y = by; y < by + bh; y++)
						for (int x = bx; x < bx + bw; x++) {
							var (wx, wy) = SolidParts.PixelCentre(p, x, y);
							int cx = (int)MathF.Floor(wx / px), cy = (int)MathF.Floor(wy / px);
							if (includes != null && !includes(cx >> CellChunk.Bits, cy >> CellChunk.Bits)) continue;
							if (!w.InBounds(cx, cy) || w.GetOrCreateChunk(cx >> CellChunk.Bits, cy >> CellChunk.Bits) is not { } c)
								continue;
							int lx = cx & CellChunk.Mask, ly = cy & CellChunk.Mask;
							if (c.IsSolidAt(lx, ly) || c.Mat[ly << CellChunk.Bits | lx] != 0)
								continue;
							ulong bit = 1UL << lx;
							c.StampTempSolid(lx, ly);
							Walls.Add((c, ly, bit, c.SolidRebuildVersion));
						}
			}
		BodyWallsLaid = Walls.Count;
	}

	/// <summary>After the copy's step: the bodies' walls go (a chunk whose walls were read again since keeps what it read).</summary>
	public static void UnstampBodies()
	{
		foreach (var (chunk, row, bit, version) in Walls)
			if (chunk.SolidRebuildVersion == version)
				chunk.UnstampTempSolid(row, bit);
		Walls.Clear();
	}

	/// <summary>Cells the last stamp made walls (tests).</summary>
	public static int BodyWallsLaid;

	/// <summary>The opaque pixels of a piece's image region as Box2D's boxes, from the client's own Noita image or the run-time pixels.</summary>
	private static List<(int x, int y, int w, int h)> LocalBoxes(in DrawPart p)
	{
		var key = (p.Image, p.SourceX, p.SourceY, p.Width, p.Height);
		if (SolidCache.TryGetValue(key, out var boxes))
			return boxes;
		int sx = p.SourceX, sy = p.SourceY, w = p.Width, h = p.Height;
		if (RuntimeImages.Is(p.Image)) {
			if (!Runtime.TryGetValue(p.Image, out RuntimePixels px))
				return new();
			boxes = sx + w <= px.Width && sy + h <= px.Height ? SolidParts.Boxes(w, h, (x, y) => px.Opaque(sx + x, sy + y)) : new();
		}
		else if (NoitaRuntime.Image(p.Image) is { } img)
			boxes = sx + w <= img.Width && sy + h <= img.Height ? SolidParts.Boxes(w, h, (x, y) => img.Alpha(sx + x, sy + y) > 0) : new();
		else
			return new();
		return SolidCache[key] = boxes;
	}

	/// <summary>A piece's image region as the owner's fixture polygons, from the client's own Noita image or the run-time pixels.</summary>
	private static List<System.Numerics.Vector2[]> LocalPolygons(in DrawPart p)
	{
		var characters = p.NormalStyle.Characters;
		var key = (p.Image, p.SourceX, p.SourceY, p.Width, p.Height, characters);
		if (PolygonCache.TryGetValue(key, out var polygons))
			return polygons;
		int sx = p.SourceX, sy = p.SourceY, w = p.Width, h = p.Height;
		if (RuntimeImages.Is(p.Image)) {
			if (!Runtime.TryGetValue(p.Image, out RuntimePixels px))
				return new();
			polygons = sx + w <= px.Width && sy + h <= px.Height ? SolidParts.Polygons(w, h, (x, y) => px.Opaque(sx + x, sy + y) && (characters?.Contains(y * w + x) ?? true), characterMask: true) : new();
		}
		else if (NoitaRuntime.Image(p.Image) is { } img)
			polygons = sx + w <= img.Width && sy + h <= img.Height ? SolidParts.Polygons(w, h, (x, y) => img.Alpha(sx + x, sy + y) > 0 && (characters?.Contains(y * w + x) ?? true), characterMask: true) : new();
		else
			return new();
		return PolygonCache[key] = polygons;
	}

	/// <summary>The lights and emitters of the entities around: Terraria gathers light while updating, before it draws.</summary>
	public override void PostUpdateEverything()
	{
		if (Main.netMode != NetmodeID.MultiplayerClient || Shown.Count == 0)
			return;
		Pose();
		PrepareParticleBodyCells(Main.GameUpdateCount);
		foreach (var pair in Shown) {
			Remote e = pair.Value;
			foreach (DrawPart p in e.Shown)
				if ((p.Flags & DrawPart.Light) != 0 && (p.Tint & 0xFFFFFF) != 0) {
					float strength = p.LightStrength(e.BlinkPhase);
					if (strength > 0)
						Lighting.AddLight(new Vector2(p.X, p.Y), (p.Tint & 0xFF) / 100f * strength,
							(p.Tint >> 8 & 0xFF) / 100f * strength, (p.Tint >> 16 & 0xFF) / 100f * strength);
				}
				else if ((p.Flags & DrawPart.XRay) != 0)
					XRayVision.Submit(pair.Key, new Vector2(p.X, p.Y), p.ScaleX);
			EmitterSpec[] specs = e.Cur.Emitters;
			if (specs == null || CastPredictionBridge.IsOwnerEntity(pair.Key))
				continue;
			for (int i = 0; i < specs.Length && i < e.Runs.Length; i++) {
				EmitterSpec s = specs[i];
				ClientEmitterRuns++;
				if (e.Runs[i] is ParticleEmission particles) {
					short pull = particles.Attractor(CosmeticReplica.ClientParticles, e.Origin, s.Values[EmitterSpec.P.Attractor]);
					particles.Update(s, e.Origin, e.Rotation, (s, pull),
						static (ctx, p, vel, life) => ParticleEmission.Cosmetic(CosmeticReplica.ClientParticles, ctx.s, p, vel, life, ctx.pull));
				}
				else if (e.Runs[i] is SpriteEmission sprites)
					sprites.Update(s, e.Origin, e.Rotation, CosmeticReplica.ClientEffects);
			}
		}
	}

	private static NormalImageDisplay NormalDisplay(string path)
	{
		if (NormalDisplays.TryGetValue(path, out var display)) return display;
		if (!Runtime.TryGetValue(path, out var pixels) || pixels.Surface == null) return null;
		return NormalDisplays[path] = new(pixels.Width, pixels.Height, pixels.Rgba, pixels.Surface);
	}

	internal static bool HasNormalGlow
	{
		get {
			if (NormalBodyIds.Count == 0)
				return false;
			foreach (int id in NormalBodyIds)
				if (!CastPredictionBridge.OwnsPresentation(id) && !OwnerCastRuntime.PresentsBody(id) && Shown.ContainsKey(id))
					return true;
			return false;
		}
	}

	internal static void DrawNormalGlow(SpriteBatch batch)
	{
		if (NormalBodyIds.Count == 0)
			return;
		foreach (int id in NormalBodyIds) {
			if (CastPredictionBridge.OwnsPresentation(id) || OwnerCastRuntime.PresentsBody(id) ||
				!Shown.TryGetValue(id, out var entity))
				continue;
			foreach (var p in entity.Shown)
				if (p.Picture == DrawPictureKind.NormalBody && NormalDisplay(p.Image) is { } display)
					NormalBodyGlow.Picture(batch, display, new Vector2(p.X, p.Y), p.Rotation, new Vector2(p.OriginX, p.OriginY),
						new Vector2(p.ScaleX, p.ScaleY), new Color { PackedValue = p.Tint }, p.NormalStyle);
		}
	}

	private static Texture2D RuntimeTexture(string path, bool body)
	{
		var key = (path, body);
		if (RuntimeTextures.TryGetValue(key, out Texture2D t))
			return t;
		if (!Runtime.TryGetValue(path, out RuntimePixels px))
			return null;
		if (body)
			return RuntimeTextures[key] = RuntimeImage.CreateBodyTexture(px.Width, px.Height, px.Rgba);
		var colors = new Color[px.Rgba.Length];
		for (int i = 0; i < colors.Length; i++)
			colors[i] = new Color { PackedValue = px.Rgba[i] };
		t = new Texture2D(Main.instance.GraphicsDevice, px.Width, px.Height);
		t.SetData(colors);
		return RuntimeTextures[key] = t;
	}

	private static Texture2D AuthoredPixelSpriteTexture(string path, Rectangle source)
	{
		if (AuthoredPixelSpriteTextures.TryGetValue(path, out Texture2D texture))
			return texture.Bounds == source ? texture : null;
		int count = source.Width * source.Height;
		if (AuthoredPixelSpriteTextures.Count >= MaxAuthoredPixelSpriteTextures || _authoredPixelSpritePixels + count > MaxAuthoredPixelSpritePixels ||
			NoitaRuntime.Image(path) is not { } png || png.Width != source.Width || png.Height != source.Height)
			return null;
		// Program 2 chooses neighbour RGB before multiplying by the filtered alpha.
		texture = new Texture2D(Main.instance.GraphicsDevice, png.Width, png.Height);
		try { texture.SetData(png.Rgba); }
		catch { texture.Dispose(); throw; }
		_authoredPixelSpritePixels += count;
		return AuthoredPixelSpriteTextures[path] = texture;
	}

	private static bool BehindGrid(in DrawPart part) => EntitySystem.HasGridRearStage && part.Depth > 0 &&
		part.Picture is DrawPictureKind.Ordinary or DrawPictureKind.SmoothSprite or DrawPictureKind.DefaultSprite;

	private static void CollectColorParts(bool captureLights, long now, FungalEyePose? eye, bool gridRear)
	{
		ColorParts.Clear();
		foreach (var (id, entity) in Shown) {
			bool ownsPresentation = CastPredictionBridge.OwnsPresentation(id);
			for (int index = 0; index < entity.Shown.Length; index++) {
				DrawPart part = entity.Shown[index];
				if (part.Picture is DrawPictureKind.Body or DrawPictureKind.NormalBody &&
					OwnerCastRuntime.PresentsBody(id)) continue;
				if (part.Picture == DrawPictureKind.FogAperture) {
					if (!gridRear) NoitaLocalLights.SubmitFogAperture(part);
					continue;
				}
				if ((part.Flags & DrawPart.Light) != 0) {
					if (!gridRear && captureLights && part.HasNativeLight &&
						(!part.IsSampledFade || FadingLights.RemoteSampleActive(part, now - entity.At))) {
						float strength = part.LightStrength(entity.BlinkPhase);
						if (strength > 0)
							NoitaLocalLights.Submit(new Vector2(part.X, part.Y), part.ScaleX,
								new Vector3(part.OriginX, part.OriginY, part.ScaleY) * strength);
					}
					continue;
				}
				if (!ownsPresentation && (part.Flags & DrawPart.XRay) == 0 && BehindGrid(part) == gridRear)
					ColorParts.Add(new(id, entity, index));
			}
		}
		if (eye is { } pose && (EntitySystem.HasGridRearStage && pose.Depth > 0) == gridRear)
			ColorParts.Add(new(0, null, 0, pose));
		foreach (var sprite in LateSpriteClient.WorldSprites(gridRear))
			ColorParts.Add(new(sprite.State.Owner.EntityId, null, 0, Managed: sprite));
		ColorParts.Sort(ColorOrder);
	}

	private static void Draw(On_Main.orig_DrawProjectiles orig, Main self)
	{
		EntitySystem.FlushFrontParticles();
		orig(self);
		DrawGridRear();
		ScenePostEffects.FlushGridRearHostLit();
		if (_frontDrawSerial != ScenePostEffects.DrawSerial) {
			_frontDrawSerial = ScenePostEffects.DrawSerial;
			DrawParts(gridRear: false);
		}
	}

	internal static void DrawGridRear()
	{
		if (Main.netMode != NetmodeID.MultiplayerClient || _gridRearSerial == ScenePostEffects.DrawSerial) return;
		if (!EntitySystem.HasGridRearStage) return;
		if (!ScenePostEffects.IsGridRearStage) {
			ScenePostEffects.ReportLateGridRear();
			return;
		}
		_gridRearSerial = ScenePostEffects.DrawSerial;
		DrawParts(gridRear: true);
	}

	private static void DrawParts(bool gridRear)
	{
		if (Main.netMode != NetmodeID.MultiplayerClient)
			return;
		FungalEyePose? eye = MatterFlightReplica.ShownEye;
		if (Shown.Count == 0 && !eye.HasValue && !LateSpriteClient.WorldSprites(gridRear).Any())
			return;
		SpriteBatch sb = Main.spriteBatch;
		Matrix transform = Main.GameViewMatrix.TransformationMatrix;
		Effect pixelFilter = EntitySystem.SharedSpritePixelFilter;
		if (pixelFilter != null)
			SpritePixelFilter.SetTransform(pixelFilter, transform, sb.GraphicsDevice.Viewport);
		Pose();
		CollectColorParts(ScenePostEffects.CapturesNativeLights, Environment.TickCount64, eye, gridRear);
		bool drawing = false, additive = false;
		ScreenTarget screen = null;
		try {
			foreach (ColorPart item in ColorParts) {
				bool glow = item.Eye.HasValue || (item.Part.Flags & DrawPart.Glow) != 0;
				if (!drawing || additive != glow) {
					if (drawing) { sb.End(); drawing = false; }
					additive = glow;
					sb.Begin(SpriteSortMode.Deferred, additive ? SpriteRenderer.AdditiveBlend : BlendState.AlphaBlend, SamplerState.PointClamp,
						DepthStencilState.None, Main.Rasterizer, pixelFilter, transform);
					drawing = true;
					screen = ScreenTarget.For(sb, pixelFilter != null, additive: additive, entityAlbedo: true, gridRear: gridRear);
				}
				if (item.Managed is { } managed)
					managed.Draw(screen);
				else if (item.Eye is { } pose)
					DrawFungalEye(screen, pose);
				else {
					Vector2 offset = OwnerCastReconciliation.DisplayOffset(item.EntityId);
					var part = item.Part;
					if (offset != Vector2.Zero) part = part with { X = part.X + offset.X, Y = part.Y + offset.Y };
					DrawColorPart(screen, item.Entity, part, pixelFilter != null, additive);
				}
			}
		}
		finally {
			if (drawing) sb.End();
			ColorParts.Clear();
		}
	}

	private static void DrawColorPart(ScreenTarget screen, Remote entity, in DrawPart part, bool pixelFilter, bool additive)
	{
		Color tint = new Color { PackedValue = part.Tint };
		bool lit = (part.Flags & DrawPart.Lit) != 0;
		var at = new Vector2(part.X, part.Y);
		if (part.Image == null) {
			screen.Quad(at, part.Rotation, new Vector2(part.OriginX, part.OriginY), new Vector2(part.ScaleX, part.ScaleY), tint, lit);
			return;
		}
		var source = new Rectangle(part.SourceX, part.SourceY, part.Width, part.Height);
		if (RuntimeImages.Is(part.Image)) {
			if (part.Picture == DrawPictureKind.NormalBody) {
				if (NormalDisplay(part.Image) is { } normal) {
					var normalOrigin = new Vector2(part.OriginX, part.OriginY);
					normal.Prepare(part.Rotation, part.NormalStyle, at / NoitaScale.Px, normalOrigin);
					screen.NormalBodyPicture(normal, at, part.Rotation, normalOrigin,
						new Vector2(part.ScaleX, part.ScaleY), tint, lit);
				}
				return;
			}
			bool body = pixelFilter && part.Picture == DrawPictureKind.Body;
			bool pixelSprite = pixelFilter && part.Picture == DrawPictureKind.PixelSprite;
			if (RuntimeTexture(part.Image, body) is not { } picture)
				return;
			var origin = new Vector2(part.OriginX, part.OriginY);
			var scale = new Vector2(part.ScaleX, part.ScaleY);
			if (body)
				screen.BodyPicture(picture, at, part.Rotation, origin, scale, tint, lit);
			else if (pixelSprite && picture.Bounds == source)
				screen.PixelSpritePicture(picture, at, origin, scale, tint, touched: true);
			else if (picture.Bounds.Contains(source))
				screen.Picture(picture, source, at, part.Rotation, origin, scale, tint, lit);
			return;
		}
		if (pixelFilter && part.Picture == DrawPictureKind.PixelSprite && AuthoredPixelSpriteTexture(part.Image, source) is { } raw) {
			screen.PixelSpritePicture(raw, at, new Vector2(part.OriginX, part.OriginY), new Vector2(part.ScaleX, part.ScaleY), tint, touched: false);
			return;
		}
		Texture2D texture = NoitaRuntime.Texture1x(part.Image) is { IsLoaded: true } asset ? asset.Value : null;
		if (texture == null || !texture.Bounds.Contains(source) || part.Picture == DrawPictureKind.PixelSprite && texture.Bounds != source)
			return;
		if (part.Picture == DrawPictureKind.SmoothSprite)
			screen.SmoothSprite(part.Image, texture, source, at, part.Rotation, new Vector2(part.OriginX, part.OriginY),
				new Vector2(part.ScaleX, part.ScaleY), (SpriteEffects)part.Effects, tint, lit);
		else if (part.Picture == DrawPictureKind.DefaultSprite) {
			var origin = new Vector2(part.OriginX, part.OriginY);
			var scale = new Vector2(part.ScaleX, part.ScaleY);
			var effects = (SpriteEffects)part.Effects;
			SpriteHitColor flash = !additive && lit && EnemySprite(part.Image) ? entity.CurrentFlash(Main.GameUpdateCount) : SpriteHitColor.None;
			if (flash == SpriteHitColor.None || !screen.FlashSprite(part.Image, texture, source, at, part.Rotation, origin, scale, effects,
				flash == SpriteHitColor.Red ? Color.Red : Color.White)) {
				ApplyStains(entity, part, ref texture, ref source, ref tint);
				screen.DefaultSprite(part.Image, texture, source, at, part.Rotation, origin, scale, effects, tint, lit,
					nativeCoverage: additive && part.Image == TripEyes.ImageFile);
			}
		}
		else
			screen.Image(part.Image, texture, source, at, part.Rotation, new Vector2(part.OriginX, part.OriginY), new Vector2(part.ScaleX, part.ScaleY),
				(SpriteEffects)part.Effects, tint, lit);
	}

	private static void DrawFungalEye(ScreenTarget screen, FungalEyePose pose)
	{
		if (NoitaRuntime.Texture1x(TripEyes.ImageFile) is not { IsLoaded: true } atlas)
			return;
		var source = new Rectangle(pose.AtlasFrame * TripEyes.FrameWidth, 0, TripEyes.FrameWidth, TripEyes.FrameHeight);
		if (!atlas.Value.Bounds.Contains(source))
			return;
		screen.DefaultSprite(TripEyes.ImageFile, atlas.Value, source, NoitaScale.ToWorld(pose.X, pose.Y), pose.Rotation,
			new Vector2(TripEyes.FrameWidth / 2f, TripEyes.FrameHeight / 2f), new Vector2(NoitaScale.Px),
			pose.FlipX ? SpriteEffects.FlipHorizontally : SpriteEffects.None, Color.White * TripEyes.Alpha, lit: false, nativeCoverage: true);
	}
}
