using System;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>Recent authoritative alpha states for a binary light, newest first in the low bits.</summary>
public struct LightBlinkHistory
{
	public const int MaxSamples = 8;
	public const int TickMask = 0x7FFF;
	internal const int MaxFadeTicks = 4096;
	public uint Tick { get; private set; }
	public byte Bits { get; private set; }
	public int Count { get; private set; }
	public bool Lit => (Bits & 1) != 0;

	public void Sample(uint tick, bool lit)
	{
		int value = lit ? 1 : 0;
		if (Count != 0 && Tick == tick) {
			Bits = (byte)((Bits & ~1) | value);
			return;
		}
		if (Count == 0 || unchecked(tick - Tick) != 1) {
			Bits = 0;
			Count = 0;
		}
		Bits = unchecked((byte)((Bits << 1) | value));
		Count = Math.Min(Count + 1, MaxSamples);
		Tick = tick;
	}

	internal LightBlinkHistory EndingAt(uint tick)
	{
		uint age = unchecked(Tick - tick);
		return age < Count ? new() { Tick = tick, Bits = (byte)(Bits >> (int)age), Count = Count - (int)age } : default;
	}

	public static bool Visible(int bits, int count, uint newest, uint tick, uint tickMask = uint.MaxValue)
	{
		uint age = unchecked(newest - tick) & tickMask;
		return age < count && (bits & (1 << (int)age)) != 0;
	}

	/// <summary>Noita's 15-bit LCG roll, including both endpoints.</summary>
	public static float Roll(ref uint state) => Entities.NoitaRandom.EngineUnit(ref state);
}

internal readonly record struct LightBlinkPhase(uint Tick, bool History, uint End = 0);

/// <summary>Play one source light sample per client update, retaining a short history against irregular arrival.</summary>
internal sealed class LightBlinkPlayback
{
	private const int BufferFrames = 3;
	private readonly object _gate = new();
	private bool _active, _terminal, _draining;
	private uint _latest, _shown, _local;
	private uint _fadeTick, _fadeLocal;

	internal void Receive(uint latest, int count, uint local)
	{
		lock (_gate) {
			if (_terminal) return;
			uint oldest = unchecked(latest - (uint)(count - 1));
			if (!_active) {
				_active = true;
				_shown = unchecked(latest - (uint)Math.Min(count - 1, BufferFrames));
				_local = local;
			}
			else if (unchecked((int)(oldest - _shown)) > 0) {
				_shown = oldest;
				_local = local;
			}
			_latest = latest;
		}
	}

	internal void ReceiveTerminal(uint latest, int count, uint serverTick, uint local)
	{
		lock (_gate) {
			if (!_terminal) {
				_terminal = true;
				// Only an existing viewer catches up on a recent tail. The fade clock keeps advancing during playback.
				_draining = _active && unchecked(serverTick - latest) <= LightBlinkHistory.MaxSamples &&
					unchecked((int)(latest - _shown)) > 0;
				if (_draining) {
					uint oldest = unchecked(latest - (uint)(count - 1));
					if (unchecked((int)(oldest - _shown)) > 0) {
						_shown = oldest;
						_local = local;
					}
				}
				_latest = latest;
				_fadeTick = serverTick;
			}
			else {
				uint projected = unchecked(_fadeTick + (local - _fadeLocal));
				_fadeTick = unchecked((int)(serverTick - projected)) > 0 ? serverTick : projected;
			}
			_fadeLocal = local;
		}
	}

	internal uint Show(uint local) => ShowPhase(local).Tick;

	internal LightBlinkPhase ShowPhase(uint local)
	{
		lock (_gate) {
			if (_terminal) {
				if (_draining) {
					if (local == _local) return new(_shown, true);
					if (_shown != _latest) {
						_local = local;
						return new(unchecked(++_shown), true);
					}
					_draining = false;
				}
				return new(unchecked(_fadeTick + (local - _fadeLocal)), false, _latest);
			}
			_shown = unchecked(_shown + Math.Min(local - _local, _latest - _shown));
			_local = local;
			return new(_shown, true);
		}
	}
}
