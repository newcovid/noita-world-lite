using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.IO;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;
using Journal = NoitaWorld.Content.Runtime.PotionCustodyJournal;

namespace NoitaWorld.Content.Items;

/// <summary>Commit an ordinary Core and its official Magic Storage Unit as one portable action.</summary>
public sealed partial class MagicStorageCoreInsertion : ModSystem
{
	private enum Step : byte { Request, Offer, RolePrepared, Resume, Inserted, Canceled, Declined }
	private enum Phase { CheckBefore, Offered, Applied, Cancel, Recover, Protected }
	private sealed record Click(Guid Action, Point16 Where, int Slot, Guid Carrier, string Item, long Until);

	private const long BaseRetryMs = 800;
	private const long MaxRetryMs = 30_000;
	private sealed class Move(MagicStorageCorePlan plan, TileEntity unit, WorldFileData file, TWorld world, NetworkPeer actor)
	{
		internal readonly MagicStorageCorePlan Plan = plan;
		internal readonly TileEntity Unit = unit;
		internal readonly WorldFileData File = file;
		internal TWorld World = world;
		internal NetworkPeer Actor = actor;
		internal NetworkPeer OfferedTo;
		internal Phase State;
		internal MagicCoreDisk.Receipt Before;
		internal bool Reading;
		internal int Failures;
		internal string LastWarning;
		internal long Until = Environment.TickCount64 + 15_000;
		internal long Retry;
	}

	private MagicStorageCoreHost _host;
	private Click _click;
	private long _resume;
	private WorldFileData _world;
	private long _rebindAfter;
	private readonly List<MagicStorageCorePlan> _loadedHolds = [];
	private readonly Dictionary<Point16, Guid> _generations = [];
	private readonly Dictionary<Point16, TileEntity> _anchors = [];
	private readonly Dictionary<Guid, Move> _actions = [];
	private readonly ConcurrentDictionary<TileEntity, Move> _reserved = new();
	private readonly ConcurrentDictionary<int, MagicCoreDisk.Frame> _frames = new();

	public override void PostSetupContent()
	{
		if (!ModLoader.TryGetMod("MagicStorage", out var storage)) return;
		try {
			if (!MagicStoragePotionSelection.Supported(storage)) return;
			_host = new(storage.Code, ClickCore, Holds, ProjectFrame);
			ModContent.GetInstance<MagicStoragePotionCarrierGuards>().BindCoreReservation(Holds);
			Mod.Logger.Info("Magic Storage ordinary Core insertion checkpoint installed.");
		}
		catch (Exception error) {
			_host?.Dispose();
			_host = null;
			Mod.Logger.Warn("Could not attach the Magic Storage Core insertion checkpoint.", error);
		}
	}

	public override void Unload()
	{
		ModContent.GetInstance<MagicStoragePotionCarrierGuards>().BindCoreReservation(null);
		_host?.Dispose();
		_host = null;
		ClearWorld();
	}

	public override void ClearWorld()
	{
		_actions.Clear();
		_reserved.Clear();
		_frames.Clear();
		_generations.Clear();
		_anchors.Clear();
		_click = null;
		_resume = 0;
		_world = null;
		_rebindAfter = 0;
		_loadedHolds.Clear();
	}

	public override void OnWorldUnload() => ClearWorld();

	public override void SaveWorldData(TagCompound tag)
	{
		if (NativeGoldSaving.CopySnapshot<MagicStorageCoreInsertion>(tag)) return;
		NativeGoldSaving.Capture(() => {
			if (_generations.Count == 0) return;
			tag["units"] = _generations.Where(row => _anchors.TryGetValue(row.Key, out var anchor) &&
				ReferenceEquals(TryUnit(row.Key), anchor)).OrderBy(row => row.Key.X).ThenBy(row => row.Key.Y).Select(row =>
				new TagCompound { ["x"] = row.Key.X, ["y"] = row.Key.Y, ["id"] = row.Value.ToString("N") }).ToList();
			var holds = _actions.Values.Where(move => move.State is Phase.Recover or Phase.Applied or Phase.Protected)
				.Select(move => move.Plan.Save()).ToList();
			if (holds.Count > 0) tag["holds"] = holds;
		});
	}

	public override void LoadWorldData(TagCompound tag)
	{
		if (_host == null || Main.netMode == NetmodeID.MultiplayerClient) return;
		foreach (var row in tag.GetList<TagCompound>("units")) {
			var point = new Point16(row.GetShort("x"), row.GetShort("y"));
			if (TryUnit(point) is { } unit && Guid.TryParseExact(row.GetString("id"), "N", out Guid id) && id != Guid.Empty) {
				_generations.TryAdd(point, id);
				_anchors.TryAdd(point, unit);
			}
		}
		foreach (var row in tag.GetList<TagCompound>("holds")) Safe(() => _loadedHolds.Add(MagicStorageCorePlan.Read(row)));
		RebindWorld();
	}

