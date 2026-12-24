using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.IO;
using Terraria.ID;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.World;

internal static class PotionThrowWorldEscrow
{
	private const string Field = "potionThrowHeld";
	private const string PrepareField = "potionThrowPrepared";
	private const uint RetryBaseFrames = 90;
	private const uint MaxRetryFrames = 1800;
	private static readonly HashSet<Guid> Prepared = [];
	private static readonly HashSet<Guid> RecoveredHolds = [];
	private static readonly Dictionary<Guid, (int Failures, uint RetryAfter, string LastDetail)> CancelRetries = [];
	private static Plan _readingRecovered;
	private static uint _retryRecovered;
	private static int _recoveredFailures;
	private static string _lastRecoveredDetail;
	internal const string BodyField = "potionThrowBody";
	private const string PendingField = "potionThrowPendingSpill";
	private const string SpentField = "potionThrowSpent";
	internal const string ReturnedField = "potionThrowReturned";
	private const string CanceledField = "potionThrowCanceled";
	private static readonly HashSet<Guid> Canceled = [];
	private static readonly HashSet<Guid> Returned = [];
	private static readonly HashSet<Guid> WritingCanceled = [];
	private static readonly HashSet<Guid> Pending = [];
	private static readonly HashSet<Guid> Spent = [];
	private static readonly HashSet<Guid> Bodies = [];
	private static Plan _armed;
	private static NoitaEntity _candidate;
	private static readonly Dictionary<Guid, Plan> Held = [];
	private static readonly Dictionary<string, List<TagCompound>> Quarantined = new(StringComparer.Ordinal);
	internal static int QuarantinedCount => Quarantined.Values.Sum(list => list.Count);

	internal sealed record Plan(Guid Admission, PotionThrowRoleEscrow.Held Role, Vector2 Origin, Vector2 Direction)
	{
		internal TagCompound Save() => new() {
			["admission"] = Admission.ToString("N"), ["role"] = Role.Save(),
			["x"] = Origin.X, ["y"] = Origin.Y, ["dx"] = Direction.X, ["dy"] = Direction.Y
		};

		internal static Plan Read(TagCompound tag)
		{
			if (!Guid.TryParseExact(tag.GetString("admission"), "N", out Guid admission) || admission == Guid.Empty)
				throw new InvalidDataException("The stored potion throw has an invalid admission identity.");
			var role = PotionThrowRoleEscrow.Held.Read(tag.GetCompound("role"));
			var origin = new Vector2(tag.GetFloat("x"), tag.GetFloat("y"));
			var direction = new Vector2(tag.GetFloat("dx"), tag.GetFloat("dy"));
			if (!Finite(origin) || !ValidDirection(direction))
				throw new InvalidDataException("The stored potion throw did not preserve its admitted transform.");
			return new(admission, role, origin, direction);
		}
	}

	internal static void Clear()
	{
		Held.Clear();
		Quarantined.Clear();
		Bodies.Clear();
		Spent.Clear();
		Returned.Clear();
		Canceled.Clear();
		WritingCanceled.Clear();
		Prepared.Clear();
		RecoveredHolds.Clear();
		CancelRetries.Clear();
		_readingRecovered = null;
		_retryRecovered = 0;
		_recoveredFailures = 0;
		_lastRecoveredDetail = null;
		Pending.Clear();
		_armed = null;
		_candidate = null;
	}

	internal static bool IsManagedBody(NoitaEntity entity) =>
		entity?.FilePath == NaturalCavePotions.Bottle && Bodies.Contains(entity.PersistentId);

	internal static bool Arm(Plan plan, WorldProof proof)
	{
		if (!Program.IsMainThread || !Authority.Write() || WorldPotionCustody.Suppresses(plan.Role.Action) ||
			!proof.ProvedHeld || proof.Prepared || proof.Admission != plan.Admission ||
			_armed != null || _candidate != null || Current(plan.Role.Action) != plan || Prepared.Contains(plan.Role.Action) ||
			Main.ActiveWorldFileData?.UniqueId != plan.Role.World || Bodies.Contains(plan.Role.Action) ||
			Pending.Contains(plan.Role.Action) || Spent.Contains(plan.Role.Action) || Returned.Contains(plan.Role.Action) ||
			Canceled.Contains(plan.Role.Action))
			return false;
		_armed = plan;
		RecoveredHolds.Remove(plan.Role.Action);
		return true;
	}

