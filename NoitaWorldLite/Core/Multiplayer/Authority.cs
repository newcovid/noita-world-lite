using System;
using System.Threading;

namespace NoitaWorld.Core.Multiplayer;

public enum LuaPhase { Data, Gameplay }

/// <summary>The host supplies its current role; headless worlds default to single player.</summary>
public static class Authority
{
	public static Func<PeerRole> Role { get; set; } = () => PeerRole.SinglePlayer;
	private static long _dataCalls, _gameplayCalls, _clientGameplayCalls, _predictionLuaCalls, _deniedWrites, _ticks;
	public static long DataCalls => Interlocked.Read(ref _dataCalls);
	public static long GameplayCalls => Interlocked.Read(ref _gameplayCalls);
	public static long ClientGameplayCalls => Interlocked.Read(ref _clientGameplayCalls);
	public static long PredictionLuaCalls => Interlocked.Read(ref _predictionLuaCalls);
	public static long DeniedWrites => Interlocked.Read(ref _deniedWrites);
	public static long GameplayTicks => Interlocked.Read(ref _ticks);
	public static bool IsOwner => Role() != PeerRole.Client;
	public static bool Write()
	{
		if (IsOwner) return true;
		Interlocked.Increment(ref _deniedWrites);
		return false;
	}
	public static void RequireOwner()
	{
		if (!Write()) throw new InvalidOperationException("gameplay is owned by the server");
	}
	public static void Lua(LuaPhase phase)
	{
		if (phase == LuaPhase.Data) { Interlocked.Increment(ref _dataCalls); return; }
		if (!IsOwner) {
			Interlocked.Increment(ref _clientGameplayCalls);
			throw new InvalidOperationException("client gameplay Lua");
		}
		Interlocked.Increment(ref _gameplayCalls);
	}

	internal static void Lua(LuaPhase phase, Entities.EntityWorld predictionWorld)
	{
		if (phase == LuaPhase.Gameplay && predictionWorld is { IsPrivateCast: true })
			Interlocked.Increment(ref _predictionLuaCalls);
		else Lua(phase);
	}
	public static bool Tick()
	{
		if (!Write()) return false;
		Interlocked.Increment(ref _ticks);
		return true;
	}
	public static void AssertClient()
	{
		if (Role() == PeerRole.Client && ClientGameplayCalls != 0)
			throw new InvalidOperationException("client gameplay Lua invariant");
	}
}
