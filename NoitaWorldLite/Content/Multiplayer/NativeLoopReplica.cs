using NoitaWorld.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Publishes AudioLoopComponent state without creating a client gameplay world.</summary>
internal static class NativeLoopReplica
{
	private const int MaxSources = 1024;
	private const int ReservedTraffic = 4096;
	private static readonly Dictionary<AudioLoopComponent, uint> Components = new();
	private static readonly SortedDictionary<uint, NativeLoopSource> Sources = new();
	private static readonly List<uint> Ended = new();
	private static readonly NativeLoopState Client = new();
	private static uint _lastSource;
	private const int MaxStoppedLocalVoices = 256;
	private static readonly Dictionary<AudioLoopComponent, CastStamp> LocalComponents = new();
	private static readonly Dictionary<CastEventKey, AudioLoopComponent> LocalVoices = new();
	private static readonly HashSet<CastEventKey> StoppedLocalVoices = new();
	private static readonly Queue<CastEventKey> StoppedLocalOrder = new();
	private static readonly Dictionary<uint, CastEventKey> RemoteIds = new();
	private static readonly HashSet<CastEventKey> RemoteVoices = new();
	private static readonly ConditionalWeakTable<NetworkPeer, RobotLaserAudio.Listener> LaserListeners = new();
	private static uint NextSource() => _lastSource = Protocol.Next(_lastSource);

	internal static void PresentLocal(AudioLoopComponent component)
	{
		if (!LocalComponents.TryGetValue(component, out var stamp)) {
			stamp = CastPredictionBridge.Birth(CastEventSite.Audio);
			if (stamp == null) { NativeAudioSystem.PresentLoop(component); return; }
			LocalComponents.Add(component, stamp);
		}
		if (RemoteVoices.Contains(stamp.Key.MatterEffectIdentity)) return;
		StoppedLocalVoices.Remove(stamp.Key.MatterEffectIdentity);
		if (LocalVoices.TryGetValue(stamp.Key.MatterEffectIdentity, out var old) && old != component)
			NativeAudioSystem.RebindLoop(old, component);
		LocalVoices[stamp.Key.MatterEffectIdentity] = component;
		NativeAudioSystem.PresentLoop(component);
	}

	internal static void StopLocal(AudioLoopComponent component, long frame)
	{
		bool hadStarted = NativeAudioSystem.StopLoop(component, frame);
		if (LocalComponents.Remove(component, out var stamp)) {
			var physical = stamp.Key.MatterEffectIdentity;
			if (LocalVoices.GetValueOrDefault(physical) == component)
				LocalVoices.Remove(physical);
			if (hadStarted && frame > 0 && !OwnerCastReconciliation.Abandoned(stamp) && StoppedLocalVoices.Add(physical)) {
				StoppedLocalOrder.Enqueue(physical);
				while (StoppedLocalOrder.Count > MaxStoppedLocalVoices)
					StoppedLocalVoices.Remove(StoppedLocalOrder.Dequeue());
			}
		}
	}

	internal static AudioLoopComponent TakeLocal(CastStamp stamp) =>
		stamp != null && LocalVoices.Remove(stamp.Key.MatterEffectIdentity, out var component) ? component : null;

	internal static bool ConsumeStoppedLocal(CastStamp stamp) =>
		stamp != null && StoppedLocalVoices.Remove(stamp.Key.MatterEffectIdentity);

	internal static Action<NativeLoopAttach> Attached { get; set; }
	internal static Action<NativeLoopUpdate> Updated { get; set; }
	internal static Action<uint, bool> Detached { get; set; }

