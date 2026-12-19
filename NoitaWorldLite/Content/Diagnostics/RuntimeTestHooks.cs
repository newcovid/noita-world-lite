using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;

namespace NoitaWorld.Content.Diagnostics;

/// <summary>Explicit development fixtures and reserved test transport. No provider means ordinary host policy.
/// Installed by the composition root, never owned or reset by an individual world or connection.</summary>
internal static class RuntimeTestHooks
{
	internal static IRuntimeFixture Fixture { get; set; }
	internal static ITestTransport Transport { get; set; }
	internal static Func<NetworkPeer, bool> HoldWorldProjection { get; set; }
	internal static Func<NetworkPeer, ChunkKey, bool> HoldInitialPage { get; set; }
	internal static Func<NetworkPeer, bool> HoldBulkWorldProjection { get; set; }
	internal static Func<NetworkPeer, uint, CastStatus, bool> HoldCastResult { get; set; }
	// Sparse reasons for handing a predicted event back to the server. The fixture stamps the actual update.
	internal static Action<Core.CastEventKey, string, int> CastCorrection { get; set; }
	internal static Action<Core.CastEventKey, Core.Multiplayer.CastTrajectoryHistory.Difference> CastFlightDifference { get; set; }
	internal static Action<NoitaEntity, Core.CastEventKey, Core.Multiplayer.CastTrajectory> CastFlightStep { get; set; }
	internal static Action<NoitaEntity, Core.CastEventKey, string, Core.CastEventKey[]> CastFlightRetired { get; set; }
	internal static Action<Core.CastEventKey, long, string, Core.CastEventKey?> CastCorrectionQueued { get; set; }
	internal static Action<Core.CastEventKey, Core.Cells.CellWorld.MatterRayRead, bool> CastRayProvenance { get; set; }
	internal static Action<Core.Cells.CellChunk, PredictionTerrainUnavailableException, long> CastWorkerPageMissed { get; set; }
	internal static Action<Core.CastEventKey, int, int, CastGroundReads.Sample, PredictedTerrainTile, string> CastGroundDifference { get; set; }
	internal static Action<string, CastGroundReceipt> CastGroundTransfer { get; set; }
	internal readonly record struct VelocityInput(int X, int Y, ushort Material, string Below, bool Occupied, int LiquidHits,
		float VX, float VY, float NextVX, float NextVY);
	internal static Action<NoitaEntity, VelocityInput> CastFlightVelocity { get; set; }
	internal readonly record struct WandPress(Core.CastEventKey Key, NoitaEntity Caster, Core.Wand.WandEngine Gun, Core.Wand.WandState Wand,
		long GunFrame, IReadOnlyList<string> Modifiers, bool Unlimited);
	internal static Action<WandPress> BeforeWandDraw { get; set; }
	internal static Action<Core.CastEventKey, Items.WandCaster.LaunchGeometry> WandMuzzle { get; set; }
	internal static IReadOnlyList<(int X, int Y)> ReplayMatterCameras { get; set; }
	internal readonly record struct WandDecision(bool Server, uint Input, long HostUpdate, long GunFrame, long? Admitted,
		long? InputReady, long NativeReady, uint Revision, int Queued, bool Expired, CastStatus Status);
	internal static Action<WandDecision> CastWandDecision { get; set; }
	// Direct timing observers leave the measured held-item and explosion code under the normal JIT.
	internal static Action<Items.NoitaWand, Player, long, float> TimedWandUse { get; set; }
	internal static Action<EntityWorld, NoitaEntity> TimedExplosion { get; set; }
	internal static Action<Core.CastStamp, bool, bool> CastEffectClaim { get; set; }
	internal static Action<NoitaEntity, Core.CastEventKey> CastProjectileBlast { get; set; }
	internal static Func<Core.Entities.NoitaEntity, int, bool, uint?> LaunchSeed { get; set; }
	// Capture registration inputs before the gun has attached its shooter and parent to the new component.
	internal readonly record struct ProjectileBirth(NoitaEntity Shooter, NoitaEntity Parent, int Member, string File);
	internal static Func<NoitaEntity, ProjectileBirth, int, int, uint, uint> BirthRandomState { get; set; }
	[ThreadStatic] private static ProjectileBirth _creatingShot;
	internal static ProjectileBirth CreatingShot => _creatingShot;
	internal static NoitaEntity CreateShot(Runtime.SpellWorld world, ProjectileBirth birth, float x, float y)
	{
		if (BirthRandomState == null) return world.Factory.Create(world, birth.File, x, y);
		var previous = _creatingShot;
		_creatingShot = birth;
		try { return world.Factory.Create(world, birth.File, x, y); }
		finally { _creatingShot = previous; }
	}
	internal static bool SkipSpriteMaskWarmup { get; set; }
	internal static bool SkipAdditiveSpriteWarmup { get; set; }
	internal static bool SkipHostSpriteCoverage { get; set; }
	internal static bool SkipHostWallCoverage { get; set; }
	internal static bool SkipHostTileCoverage { get; set; }
	internal static bool PreserveStockShapedBacking { get; set; }
	internal static bool SkipWaterSeams { get; set; }
	internal static bool PreserveOptimizedBlackTiles { get; set; }
	internal static Action<bool> ObserveBlackTileRoute { get; set; }
	internal static Action<int, int, bool> ObserveShapedBacking { get; set; }
	internal static bool ClientRole => Fixture?.ClientRole ?? false;
	internal static bool Multiplayer => Fixture?.Multiplayer ?? false;
	internal static bool FreezeMatter => Fixture?.FreezeMatter ?? false;
	internal static bool AllowBaselineInvalidation => Fixture?.AllowBaselineInvalidation ?? false;
	internal static (int X, int Y)? MatterCamera => Fixture?.MatterCamera;
	internal static string ClientScene => Fixture?.ClientScene;
	internal static bool IsDummy(NPC npc) => Fixture?.IsDummy(npc) ?? false;
	// Reserved test packets remain invalid outside the harness, including packets with an empty payload.
	internal static void Command(BinaryReader reader) => (Transport ?? throw new InvalidDataException("test command outside harness")).Command(reader);
	internal static void Report(NetworkPeer peer, BinaryReader reader) => (Transport ?? throw new InvalidDataException("test report outside harness")).Report(peer, reader);
	internal static void FromLink(int world, BinaryReader reader) => (Transport ?? throw new InvalidDataException("test link outside harness")).FromLink(world, reader);
	internal static (string Runtime, string Output) ConfigureSubserver(Process process) =>
		Fixture?.ConfigureSubserver(process) ?? ("", "");
}

internal interface IRuntimeFixture
{
	bool ClientRole { get; }
	bool Multiplayer { get; }
	bool FreezeMatter { get; }
	bool AllowBaselineInvalidation { get; }
	(int X, int Y)? MatterCamera { get; }
	string ClientScene { get; }
	bool IsDummy(NPC npc);
	void BeforePublish(NetworkPeer peer);
	void BeforeMatterBaseline(Core.Multiplayer.ChunkKey key, uint baseline);
	(string Runtime, string Output) ConfigureSubserver(Process process);
}

internal interface ITestTransport
{
	void Command(BinaryReader reader);
	void Report(NetworkPeer peer, BinaryReader reader);
	void FromLink(int world, BinaryReader reader);
}
