using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using Terraria;

namespace NoitaWorld.Content.Multiplayer;

public sealed partial class EntityReplica
{
	private const uint StainRefresh = 240, StainLifetime = 360;
	private const int StainBytesPerSend = 4352, StainSamplesPerSend = 4;
	private sealed class StainSource(string image, SpriteStainLayout layout, SpriteStains pixels, uint binding)
	{
		internal readonly string Image = image;
		internal readonly SpriteStainLayout Layout = layout;
		internal readonly SpriteStains Pixels = pixels;
		internal readonly uint Binding = binding;
		internal uint Seen, Revision;
		internal Vector2 Position;
		internal byte[] Encoded;
	}
	private sealed record ReceivedStain(EntitySpriteStain Sample, string Image, uint At, object TextureKey);
	private static uint _stainBinding;
	private static readonly Dictionary<(int Entity, SpriteStains Grid), StainSource> StainSources = new();
	private static readonly List<(int Entity, SpriteStains Grid)> GoneStains = new();
	private static readonly List<(int Entity, StainSource Source, uint Age)> StainCandidates = new();

	private static void RecordStains(CreatureProxy owner, Vector2 position)
	{
		foreach (var selected in Recorder.StainParts) {
			DrawPart part = Recorder.Parts[selected.Index];
			var key = (owner.Id, selected.Pixels);
			if (!StainSources.TryGetValue(key, out StainSource source) || source.Image != part.Image || source.Layout != selected.Layout) {
				_stainBinding = Protocol.Next(_stainBinding);
				StainSources[key] = source = new StainSource(part.Image, selected.Layout, selected.Pixels, _stainBinding);
			}
			uint revision = selected.Pixels.Revision;
			if (source.Encoded == null || revision != source.Revision) {
				source.Encoded = EntitySpriteStain.EncodeGrid(selected.Pixels);
				source.Revision = revision;
			}
			source.Seen = Main.GameUpdateCount;
			source.Position = position;
			Recorder.Parts[selected.Index] = part with {
				Flags = (byte)(part.Flags | DrawPart.StainSprite | (selected.Invisible ? DrawPart.Invisible : 0)),
				Tint = selected.Tint, StainBinding = source.Binding,
			};
		}
	}

	private static void PruneStains()
	{
		foreach (var (key, source) in StainSources)
			if (source.Seen != Main.GameUpdateCount)
				GoneStains.Add(key);
		foreach (var key in GoneStains)
			StainSources.Remove(key);
		GoneStains.Clear();
	}

	private static bool HasStainPart(in EntityLook look, uint binding, string image = null)
	{
		foreach (DrawPart part in look.Parts)
			if (part.HasStainBinding && part.StainBinding == binding && (image == null || part.Image == image))
				return true;
		return false;
	}

	private static void ReconcileSentStains(NetworkPeer peer, EntityFrame frame)
	{
		foreach (int id in frame.Gone)
			peer.SpriteStains.Remove(id);
		Span<uint> gone = stackalloc uint[EntitySpriteStain.MaxBindings];
		foreach (var (id, look) in frame.Shown) {
			if (!peer.SpriteStains.TryGetValue(id, out var receipts))
				continue;
			int count = 0;
			foreach (uint binding in receipts.Keys)
				if (!HasStainPart(look, binding))
					gone[count++] = binding;
			foreach (uint binding in gone[..count])
				receipts.Remove(binding);
			if (receipts.Count == 0)
				peer.SpriteStains.Remove(id);
		}
	}

	internal static void SendSpriteStains(NetworkPeer peer)
	{
		uint tick = Main.GameUpdateCount;
		if (tick % 4 != 0 || StainSources.Count == 0)
			return;
		var (center, hx, hy) = Interest(peer);
		foreach (var (key, source) in StainSources) {
			if (!peer.Entities.KnowsStain(key.Entity, source.Binding, source.Image) || Math.Abs(source.Position.X - center.X) > hx ||
				Math.Abs(source.Position.Y - center.Y) > hy)
				continue;
			uint age = uint.MaxValue;
			if (peer.SpriteStains.TryGetValue(key.Entity, out var receipts) && receipts.TryGetValue(source.Binding, out var sent)) {
				age = unchecked(tick - sent.At);
				if (age < StainRefresh && sent.Revision == source.Revision)
					continue;
			}
			StainCandidates.Add((key.Entity, source, age));
		}
		StainCandidates.Sort(static (a, b) => {
			int age = b.Age.CompareTo(a.Age);
			if (age != 0) return age;
			int entity = a.Entity.CompareTo(b.Entity);
			return entity != 0 ? entity : a.Source.Binding.CompareTo(b.Source.Binding);
		});
		int sentCount = 0, remaining = StainBytesPerSend;
		long now = Environment.TickCount64;
		foreach (var (id, source, _) in StainCandidates) {
			int bytes = EntitySpriteStain.MetadataBytes + source.Encoded.Length + Protocol.Header + NetworkSession.EnvelopeBytes;
			if (bytes > remaining || bytes > Math.Min(peer.Budget.Available(now), ReplicationTraffic.Server.Available(now)) - 4096)
				continue;
			var sample = new EntitySpriteStain(id, source.Binding, peer.Entities.ImageId(source.Image), tick, source.Layout, source.Pixels);
			NetworkSession.Send(peer, PacketKind.EntitySpriteStains, writer => sample.Write(writer, source.Encoded));
			if (!peer.SpriteStains.TryGetValue(id, out var receipts))
				peer.SpriteStains[id] = receipts = new();
			receipts[source.Binding] = (source.Revision, tick);
			remaining -= bytes;
			if (++sentCount == StainSamplesPerSend)
				break;
		}
		StainCandidates.Clear();
	}