	internal static void Observe(AudioLoopComponent component)
	{
		if (Main.netMode != NetmodeID.Server || !component.Active || component.World is not { } world)
			return;
		var sample = new NativeLoopSample(world.Frame, component.Entity.X, component.Entity.Y, Math.Clamp(component.Volume, 0, 1),
			component.Intensity, component.Intensity2, component.Speed);
		if (!sample.Valid)
			return;
		if (Components.TryGetValue(component, out uint id)) {
			NativeLoopSource source = Sources[id];
			Sources[id] = source with { Attach = source.Attach with { Sample = sample } };
			return;
		}
		if (Sources.Count >= MaxSources)
			return;
		var attach = new NativeLoopAttach(Protocol.Next(_lastSource), NativeSoundShot.BankName(component.S("file")),
			NativeSoundShot.NormalizeEvent(component.S("event_name")), component.B("calculate_material_lowpass"), false, sample);
		if (!attach.Valid)
			return;
		attach = attach with { Stamp = CastPredictionBridge.Birth(CastEventSite.Audio) };
		_lastSource = attach.Id;
		Components.Add(component, attach.Id);
		Sources.Add(attach.Id, new(attach, sample.Frame));
	}

	internal static void Forget(AudioLoopComponent component, long frame)
	{
		if (Main.netMode == NetmodeID.Server && Components.Remove(component, out uint id))
			Sources[id] = Sources[id] with { EndsAt = frame };
	}

	internal static void Collect(long frame)
	{
		foreach (var (id, source) in Sources)
			if (!source.Alive(frame))
				Ended.Add(id);
		foreach (uint id in Ended)
			Sources.Remove(id);
		Ended.Clear();
	}

	internal static void Send(NetworkPeer peer, long frame, bool materialsReady)
	{
		if (!peer.Projection.InitialReady)
			return;
		long now = Environment.TickCount64;
		int available = Math.Min(peer.Budget.Available(now), ReplicationTraffic.Server.Available(now)) -
			Protocol.Header - NetworkSession.EnvelopeBytes;
		var listener = NoitaScale.FromWorld(Main.player[peer.Guard.Sender].Center);
		TWorld world = TWorld.Instance;
		if (!LaserListeners.TryGetValue(peer, out var laser) && RobotLaserAudio.HasBeams(world, frame))
			laser = LaserListeners.GetOrCreateValue(peer);
		NativeLoopDelta delta;
		try {
			laser?.Stage(world, new(listener.X, listener.Y), frame, Sources, MaxSources, NextSource);
			delta = peer.AudioLoops.Prepare(Sources, _lastSource, frame, listener.X, listener.Y, available,
				materialsReady ? available - ReservedTraffic : 0);
		}
		finally { laser?.Unstage(Sources); }
		if (delta.Count == 0)
			return;
		NetworkSession.Send(peer, PacketKind.NativeLoopDelta, w => delta.Write(w,peer.Guard.ActorSession));
		peer.AudioLoops.Commit(delta);
	}

	internal static void Receive(NetworkPeer peer, BinaryReader reader)
	{
		NativeLoopDelta delta = NativeLoopDelta.Read(reader);
		Protocol.End(reader);
		Client.Apply(delta, attach => {
			if (attach.Stamp is { } stamp) {
				CastPredictionBridge.ForeignMaterial(peer,stamp.Key);
				var physical=stamp.Key.MatterEffectIdentity;
				RemoteIds.Add(attach.Id,physical);
				RemoteVoices.Add(physical);
			}
			Attached?.Invoke(attach);
		}, Updated, id => {
			if (RemoteIds.Remove(id, out var key)) RemoteVoices.Remove(key);
			Detached?.Invoke(id, true);
		});
	}

	internal static void Clear()
	{
		Client.Clear(id => Detached?.Invoke(id, false));
		NativeAudioSystem.CancelPendingRemoteLoopStarts();
		foreach (var component in LocalComponents.Keys) NativeAudioSystem.StopLoop(component, 0);
		LocalComponents.Clear(); LocalVoices.Clear(); StoppedLocalVoices.Clear(); StoppedLocalOrder.Clear();
		RemoteIds.Clear(); RemoteVoices.Clear();
		Components.Clear();
		Sources.Clear();
		LaserListeners.Clear();
		Ended.Clear();
		_lastSource = 0;
	}
}
