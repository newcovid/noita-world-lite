using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.Utilities;

namespace NoitaWorld.Content.Items;

/// <summary>The installed wand's ground rays and the image emitted at its first pickup.</summary>
public sealed class WandPickupVisuals : ModSystem
{
	private const string PickupEffect = "data/entities/particles/image_emitters/wand_effect.xml";
	private sealed record Burst(Vector2 At, ParticleEmission Emission, UnifiedRandom Random, long Start);
	internal readonly record struct GroundWand(NetworkPeer Picker, Guid Id, Vector2 At, int Slot);
	private static readonly List<Burst> Bursts = new();
	private static readonly List<(GroundWand Wand, long Expires)> Removed = new();
	private static EmitterSpec _pickup;
	private static int _pickupLifetime;
	private static (string Bank, string Root)? _pickupAudio;
	internal static EmitterSpec Source { get; private set; }

	public override void PostSetupContent()
	{
		if (Main.dedServ || NoitaRuntime.Factory is not { } factory)
			return;
		var component = factory.Xml.Load("data/entities/base_wand.xml")?.Components.FirstOrDefault(c =>
			c.Type == "SpriteParticleEmitterComponent" && c.Attrs.TryGetValue("sprite_file", out string sprite)
			&& sprite == "data/particles/ray.xml");
		if (component != null && factory.CreateComponent(component) is SpriteParticleEmitterBehaviour emitter)
			Source = emitter.Spec();
		else
			Mod.Logger.Warn("Noita wand pickup ray emitter is missing from the installed base wand.");

		var effect = factory.Xml.Load(PickupEffect);
		var audio = effect?.Components.FirstOrDefault(c => c.Type == "AudioComponent");
		if (audio != null && audio.Attrs.TryGetValue("file", out string bank) && audio.Attrs.TryGetValue("event_root", out string root)
			&& bank.Length > 0 && root.Length > 0) _pickupAudio = (bank, root);
		var image = effect?.Components.FirstOrDefault(c => c.Type == "ParticleEmitterComponent");
		var duration = effect?.Components.FirstOrDefault(c => c.Type == "LifetimeComponent");
		if (image != null && duration != null && factory.CreateComponent(image) is ParticleEmitterBehaviour grid) {
			EmitterSpec spec = grid.Spec();
			if (spec.File.Length > 0 && (spec.Flags & EmitterSpec.P.Loop) == 0 && NoitaRuntime.Image(spec.File) != null) {
				_pickup = spec;
				_pickupLifetime = factory.CreateComponent(duration).I("lifetime");
			}
		}
		if (_pickup == null || _pickupLifetime <= 0)
			Mod.Logger.Warn("Noita wand pickup image emitter or lifetime is missing from the installed data.");
	}

	internal static void Play(Player picker) => Play(PickupPosition(picker));
	internal static void PlayClaim(Player picker)
	{
		Play(picker);
		NetworkNotices.ShowLocal("$itemtitle_wand_pickup", "");
	}

	internal static void PublishClaim(NetworkPeer picker, Vector2 fallback) =>
		Publish(picker?.Guard.Sender ?? -1, picker == null ? fallback : PickupPosition(Main.player[picker.Guard.Sender]));

	private static Vector2 PickupPosition(Player picker) => InheritTransformBehaviour.NativePlayerPosition(picker) * NoitaScale.Px;

	private static void Play(Vector2 at)
	{
		if (_pickupAudio is { } audio) {
			Vector2 native = NoitaScale.FromWorld(at);
			NativeAudioSystem.TryPlay(audio.Bank, audio.Root + "/create", native.X, native.Y, fallback: null);
		}
		if (_pickup != null && _pickupLifetime > 0 && Bursts.Count < 64)
			Bursts.Add(new(at, new ParticleEmission(), new UnifiedRandom(Random.Shared.Next()), NoitaWand.Frame + 1));
	}