	internal static void StartBuild()
	{
		if (_armed == null) RestoreKnownHold();
		if (_armed is not { } plan || _candidate != null || !Authority.Write() ||
			TWorld.Instance is not { } world || Cells.PhysicsSystem.World == null)
			return;
		if (ItemIO.Load(plan.Role.Item).ModItem is not NoitaThing thing ||
			!NoitaSpawnReplay.CanLoadWorldThing(thing.Info.File, plan.Origin.X, plan.Origin.Y)) {
			_armed = null;
			return;
		}
		_candidate = Pickups.ThrowFromEscrow(world, thing, plan.Origin, plan.Direction);
		if (_candidate == null) _armed = null;
	}

	internal static void QueueRecoveredHold(Plan plan)
	{
		if (!WorldPhysicalStepFinished(plan.Role.Action)) RecoveredHolds.Add(plan.Role.Action);
	}

	private static void RestoreKnownHold()
	{
		if (RecoveredHolds.Count == 0 || _readingRecovered != null || Main.gameMenu || !Authority.Write() ||
			Main.GameUpdateCount < _retryRecovered || Cells.PhysicsSystem.World == null)
			return;
		var plan = RecoveredHolds.Select(Current).FirstOrDefault(row => row != null &&
			Main.player.Any(player => player is { active: true, dead: false, ghost: false } &&
				Math.Abs(player.Center.X - NoitaScale.ToWorld(row.Origin.X, row.Origin.Y).X) <= NoitaSpawnReplay.RangeX * WorldScale.TileWorldPixels &&
				Math.Abs(player.Center.Y - NoitaScale.ToWorld(row.Origin.X, row.Origin.Y).Y) <= NoitaSpawnReplay.RangeY * WorldScale.TileWorldPixels) &&
			WorldPotionCustody.RecordsThrow(row, PotionCustodyJournal.Stage.WorldThrowHeld));
		if (plan == null) {
			_retryRecovered = Main.GameUpdateCount + RetryBaseFrames;
			return;
		}
		_readingRecovered = plan;
		_ = VerifyRecoveredHold(plan);
	}

	private static async Task VerifyRecoveredHold(Plan plan)
	{
		var proof = await SaveCurrent(plan).ConfigureAwait(false);
		Main.QueueMainThreadAction(() => {
			if (!ReferenceEquals(_readingRecovered, plan)) return;
			_readingRecovered = null;
			if (WorldPotionCustody.RecordsThrow(plan, PotionCustodyJournal.Stage.WorldThrowHeld) && Arm(plan, proof)) {
				_recoveredFailures = 0;
				_lastRecoveredDetail = null;
				_retryRecovered = Main.GameUpdateCount + RetryBaseFrames;
				return;
			}
			_recoveredFailures++;
			uint delay = Math.Min(RetryBaseFrames << Math.Min(_recoveredFailures - 1, 5), MaxRetryFrames);
			_retryRecovered = Main.GameUpdateCount + delay;
			string detail = proof.Detail ?? $"ProvedHeld={proof.ProvedHeld}, Prepared={proof.Prepared}";
			if (_lastRecoveredDetail != detail) {
				_lastRecoveredDetail = detail;
				NoitaWorldMod.Instance?.Logger.Warn($"Recovered potion throw checkpoint did not complete ({plan.Role.Action}): {detail}");
			}
		});
	}

	internal static void FinishBuild()
	{
		if (_candidate is not { } entity) return;
		Plan plan = _armed;
		_armed = null;
		_candidate = null;
		if (!entity.Alive || entity.First<PhysicsBodyBehaviour>() is not
			{ TypeName: "PhysicsBodyComponent", OwnedBody: { } body } || body.GetFixtureList() == null) {
			if (entity is { Alive: true, Dying: false, DeathSent: false }) {
				entity.World.Unload(entity);
				if (WorldPotionCustody.RecordsThrow(plan, PotionCustodyJournal.Stage.WorldThrowHeld) &&
					RecoverCanceled(plan.Role.Action))
					StoreCanceled(plan);
			}
			return;
		}
		entity.PersistentId = plan.Role.Action;
		Bodies.Add(plan.Role.Action);
		NoitaPersistence.MarkWorldBorn(entity);
		if (Main.netMode == NetmodeID.SinglePlayer) LocalPotionCustody.BodyBuilt(plan);
		else NetworkManagedPotionThrow.BodyBuilt(plan);
	}

