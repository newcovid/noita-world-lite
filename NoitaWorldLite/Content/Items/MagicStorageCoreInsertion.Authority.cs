using System;
using System.Linq;
using System.Threading.Tasks;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.World;
using Terraria;
using Terraria.DataStructures;
using Terraria.IO;
using Terraria.ModLoader.IO;
using Journal = NoitaWorld.Content.Runtime.PotionCustodyJournal;

namespace NoitaWorld.Content.Items;

public sealed partial class MagicStorageCoreInsertion
{
	private bool Begin(NetworkPeer peer, Player player, WorldFileData file, TWorld world, Guid action, TagCompound tag)
	{
		if (_actions.TryGetValue(action, out var old)) return ReferenceEquals(old.Actor, peer);
		var point = new Point16(tag.GetShort("x"), tag.GetShort("y"));
		int slot = tag.GetInt("slot");
		if (slot is < -1 or >= 50 || _actions.Values.Any(move => move.Plan.Owner == peer.PerkCharacter) ||
			TryUnit(point) is not { } unit || Holds(unit) || !_host.Access(player, unit) || !_host.EmptyTier(unit) ||
			_host.Items(unit).Count != 0 || _host.Frames(point) is not { } before)
			return false;
		var raw = tag.GetCompound("source");
		Item item = ItemIO.Load(raw);
		if (!_host.Inspect(item, unit, out var after, out string digest, out int capacity) ||
			!MatchesEquipment(player, slot, item) || MagicStorageCoreMark.Mark(item) is not { Carrier: var id } marker ||
			id != Guid.Empty || PotionStorageLedger.Digest(ItemIO.Save(item)) != PotionStorageLedger.Digest(raw))
			return false;
		Guid generation = Generation(unit);
		marker.Owner = peer.PerkCharacter;
		marker.Carrier = MagicStorageCorePlan.Id(tag, "carrier");
		var plan = new MagicStorageCorePlan(action, file.UniqueId, peer.PerkCharacter, generation, point, slot, marker.Carrier,
			ItemIO.Save(item), before, after, digest, capacity);
		var (binding, log) = ReadWorld(file);
		if (log.State == Journal.ReadState.Missing) log = Journal.Initialize(binding);
		if (log.State != Journal.ReadState.Valid || log.Snapshot.Find(action) != null ||
			log.Snapshot.Entries.Any(row => row.Container == plan.Carrier)) return false;
		var move = new Move(plan, unit, file, world, peer) { State = Phase.CheckBefore };
		Reserve(move);
		_ = ReadDisk(move);
		return true;
	}

	private static bool MatchesEquipment(Player player, int slot, Item requested)
	{
		var actual = player.inventory[slot < 0 ? 58 : slot];
		if (actual.type != requested.type || actual.stack != 1) return false;
		var raw = ItemIO.Save(actual);
		var offer = ItemIO.Save(requested);
		raw.Remove("fav");
		offer.Remove("fav");
		return PotionStorageLedger.Digest(raw) == PotionStorageLedger.Digest(offer);
	}

	private void Resume(NetworkPeer peer, WorldFileData file, TWorld world, MagicStorageCorePlan plan)
	{
		if (plan.Owner != peer.PerkCharacter || plan.World != file.UniqueId) return;
		var (_, log) = ReadWorld(file);
		if (log.State != Journal.ReadState.Valid) return;
		var existing = log.Snapshot.Find(plan.Action);
		if (existing != null) {
			if (!plan.Matches(existing)) return;
			if (existing.Stage == Journal.Stage.WorldCoreCommitted) {
				Send(peer, Step.Inserted, plan.Save());
				return;
			}
			if (existing.Stage == Journal.Stage.WorldCoreCanceled) {
				Send(peer, Step.Canceled, plan.Save());
				return;
			}
		}
		if (_actions.TryGetValue(plan.Action, out var move) && move.Plan.Same(plan)) {
			move.Actor = peer;
			if (move.State == Phase.Offered && (move.Until <= Environment.TickCount64 || !ReferenceEquals(move.OfferedTo, peer)))
				move.State = Phase.Cancel;
			return;
		}
		if (!_generations.TryGetValue(plan.Where, out Guid actualGeneration) || actualGeneration != plan.Generation || TryUnit(plan.Where) is not { } unit || Holds(unit))
			return;
		Reserve(new(plan, unit, file, world, peer) { State = existing == null ? Phase.Cancel : Phase.Recover });
	}

	private async Task ReadDisk(Move move)
	{
		move.Reading = true;
		var phase = move.State;
		bool after = phase == Phase.Applied;
		var (receipt, error) = await Task.Run<(MagicCoreDisk.Receipt Receipt, string Error)>(() => {
			lock (WorldPotionCustody.NativeSaveGate) {
				try {
					if (!Current(move)) return (null, null);
					bool Needed(MagicCoreDisk.Receipt r) => after ? move.Plan.IsAfter(r) : move.Plan.IsBefore(r);
					MagicCoreDisk.Receipt Read() => MagicCoreDisk.Read(move.File.Path, move.Plan.World, move.Unit.Position);
					try {
						var existing = Read();
						if (Needed(existing)) return (existing, null);
					}
					catch (Exception ex) when (NaturalPotionRoleCheckpoint.DiskFailure(ex)) { }
					if (phase == Phase.Cancel || NativeGoldSaving.Active || !Current(move)) return (null, null);
					WorldFile.SaveWorld();
					var saved = Read();
					return Needed(saved) ? (saved, null) : (null, null);
				}
				catch (Exception ex) when (NaturalPotionRoleCheckpoint.DiskFailure(ex)) {
					return (null, $"{ex.GetType().Name}: {ex.Message}");
				}
			}
		}).ConfigureAwait(false);
		Main.QueueMainThreadAction(() => Safe(() => {
			move.Reading = false;
			if (!Current(move) || move.State != phase || !_actions.TryGetValue(move.Plan.Action, out var current) ||
				!ReferenceEquals(move, current))
				return;
			if (receipt == null) {
				move.Failures++;
				long delay = Math.Min(BaseRetryMs << Math.Min(move.Failures - 1, 6), MaxRetryMs);
				move.Retry = Environment.TickCount64 + delay;
				if (error != null && move.LastWarning != error) {
					move.LastWarning = error;
					Mod.Logger.Warn($"The dedicated Core is waiting for its exact native Unit files ({move.Plan.Action}): {error}");
				}
				return;
			}
			move.Failures = 0;
			move.LastWarning = null;
			if (phase == Phase.CheckBefore) Offer(move, receipt);
			else Complete(move, receipt, inserted: after);
		}));
	}

