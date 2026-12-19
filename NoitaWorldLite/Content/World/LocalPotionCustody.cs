using Terraria.ModLoader.IO;
using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.ID;
using Terraria.IO;
using Terraria.ModLoader;
using Journal = NoitaWorld.Content.Runtime.PotionCustodyJournal;

namespace NoitaWorld.Content.World;

/// <summary>Single-player inputs for the same native world and role custody transitions as multiplayer.</summary>
public sealed class LocalPotionCustody : ModSystem
{
	private sealed record Intent(Player Player, PlayerFileData File, Item Item, PotionThrowWorldEscrow.Plan Plan);
	private const uint PickupCheckFrames = 90;
	private const uint MaxPickupRetryFrames = 1800;
	private static Intent _intent;
	private static Guid _storingPickup;
	private static Guid _storingThrow;
	private static uint _nextCheck;
	private static Guid _failedPickupTransaction;
	private static NaturalPotionDeliveryStage _failedPickupStage;
	private static string _failedPickupDetail;
	private static int _pickupFailureCount;
	private static uint _nextPickupRetry;
	private static Guid _failedThrowAction;
	private static bool _failedThrowPrepared;
	private static string _failedThrowDetail;
	private static int _throwFailureCount;
	private static uint _nextThrowRetry;

	public override void ClearWorld()
	{
		_intent = null;
		_storingPickup = Guid.Empty;
		_storingThrow = Guid.Empty;
		_nextCheck = 0;
		ResetPickupRetry();
		ResetThrowRetry();
	}

	internal static bool LocksInventory(Player player) => _intent is { } intent &&
		ReferenceEquals(intent.Player, player) && ReferenceEquals(intent.File, Main.ActivePlayerFileData) &&
		ReferenceEquals(intent.Item, player.inventory[intent.Plan.Role.Slot]);

	internal static bool LocksSelected(Player player) => LocksInventory(player) && _intent.Plan.Role.Slot == player.selectedItem;

	internal static void Pickup(NoitaEntity entity, Player player)
	{
		if (!Local(player) || _storingPickup != Guid.Empty || !WorldPotionCustody.Readable ||
			WorldPotionCustody.Suppresses(entity.PersistentId) || player.GetModPlayer<PotionIncomingRole>().Occupied ||
			FreeSlot(player) < 0 || TWorld.Instance is not { } world)
			return;
		Guid owner = player.GetModPlayer<PerkCharacterIdentity>().Id;
		var held = NaturalPotionHandoff.Hold(world, entity, owner);
		if (held != null && NaturalPotionClaims.Advance(held, NaturalPotionDeliveryStage.MayDeliver) is { } staged)
			StorePickup(player, staged);
	}

	private static void StorePickup(Player player, NaturalPotionClaim claim)
	{
		_storingPickup = claim.Source;
		_ = CompletePickupWrite(player, Main.ActivePlayerFileData, claim);
	}

	private static async Task CompletePickupWrite(Player player, PlayerFileData role, NaturalPotionClaim claim)
	{
		var stored = await NaturalPotionWorldCheckpoint.Save(claim).ConfigureAwait(false);
		Main.QueueMainThreadAction(() => {
			if (_storingPickup == claim.Source) _storingPickup = Guid.Empty;
			if (!Local(player, role) || Main.ActiveWorldFileData?.UniqueId != claim.World ||
				NaturalPotionClaims.Find(claim.Source) != claim)
				return;
			if (stored.State == NaturalPotionDiskReader.State.ProvedOld && stored.RecoverablePrior is { } prior &&
				WorldPotionCustody.Find(claim.Transaction) == null &&
				NaturalPotionWorldCheckpoint.IsCurrentOld(claim, prior) &&
				NaturalPotionClaims.ReturnToReserved(claim) is { } reserved) {
				ResetPickupRetry();
				if (prior.Claim == null) NaturalPotionHandoff.RestoreHeldReservation(reserved);
				return;
			}
			var stage = claim.Stage == NaturalPotionDeliveryStage.Paid ? Journal.Stage.WorldOfferPaid :
				Journal.Stage.WorldOfferReserved;
			if (stored.State == NaturalPotionDiskReader.State.ProvedNew &&
				WorldPotionCustody.Commit(WorldPotionCustody.OfferEntry(claim, stage))) {
				ResetPickupRetry();
				AdvancePickup(player, claim);
				return;
			}
			RecordPickupFailure(claim, stored);
		});
	}