	internal static Plan Current(Guid action) => Held.GetValueOrDefault(action);
	internal static bool IsCanceled(Guid action) => Canceled.Contains(action);

	internal static bool RecoverCanceled(Guid action)
	{
		if (WorldPhysicalStepFinished(action) || NoitaSpawns.Calls.Any(row => row.Identity == action) ||
			NoitaSpawns.HasPendingSpill(action))
			return false;
		Prepared.Remove(action);
		RecoveredHolds.Remove(action);
		Canceled.Add(action);
		return true;
	}

	internal static void StoreCanceled(Plan plan)
	{
		if (!Canceled.Contains(plan.Role.Action) || !WorldPotionCustody.RecordsThrow(plan, PotionCustodyJournal.Stage.WorldThrowHeld) ||
			CancelRetries.TryGetValue(plan.Role.Action, out var retry) && Main.GameUpdateCount < retry.RetryAfter ||
			!WritingCanceled.Add(plan.Role.Action))
			return;
		_ = SaveCanceled(plan);
	}

	private static async Task SaveCanceled(Plan plan)
	{
		var proof = await SaveCurrent(plan, canceled: true).ConfigureAwait(false);
		Main.QueueMainThreadAction(() => {
			if (Current(plan.Role.Action) != plan) return;
			WritingCanceled.Remove(plan.Role.Action);
			if (!proof.ProvedHeld || Main.ActiveWorldFileData?.UniqueId != plan.Role.World ||
				!WorldPotionCustody.Commit(WorldPotionCustody.ThrowEntry(plan, PotionCustodyJournal.Stage.WorldCanceled, null))) {
				RecordCancelFailure(plan.Role.Action, proof.ProvedHeld
					? "WorldPotionCustody.Commit failed"
					: proof.Detail ?? $"ProvedHeld={proof.ProvedHeld}");
				return;
			}
			CancelRetries.Remove(plan.Role.Action);
			if (Main.netMode == NetmodeID.SinglePlayer) LocalPotionCustody.WorldCanceled(plan.Role);
			else NetworkManagedPotionThrow.WorldCanceled(plan.Role);
		});
	}

	private static void RecordCancelFailure(Guid action, string detail)
	{
		CancelRetries.TryGetValue(action, out var previous);
		int failures = previous.Failures + 1;
		uint delay = Math.Min(RetryBaseFrames << Math.Min(failures - 1, 5), MaxRetryFrames);
		CancelRetries[action] = (failures, Main.GameUpdateCount + delay, detail);
		if (previous.LastDetail != detail)
			NoitaWorldMod.Instance?.Logger.Warn($"Canceled potion throw checkpoint did not complete ({action}): {detail}");
	}
	internal static bool IsPrepared(Guid action) => Prepared.Contains(action);
	internal static bool WorldPhysicalStepFinished(Guid action) => Bodies.Contains(action) || Pending.Contains(action) ||
		Spent.Contains(action) || Returned.Contains(action);

	internal static Plan FindPrepared(Guid owner, Guid container, Guid epoch) => Held.Values.FirstOrDefault(row =>
		Prepared.Contains(row.Role.Action) && row.Role.Owner == owner && row.Role.Container == container && row.Role.Epoch == epoch);

