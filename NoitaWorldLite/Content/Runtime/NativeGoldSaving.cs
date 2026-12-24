using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using System.Threading;
using NoitaWorld.Content.World;
using Terraria;
using Terraria.ID;
using Terraria.IO;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime;

/// <summary>Capture participating systems on the owner and expose this snapshot to its native writer.</summary>
public sealed class NativeGoldSaving : ModSystem
{
	private static int _saving;
	private sealed record SaveContext(Cells.MatterSystem.SaveCapture Matter, Dictionary<Type, TagCompound> Tags, Guid WalletSaveGeneration);
	[ThreadStatic] private static SaveContext _snapshot;
	internal static Cells.MatterSystem.SaveCapture MatterSnapshot => _snapshot?.Matter;
	internal static double LastCaptureMs;
	internal static uint LastCaptureFrame;
	internal static bool Active => Volatile.Read(ref _saving) != 0;

	internal sealed record Lease(TWorld World, WorldFileData File);

	private ILHook _dedicatedExit;
	private static object _nativeIoLock;
	private static Action _mainThreadActions;

	public override void Load()
	{
		On_WorldFile.InternalSaveWorld += Save;
		if (!Main.dedServ) return;
		const BindingFlags host = BindingFlags.Static | BindingFlags.NonPublic;
		_nativeIoLock = typeof(WorldFile).GetField("IOLock", host).GetValue(null);
		_mainThreadActions = typeof(Main).GetMethod("ConsumeAllMainThreadActions", host).CreateDelegate<Action>();
		// This callback is entered after ModLoader.Reload returns, so its current dedicated invocation uses the hook.
		_dedicatedExit = new ILHook(typeof(Main).GetMethod("DedServ_PostModLoad", BindingFlags.Instance | BindingFlags.NonPublic),
			PatchDedicatedExit);
	}

	public override void Unload()
	{
		_dedicatedExit?.Dispose();
		On_WorldFile.InternalSaveWorld -= Save;
		_mainThreadActions = null;
		_nativeIoLock = null;
	}

	private static void PatchDedicatedExit(ILContext il)
	{
		var cursor = new ILCursor(il);
		if (!cursor.TryGotoNext(MoveType.Before, code => code.MatchCall(typeof(WorldFile), nameof(WorldFile.SaveWorld))) ||
			cursor.Next.Operand is not Mono.Cecil.MethodReference { Parameters.Count: 0 })
			throw new InvalidOperationException("Installed dedicated exit did not have the verified native save call.");
		ReplaceExitCall(il, cursor, () => FinishPreviousWriter(WorldFile.SaveWorld));
		if (!cursor.TryGotoNext(MoveType.Before, code => code.MatchCall(typeof(SystemLoader), "OnWorldUnload")))
			throw new InvalidOperationException("Installed dedicated exit did not have the verified native unload call.");
		ReplaceExitCall(il, cursor, () => FinishPreviousWriter(SystemLoader.OnWorldUnload));
	}

	private static void ReplaceExitCall(ILContext il, ILCursor cursor, Action run)
	{
		var pendingLabels = il.GetIncomingLabels(cursor.Next).ToArray();
		int insert = cursor.Index;
		cursor.Remove();
		cursor.EmitDelegate(run);
		foreach (var label in pendingLabels) label.Target = il.Body.Instructions[insert];
	}

	private static void FinishPreviousWriter(Action next)
	{
		LiteWorldState.CloseSaveWorld(TWorld.Instance);
		// An admitted writer can still use tML main-thread callbacks during its native serialization.
		while (!Monitor.TryEnter(_nativeIoLock, 1)) _mainThreadActions();
		try { next(); }
		finally { Monitor.Exit(_nativeIoLock); }
	}
	private static void Save(On_WorldFile.orig_InternalSaveWorld original, bool cloud, bool resetTime)
	{
		bool backgroundServerSave = !Program.IsMainThread && Main.netMode == NetmodeID.Server && !WorldGen.generatingWorld;
		Lease lease = backgroundServerSave && TWorld.Instance is { } world && Main.ActiveWorldFileData is { } file
			? new(world, file) : null;
		// Terraria's dedicated autogen saves on the load worker after generation, before a live TWorld exists.
		if (Main.dedServ && backgroundServerSave && lease == null && !Cells.MatterSystem.DedicatedAutogenLoad) return;
		SaveContext previous = _snapshot;
		SaveContext snapshot = null;
		Interlocked.Increment(ref _saving);
		try {
			_snapshot = null;
			if (lease == null) Capture(() => snapshot = CaptureSnapshot(cloud));
			else if (!LiteWorldState.CaptureForSave(lease, () => snapshot = CaptureSnapshot(cloud))) return;
			else if (!LiteWorldState.TryStartWriter(lease)) {
				if (snapshot != null) NativeGoldWallet.AbortWorldSaveGeneration(snapshot.WalletSaveGeneration);
				return;
			}
			_snapshot = snapshot;
			original(cloud, resetTime);
			if (snapshot != null) NativeGoldWallet.CompleteWorldSaveGeneration(snapshot.WalletSaveGeneration);
		}
		finally {
			_snapshot = previous;
			if (lease != null) LiteWorldState.EndWriter(lease);
			Interlocked.Decrement(ref _saving);
		}
	}