	private static void ResetPickupRetry()
	{
		_failedPickupTransaction = Guid.Empty;
		_failedPickupStage = default;
		_failedPickupDetail = null;
		_pickupFailureCount = 0;
		_nextPickupRetry = 0;
	}

	private static void RecordPickupFailure(NaturalPotionClaim claim, NaturalPotionDiskReader.Result stored)
	{
		string detail = stored.State == NaturalPotionDiskReader.State.ProvedNew
			? "WorldPotionCustody.Commit failed"
			: $"{stored.State}: {stored.Detail}";
		bool same = _failedPickupTransaction == claim.Transaction && _failedPickupStage == claim.Stage;
		_pickupFailureCount = same ? _pickupFailureCount + 1 : 1;
		uint delay = Math.Min(PickupCheckFrames << Math.Min(_pickupFailureCount - 1, 5), MaxPickupRetryFrames);
		_nextPickupRetry = Main.GameUpdateCount + delay;
		if (!same || _failedPickupDetail != detail) {
			NoitaWorldMod.Instance.Logger.Warn(
				$"Natural potion pickup checkpoint did not complete ({claim.Transaction}, {claim.Stage}): {detail}");
			_failedPickupDetail = detail;
		}
		_failedPickupTransaction = claim.Transaction;
		_failedPickupStage = claim.Stage;
	}

	private static bool CanRetryPickup(NaturalPotionClaim claim) =>
		claim.Transaction != _failedPickupTransaction || claim.Stage != _failedPickupStage ||
		Main.GameUpdateCount >= _nextPickupRetry;

	private static void AdvancePickup(Player player, NaturalPotionClaim claim)
	{
		if (WorldPotionCustody.Suppresses(claim.Source) || _storingPickup != Guid.Empty)
			return;
		var expected = NaturalPotionWorldCheckpoint.Expect(claim);
		if (claim.Stage == NaturalPotionDeliveryStage.Paid) {
			if (WorldPotionCustody.RecordsOffer(claim, Journal.Stage.WorldOfferPaid)) {
				var result = NaturalPotionRoleCheckpoint.Publish(player, expected);
				if (result.State == NaturalPotionRoleCheckpoint.State.ProvedNew)
					Pickups.Count++;
			}
			else if (player.GetModPlayer<PotionIncomingRole>().Prove(expected) &&
				WorldPotionCustody.RecordsOffer(claim, Journal.Stage.WorldOfferReserved))
				StorePickup(player, claim);
			return;
		}
		if (claim.Stage == NaturalPotionDeliveryStage.Reserved) {
			if (FreeSlot(player) >= 0 && NaturalPotionClaims.Advance(claim, NaturalPotionDeliveryStage.MayDeliver) is { } staged)
				StorePickup(player, staged);
			return;
		}
		if (!WorldPotionCustody.RecordsOffer(claim, Journal.Stage.WorldOfferReserved)) {
			StorePickup(player, claim);
			return;
		}
		var staging = player.GetModPlayer<PotionIncomingRole>();
		int slot = FreeSlot(player);
		if ((staging.Prove(expected) || slot >= 0 && staging.Stage(expected, ItemIO.Load(claim.Item), slot)) &&
			NaturalPotionClaims.Advance(claim, NaturalPotionDeliveryStage.Paid) is { } paid) {
			Ledger.Note("natural potion pickup", ItemIO.Load(claim.Item));
			StorePickup(player, paid);
		}
	}

	internal static void Throw(Player player, NoitaThing bottle, Vector2 aim)
	{
		if (!Local(player) || _intent != null || _storingThrow != Guid.Empty || Main.playerInventory || player.chest >= 0 ||
			!ReferenceEquals(player.HeldItem, bottle.Item) || !PotionOutboundRole.OwnsCurrent(player, bottle) ||
			player.GetModPlayer<PotionThrowRoleEscrow>().Current != null)
			return;
		if (!WorldPotionCustody.Readable && !WorldPotionCustody.Initialize(Main.ActiveWorldFileData))
			return;
		Guid owner = player.GetModPlayer<PerkCharacterIdentity>().Id;
		var plan = PotionThrowWorldEscrow.FindPrepared(owner, bottle.ContainerIdentity, bottle.OwnershipEpoch) ??
			PotionThrowWorldEscrow.Prepare(player, owner, player.selectedItem, Guid.NewGuid(), aim);
		if (plan == null || plan.Role.Slot != player.selectedItem ||
			plan.Role.Payload != NaturalPotionHandoff.PayloadDigest(bottle.Item))
			return;
		_intent = new(player, Main.ActivePlayerFileData, bottle.Item, plan);
		ResetThrowRetry();
		ContinueThrow(player, plan);
	}