	internal static Plan Prepare(Player player, Guid owner, int slot, Guid action, Vector2 aim)
	{
		if (!Program.IsMainThread || !Authority.Write() || Main.ActiveWorldFileData is not { IsCloudSave: false } world ||
			player is not { active: true, dead: false, ghost: false } || slot is < 0 or >= 10 || owner == Guid.Empty ||
			action == Guid.Empty || !Finite(aim) || player.inventory[slot].ModItem is not NoitaThing { IsPotion: true } bottle ||
			bottle.ContainerIdentity == Guid.Empty || bottle.OwnershipEpoch == Guid.Empty || Held.ContainsKey(action) ||
			WorldPotionCustody.Suppresses(action) || WorldPotionCustody.IsContainerPaused(bottle.ContainerIdentity) ||
			ActiveContainer(bottle.ContainerIdentity) || ConsumedEpoch(bottle.ContainerIdentity, bottle.OwnershipEpoch) ||
			NaturalPotionHandoff.PayloadDigest(bottle.Item) is not { } digest)
			return null;
		Vector2 origin = Pickups.ThrowOrigin(player, aim, out Vector2 direction);
		if (!Finite(origin) || !ValidDirection(direction)) return null;
		var source = new PotionThrowRoleEscrow.Held(world.UniqueId, owner, action, bottle.ContainerIdentity,
			bottle.OwnershipEpoch, slot, digest, ItemIO.Save(bottle.Item));
		var plan = new Plan(Guid.NewGuid(), source, origin, direction);
		Held.Add(action, plan);
		Prepared.Add(action);
		return plan;
	}

	internal static bool PromotePrepared(Plan plan, PotionThrowRoleEscrow.Held staged)
	{
		if (!Program.IsMainThread || !Authority.Write() || Current(plan.Role.Action) != plan ||
			Main.ActiveWorldFileData?.UniqueId != plan.Role.World || !SameReceipt(plan.Role, staged))
			return false;
		if (WorldPhysicalStepFinished(plan.Role.Action) || Canceled.Contains(plan.Role.Action)) return false;
		Prepared.Remove(plan.Role.Action);
		return true;
	}

	internal static bool SameReceipt(PotionThrowRoleEscrow.Held expected, PotionThrowRoleEscrow.Held actual) =>
		actual != null && expected.World == actual.World && expected.Owner == actual.Owner && expected.Action == actual.Action &&
		expected.Container == actual.Container && expected.Epoch == actual.Epoch && expected.Payload == actual.Payload &&
		expected.Slot == actual.Slot && ItemIO.Load(expected.Item) is { } original && ItemIO.Load(actual.Item) is { } restored &&
		original.type == restored.type && original.prefix == restored.prefix;
	internal static bool Recover(Plan plan, bool prepared)
	{
		Guid action = plan.Role.Action;
		if (WorldPotionCustody.Suppresses(action) || WorldPotionCustody.IsContainerPaused(plan.Role.Container))
			return false;
		if (Current(action) is { } live) {
			if (live.Admission != plan.Admission || !SameReceipt(live.Role, plan.Role) ||
				live.Origin != plan.Origin || live.Direction != plan.Direction)
				return false;
			if (!prepared) Prepared.Remove(action);
			return true;
		}
		if (ActiveContainer(plan.Role.Container) || ConsumedEpoch(plan.Role.Container, plan.Role.Epoch))
			return false;
		Held.Add(action, plan);
		if (prepared) Prepared.Add(action);
		return true;
	}

	internal static Guid FindActionForWorldEpoch(Guid container, Guid epoch) =>
		Held.Values.FirstOrDefault(plan => plan.Role.Container == container &&
			NaturalPotionClaim.SourceEpoch(plan.Role.Action, container) == epoch)?.Role.Action ?? Guid.Empty;

	internal static bool Archive(NaturalPotionClaim claim, Plan recovered, bool hasBody)
	{
		Guid action = claim.Source;
		if (WorldPotionCustody.Suppresses(action) || WorldPotionCustody.IsContainerPaused(claim.Container))
			return false;
		var plan = Current(action) ?? recovered;
		if (plan == null || plan.Role.World != claim.World || plan.Role.Container != claim.Container ||
			NaturalPotionClaim.SourceEpoch(action, claim.Container) != claim.BeforeEpoch ||
			Pending.Contains(action) || Spent.Contains(action) || hasBody != Bodies.Contains(action))
			return false;
		if (Current(action) == null) {
			if (ConsumedEpoch(claim.Container, plan.Role.Epoch)) return false;
			Held.Add(action, plan);
		}
		Prepared.Remove(action);
		Bodies.Remove(action);
		Returned.Add(action);
		return true;
	}

	internal static bool HasTrackedActions => Held.Count > 0 || Quarantined.Count > 0;
	internal static bool IsSpent(Guid action) => Spent.Contains(action);

	internal static bool ActiveContainer(Guid container) =>
		Held.Values.Any(row => row.Role.Container == container && !Returned.Contains(row.Role.Action) &&
			!Spent.Contains(row.Role.Action) && !Canceled.Contains(row.Role.Action));