	internal static void ReceiveSpriteStains(BinaryReader reader)
	{
		EntitySpriteStain sample = EntitySpriteStain.Read(reader, MatterSystem.Rules?.Table.Count ?? 0);
		Protocol.End(reader);
		if (!Shown.TryGetValue(sample.Entity, out Remote remote) || sample.Tick < remote.FirstTick ||
			!Images.TryGetValue(sample.Image, out string image) || !HasStainPart(remote.Cur, sample.Binding, image))
			return;
		var (family, segment) = EntitySpriteStain.WormSprite(image);
		bool worm = family != WormStainFamily.None;
		if (worm && !sample.MatchesWormLayout(family, segment))
			throw new InvalidDataException("worm stain layout");

		// The receiver publishes an immutable snapshot for the draw thread. A packet changes just one binding.
		ReceivedStain[] previous = Volatile.Read(ref remote.Stains);
		int index = Array.FindIndex(previous, entry => entry.Sample.Binding == sample.Binding);
		bool exists = index >= 0;
		if (exists && sample.Tick <= previous[index].Sample.Tick || !exists && previous.Length == EntitySpriteStain.MaxBindings)
			return;
		var next = new ReceivedStain[previous.Length + (exists ? 0 : 1)];
		Array.Copy(previous, next, previous.Length);
		object textureKey = exists ? previous[index].TextureKey : worm ? new object() : remote;
		next[exists ? index : previous.Length] = new(sample, image, Main.GameUpdateCount, textureKey);
		Volatile.Write(ref remote.Stains, next);
	}

	private static void CheckStainBindings(Remote remote, in EntityLook look)
	{
		ReceivedStain[] previous = Volatile.Read(ref remote.Stains);
		int kept = 0, keepMask = 0;
		for (int i = 0; i < previous.Length; i++) {
			ReceivedStain entry = previous[i];
			if (HasStainPart(look, entry.Sample.Binding, entry.Image)) {
				kept++;
				keepMask |= 1 << i;
			}
		}
		if (kept == previous.Length)
			return;
		var next = kept == 0 ? Array.Empty<ReceivedStain>() : new ReceivedStain[kept];
		for (int i = 0, target = 0; i < previous.Length; i++)
			if ((keepMask & (1 << i)) != 0)
				next[target++] = previous[i];
		Volatile.Write(ref remote.Stains, next);
		for (int i = 0; i < previous.Length; i++)
			if ((keepMask & (1 << i)) == 0 && !ReferenceEquals(previous[i].TextureKey, remote))
				SpriteStainRenderer.RetireRemoteFrame(previous[i].TextureKey);
	}

	private static void ForgetStains(Remote remote)
	{
		foreach (ReceivedStain entry in Interlocked.Exchange(ref remote.Stains, Array.Empty<ReceivedStain>()))
			if (!ReferenceEquals(entry.TextureKey, remote))
				SpriteStainRenderer.RetireRemoteFrame(entry.TextureKey);
	}

	private static void ApplyStains(Remote remote, in DrawPart part, ref Texture2D texture, ref Rectangle source, ref Color tint)
	{
		if (!part.HasStainBinding)
			return;
		bool invisible = (part.Flags & DrawPart.Invisible) != 0;
		foreach (ReceivedStain entry in Volatile.Read(ref remote.Stains)) {
			if (entry.Sample.Binding != part.StainBinding || entry.Image != part.Image || unchecked(Main.GameUpdateCount - entry.At) >= StainLifetime)
				continue;
			if (SpriteStainRenderer.RemoteFrame(entry.TextureKey, part.Image, source, entry.Sample, invisible) is { } mapped) {
				texture = mapped;
				source = mapped.Bounds;
				return;
			}
			break;
		}
		if (invisible)
			tint = SpriteBehaviour.InvisibleTint(tint);
	}
}