	private static void ContinueThrow(Player player, PotionThrowWorldEscrow.Plan plan)
	{
		if (_storingThrow != Guid.Empty || WorldPotionCustody.Suppresses(plan.Role.Action)) return;
		var action = plan.Role.Action;
		if (PotionThrowWorldEscrow.IsCanceled(action)) {
			if (WorldPotionCustody.RecordsThrow(plan, Journal.Stage.WorldCanceled)) WorldCanceled(plan.Role);
			else PotionThrowWorldEscrow.StoreCanceled(plan);
			return;
		}
		if (WorldPotionCustody.RecordsThrow(plan, Journal.Stage.WorldThrowHeld)) {
			if (PotionThrowWorldEscrow.WorldPhysicalStepFinished(action))
				PotionOutboundRole.Finish(player, action);
			else
				StoreThrow(plan, prepared: false);
			return;
		}
		if (!WorldPotionCustody.RecordsThrow(plan, Journal.Stage.WorldThrowPrepared)) {
			if (PotionThrowWorldEscrow.IsPrepared(action)) StoreThrow(plan, prepared: true);
			return;
		}
		var role = player.GetModPlayer<PotionThrowRoleEscrow>();
		if (role.Current == null && LocksInventory(player) && _intent.Plan == plan &&
			_intent.Item.ModItem is NoitaThing usable && PotionOutboundRole.OwnsCurrent(player, usable) &&
			NaturalPotionHandoff.PayloadDigest(_intent.Item) == plan.Role.Payload)
			role.Hold(plan.Role.Slot, _intent.Item, plan.Role.World, action);
		var receipt = PotionOutboundRole.Attest(player, action);
		if (receipt == null || !PotionThrowWorldEscrow.PromotePrepared(plan, receipt.Held))
			return;
		_intent = null;
		StoreThrow(plan, prepared: false, receipt);
	}

	private static void StoreThrow(PotionThrowWorldEscrow.Plan plan, bool prepared, PotionOutboundRole.Receipt receipt = null)
	{
		_storingThrow = plan.Role.Action;
		_ = CompleteThrowWrite(Main.LocalPlayer, Main.ActivePlayerFileData, plan, prepared, receipt);
	}

	private static async Task CompleteThrowWrite(Player player, PlayerFileData role, PotionThrowWorldEscrow.Plan plan,
		bool prepared, PotionOutboundRole.Receipt receipt)
	{
		var proof = await PotionThrowWorldEscrow.SaveCurrent(plan, prepared).ConfigureAwait(false);
		Main.QueueMainThreadAction(() => {
			if (_storingThrow == plan.Role.Action) _storingThrow = Guid.Empty;
			if (!Local(player, role) || Main.ActiveWorldFileData?.UniqueId != plan.Role.World ||
				PotionThrowWorldEscrow.Current(plan.Role.Action) != plan)
				return;
			if (!proof.ProvedHeld || proof.Prepared != prepared) {
				RecordThrowFailure(plan, prepared, proof.Detail ?? $"ProvedHeld={proof.ProvedHeld}, Prepared={proof.Prepared}");
				return;
			}
			var stage = prepared ? Journal.Stage.WorldThrowPrepared : Journal.Stage.WorldThrowHeld;
			if (!WorldPotionCustody.RecordsThrow(plan, stage) && (prepared || receipt != null) &&
				!WorldPotionCustody.Commit(WorldPotionCustody.ThrowEntry(plan, stage, proof, receipt?.NativeSidecar, receipt?.IndependentRecord))) {
				RecordThrowFailure(plan, prepared, "WorldPotionCustody.Commit failed");
				return;
			}
			if (!WorldPotionCustody.RecordsThrow(plan, stage)) {
				RecordThrowFailure(plan, prepared, $"Missing throw journal entry ({stage})");
				return;
			}
			ResetThrowRetry();
			if (prepared)
				ContinueThrow(player, plan);
			else
				PotionThrowWorldEscrow.Arm(plan, proof);
		});
	}

	private static void ResetThrowRetry()
	{
		_failedThrowAction = Guid.Empty;
		_failedThrowPrepared = false;
		_failedThrowDetail = null;
		_throwFailureCount = 0;
		_nextThrowRetry = 0;
	}