	internal static bool ConsumedEpoch(Guid container, Guid epoch) =>
		Held.Values.Any(row => row.Role.Container == container && row.Role.Epoch == epoch);

	internal static Guid ContainerOf(NoitaEntity entity) =>
		IsManagedBody(entity) && Current(entity.PersistentId) is { } plan ? plan.Role.Container : Guid.Empty;

	internal static bool MarkReturned(NoitaEntity entity) =>
		IsManagedBody(entity) && Bodies.Remove(entity.PersistentId) && Returned.Add(entity.PersistentId);

	internal static bool UndoReturn(Guid action, Guid container)
	{
		if (!IsReturned(action, container) || !Returned.Remove(action)) return false;
		Bodies.Add(action);
		return true;
	}

	internal static bool IsReturned(Guid action, Guid container) =>
		Returned.Contains(action) && Current(action)?.Role.Container == container;

	private static bool TryReadPlan(TagCompound row, out Plan plan)
	{
		try {
			plan = Plan.Read(row);
			return true;
		}
		catch (Exception ex) when (ex is InvalidDataException or FormatException or ArgumentException or KeyNotFoundException or InvalidOperationException) {
			plan = null;
			return false;
		}
	}

	internal static Plan FindOnDisk(TagCompound spawns, string field, Guid action)
	{
		Plan found = null;
		foreach (var row in spawns.GetList<TagCompound>(field)) {
			if (!TryReadPlan(row, out var plan) || plan.Role.Action != action) continue;
			if (found != null) throw new InvalidOperationException("Sequence contains more than one matching element");
			found = plan;
		}
		return found;
	}

	internal static void MarkPendingRestored(TagCompound record)
	{
		if (Guid.TryParse(record.GetString("id"), out Guid action) && Pending.Remove(action))
			Spent.Add(action);
	}

	internal static void MarkSpent(NoitaEntity entity)
	{
		if (IsManagedBody(entity) && Bodies.Remove(entity.PersistentId))
			Spent.Add(entity.PersistentId);
	}

	internal static Plan Authorize(Player player, PotionThrowRoleEscrow.Held receipt, Vector2 aim)
	{
		if (!Program.IsMainThread || !Authority.Write() || Main.ActiveWorldFileData is not { IsCloudSave: false } world ||
			world.UniqueId != receipt.World || player is not { active: true, dead: false, ghost: false } ||
			player.GetModPlayer<PerkCharacterIdentity>().Id != receipt.Owner || !Finite(aim) ||
			!player.inventory[receipt.Slot].IsAir ||
			WorldPotionCustody.Suppresses(receipt.Action) || WorldPotionCustody.IsContainerPaused(receipt.Container) ||
			Held.ContainsKey(receipt.Action) || ActiveContainer(receipt.Container) || ConsumedEpoch(receipt.Container, receipt.Epoch))
			return null;
		Vector2 origin = Pickups.ThrowOrigin(player, aim, out Vector2 direction);
		if (!Finite(origin) || !ValidDirection(direction))
			return null;
		var copy = PotionThrowRoleEscrow.Held.Read(receipt.Save());
		var plan = new Plan(Guid.NewGuid(), copy, origin, direction);
		Held.Add(receipt.Action, plan);
		return plan;
	}

	private static void AddQuarantined(string field, TagCompound row, string reason)
	{
		if (!Quarantined.TryGetValue(field, out var list)) Quarantined[field] = list = [];
		list.Add(row);
		bool attributed = false;
		if (row != null) {
			try {
				if (row.TryGet("role", out TagCompound role)) {
					try {
						if (Guid.TryParse(role.GetString("action"), out Guid action) && action != Guid.Empty) {
							WorldPotionCustody.PauseSource(action, $"quarantined escrow ({field}): {reason}");
							attributed = true;
						}
					}
					catch (Exception ex) when (ex is IOException or FormatException or ArgumentException or InvalidOperationException) { }
					try {
						if (Guid.TryParse(role.GetString("container"), out Guid container) && container != Guid.Empty) {
							WorldPotionCustody.PauseContainer(container);
							attributed = true;
						}
					}
					catch (Exception ex) when (ex is IOException or FormatException or ArgumentException or InvalidOperationException) { }
				}
			}
			catch (Exception ex) when (ex is IOException or FormatException or ArgumentException or InvalidOperationException) { }
		}
		if (!attributed)
			WorldPotionCustody.PauseUnresolved($"escrow ({field}): {reason}");
	}