	private void RebindWorld()
	{
		if (_host == null || Main.netMode == NetmodeID.MultiplayerClient || Main.ActiveWorldFileData is not { IsCloudSave: false } file ||
			!Path.IsPathFullyQualified(file.Path ?? "") || ReferenceEquals(_world, file))
			return;
		Safe(() => {
			foreach (var plan in _loadedHolds) {
				if (plan.World == file.UniqueId && !_actions.ContainsKey(plan.Action) &&
					_generations.GetValueOrDefault(plan.Where) == plan.Generation && TryUnit(plan.Where) is { } unit && !Holds(unit))
					Reserve(new(plan, unit, file, TWorld.Instance, null) { State = Phase.Protected });
			}
			var (_, read) = ReadWorld(file);
			if (read.State == Journal.ReadState.Missing && _loadedHolds.Count == 0) {
				_world = file;
				return;
			}
			if (read.State != Journal.ReadState.Valid) return;
			foreach (var entry in read.Snapshot.Entries.Where(row => row.Stage == Journal.Stage.WorldCorePrepared)) {
				var plan = MagicStorageCorePlan.Read(entry);
				if (_actions.TryGetValue(plan.Action, out var existing) && existing.Plan.Same(plan)) {
					existing.State = Phase.Recover;
					continue;
				}
				if (_generations.GetValueOrDefault(plan.Where) == plan.Generation && TryUnit(plan.Where) is { } unit && !Holds(unit))
					Reserve(new(plan, unit, file, TWorld.Instance, null) { State = Phase.Recover });
			}
			foreach (var action in _actions.Values.Where(move => move.State == Phase.Protected).ToArray()) {
				if (read.Snapshot.Find(action.Plan.Action) is not { } entry ||
					!action.Plan.Matches(entry)) continue;
				if (entry.Stage == Journal.Stage.WorldCoreCommitted) {
					var actual = _host.Frames(action.Plan.Where);
					if (actual?.SequenceEqual(action.Plan.After) == true && _host.Contents(action.Unit) == action.Plan.Contents)
						Release(action);
				}
				else if (entry.Stage == Journal.Stage.WorldCoreCanceled && Before(action))
					Release(action);
			}
			_world = file;
		});
	}
	public override void PostUpdateEverything()
	{
		if (_host == null) return;
		long now = Environment.TickCount64;
		if (Main.netMode == NetmodeID.MultiplayerClient && NetworkSession.Ready && !Main.gameMenu && now >= _resume) {
			_resume = now + 1_600;
			if (Main.LocalPlayer.GetModPlayer<MagicStorageCoreRole>().Pending is { } pending)
				Send(NetworkSession.Client, Step.Resume, pending.Save());
			else if (_click is { Until: var until } && until <= now)
				_click = null;
		}
		if (Main.netMode == NetmodeID.MultiplayerClient || NativeGoldSaving.Active) return;
		if (now >= _rebindAfter) {
			_rebindAfter = now + 2_000;
			RebindWorld();
		}
		foreach (var move in _actions.Values.ToArray()) {
			move.World ??= TWorld.Instance;
			if (!Current(move) || move.Reading || now < move.Retry) continue;
			move.Retry = now + BaseRetryMs;
			Safe(() => {
				if (move.State == Phase.Offered && move.Until <= now) {
					move.State = Phase.Cancel;
					move.Failures = 0;
					move.LastWarning = null;
				}
				if (move.State is Phase.CheckBefore or Phase.Applied or Phase.Cancel) _ = ReadDisk(move);
				else if (move.State == Phase.Recover) RecoverApplied(move);
			});
		}
	}

	private TileEntity TryUnit(Point16 point) => point.X >= 0 && point.Y >= 0 && point.X + 1 < Main.maxTilesX &&
		point.Y + 1 < Main.maxTilesY && TileEntity.ByPosition.TryGetValue(point, out var unit) && _host.IsUnit(unit) ? unit : null;

	private Guid Generation(TileEntity unit)
	{
		Point16 at = unit.Position;
		if (_anchors.TryGetValue(at, out var anchor) && ReferenceEquals(anchor, unit))
			return _generations[at];
		Guid id = Guid.NewGuid();
		_anchors[at] = unit;
		_generations[at] = id;
		return id;
	}

	private void Reserve(Move move)
	{
		_actions.Add(move.Plan.Action, move);
		_reserved.TryAdd(move.Unit, move);
		for (int i = 0; i < 4; i++)
			_frames[FrameId(move.Plan.Where, i)] = move.Plan.Before[i];
	}

	private void Release(Move move)
	{
		_actions.Remove(move.Plan.Action);
		_reserved.TryRemove(move.Unit, out _);
		for (int i = 0; i < 4; i++)
			_frames.TryRemove(FrameId(move.Plan.Where, i), out _);
	}

	private static int FrameId(Point16 where, int i) => Main.tile[where.X + i % 2, where.Y + i / 2].GetHashCode();
	internal bool Holds(TileEntity unit) => Main.netMode != NetmodeID.MultiplayerClient && unit != null && _reserved.ContainsKey(unit);
	internal static bool IsReserved(TileEntity unit) => Main.netMode != NetmodeID.MultiplayerClient &&
		ModContent.GetInstance<MagicStorageCoreInsertion>().Holds(unit);

	private MagicCoreDisk.Frame? ProjectFrame(int id) => _frames.TryGetValue(id, out var frame) ? frame : null;
	internal bool HoldsTile(int i, int j) => !_reserved.IsEmpty && _frames.ContainsKey(Main.tile[i, j].GetHashCode());

	private void Safe(Action action)
	{
		try { action(); }
		catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
			Mod.Logger.Warn("The ordinary Core insertion is paused at its current checkpoint.", error);
		}
	}
}

public sealed class MagicStorageCoreReservedTile : GlobalTile
{
	public override bool CanKillTile(int i, int j, int type, ref bool blockDamaged) =>
		!ModContent.GetInstance<MagicStorageCoreInsertion>().HoldsTile(i, j);

	public override bool CanExplode(int i, int j, int type) =>
		!ModContent.GetInstance<MagicStorageCoreInsertion>().HoldsTile(i, j);
}
