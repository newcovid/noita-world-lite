using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Airborne matter rendered on a client's delayed matter clock, with no access to its simulation.</summary>
internal static class MatterFlightReplica
{
	private static readonly Dictionary<ChunkKey, int> Heads = new();
	private static readonly List<(MatterFlightPixel Pixel, int Next)> Captured = new();
	private static readonly List<(MatterFlightPixel Pixel, ChunkKey Key)> Fungal = new();
	private static readonly List<MatterFlightPixel> SendPixels = new(MatterFlightFrame.MaxPixels);
	private static readonly List<MatterFlightPixel> GroupedPixels = new(MatterFlightFrame.MaxPixels);
	private static readonly List<int> SendHeads = new();
	private static readonly List<int> DeferredHeads = new();
	private static readonly HashSet<CastInputKey> SendRoots = new();
	private static readonly Func<CastInputKey, bool> IsDelegated = CastOwnerGround.Delegated;
	private static readonly PartRecorder EyeRecorder = new();
	private static FungalEyePose? _eye;
	private static CellWorld _world;
	private static long _frame = -1;
	private static readonly ConditionalWeakTable<NetworkPeer, CastFlightEndQueue> Ends = new();
	private static readonly List<CastStamp> SendEnds = new(CastFlightEndQueue.MaxPerPacket);
	// A flight can leave the owner's view or use up a sample budget before it lands.
	private static readonly ConditionalWeakTable<CastStamp,HashSet<uint>> SharedViewers=new();
	private static readonly List<MatterFlightPixel> LocalPixels = new();
	private static CastFlightView _owner = new();
	private static IReadOnlyList<MatterFlightPixel> _shown = Array.Empty<MatterFlightPixel>();
	private static ulong _presented = ulong.MaxValue;
	private static long _presentedShown = -1, _presentedPrivate = long.MinValue;
	private static bool _presentedFormal;

	internal static void Install()
	{
		CellParticles.NewCastFlight = () => CastPredictionBridge.Birth(CastEventSite.MaterialFlight);
		CellParticles.CastFlightChanged = FlightChanged;
	}
	internal static void Uninstall()
	{
		CellParticles.NewCastFlight = null;
		CellParticles.CastFlightChanged = null;
	}

	private static void FlightChanged(CellWorld world, CastStamp birth, CellParticles.FlightChange change, float x, float y)
	{
		bool born=change==CellParticles.FlightChange.Began;
		if (Main.netMode==NetmodeID.MultiplayerClient) {
			if (OwnerCastReconciliation.Abandoned(birth.Key)) {
				if (!born) _owner.Retire(birth.Key, recordMissing: false);
			}
			else _owner.Local(birth.Key,world.Frame,born);
			_presented = ulong.MaxValue;
			return;
		}
		if (Main.netMode!=NetmodeID.Server) return;
		if (born) CastPredictionBridge.RetainFuture(birth.Key);
		else if (change==CellParticles.FlightChange.Ended) CastPredictionBridge.ReleaseFuture(birth.Key);
		bool physical=birth.Key.TryPhysicalEffectIdentity(out _);
		var chunk=Key(x,y);
		if (physical && change!=CellParticles.FlightChange.Ended && CellCastOrigin.Current is { } sources) {
			for (int i=0;i<sources.Words;i++) {
				var input=sources.At(i).Page.Family.Cast;
				if (input.WorldSession==birth.Key.Cast.WorldSession && input.ActorSession!=birth.Key.Cast.ActorSession)
					SharedViewers.GetOrCreateValue(birth).Add(input.ActorSession);
			}
		}
		if (born && !physical) return;
		foreach (var peer in NetworkSession.Peers.Values) {
			if (peer.Guard.World.Session!=birth.Key.Cast.WorldSession) continue;
			uint actor=peer.Guard.ActorSession;
			bool primary=actor==birth.Key.Cast.ActorSession;
			if (!primary && physical && peer.LastInput!=0 &&
				peer.Projection.AppliedChunks?.ContainsKey(chunk)==true && WorldReplication.Interest(peer).Contains(chunk))
				SharedViewers.GetOrCreateValue(birth).Add(actor);
			if (!born && (primary || physical && SharedViewers.TryGetValue(birth,out var viewers) && viewers.Contains(actor)))
				Ends.GetOrCreateValue(peer).Enqueue(world.Frame, birth);
		}
		if (!born && physical) SharedViewers.Remove(birth);
	}