	private static SaveContext CaptureSnapshot(bool cloud)
	{
		long started = Stopwatch.GetTimestamp();
		Cells.BodyCells.FinishFire(Cells.MatterSystem.World);
		BodyDamage.CompleteGridCuts();
		var matter = Cells.MatterSystem.CaptureSaveData();
		Guid walletGen = NativeGoldWallet.BeginWorldSaveGeneration(cloud);
		var snapshot = new Dictionary<Type, TagCompound>();
		foreach (ModSystem system in new ModSystem[] {
			ModContent.GetInstance<NoitaSpawns>(),
			ModContent.GetInstance<NativeGold>(),
			ModContent.GetInstance<NativeGoldWallet>(),
			ModContent.GetInstance<LiteWorldState>(),
			ModContent.GetInstance<PotionStorageChest>(),
			ModContent.GetInstance<Content.Items.PotionMagicStorageCustody>(),
			ModContent.GetInstance<Content.Items.MagicStorageCoreInsertion>(),
			ModContent.GetInstance<NoitaTileData>(),
			ModContent.GetInstance<Cells.GroundBites>(),
			ModContent.GetInstance<Cells.PhysicsSystem>(),
			ModContent.GetInstance<Cells.MaterialBodyConversions>(),
			ModContent.GetInstance<NoitaBiomeModifiers>(),
			ModContent.GetInstance<NativeMaterialConversions>(),
			ModContent.GetInstance<NoitaLore>(),
			ModContent.GetInstance<Content.Creatures.LiteBossChecklist>(),
			ModContent.GetInstance<Perks.LitePerkCompanionRegions>(),
			ModContent.GetInstance<Perks.PerkDietControls>(),
			ModContent.GetInstance<Perks.LiteMovementKeys>(),
			ModContent.GetInstance<Perks.LitePerkVitalitySystem>(),
			ModContent.GetInstance<Perks.PerkWandHistory>(),
			ModContent.GetInstance<Perks.PerkArtifact>(),
			ModContent.GetInstance<Perks.PerkCoinSystem>(),
			ModContent.GetInstance<Multiplayer.NetworkSession>(),
			ModContent.GetInstance<Rendering.WorldVisualClock>(),
			ModContent.GetInstance<CessationWorldState>(),
		}) {
			if (system == null) continue;
			var tag = new TagCompound();
			system.SaveWorldData(tag);
			snapshot.Add(system.GetType(), tag);
		}
		LastCaptureFrame = Main.GameUpdateCount;
		LastCaptureMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
		Diagnostics.RuntimeDiagnostics.Observer?.Event("native_gold_save_captured",
			new { frame = LastCaptureFrame, milliseconds = LastCaptureMs });
		return new(matter, snapshot, walletGen);
	}

	internal static bool CopySnapshot<T>(TagCompound tag) where T : ModSystem
	{
		if (_snapshot is not { } snapshot || !snapshot.Tags.TryGetValue(typeof(T), out var saved)) return false;
		foreach (var pair in saved) tag[pair.Key] = pair.Value;
		return true;
	}

	internal static void Capture(Action capture)
	{
		if (Program.IsMainThread || WorldGen.generatingWorld || TWorld.Instance == null || Main.gameMenu) { capture(); return; }
		if (Main.netMode == NetmodeID.Server) LiteWorldState.CaptureForSave(capture);
		else Main.RunOnMainThread(capture).GetAwaiter().GetResult();
	}
}