	private static void RecordThrowFailure(PotionThrowWorldEscrow.Plan plan, bool prepared, string detail)
	{
		bool same = _failedThrowAction == plan.Role.Action && _failedThrowPrepared == prepared;
		_throwFailureCount = same ? _throwFailureCount + 1 : 1;
		uint delay = Math.Min(PickupCheckFrames << Math.Min(_throwFailureCount - 1, 5), MaxPickupRetryFrames);
		_nextThrowRetry = Main.GameUpdateCount + delay;
		if (!same || _failedThrowDetail != detail) {
			NoitaWorldMod.Instance.Logger.Warn(
				$"Potion throw checkpoint did not complete ({plan.Role.Action}, prepared={prepared}): {detail}");
			_failedThrowDetail = detail;
		}
		_failedThrowAction = plan.Role.Action;
		_failedThrowPrepared = prepared;
	}

	private static bool CanRetryThrow(PotionThrowWorldEscrow.Plan plan) =>
		plan.Role.Action != _failedThrowAction || PotionThrowWorldEscrow.IsPrepared(plan.Role.Action) != _failedThrowPrepared ||
		Main.GameUpdateCount >= _nextThrowRetry;

	internal static void WorldCanceled(PotionThrowRoleEscrow.Held held)
	{
		var player = Main.LocalPlayer;
		if (Local(player) && player.GetModPlayer<PerkCharacterIdentity>().Id == held.Owner &&
			Main.ActiveWorldFileData?.UniqueId == held.World)
			PotionReclaimRole.TryReturn(player, held.Action);
	}

	internal static void BodyBuilt(PotionThrowWorldEscrow.Plan plan)
	{
		if (!WorldPotionCustody.RecordsThrow(plan, Journal.Stage.WorldThrowHeld)) return;
		Ledger.Retire("potion thrown", ItemIO.Load(plan.Role.Item).type);
		if (Local(Main.LocalPlayer)) PotionOutboundRole.Finish(Main.LocalPlayer, plan.Role.Action);
	}

	public override void PostUpdateEverything()
	{
		if (Main.netMode != NetmodeID.SinglePlayer || Main.gameMenu || Main.GameUpdateCount < _nextCheck || !Local(Main.LocalPlayer))
			return;
		_nextCheck = Main.GameUpdateCount + PickupCheckFrames;
		if (!WorldPotionCustody.Required) return;
		var player = Main.LocalPlayer;
		if (_storingThrow == Guid.Empty) {
			var held = PotionReclaimRole.Pending(player);
			if (held != null && WorldPotionCustody.Find(held.Action) is { Stage: Journal.Stage.WorldCanceled } end &&
				end.Owner == held.Owner && end.World == held.World && end.Container == held.Container && end.BeforeEpoch == held.Epoch &&
				end.Payload == held.Payload && !WorldPotionCustody.Suppresses(held.Action))
				WorldCanceled(held);
			else if (held != null && PotionThrowWorldEscrow.Current(held.Action) is { } admitted &&
				PotionThrowWorldEscrow.SameReceipt(admitted.Role, held)) {
				if (PotionThrowWorldEscrow.IsCanceled(admitted.Role.Action) || CanRetryThrow(admitted))
					ContinueThrow(player, admitted);
			}
			else if (LocksInventory(player)) {
				if (PotionThrowWorldEscrow.IsCanceled(_intent.Plan.Role.Action) || CanRetryThrow(_intent.Plan))
					ContinueThrow(player, _intent.Plan);
			}
			else _intent = null;
		}
		if (_storingPickup != Guid.Empty || !WorldPotionCustody.Readable) return;
		Guid owner = player.GetModPlayer<PerkCharacterIdentity>().Id;
		var incoming = player.GetModPlayer<PotionIncomingRole>().Awaiting;
		var claim = incoming != null ? NaturalPotionClaims.Find(incoming.Claim.Source) :
			NaturalPotionClaims.Waiting().FirstOrDefault(row => row.Owner == owner);
		if (claim != null && claim.Owner == owner && CanRetryPickup(claim)) AdvancePickup(player, claim);
	}

	private static bool Local(Player player, PlayerFileData expected = null) =>
		Main.netMode == NetmodeID.SinglePlayer && !Main.gameMenu &&
		player is { active: true, dead: false, ghost: false } &&
		Main.ActivePlayerFileData is { IsCloudSave: false, ServerSideCharacter: false } role &&
		(expected == null || ReferenceEquals(role, expected)) && ReferenceEquals(Main.LocalPlayer, player) &&
		ReferenceEquals(role.Player, player) && SpellMoveCheckpoint.Available(player);

	private static int FreeSlot(Player player) => Array.FindIndex(player.inventory, 0, 50, item => item.IsAir);
}
