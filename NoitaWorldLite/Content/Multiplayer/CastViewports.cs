using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Multiplayer;
using Terraria;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>The server's camera union uses the viewport each connected client actually reported. Ordinary
/// player motion already supplies their centres; only a changed set of viewport sizes crosses the wire.</summary>
internal static class CastViewports
{
	private const int MaxPlayerSlots = 255, MinViewWidth = 320, MaxViewWidth = 4096, MinViewHeight = 200, MaxViewHeight = 2160;
	private readonly record struct View(byte Player, ushort Width, ushort Height);
	private sealed class Cursor { internal uint Revision; }
	private static readonly List<View> Building = new();
	private static View[] _published = [];
	private static View[] _received;
	private static uint _revision;
	private static readonly ConditionalWeakTable<NetworkPeer, Cursor> Cursors = new();

	internal static void Collect(NetworkPeer[] peers)
	{
		if (!peers.Any(p => p.Guard.Ready)) return;
		Building.Clear();
		foreach (var p in peers) {
			int slot = p.Guard.Sender;
			if (Main.player[slot] is { active: true } && p.ViewWidth > 0 && p.ViewHeight > 0)
				Building.Add(new((byte)slot, (ushort)p.ViewWidth, (ushort)p.ViewHeight));
		}
		if (_revision != 0 && System.Runtime.InteropServices.CollectionsMarshal.AsSpan(Building).SequenceEqual(_published)) return;
		_published = Building.ToArray();
		_revision++;
	}

	internal static void Send(NetworkPeer peer)
	{
		if (!peer.Guard.Ready || _revision == 0) return;
		var cursor = Cursors.GetOrCreateValue(peer);
		if (cursor.Revision == _revision) return;
		NetworkSession.Send(peer, PacketKind.CastViewports, w => {
			w.Write(checked((byte)_published.Length));
			foreach (var view in _published) { w.Write(view.Player); w.Write(view.Width); w.Write(view.Height); }
		});
		cursor.Revision = _revision;
	}

	internal static void Receive(NetworkPeer peer, BinaryReader reader)
	{
		var views = new View[reader.ReadByte()];
		Span<bool> seen = stackalloc bool[MaxPlayerSlots];
		seen.Clear();
		for (int i = 0; i < views.Length; i++) {
			var view = new View(reader.ReadByte(), reader.ReadUInt16(), reader.ReadUInt16());
			if (view.Player >= seen.Length || seen[view.Player] ||
				view.Width is < MinViewWidth or > MaxViewWidth || view.Height is < MinViewHeight or > MaxViewHeight)
				throw new InvalidDataException("cast viewport");
			seen[view.Player] = true;
			views[i] = view;
		}
		Protocol.End(reader);
		_received = views;
	}

	internal static void Reset() => _received = null;

	private static View[] Required => _received ?? throw new InvalidOperationException("waiting for the authoritative camera bounds");

	private static IEnumerable<(View view, Player player)> Living()
	{
		foreach (var view in Required) {
			var player = Main.player[view.Player];
			if (player is not { active: true }) throw new InvalidOperationException("waiting for the camera owner's position");
			if (!player.dead) yield return (view, player);
		}
	}

	internal static IEnumerable<Rectangle> Areas()
	{
		foreach (var (view, player) in Living()) yield return Bounds(player.Center, view.Width, view.Height);
	}

	internal static IEnumerable<(int id,Core.Physics.FlyingPathSearch.Point camera)> PathCameras()
	{
		foreach (var (view, player) in Living())
			yield return (view.Player, new((int)(player.Center.X / NoitaScale.Px), (int)(player.Center.Y / NoitaScale.Px)));
	}
	internal static IEnumerable<(float x, float y)> Centers()
	{
		foreach (var (_, player) in Living()) yield return (player.Center.X / NoitaScale.Px, player.Center.Y / NoitaScale.Px);
	}

	// A camera-bound component can load an entity as well as emit sprites. Dedicated servers also count dead spectators.
	internal static bool NearSprite(Vector2 position, float distance)
	{
		bool missing = false;
		foreach (var view in Required) {
			var player = Main.player[view.Player];
			if (player is not { active: true }) { missing = true; continue; }
			var size = new Vector2(view.Width, view.Height);
			if (SpriteEmission.WithinViewport(position, distance, player.Center - size * .5f, size)) return true;
		}
		if (missing) throw new InvalidOperationException("waiting for the camera owner's position");
		return false;
	}

	internal static Rectangle Bounds(Vector2 center, int width, int height) =>
		new((int)center.X - width / 2, (int)center.Y - height / 2, width, height);
	internal static (float x, float y, float w, float h) Union(IEnumerable<Rectangle> views)
	{
		Rectangle? union = null;
		foreach (var view in views) union = union.HasValue ? Rectangle.Union(union.Value, view) : view;
		return union is { } area ? (area.X / NoitaScale.Px, area.Y / NoitaScale.Px, area.Width / NoitaScale.Px, area.Height / NoitaScale.Px) : default;
	}
}