	private void Offer(Move move, MagicCoreDisk.Receipt prior)
	{
		move.Before = prior;
		if (ActorReady(move.Actor) && Before(move) && _host.Access(Main.player[move.Actor.Guard.Sender], move.Unit) &&
			Send(move.Actor, Step.Offer, move.Plan.Save())) {
			move.State = Phase.Offered;
			move.OfferedTo = move.Actor;
			move.Until = Environment.TickCount64 + 15_000;
		}
		else move.State = Phase.Cancel;
	}

	private void RecoverApplied(Move move)
	{
		if (!Current(move) || NativeGoldSaving.Active) return;
		var plan = move.Plan;
		var frames = _host.Frames(plan.Where);
		var items = _host.Contents(move.Unit);
		if (frames == null || frames.Where((frame, index) => frame != plan.Before[index] && frame != plan.After[index]).Any() ||
			items != MagicStorageCorePlan.EmptyContents && items != plan.Contents)
			return;
		var item = ItemIO.Load(plan.Item);
		if (!_host.Inspect(item, move.Unit, out var expected, out string digest, out int capacity) ||
			!expected.SequenceEqual(plan.After) || digest != plan.Contents || capacity != plan.Capacity)
			return;
		if (items != plan.Contents || !frames.SequenceEqual(plan.After) || _host.Capacity(move.Unit) != plan.Capacity) {
			if (items == plan.Contents && (!frames.SequenceEqual(plan.Before) || items != MagicStorageCorePlan.EmptyContents))
				_host.SetFrames(plan.Where, plan.After);
			else _host.Apply(move.Unit, plan);
		}
		if (_host.Contents(move.Unit) != plan.Contents || _host.Capacity(move.Unit) != plan.Capacity ||
			_host.Frames(plan.Where)?.SequenceEqual(plan.After) != true)
			return;
		move.State = Phase.Applied;
		move.Failures = 0;
		move.LastWarning = null;
		move.Retry = Environment.TickCount64;
		RuntimeDiagnostics.Observer?.Event("magic_core_unit_applied", new { plan.Action, plan.Where.X, plan.Where.Y, plan.Capacity });
		_ = ReadDisk(move);
	}

	private void Complete(Move move, MagicCoreDisk.Receipt disk, bool inserted)
	{
		if (inserted ? _host.Contents(move.Unit) != move.Plan.Contents ||
			_host.Frames(move.Plan.Where)?.SequenceEqual(move.Plan.After) != true : !Before(move))
			return;
		var plan = move.Plan;
		var (binding, log) = ReadWorld(move.File);
		if (log.State != Journal.ReadState.Valid) return;
		var previous = log.Snapshot.Find(plan.Action);
		if (!inserted && previous?.Stage == Journal.Stage.WorldCorePrepared && plan.Matches(previous)) {
			move.State = Phase.Recover;
			return;
		}
		if (previous != null && !plan.Matches(previous)) return;
		var stage = inserted ? Journal.Stage.WorldCoreCommitted : Journal.Stage.WorldCoreCanceled;
		if (previous?.Stage != stage) {
			if (inserted ? previous?.Stage != Journal.Stage.WorldCorePrepared : previous != null) return;
			if (Journal.Commit(binding, log, plan.Record(stage, Evidence(disk, previous?.Active?.GetCompound("proof"))))
				.State != Journal.ReadState.Valid) return;
		}
		Release(move);
		if (inserted) _host.Publish(move.Unit);
		Send(move.Actor, inserted ? Step.Inserted : Step.Canceled, plan.Save());
		RuntimeDiagnostics.Observer?.Event("magic_core_world_resolved", new { plan.Action, inserted, disk.Native, disk.Sidecar });
	}

	private bool Current(Move move) => ReferenceEquals(Main.ActiveWorldFileData, move.File) &&
		ReferenceEquals(TWorld.Instance, move.World) && ReferenceEquals(TryUnit(move.Plan.Where), move.Unit);
	private bool Before(Move move) => _host.EmptyTier(move.Unit) && _host.Items(move.Unit).Count == 0 &&
		_host.Frames(move.Plan.Where)?.SequenceEqual(move.Plan.Before) == true;

	private static TagCompound Evidence(MagicCoreDisk.Receipt disk, TagCompound previous)
	{
		var proof = new TagCompound { ["native"] = disk.Native, ["sidecar"] = disk.Sidecar };
		if (previous != null) proof["predecessor"] = previous;
		return proof;
	}

	private static (Journal.Binding Binding, Journal.Result Read) ReadWorld(WorldFileData file)
	{
		var binding = Journal.BindMagicCore(Journal.Scope.World, file.Path, file.UniqueId);
		return (binding, Journal.Read(binding));
	}
}
