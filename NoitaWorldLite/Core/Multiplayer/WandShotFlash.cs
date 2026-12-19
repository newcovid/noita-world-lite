using System;
using System.IO;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>One accepted colored-root cast. The envelope authenticates the server and the world session.</summary>
internal readonly record struct WandShotFlash(byte Player, uint Actor, uint Tick, long CastAt, byte Slot, Guid Wand, uint Rgb)
{
	internal uint Input { get; init; }
	internal const int Bytes = 1 + 4 + 4 + 8 + 1 + 16 + 4 + 3;
	internal const int FreshMilliseconds = 250;
	internal const int DisplayFrames = 2;

	internal bool Valid => Player < byte.MaxValue && Actor != 0 && CastAt >= 0 && Slot <= 58 && Wand != Guid.Empty &&
		(Rgb & 0xFF000000u) == 0 && ((byte)Rgb == 255 || (byte)(Rgb >> 8) == 255 || (byte)(Rgb >> 16) == 255);

	internal bool Matches(int player, uint actor, int slot, Guid wand) =>
		Player == player && Actor == actor && Slot == slot && Wand == wand;

	internal void Write(BinaryWriter writer)
	{
		if (!Valid) throw new InvalidDataException("wand shot flash bounds");
		writer.Write(Player);
		writer.Write(Actor);
		writer.Write(Tick);
		writer.Write(CastAt);
		writer.Write(Slot);
		Span<byte> id = stackalloc byte[16];
		Wand.TryWriteBytes(id);
		writer.Write(id);
		writer.Write(Input);
		writer.Write((byte)Rgb);
		writer.Write((byte)(Rgb >> 8));
		writer.Write((byte)(Rgb >> 16));
	}

	internal static WandShotFlash Read(BinaryReader reader)
	{
		if (reader.BaseStream.Length - reader.BaseStream.Position != Bytes)
			throw new InvalidDataException("wand shot flash length");
		byte player = reader.ReadByte(); uint actor = reader.ReadUInt32(), tick = reader.ReadUInt32(); long castAt = reader.ReadInt64();
		byte slot = reader.ReadByte(); Guid wand = Protocol.Guid(reader); uint input = reader.ReadUInt32();
		var shot = new WandShotFlash(player, actor, tick, castAt, slot, wand,
			(uint)(reader.ReadByte() | reader.ReadByte() << 8 | reader.ReadByte() << 16)) { Input = input };
		if (!shot.Valid) throw new InvalidDataException("wand shot flash bounds");
		return shot;
	}
}

/// <summary>A receiver-owned latch for one player slot and server world session.</summary>
internal sealed class WandShotFlashPlayback
{
	private uint _seenActor, _seenTick;
	private WandShotFlash _shot;
	private WandShotFlash[] _predicted;
	private uint _receivedFrame;
	private uint? _firstDraw;

	internal void Predict(in WandShotFlash shot, uint frame)
	{
		if (shot.Input == 0 || !shot.Valid) return;
		_predicted ??= new WandShotFlash[WandUpdateQueue.MaxQueued];
		_predicted[shot.Input % _predicted.Length] = shot;
		Begin(shot, frame);
	}
	private void Begin(in WandShotFlash shot, uint frame)
	{
		_shot = shot;
		_receivedFrame = frame;
		_firstDraw = null;
	}

	internal bool TryReceive(in WandShotFlash shot, int player, uint actor, int slot, Guid wand, uint receivedFrame, double ageMilliseconds)
	{
		if (!shot.Valid || shot.Player != player || shot.Actor != actor || actor < _seenActor ||
			actor == _seenActor && unchecked((int)(shot.Tick - _seenTick)) <= 0)
			return false;
		if (actor != _seenActor && _shot.Actor != actor) Hide();
		_seenActor = actor;
		_seenTick = shot.Tick;
		// A trusted event is consumed even if its appearance has already expired or changed.
		if (!shot.Matches(player, actor, slot, wand) || !(ageMilliseconds >= 0 && ageMilliseconds < WandShotFlash.FreshMilliseconds))
			return false;
		if (shot.Input != 0 && _predicted != null) {
			var predicted = _predicted[shot.Input % _predicted.Length];
			if (predicted.Input == shot.Input && predicted.Matches(player, actor, slot, wand) && predicted.Rgb == shot.Rgb)
				return false;
		}
		Begin(shot, receivedFrame);
		return true;
	}

	internal uint ColorAt(int player, uint actor, int slot, Guid wand, uint frame)
	{
		if (_shot.Actor == 0) return 0;
		if (!_shot.Matches(player, actor, slot, wand)) {
			Hide();
			return 0;
		}
		// Network apply can run before or after the host advances the tick for the next draw.
		if (_firstDraw == null && unchecked(frame - _receivedFrame) <= 1)
			_firstDraw = frame;
		if (_firstDraw is { } start && unchecked(frame - start) < WandShotFlash.DisplayFrames)
			return _shot.Rgb;
		Hide();
		return 0;
	}

	internal void ObserveHeld(int player, uint actor, int slot, Guid wand)
	{
		if (_shot.Actor != 0 && !_shot.Matches(player, actor, slot, wand)) Hide();
	}

	internal void Hide()
	{
		_shot = default;
		_firstDraw = null;
	}

	internal void Reset()
	{
		Hide();
		_seenActor = _seenTick = 0;
		_predicted = null;
	}
}