	internal static GroundWand? BeforeSyncItem(int sender, int slot)
	{
		if ((uint)slot >= Main.maxItems) return null;
		Item item = Main.item[slot];
		if (!item.active || item.playerIndexTheItemIsReservedFor != sender ||
			item.ModItem is not NoitaWand { GroundPickupNoticePending: true } wand ||
			!NetworkSession.Peers.TryGetValue(sender, out var peer) || !peer.Projection.InitialReady) return null;
		Player picker = Main.player[sender];
		if (!picker.active || picker.dead ||
			Vector2.DistanceSquared(picker.Center, item.Center) > 128 * 128) return null;
		return new(peer, wand.NetworkId, PickupPosition(picker), slot);
	}

	internal static void AfterSyncItem(GroundWand wand)
	{
		if (!Main.item[wand.Slot].active)
			NetworkSession.QueuePeerAction(wand.Picker, () => {
				if (Removed.Count < Main.maxItems)
					Removed.Add((wand, NoitaWand.Frame + 120));
			});
	}

	internal static void Receive(NetworkPeer peer, BinaryReader reader)
	{
		var at = new Vector2(Protocol.Finite(reader), Protocol.Finite(reader));
		Protocol.End(reader);
		NetworkSession.QueueClientAction(peer, () => Play(at));
	}

	public override void PostUpdateEverything()
	{
		if (Main.netMode == NetmodeID.Server) {
			PublishAcceptedPickups();
			return;
		}
		if (Bursts.Count == 0) return;
		bool client = Main.netMode == NetmodeID.MultiplayerClient;
		Particles particles = client ? CosmeticReplica.ClientParticles : TWorld.Instance?.Particles;
		if (particles == null) return;
		var matter = client ? ClientMatter.World : MatterSystem.World;
		long frame = NoitaWand.Frame;
		for (int i = Bursts.Count - 1; i >= 0; i--) {
			Burst burst = Bursts[i];
			if (frame < burst.Start) continue;
			if (burst.Emission.Done || frame - burst.Start >= _pickupLifetime) {
				Bursts.RemoveAt(i);
				continue;
			}
			burst.Emission.Update(_pickup, burst.At, 0, (at, velocity, life) => {
				var (x, y) = Matter.Cell(at);
				if (matter != null) {
					matter.MaterialAt(x, y, out bool occupied);
					if (occupied) return;
				}
				ParticleEmission.Cosmetic(particles, _pickup, at, velocity, life);
			}, (from, to) => !TileRay.Cast(from, to, out _, out _, out _, pixels: true, displayMatter: matter), random: burst.Random);
		}
	}

	private static void PublishAcceptedPickups()
	{
		for (int i = Removed.Count - 1; i >= 0; i--) {
			var (wand, expires) = Removed[i];
			int sender = wand.Picker.Guard.Sender;
			if (NoitaWand.Frame >= expires || !ReferenceEquals(NetworkSession.Peers.GetValueOrDefault(sender), wand.Picker)) {
				Removed.RemoveAt(i);
				continue;
			}
			Player picker = Main.player[sender];
			// The ground slot's removal alone also occurs for discarded items. Match the real inventory receipt by ID.
			bool Received(Item item) => item?.ModItem is NoitaWand { GroundPickupNoticePending: false } received && received.NetworkId == wand.Id;
			if (!picker.inventory.Any(Received) && !picker.bank4.item.Any(Received)) continue;
			Removed.RemoveAt(i);
			Publish(sender, wand.At);
		}
	}

	private static void Publish(int picker, Vector2 at)
	{
		foreach (NetworkPeer observer in NetworkSession.Peers.Values) {
			int recipient = observer.Guard.Sender;
			if (recipient == picker || !observer.Projection.InitialReady || !Main.player[recipient].active ||
				Vector2.DistanceSquared(Main.player[recipient].Center, at) > 2400 * 2400) continue;
			NetworkSession.Send(observer, PacketKind.WandPickupFx, w => { w.Write(at.X); w.Write(at.Y); });
		}
	}

	internal static void Clear() { Bursts.Clear(); Removed.Clear(); }
	public override void OnWorldUnload() => Clear();
	public override void Unload() { Source = _pickup = null; _pickupLifetime = 0; _pickupAudio = null; Clear(); }
}
