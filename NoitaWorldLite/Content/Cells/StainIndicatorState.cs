using System;
using System.IO;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Cells;

internal readonly record struct HeadStainDisplay(ushort StatusIndex, float Fill);

/// <summary>One bounded set of status snapshots and its reusable draw view.</summary>
internal sealed class HeadStainList
{
	private readonly HeadStainGlyph[] _samples = new HeadStainGlyph[HeadStainGlyph.MaxGlyphs];
	private readonly HeadStainDisplay[] _display = new HeadStainDisplay[HeadStainGlyph.MaxGlyphs];
	private int _count;
	private uint _receivedFrame;
	private double _receivedAge;
	internal HeadEffectGlyph[] Effects { get; set; } = Array.Empty<HeadEffectGlyph>();
	internal Vector2? AnchorOffset { get; set; }
	internal bool Visible => _count != 0 || Effects.Length != 0;

	internal ReadOnlySpan<HeadStainGlyph> Samples => _samples.AsSpan(0, _count);

	internal bool Update(ReadOnlySpan<HeadStainGlyph> samples, ReadOnlySpan<HeadStainDisplay> exact = default)
	{
		bool changed = !HeadStainGlyph.SameTargets(Samples, samples);
		samples.CopyTo(_samples);
		exact.CopyTo(_display);
		_count = samples.Length;
		return changed;
	}

	internal void Receive(ReadOnlySpan<HeadStainGlyph> samples, double ageMilliseconds)
	{
		Update(samples);
		_receivedAge = ageMilliseconds;
		_receivedFrame = Main.GameUpdateCount;
	}

	internal ReadOnlySpan<HeadStainDisplay> Draw(bool replica = false)
	{
		if (!replica) return _display.AsSpan(0, _count);
		double age = _receivedAge + unchecked(Main.GameUpdateCount - _receivedFrame) * (1000d / 60d);
		for (int i = 0; i < _count; i++) {
			HeadStainGlyph glyph = _samples[i];
			float amount = glyph.ShownAt(age);
			_display[i] = new(glyph.Status, Fill(amount));
		}
		return _display.AsSpan(0, _count);
	}

	internal static float Fill(float amount) => Math.Clamp((amount - SpriteStains.On) / (1f - SpriteStains.On), 0f, 1f);
}

public sealed partial class StainIndicatorNPC
{
	private volatile HeadStainList _head;
	private NPC _npc;

	public override void SetDefaults(NPC npc)
	{
		_npc = npc;
		_head = null;
	}

	internal void Publish(NPC npc, HeadStainList source)
	{
		_npc = npc;
		ReadOnlySpan<HeadStainGlyph> samples = source == null ? default : source.Samples;
		if (_head == null && samples.IsEmpty) return;
		HeadStainList head = _head ??= new();
		bool changed;
		lock (head) {
			bool wasVisible = head.Visible;
			changed = head.Update(samples, source == null ? default : source.Draw());
			if (wasVisible != head.Visible)
				RefreshAnchor(head, TWorld.Instance?.NpcEntityIfAny(npc));
		}
		if (changed && Main.netMode == NetmodeID.Server)
			npc.netUpdate = true;
	}

	internal ReadOnlySpan<HeadStainDisplay> HeadGlyphs() => _npc is { active: true, life: > 0 } && _head is { } head
		? head.Draw(Main.netMode == NetmodeID.MultiplayerClient) : default;

	internal static ReadOnlySpan<HeadEffectGlyph> HeadEffects(NPC npc) => npc is { active: true, life: > 0 } &&
		npc.TryGetGlobalNPC(out StainIndicatorNPC visual) && visual._head is { } head ? head.Effects : default;

	internal bool HasHeadEffects => _head?.Effects.Length > 0;

	internal static Vector2? HeadAnchor(NPC npc) => npc.TryGetGlobalNPC(out StainIndicatorNPC visual) &&
		visual._head?.AnchorOffset is { } offset ? npc.position + offset : null;

	private void ReadDrawHead(NPC npc, out ReadOnlySpan<HeadStainDisplay> stains, out ReadOnlySpan<HeadEffectGlyph> effects, out Vector2? anchor)
	{
		HeadStainList head = _head;
		stains = head == null ? default : head.Draw(Main.netMode == NetmodeID.MultiplayerClient);
		effects = head == null ? default : head.Effects;
		anchor = head?.AnchorOffset is { } offset ? npc.position + offset : null;
	}

	internal void PublishEffects(NpcProxy proxy, ReadOnlySpan<HeadEffectGlyph> effects)
	{
		NPC npc = proxy.Npc;
		if (!npc.active || npc.life <= 0 || _head == null && effects.IsEmpty) return;
		HeadStainList head = _head ??= new();
		bool changed;
		lock (head) {
			changed = !HeadEffectGlyphs.Same(head.Effects, effects);
			if (changed) head.Effects = effects.IsEmpty ? Array.Empty<HeadEffectGlyph>() : effects.ToArray();
			changed |= RefreshAnchor(head, proxy);
		}
		if (changed && Main.netMode == NetmodeID.Server) npc.netUpdate = true;
	}

	private static bool RefreshAnchor(HeadStainList head, NpcProxy proxy)
	{
		Vector2? offset = head.Visible ? HeadGlyphAnchor.Capture(proxy) : null;
		if (offset == head.AnchorOffset) return false;
		head.AnchorOffset = offset;
		return true;
	}

	public override void SendExtraAI(NPC npc, BitWriter bitWriter, BinaryWriter binaryWriter)
	{
		if (_head is not { } head) {
			HeadStainGlyph.WriteList(binaryWriter, default);
			HeadEffectGlyphs.WriteList(binaryWriter, default);
			return;
		}
		lock (head) {
			HeadStainGlyph.WriteList(binaryWriter, head.Samples);
			if (!head.Samples.IsEmpty) binaryWriter.Write(Environment.TickCount64);
			HeadEffectGlyphs.WriteList(binaryWriter, head.Effects);
			if (head.Visible) {
				binaryWriter.Write(head.AnchorOffset.HasValue);
				if (head.AnchorOffset is { } offset) {
					binaryWriter.Write(offset.X);
					binaryWriter.Write(offset.Y);
				}
			}
		}
	}

	public override void ReceiveExtraAI(NPC npc, BitReader bitReader, BinaryReader binaryReader)
	{
		_npc = npc;
		HeadStainGlyph[] samples = HeadStainGlyph.ReadList(binaryReader);
		long sentAt = samples.Length == 0 ? 0 : binaryReader.ReadInt64();
		HeadEffectGlyph[] effects = HeadEffectGlyphs.ReadList(binaryReader);
		if (samples.Length == 0 && effects.Length == 0) {
			_head = null;
			return;
		}
		// tML may receive ExtraAI on the TCP thread. Publish a complete snapshot to the draw thread.
		Vector2? offset = binaryReader.ReadBoolean() ? new Vector2(Protocol.Finite(binaryReader), Protocol.Finite(binaryReader)) : null;
		var head = new HeadStainList { Effects = effects, AnchorOffset = offset };
		if (samples.Length != 0) head.Receive(samples, WorldReplication.EstimatedAge(sentAt));
		_head = head;
	}
}