	private static void AppendField(TagCompound tag, string field, List<TagCompound> rows)
	{
		if (Quarantined.TryGetValue(field, out var extra))
			rows.AddRange(extra);
		if (rows.Count > 0)
			tag[field] = rows;
	}

	internal static void Save(TagCompound tag, Guid world, IReadOnlyList<NoitaSpawns.Stored> calls, IEnumerable<TagCompound> spills)
	{
		if (Held.Count == 0 && Quarantined.Count == 0) return;
		var spillList = spills as IReadOnlyList<TagCompound> ?? spills.ToList();
		int invalid = 0;

		List<TagCompound> Collect(IEnumerable<Plan> source, string field, Action<Plan> validate)
		{
			var rows = new List<TagCompound>();
			foreach (var row in source) {
				var saved = row.Save();
				try {
					if (row.Role.World != world)
						throw new InvalidDataException("The world capture includes a held potion from another world.");
					validate(row);
				}
				catch (Exception ex) when (ex is InvalidDataException or ArgumentException or FormatException or InvalidOperationException) {
					invalid++;
					WorldPotionCustody.PauseSource(row.Role.Action, $"inconsistent escrow ({field}) during save: {ex.Message}");
					WorldPotionCustody.PauseContainer(row.Role.Container);
				}
				rows.Add(saved);
			}
			return rows;
		}

		var prepared = Held.Values.Where(row => Prepared.Contains(row.Role.Action)).ToArray();
		AppendField(tag, PrepareField, Collect(prepared, PrepareField, row => RequireNoBody(calls, row.Role.Action)));

		var held = Held.Values.Where(row => !Bodies.Contains(row.Role.Action) && !Pending.Contains(row.Role.Action) &&
			!Prepared.Contains(row.Role.Action) && !Spent.Contains(row.Role.Action) && !Returned.Contains(row.Role.Action) &&
			!Canceled.Contains(row.Role.Action)).ToArray();
		AppendField(tag, Field, Collect(held, Field, _ => { }));

		var dying = Held.Values.Where(row => Pending.Contains(row.Role.Action) ||
			Bodies.Contains(row.Role.Action) && SpillCopies(spillList, row.Role.Action) != 0).ToArray();
		var dyingIds = dying.Select(row => row.Role.Action).ToHashSet();
		AppendField(tag, PendingField, Collect(dying, PendingField, row => RequirePending(calls, spillList, row.Role.Action)));

		var live = Held.Values.Where(row => Bodies.Contains(row.Role.Action) && !dyingIds.Contains(row.Role.Action)).ToArray();
		AppendField(tag, BodyField, Collect(live, BodyField, row => RequireBody(calls, row.Role.Action)));

		var terminal = Held.Values.Where(row => Spent.Contains(row.Role.Action)).ToArray();
		AppendField(tag, SpentField, Collect(terminal, SpentField, row => {
			RequireNoBody(calls, row.Role.Action);
			if (SpillCopies(spillList, row.Role.Action) != 0)
				throw new InvalidDataException("A spent potion also retains a pending spill.");
		}));

		var returns = Held.Values.Where(row => Returned.Contains(row.Role.Action)).ToArray();
		AppendField(tag, ReturnedField, Collect(returns, ReturnedField, row => {
			RequireNoBody(calls, row.Role.Action);
			if (NaturalPotionClaims.Find(row.Role.Action)?.Container != row.Role.Container ||
				SpillCopies(spillList, row.Role.Action) != 0)
				throw new InvalidDataException("The returned potion has no unique delivery claim.");
		}));

		var canceled = Held.Values.Where(row => Canceled.Contains(row.Role.Action)).ToArray();
		AppendField(tag, CanceledField, Collect(canceled, CanceledField, row => {
			RequireNoBody(calls, row.Role.Action);
			if (SpillCopies(spillList, row.Role.Action) != 0)
				throw new InvalidDataException("A canceled potion retains a pending spill.");
		}));

		if (invalid > 0)
			NoitaWorldMod.Instance?.Logger.Warn($"PotionThrowWorldEscrow: preserved {invalid} inconsistent escrow records in quarantine during world save.");
	}