	internal static bool PublishEnds(NetworkPeer peer)
	{
		if (!Ends.TryGetValue(peer, out var queue) || queue.Empty) return true;
		int overhead = Protocol.Header + NetworkSession.EnvelopeBytes;
		int tickAllowance = ReplicationTraffic.PlayerRate / 60;
		while (!queue.Empty && tickAllowance > overhead) {
			long now = Environment.TickCount64;
			int available = Math.Min(peer.Budget.Available(now), ReplicationTraffic.Server.Available(now)) - 4096;
			int room = Math.Min(Protocol.MaxPacket, Math.Min(available, tickAllowance));
			int bodyRoom = room - overhead;
			if (!queue.TryTakePacket(bodyRoom, out long frame, SendEnds, out int bodyBytes)) return false;
			NetworkSession.Send(peer, PacketKind.CastFlightEnds, writer => {
				writer.Write(frame);
				var tags = new CastMemberWriter(writer, peer.Guard.ActorSession);
				for (int i = 0; i < SendEnds.Count; i++) tags.Add(i, SendEnds[i]);
			});
			tickAllowance -= bodyBytes + overhead;
		}
		return queue.Empty;
	}

	internal static void ReceiveEnds(NetworkPeer peer, BinaryReader reader)
	{
		long frame = reader.ReadInt64();
		if (frame < 0) throw new InvalidDataException("cast flight end frame");
		int count = 0;
		CastMemberWriter.Read(reader, (i, birth) => {
			if (i!=count++ || i>=256) throw new InvalidDataException("cast flight termination");
			bool foreign=CastPredictionBridge.ForeignMaterial(peer,birth.Key);
			_owner.End(birth.Key,frame,foreign);
		});
		if (count == 0) throw new InvalidDataException("missing cast flight ends");
		_presented = ulong.MaxValue;
	}
	internal static void Predicting(uint input) => _owner.Predicting(input);
	internal static void Lifetime(uint input, bool live) { _owner.Lifetime(input, live); _presented = ulong.MaxValue; }
	internal static void Advance(uint through) { _owner.Advance(through); _presented = ulong.MaxValue; }
	internal static void Reject(uint input) { _owner.Reject(input); _presented = ulong.MaxValue; }
	internal static void RetirePresentation(CastEventKey key)
	{
		if (_owner.Retire(key, recordMissing: false)) _presented = ulong.MaxValue;
	}

	internal static void RetirePresentationBranch(IReadOnlySet<CastEventKey> affected)
	{
		if (_owner.RetireBranch(affected)) _presented = ulong.MaxValue;
	}

	private static MatterFlightFrame? ShownFrame(CellWorld world) =>
		NetworkSession.Client?.FlightPlayback?.FrameAt(world.Frame, Environment.TickCount64);

	internal static IReadOnlyList<MatterFlightPixel> Shown
	{
		get {
			if (ClientMatter.World is not { } world) return Array.Empty<MatterFlightPixel>();
			var sandbox = CastPredictionBridge.PrivateMatter?.Invoke();
			long privateFrame = sandbox?.Frame ?? world.Frame;
			MatterFlightFrame? formalFrame = null;
			bool checkedFormal = false;
			if (_presented == Main.GameUpdateCount && _presentedShown == world.Frame && _presentedPrivate == privateFrame) {
				if (_presentedFormal) return _shown;
				formalFrame = ShownFrame(world);
				checkedFormal = true;
				if (!formalFrame.HasValue) return _shown;
			}
			if (!checkedFormal) formalFrame = ShownFrame(world);
			_presented = Main.GameUpdateCount;
			_presentedShown = world.Frame;
			_presentedPrivate = privateFrame;
			_presentedFormal = formalFrame.HasValue;
			var formal = formalFrame?.Pixels ?? Array.Empty<MatterFlightPixel>();
			LocalPixels.Clear();
			if (sandbox != null)
				foreach (var p in sandbox.Particles.Live)
					if (p.CastBirth != null && (p.CarriesCell || p.Fragment.IsPresent)) LocalPixels.Add(MatterFlightPixel.From(p));
			return _shown = _owner.Present(world.Frame, privateFrame, formal, LocalPixels);
		}
	}

	internal static FungalEyePose? ShownEye => ClientMatter.World is { } world &&
		ShownFrame(world)?.Eye is { } eye && eye.Revision <= world.Rules.FungalAliasCount &&
		Main.sectionManager.TileLoaded((int)eye.X / WorldScale.NoitaPixelsPerTile, (int)eye.Y / WorldScale.NoitaPixelsPerTile)
		? eye : null;

	internal static void Clear()
	{
		Heads.Clear(); Captured.Clear(); Fungal.Clear(); SendPixels.Clear(); GroupedPixels.Clear(); SendHeads.Clear(); DeferredHeads.Clear(); SendRoots.Clear(); EyeRecorder.Parts.Clear();
		_world = null; _frame = -1; _eye = null;
		Ends.Clear(); SendEnds.Clear(); SharedViewers.Clear(); _owner = new(); LocalPixels.Clear(); _shown = Array.Empty<MatterFlightPixel>();
		_presented = ulong.MaxValue; _presentedShown = -1; _presentedPrivate = long.MinValue; _presentedFormal = false;
	}

	internal static void Receive(NetworkPeer peer, BinaryReader r)
	{
		// The ordered journal has already been decoded, but its main-thread cutover can still be pending.
		int revision = Volatile.Read(ref peer.FungalReceived)?.Stamp.Revision ?? 0;
		int materials = (MatterSystem.BaseRules?.Table.Count ?? 0) + revision;
		var frame = MatterFlightFrame.Read(r, Main.maxTilesX * WorldScale.NoitaPixelsPerTile,
			Main.maxTilesY * WorldScale.NoitaPixelsPerTile, materials, revision);
		Protocol.End(r);
		foreach (var pixel in frame.Pixels)
			if (pixel.Stamp is { } birth) CastPredictionBridge.ForeignMaterial(peer,birth.Key);
		peer.FlightPlayback?.Receive(frame, Environment.TickCount64);
	}

	private static void Capture(CellWorld world)
	{
		if (ReferenceEquals(_world, world) && _frame == world.Frame) return;
		_world = world; _frame = world.Frame;
		Heads.Clear(); Captured.Clear(); Fungal.Clear();
		_eye = CaptureEye(world);
		var live = world.Particles.Live;
		for (int i = live.Count - 1; i >= 0; i--) {
			if (live[i] is { CarriesCell: false, Fragment.IsPresent: true } fragment) Add(fragment);
		}
		for (int i = live.Count - 1; i >= 0; i--) {
			CellParticles.P p = live[i];
			if (p.CarriesCell) Add(p);
		}
		void Add(CellParticles.P p)
		{
			var sample = MatterFlightPixel.From(p);
			if (!sample.Valid(world.Width, world.Height, world.M.Count)) return;
			var key = Key(p.X, p.Y);
			if (p.FungalBurst) {
				Fungal.Add((sample, key));
				return;
			}
			int index = Captured.Count;
			Captured.Add((sample, Heads.GetValueOrDefault(key, -1)));
			Heads[key] = index;
		}
	}

	private static ChunkKey Key(float x, float y) => new((ushort)(Math.Max(0, (int)x) >> CellChunk.Bits), (ushort)(Math.Max(0, (int)y) >> CellChunk.Bits));

	private static FungalEyePose? CaptureEye(CellWorld world)
	{
		if (FungalShiftRuntime.AttachedEye is not { Alive: true, Dying: false, Parent.Alive: true } entity ||
			entity.First<SpriteBehaviour>() is not { Glow: true } sprite || FungalShiftRuntime.Journal is not { } journal)
			return null;
		EyeRecorder.Parts.Clear();
		EyeRecorder.Glow = true;
		sprite.Draw(EyeRecorder, 1f);
		if (EyeRecorder.Parts is not [{ Image: TripEyes.ImageFile, Width: TripEyes.FrameWidth, Height: TripEyes.FrameHeight,
			SourceY: 0 } part] || (SpriteEffects)part.Effects is not (SpriteEffects.None or SpriteEffects.FlipHorizontally) ||
			part.SourceX < 0 || part.SourceX % TripEyes.FrameWidth != 0 ||
			part.SourceX / TripEyes.FrameWidth >= FungalEyePose.AtlasFrames)
			return null;
		var pose = new FungalEyePose(part.X / NoitaScale.Px, part.Y / NoitaScale.Px, part.Rotation,
			(byte)(part.SourceX / TripEyes.FrameWidth), journal.Stamp.Revision, (SpriteEffects)part.Effects == SpriteEffects.FlipHorizontally,
			sprite.Depth, sprite.Id);
		return pose.Valid(world.Width, world.Height, journal.Stamp.Revision) ? pose : null;
	}