	internal static void Load(TagCompound tag, Guid world)
	{
		Quarantined.Clear();
		HashSet<Guid> activeContainers = [];
		HashSet<(Guid Container, Guid Epoch)> consumed = [];
		var spills = tag.GetList<TagCompound>("naturalSpills");
		int quarantined = 0;
		foreach (var field in new[] { PrepareField, Field, BodyField, PendingField, SpentField, ReturnedField, CanceledField }) {
			foreach (var row in tag.GetList<TagCompound>(field)) {
				try {
					var plan = Plan.Read(row);
					bool active = field != ReturnedField && field != SpentField && field != CanceledField;
					if (plan.Role.World != world || active && activeContainers.Contains(plan.Role.Container) ||
						consumed.Contains((plan.Role.Container, plan.Role.Epoch)) || Held.ContainsKey(plan.Role.Action))
						throw new InvalidDataException("Duplicate or foreign held potion in the world snapshot.");
					if (field == PrepareField) {
						RequireNoBody(NoitaSpawns.Calls, plan.Role.Action);
					}
					else if (field == BodyField) {
						RequireBody(NoitaSpawns.Calls, plan.Role.Action);
					}
					else if (field == PendingField) {
						RequirePending(NoitaSpawns.Calls, spills, plan.Role.Action);
					}
					else if (field == SpentField) {
						if (SpillCopies(spills, plan.Role.Action) != 0)
							throw new InvalidDataException("A spent potion also retains a pending spill.");
						RequireNoBody(NoitaSpawns.Calls, plan.Role.Action);
					}
					else if (field == CanceledField) {
						RequireNoBody(NoitaSpawns.Calls, plan.Role.Action);
						if (SpillCopies(spills, plan.Role.Action) != 0)
							throw new InvalidDataException("A canceled potion retains a pending spill.");
					}
					else if (field == ReturnedField) {
						RequireNoBody(NoitaSpawns.Calls, plan.Role.Action);
						if (SpillCopies(spills, plan.Role.Action) != 0)
							throw new InvalidDataException("The returned potion also retains a pending spill.");
					}
					if (active) activeContainers.Add(plan.Role.Container);
					consumed.Add((plan.Role.Container, plan.Role.Epoch));
					Held.Add(plan.Role.Action, plan);
					if (field == PrepareField) Prepared.Add(plan.Role.Action);
					else if (field == BodyField) Bodies.Add(plan.Role.Action);
					else if (field == PendingField) Pending.Add(plan.Role.Action);
					else if (field == SpentField) Spent.Add(plan.Role.Action);
					else if (field == CanceledField) Canceled.Add(plan.Role.Action);
					else if (field == ReturnedField) Returned.Add(plan.Role.Action);
				}
				catch (Exception ex) when (ex is InvalidDataException or IOException or FormatException or ArgumentException or KeyNotFoundException or InvalidOperationException) {
					quarantined++;
					AddQuarantined(field, row, ex.Message);
				}
			}
		}
		if (quarantined > 0)
			NoitaWorldMod.Instance?.Logger.Warn($"PotionThrowWorldEscrow: quarantined {quarantined} unreadable or conflicting saved throw-escrow records.");
	}

	internal static void ValidateReturnedClaims()
	{
		int quarantined = 0;
		foreach (Guid action in Returned.ToArray()) {
			var plan = Current(action);
			if (plan == null || NaturalPotionClaims.Find(action)?.Container != plan.Role.Container) {
				quarantined++;
				Returned.Remove(action);
				Held.Remove(action);
				if (plan != null)
					AddQuarantined(ReturnedField, plan.Save(), "returned potion has no unique delivery claim");
				else
					WorldPotionCustody.PauseSource(action, "returned potion has no unique delivery claim");
			}
		}
		if (quarantined > 0)
			NoitaWorldMod.Instance?.Logger.Warn($"PotionThrowWorldEscrow: quarantined {quarantined} returned throw records lacking a matching delivery claim.");
	}

	private static int SpillCopies(IEnumerable<TagCompound> spills, Guid action) =>
		spills.Count(row => Guid.TryParse(row.GetString("id"), out Guid saved) && saved == action);

	private static void RequirePending(IReadOnlyList<NoitaSpawns.Stored> calls, IEnumerable<TagCompound> spills, Guid action)
	{
		RequireNoBody(calls, action);
		if (SpillCopies(spills, action) != 1)
			throw new InvalidDataException("A dying potion needs exactly one material release snapshot.");
	}

	private static void RequireNoBody(IReadOnlyList<NoitaSpawns.Stored> calls, Guid action)
	{
		if (calls.Any(row => row.Identity == action))
			throw new InvalidDataException("The spent potion also owns a live body snapshot.");
	}

	private static void RequireBody(IReadOnlyList<NoitaSpawns.Stored> calls, Guid action)
	{
		var rows = calls.Where(row => row.Identity == action).ToArray();
		if (rows is not [var row] || row.Done || !NoitaSpawns.IsStash(row) ||
			NoitaSpawns.Name(row.Function) != NaturalCavePotions.Bottle || row.Body == null || row.Prop == null)
			throw new InvalidDataException("Held potion moved to the actual world body without one complete body snapshot.");
	}

	internal static Task<WorldProof> SaveCurrent(Plan expected, bool prepared = false, bool canceled = false)
	{
		if (!Program.IsMainThread || !Authority.Write() || Current(expected.Role.Action) != expected ||
			IsPrepared(expected.Role.Action) != prepared || IsCanceled(expected.Role.Action) != canceled ||
			Main.ActiveWorldFileData is not { IsCloudSave: false } file || file.UniqueId != expected.Role.World)
			return Task.FromResult(new WorldProof(null, null, false));
		string path = file.Path;
		return Task.Run(() => {
			lock (WorldPotionCustody.NativeSaveGate) {
				if (!ReferenceEquals(Main.ActiveWorldFileData, file))
					return new WorldProof(null, null, false);
				try {
					WorldFile.SaveWorld();
					return ReadActual(path, expected, prepared, canceled);
				}
				catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) {
					return new WorldProof(null, null, false, Detail: $"{error.GetType().Name}: {error.Message}");
				}
			}
		});
	}

	internal sealed record WorldProof(string Primary, string Sidecar, bool ProvedHeld, Guid Admission = default, bool Prepared = false, string Detail = null);

	internal static WorldProof ReadActual(string worldPath, Plan expected, bool prepared = false, bool canceled = false)
	{
		byte[] primary = File.ReadAllBytes(worldPath);
		byte[] sidecar = File.ReadAllBytes(Path.ChangeExtension(worldPath, ".twld"));
		using var native = new MemoryStream(primary, writable: false);
		using var mod = new MemoryStream(sidecar, writable: false);
		if (NaturalPotionDiskReader.ReadNativeWorld(native) != expected.Role.World) return new(null, null, false);
		var tag = NaturalPotionDiskReader.ReadSpawns(NaturalPotionDiskReader.ReadCompleteSidecar(mod));
		string field = canceled ? CanceledField : prepared ? PrepareField : Field;
		var held = new List<Plan>();
		foreach (var candidate in tag.GetList<TagCompound>(field))
			if (TryReadPlan(candidate, out var parsed) && parsed.Role.Action == expected.Role.Action)
				held.Add(parsed);
		byte[] ids = tag.GetByteArray("identities");
		if (ids.Length % 16 != 0 || Enumerable.Range(0, ids.Length / 16)
			.Any(index => new Guid(ids.AsSpan(index * 16, 16)) == expected.Role.Action) ||
			SpillCopies(tag.GetList<TagCompound>("naturalSpills"), expected.Role.Action) != 0)
			return new(null, null, false);
		if (held is not [var row] || row.Admission != expected.Admission || row.Role.Container != expected.Role.Container ||
			!SameReceipt(expected.Role, row.Role) || row.Origin != expected.Origin || row.Direction != expected.Direction)
			return new(null, null, false);
		var nativeHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(primary));
		var sidecarHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(sidecar));
		return new(nativeHash, sidecarHash, true, row.Admission, prepared);
	}

	private static bool Finite(Vector2 value) => float.IsFinite(value.X) && float.IsFinite(value.Y);
	private static bool ValidDirection(Vector2 value) => Finite(value) && Math.Abs(value.LengthSquared() - 1f) <= .001f;
}