	internal static void Send(NetworkPeer peer, bool fungalPriority = false)
	{
		if (MatterSystem.World is not { } world || peer.MatterFlightFrame == world.Frame ||
			world.Particles.Count == 0 && FungalShiftRuntime.AttachedEye is not { Alive: true } && !peer.SentMatterFlight ||
			peer.Projection.AppliedChunks is not { } applied)
			return;
		long now = Environment.TickCount64;
		int bytes = MatterFlightFrame.HeaderBytes + Protocol.Header + NetworkSession.EnvelopeBytes;
		long room = Math.Min(Protocol.MaxPacket, Math.Min(peer.Budget.Available(now), ReplicationTraffic.Server.Available(now)) - 2048);
		if (bytes > room) return;

		Capture(world);
		if (fungalPriority && Fungal.Count == 0 && !_eye.HasValue) return;
		SendPixels.Clear();
		SendRoots.Clear();
		bool hasTags = false;
		uint actor = peer.Guard.ActorSession;
		ChunkRect region = WorldReplication.Visible(peer);
		ChunkRect interest = WorldReplication.Interest(peer);
		FungalEyePose? visibleEye = null;
		if (_eye is { } pose) {
			var key = Key(pose.X, pose.Y);
			if (region.Contains(key) && applied.ContainsKey(key) && bytes + FungalEyePose.WireBytes <= room) {
				visibleEye = pose;
				bytes += FungalEyePose.WireBytes;
			}
		}
		foreach (var (pixel, key) in Fungal) {
			if (SendPixels.Count == MatterFlightFrame.MaxPixels) break;
			if (!region.Contains(key) || !applied.ContainsKey(key)) continue;
			if (!MatterFlightSelection.TryAdd(pixel, actor, room, ref bytes, ref hasTags, SendRoots, SendPixels)) break;
		}
		// Give each visible page a sample before taking more from dense pages, prioritizing
		// non-delegated flights (e.g. casts awaiting deck reconciliation) ahead of locally-predicted ones.
		var isDelegated = peer.LastInput != 0 ? IsDelegated : null;
		CollectHeads(region, null, applied, SendHeads, isDelegated != null ? DeferredHeads : null);
		if (SendHeads.Count != 0)
			MatterFlightSelection.SelectTier(Captured, SendHeads, DeferredHeads, actor, room, ref bytes, ref hasTags, SendRoots, SendPixels, isDelegated);
		// Use leftover frame capacity for applied chunks one page past the lagging server viewport.
		if (SendPixels.Count < MatterFlightFrame.MaxPixels && room - bytes >= MatterFlightFrame.PointBytes &&
			MatterFlightSelection.TryBoundaryHalo(region, interest, out var halo) && halo != region) {
			CollectHeads(halo, region, applied, SendHeads, isDelegated != null ? DeferredHeads : null);
			if (SendHeads.Count != 0)
				MatterFlightSelection.SelectTier(Captured, SendHeads, DeferredHeads, actor, room, ref bytes, ref hasTags, SendRoots, SendPixels, isDelegated);
		}
		bool visible = SendPixels.Count != 0 || visibleEye.HasValue;
		if (!visible && !peer.SentMatterFlight) return;
		MatterFlightSelection.GroupByVisibleCast(SendPixels, actor, GroupedPixels);
		NetworkSession.Send(peer, PacketKind.MatterFlight, w => MatterFlightFrame.Write(w, _frame, SendPixels, visibleEye, actor));
		if (peer.LastInput != 0)
			foreach (var pixel in SendPixels)
				if (pixel.Stamp is { } stamp && stamp.Key.Cast.ActorSession != actor && stamp.Key.TryPhysicalEffectIdentity(out _))
					SharedViewers.GetOrCreateValue(stamp).Add(actor);
		peer.MatterFlightFrame = _frame;
		peer.SentMatterFlight = visible;
	}

	private static void CollectHeads(ChunkRect rect, ChunkRect? exclude, IReadOnlyDictionary<ChunkKey, ChunkProjection> applied,
		List<int> primary, List<int> deferred)
	{
		int width = rect.X1 - rect.X0 + 1, count = rect.Count;
		int start = (int)(_frame % count);
		primary.Clear();
		deferred?.Clear();
		for (int j = 0; j < count; j++) {
			int i = (j + start) % count;
			var key = new ChunkKey((ushort)(rect.X0 + i % width), (ushort)(rect.Y0 + i / width));
			if (exclude is { } skip && skip.Contains(key)) continue;
			if (Heads.TryGetValue(key, out int index) && applied.ContainsKey(key)) {
				primary.Add(index);
				deferred?.Add(index);
			}
		}
	}
}
