using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lite;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// A paid spell wallet spanning carried coins (inventory 0..53) and Piggy Bank (bank 0..39).
/// Synchronous Lua spends only confirmed copper, while a write-ahead journal and role receipts
/// preserve exact funds across abnormal server stops and independent restarts.
/// </summary>
public sealed class NativeGoldWallet : ModSystem
{
	internal sealed class Account
	{
		internal Guid Owner, Transaction, Wand;
		internal long Sequence, Deposit, CarriedDeposit, BankDeposit, Balance;
		internal ulong Revision = 1, Hash, CoinHash;
		internal bool Paid, Confirmed, Casting, Refunding, RecoverProposal, MirrorTainted;
		internal NetworkPeer Peer;
		internal long SentAt, UsedAt;
		internal Action<uint, bool> Held;
		internal uint HeldInput;

		internal WalletEscrowStage JournalStage =>
			Refunding ? WalletEscrowStage.Refunding :
			Paid ? WalletEscrowStage.Active :
			WalletEscrowStage.Proposed;

		internal WalletEscrowRecord ToRecord() => new(
			Transaction, Owner, Sequence, Revision, Deposit, CarriedDeposit, BankDeposit, Balance, Hash, CoinHash, Wand, JournalStage);
	}

	private sealed class CreditLine
	{
		internal Guid Owner;
		internal long Copper;
	}

	private static readonly Dictionary<Guid, Account> Accounts = new();
	private static readonly Dictionary<Guid, WalletEscrowRecord> SettledRecords = new();
	private static readonly Dictionary<Guid, long> Spending = new();
	private static readonly List<CreditLine> Credits = new();
	private static readonly List<TagCompound> QuarantinedAccounts = new();
	private static readonly List<TagCompound> QuarantinedSettled = new();
	private static readonly List<TagCompound> QuarantinedCredits = new();
	private static readonly List<TagCompound> QuarantinedSpending = new();
	private static readonly HashSet<Guid> QuarantinedOwners = new();
	private static bool _hasUnattributedQuarantine;
	internal static int QuarantinedCount { get { lock (JournalStateGate) return QuarantinedAccounts.Count + QuarantinedSettled.Count + QuarantinedCredits.Count + QuarantinedSpending.Count; } }
	internal static bool IsOwnerQuarantined(Guid owner) { lock (JournalStateGate) return _hasUnattributedQuarantine || (owner != Guid.Empty && QuarantinedOwners.Contains(owner)); }
	private static readonly object JournalStateGate = new();
	private static long _sequence;
	private static Guid _worldId, _saveGeneration, _previousSaveGeneration;
	private static bool _hasPreviousSaveGeneration, _reconciledLoad;
	private static string _lastJournalPath;
	private static WalletJournalSnapshot _lastJournalSnapshot;
	private static Guid _clientPending;
	[ThreadStatic] private static Account _casting;
	[ThreadStatic] private static Player _caster;

	internal static long Deposits, FailedDeposits, PaidCasts, DuplicateAcks, Refunds;
	internal static bool ClientBusy => _clientPending != Guid.Empty;
	private static Guid ClientWorld => NetworkSession.Identity.Key.MainWorld;

	public override void Load() => On_Player.PayCurrency += PayCurrency;
	public override void Unload() => On_Player.PayCurrency -= PayCurrency;

	private static bool PayCurrency(On_Player.orig_PayCurrency original, Player player, long price, int currency) =>
		Main.netMode == NetmodeID.MultiplayerClient && player.whoAmI == Main.myPlayer && ClientBusy ? false : original(player, price, currency);

	private static IEnumerable<string> Actions(WandState state) =>
		state.Stats.AlwaysCasts.Concat(state.Slots.Where(s => s != null).Select(s => s.ActionId));

	private static int WalletActions(Player player, WandState state) => GoldEconomy.WalletActionCount(
		Actions(state),
		player.inventory.Take(GoldEconomy.BackpackMainSlots).Select(i => i.ModItem).OfType<NoitaWand>().Select(w => Actions(w.State)));

	private static bool NeedsWallet(Player player, WandState state) => WalletActions(player, state) > 0;

	internal static long Copper(Player player)
	{
		long owned = SpellShopWallet.SpellWalletCopper(player);
		if (_caster == player && _casting != null) return checked(_casting.Balance + owned);
		Guid owner = NetworkPerkActions.CharacterId(player);
		long escrowed = Accounts.TryGetValue(owner, out var account) && account.Paid ? account.Balance : 0;
		long pendingCredits = Credits.Where(line => line.Owner == owner).Sum(line => line.Copper);
		return checked(owned + escrowed + pendingCredits);
	}

	internal static long Spent(Player player) => Spending.GetValueOrDefault(NetworkPerkActions.CharacterId(player));

	private static bool CanDebitConfirmed(Player player, long copper) =>
		_caster == player && _casting is { Paid: true, Confirmed: true, Refunding: false } && _casting.Balance >= copper;

	internal static bool CanPayMoneyMagic(NoitaEntity caster)
	{
		if (caster is not PlayerProxy shooter) return true;
		Player player = shooter.Player;
		long cost = GoldEconomy.MoneyMagicCost(Copper(player));
		if (cost == 0) return true;
		if (NativeGoldSaving.Active || IsOwnerQuarantined(NetworkPerkActions.CharacterId(player))) return false;
		return Main.netMode == NetmodeID.Server
			? CanDebitConfirmed(player, cost)
			: SpellShopWallet.CanDebitSpellWallet(player, cost, out _, out _);
	}

	internal static void Credit(Player player, long copper)
	{
		if (!Authority.Write() || copper <= 0) return;
		if (NativeGoldSaving.Active) throw new InvalidOperationException("native wallet is taking its world-save snapshot");
		Guid owner = NetworkPerkActions.CharacterId(player);
		if (IsOwnerQuarantined(owner)) return;
		if (_caster == player && _casting != null) {
			_casting.Balance = checked(_casting.Balance + copper);
			_casting.Revision++;
			return;
		}
		if (owner == Guid.Empty) throw new InvalidOperationException("native wallet character identity");
		Credits.Add(new CreditLine { Owner = owner, Copper = copper });
		PayCredits(player);
		PersistJournal();
	}

	internal static void Debit(Player player, long copper)
	{
		if (!Authority.Write() || copper <= 0) return;
		if (NativeGoldSaving.Active) throw new InvalidOperationException("native wallet is taking its world-save snapshot");
		Guid owner = NetworkPerkActions.CharacterId(player);
		if (IsOwnerQuarantined(owner))
			throw new InvalidOperationException("native wallet owner is quarantined");
		if (Main.netMode == NetmodeID.Server) {
			if (!CanDebitConfirmed(player, copper))
				throw new InvalidOperationException("native wallet debit requires a confirmed copper deposit before Lua effects");
			_casting.Balance -= copper;
			_casting.Revision++;
		}
		else {
			long before = SpellShopWallet.SpellWalletCopper(player);
			var snapshot = SpellShopWallet.CaptureSpellWallet(player);
			if (before < copper ||
				!SpellShopWallet.TryDebitSpellWallet(player, copper, recordLedger: true, "native wallet debit", "native wallet change", out _, out _) ||
				SpellShopWallet.SpellWalletCopper(player) != before - copper) {
				SpellShopWallet.RestoreSpellWallet(player, snapshot);
				throw new InvalidOperationException("native wallet change failed");
			}
		}
		Spending[owner] = checked(Spending.GetValueOrDefault(owner) + GoldEconomy.WholeGold(copper));
	}

	internal sealed class CastLease : IDisposable
	{
		internal bool Allowed;
		private readonly Account _account;
		private readonly Account _previous;
		private readonly Player _previousPlayer;
		private readonly long _balanceBefore, _spentBefore;
		private readonly ulong _revisionBefore;
		private bool _completed;

		private CastLease(bool allowed, Player player = null, Account account = null)
		{
			Allowed = allowed;
			_account = account;
			_previous = _casting;
			_previousPlayer = _caster;
			if (account != null) {
				_balanceBefore = account.Balance;
				_spentBefore = Spending.GetValueOrDefault(account.Owner);
				_revisionBefore = account.Revision;
				_casting = account;
				_caster = player;
				account.Casting = true;
			}
		}

		internal void Complete() => _completed = true;

		public void Dispose()
		{
			if (_account == null) return;
			_casting = _previous;
			_caster = _previousPlayer;
			_account.Casting = false;
			_account.UsedAt = Environment.TickCount64;
			if (!_completed) {
				_account.Balance = _balanceBefore;
				_account.Revision = _revisionBefore;
				Spending[_account.Owner] = _spentBefore;
			}
			else {
				PaidCasts++;
				if (_account.Balance != _balanceBefore || Spending.GetValueOrDefault(_account.Owner) != _spentBefore)
					PersistJournal();
			}
		}

		internal static CastLease Local() => new(true);
		internal static CastLease Wait() => new(false);
		internal static CastLease Paid(Player player, Account account) => new(true, player, account);
	}

	internal static CastLease BeginCast(Player player, WandState state)
	{
		int walletActions = Main.netMode == NetmodeID.Server ? WalletActions(player, state) : 0;
		if (Main.netMode != NetmodeID.Server || walletActions == 0) return CastLease.Local();
		if (NativeGoldSaving.Active) return CastLease.Wait();
		Guid owner = NetworkPerkActions.CharacterId(player);
		if (IsOwnerQuarantined(owner)) return CastLease.Wait();
		long ownedCopper = SpellShopWallet.SpellWalletCopper(player);
		if (Accounts.TryGetValue(owner, out var account)) {
			if (account.Paid && account.Confirmed && !account.Refunding && !account.Casting &&
				NetworkSession.Peers.TryGetValue(player.whoAmI, out var peer) && ReferenceEquals(account.Peer, peer)) {
				long needed = GoldEconomy.MaxCastSpend(checked(account.Balance + ownedCopper), walletActions);
				if (account.Balance >= needed) return CastLease.Paid(player, account);
				StartRefund(account, peer);
				return CastLease.Wait();
			}
			if (NetworkSession.Peers.TryGetValue(player.whoAmI, out var activePeer)) SendPrepare(account, activePeer);
			return CastLease.Wait();
		}

		long planned = GoldEconomy.PlannedDeposit(SpellShopWallet.CarriedCopper(player), SpellShopWallet.BankCopper(player), walletActions);
		if (planned <= 0 || !SpellShopWallet.CanDebitSpellWallet(player, planned, out _, out _))
			return CastLease.Local();
		Prepare(player, walletActions);
		return CastLease.Wait();
	}

	/// <summary>Preserve a tap's intent. Revalidate the wand and world after the saved payment, then run it once.</summary>
	internal static bool DeferCast(NetworkPeer peer, CastIntent intent, Action<uint, bool> held)
	{
		Player player = Main.player[peer.Guard.Sender];
		if (player.inventory[intent.Slot].ModItem is not NoitaWand wand ||
			!WorldReplication.InteractionReady(peer) || player.dead)
			return false;
		int walletActions = WalletActions(player, wand.State);
		if (walletActions == 0) return false;
		if (NativeGoldSaving.Active) return false;

		Guid owner = NetworkPerkActions.CharacterId(player);
		if (IsOwnerQuarantined(owner)) return false;
		long ownedCopper = SpellShopWallet.SpellWalletCopper(player);
		if (Accounts.TryGetValue(owner, out var existing)) {
			if (existing.Paid && existing.Confirmed && !existing.Refunding && ReferenceEquals(existing.Peer, peer)) {
				long needed = GoldEconomy.MaxCastSpend(checked(existing.Balance + ownedCopper), walletActions);
				if (existing.Balance >= needed) return false;
				StartRefund(existing, peer);
			}
			else {
				SendPrepare(existing, peer);
			}
			existing.Held = held;
			existing.HeldInput = intent.Input;
			return true;
		}

		long planned = GoldEconomy.PlannedDeposit(SpellShopWallet.CarriedCopper(player), SpellShopWallet.BankCopper(player), walletActions);
		if (planned <= 0 || !SpellShopWallet.CanDebitSpellWallet(player, planned, out _, out _))
			return false;
		Account account = Prepare(player, walletActions);
		if (account == null) return false;
		account.Held = held;
		account.HeldInput = intent.Input;
		return true;
	}

	private static Account Prepare(Player player, int walletActions)
	{
		if (NativeGoldSaving.Active) return null;
		Guid owner = NetworkPerkActions.CharacterId(player);
		if (owner == Guid.Empty || IsOwnerQuarantined(owner) || !NetworkSession.Peers.TryGetValue(player.whoAmI, out var peer) || !WorldReplication.InteractionReady(peer) ||
			peer.SpellMovePrepared.HasValue || peer.PerkUsePrepared != null)
			return null;
		if (Accounts.TryGetValue(owner, out var current)) {
			SendPrepare(current, peer);
			return current;
		}
		long carried = SpellShopWallet.CarriedCopper(player);
		long bank = SpellShopWallet.BankCopper(player);
		long deposit = GoldEconomy.PlannedDeposit(carried, bank, walletActions);
		if (deposit <= 0 || !SpellShopWallet.CanDebitSpellWallet(player, deposit, out long fromCarried, out long fromBank))
			return null;

		var account = new Account {
			Owner = owner,
			Transaction = Guid.NewGuid(),
			Sequence = checked(++_sequence),
			Revision = 1,
			Deposit = deposit,
			CarriedDeposit = fromCarried,
			BankDeposit = fromBank,
			Balance = 0,
			Hash = SpellShopWallet.SpellWalletHash(player),
			CoinHash = SpellShopWallet.SpellWalletHash(player, coinsOnly: true),
			Peer = peer,
			UsedAt = Environment.TickCount64,
			Wand = (player.HeldItem.ModItem as NoitaWand)?.NetworkId ?? Guid.Empty,
		};
		Accounts.Add(owner, account);
		PersistJournal();
		SendPrepare(account, peer, force: true);
		return account;
	}

	internal static bool IsWalletSlot(int slot) =>
		slot is >= 0 and < GoldEconomy.CarriedSlots ||
		slot >= PlayerItemSlotID.Bank1_0 && slot < PlayerItemSlotID.Bank1_0 + GoldEconomy.PiggyBankSlots;

	internal static bool Locked(int sender, int slot) => IsWalletSlot(slot) &&
		NetworkSession.Peers.TryGetValue(sender, out var peer) &&
		Accounts.TryGetValue(peer.PerkCharacter, out var account) &&
		(!account.Confirmed || account.Refunding) && ReferenceEquals(account.Peer, peer);

	private static void SendPrepare(Account account, NetworkPeer peer, bool force = false)
	{
		if (!force && ReferenceEquals(account.Peer, peer) && account.SentAt != 0 && Environment.TickCount64 - account.SentAt < 1000)
			return;
		account.Peer = peer;
		if (!account.Refunding) account.Confirmed = false;
		account.SentAt = Environment.TickCount64;

		NativeWalletPreparation message;
		if (account.Refunding) {
			var (carriedRefund, bankRefund) = GoldEconomy.RefundSplit(account.Balance, account.BankDeposit);
			message = NativeWalletPreparation.CreateRefund(account.Sequence, account.Transaction, account.Owner, carriedRefund, bankRefund);
		}
		else {
			var stage = account.RecoverProposal || account.Paid ? NativeWalletStage.RecoverWithdraw : NativeWalletStage.Withdraw;
			message = new NativeWalletPreparation(account.Sequence, account.Transaction, account.Owner, account.Deposit, account.Hash, stage);
		}
		NetworkSession.Send(peer, PacketKind.NativeWalletPrepare, message.Write);
	}

	internal static void ReceivePrepare(NetworkPeer peer, BinaryReader reader)
	{
		var proposal = NativeWalletPreparation.Read(reader);
		Protocol.End(reader);
		long sequence = proposal.Sequence;
		Guid transaction = proposal.Transaction;
		if (proposal.Committed) {
			NetworkSession.QueueClientAction(peer, () => {
				if (_clientPending == transaction) {
					_clientPending = Guid.Empty;
					SpellShopWallet.SyncSpellWallet(Main.LocalPlayer);
				}
				else if (_clientPending == Guid.Empty && !Main.gameMenu && !NetworkSpellMoves.Busy && !NetworkPerkActions.Busy) {
					SpellShopWallet.SyncSpellWallet(Main.LocalPlayer);
				}
			});
			return;
		}

		if (proposal.IsRefund) {
			Guid refundOwner = proposal.Character;
			long carriedRefund = proposal.Copper, bankRefund = proposal.BankCopper;
			NetworkSession.QueueClientAction(peer, () => {
				Player player = Main.LocalPlayer;
				if (NetworkPerkActions.CharacterId(player) != refundOwner || Main.gameMenu || player.dead || player.ghost ||
					NetworkSpellMoves.Busy || NetworkPerkActions.Busy || !SpellMoveCheckpoint.Available(player))
					return;
				var receipt = player.GetModPlayer<NativeWalletReceipt>();
				Guid world = ClientWorld;
				if (receipt.IsWorldQuarantined(world))
					return;
				if (receipt.Ledger.IsSettled(world, transaction)) {
					NetworkSession.Send(peer, PacketKind.NativeWalletAck,
						new NativeWalletAcknowledgement(sequence, transaction, NativeWalletAckOutcome.RefundSaved).Write);
					return;
				}
				bool wasEscrowed = receipt.Ledger.IsEscrowed(world, transaction);
				long applyCarried = wasEscrowed ? carriedRefund : 0;
				long applyBank = wasEscrowed ? bankRefund : 0;
				var snapshot = SpellShopWallet.CaptureSpellWallet(player);
				var outcome = NativeWalletAckOutcome.RefundRejected;
				lock (player) {
					bool placed = SpellShopWallet.TryCreditSpellWallet(player, applyCarried, applyBank, recordLedger: false, null, null);
					if (!placed) SpellShopWallet.RestoreSpellWallet(player, snapshot);
					receipt.Ledger.RecordSettled(world, transaction);
					bool saved = SpellMoveCheckpoint.Save();
					if (!saved) {
						SpellShopWallet.RestoreSpellWallet(player, snapshot);
						receipt.Ledger.RollbackSettled(world, transaction, wasEscrowed);
					}
					else {
						outcome = placed ? NativeWalletAckOutcome.RefundSaved : NativeWalletAckOutcome.RefundGroundFallback;
					}
				}
				if (outcome is NativeWalletAckOutcome.RefundSaved or NativeWalletAckOutcome.RefundGroundFallback) {
					_clientPending = transaction;
					Diagnostics.RuntimeDiagnostics.Observer?.Event("native_wallet_refund_saved",
						new { sequence, transaction, carriedRefund = applyCarried, bankRefund = applyBank, groundFallback = outcome == NativeWalletAckOutcome.RefundGroundFallback });
				}
				NetworkSession.Send(peer, PacketKind.NativeWalletAck, new NativeWalletAcknowledgement(sequence, transaction, outcome).Write);
			});
			return;
		}

		Guid owner = proposal.Character;
		long copper = proposal.Copper;
		ulong hash = proposal.WalletHash;
		bool recoverOnly = proposal.RecoverOnly;
		NetworkSession.QueueClientAction(peer, () => {
			Player player = Main.LocalPlayer;
			if (NetworkPerkActions.CharacterId(player) != owner) return;
			var receipt = player.GetModPlayer<NativeWalletReceipt>();
			Guid world = ClientWorld;
			if (receipt.IsWorldQuarantined(world))
				return;
			if (receipt.Ledger.IsSettled(world, transaction)) {
				NetworkSession.Send(peer, PacketKind.NativeWalletAck,
					new NativeWalletAcknowledgement(sequence, transaction, NativeWalletAckOutcome.Rejected).Write);
				return;
			}
			bool saved = receipt.Ledger.IsEscrowed(world, transaction);
			bool newlySaved = false;
			if (!saved && !recoverOnly && !Main.gameMenu && !player.dead && !player.ghost &&
				!NetworkSpellMoves.Busy && !NetworkPerkActions.Busy &&
				SpellShopWallet.SpellWalletHash(player) == hash &&
				SpellShopWallet.SpellWalletCopper(player) >= copper &&
				SpellMoveCheckpoint.Available(player)) {
				var snapshot = SpellShopWallet.CaptureSpellWallet(player);
				lock (player) {
					if (SpellShopWallet.TryDebitSpellWallet(player, copper, recordLedger: false, null, null, out _, out _)) {
						receipt.Ledger.RecordWithdraw(world, transaction);
						saved = SpellMoveCheckpoint.Save();
						newlySaved = saved;
						if (!saved) {
							SpellShopWallet.RestoreSpellWallet(player, snapshot);
							receipt.Ledger.RollbackWithdraw(world, transaction);
						}
					}
				}
			}
			if (newlySaved) {
				_clientPending = transaction;
				Diagnostics.RuntimeDiagnostics.Observer?.Event("native_wallet_saved", new { sequence, transaction, copper });
			}
			NetworkSession.Send(peer, PacketKind.NativeWalletAck, new NativeWalletAcknowledgement(sequence, transaction, saved).Write);
			if (!saved && !recoverOnly && !Main.gameMenu && !NetworkSpellMoves.Busy && !NetworkPerkActions.Busy && _clientPending == Guid.Empty)
				SpellShopWallet.SyncSpellWallet(player);
		});
	}

	internal static void ReceiveAck(NetworkPeer peer, BinaryReader reader)
	{
		var acknowledgement = NativeWalletAcknowledgement.Read(reader);
		Protocol.End(reader);
		long sequence = acknowledgement.Sequence;
		NetworkSession.QueuePeerAction(peer, () => {
			if (NativeGoldSaving.Active || IsOwnerQuarantined(peer.PerkCharacter)) return; // The existing proposal or refund is retried after the snapshot completes.

			if (acknowledgement.IsRefund) {
				ReceiveRefundAck(peer, acknowledgement);
				return;
			}

			if (!Accounts.TryGetValue(peer.PerkCharacter, out var account) ||
				account.Sequence != sequence || account.Transaction != acknowledgement.Transaction || !ReferenceEquals(account.Peer, peer) ||
				account.Refunding) {
				DuplicateAcks++;
				return;
			}

			if (!acknowledgement.Saved) {
				if (!account.RecoverProposal && !account.Paid) FailedDeposits++;
				Accounts.Remove(account.Owner);
				RecordSettled(account, WalletEscrowStage.Settled);
				PersistJournal();
				NetworkSession.Send(peer, PacketKind.NativeWalletPrepare,
					new NativeWalletPreparation(sequence, account.Transaction, Guid.Empty, 0, 0, true).Write);
				HeldResult(account, false);
				return;
			}

			if (account.Paid && account.Confirmed) {
				DuplicateAcks++;
				return;
			}

			Player serverPlayer = Main.player[peer.Guard.Sender];
			bool changedCoins = false;
			if (!account.Paid) {
				Diagnostics.RuntimeDiagnostics.Observer?.Event("native_wallet_accepting", new { sequence, account.Transaction, account.Deposit });
				if (account.RecoverProposal) {
					// A restarted server already received the client's post-withdrawal inventory sync on join.
					RetireNominalCoins("native wallet deposit", account.Deposit);
					account.Paid = true;
					account.Confirmed = true;
					account.RecoverProposal = false;
					account.Balance = account.Deposit;
					account.Revision++;
					Deposits++;
					StartRefund(account, peer, forceSend: true);
					return;
				}

				changedCoins = SpellShopWallet.SpellWalletHash(serverPlayer, coinsOnly: true) != account.CoinHash;
				if (!changedCoins) {
					if (!SpellShopWallet.TryDebitSpellWallet(serverPlayer, account.Deposit, recordLedger: true,
							"native wallet deposit", "native wallet change", out _, out _)) {
						changedCoins = true;
					}
				}
				if (changedCoins) {
					RetireNominalCoins("native wallet deposit", account.Deposit);
					account.MirrorTainted = true;
				}
				account.Paid = true;
				account.Balance = account.Deposit;
				account.Revision++;
				Deposits++;
			}

			account.Confirmed = true;
			account.UsedAt = Environment.TickCount64;
			PersistJournal();
			NetworkSession.Send(peer, PacketKind.NativeWalletPrepare,
				new NativeWalletPreparation(sequence, account.Transaction, Guid.Empty, 0, 0, true).Write);
			if (changedCoins) {
				HeldResult(account, false);
				StartRefund(account, peer, forceSend: true);
				return;
			}
			HeldResult(account, true);
		});
	}

	private static void ReceiveRefundAck(NetworkPeer peer, NativeWalletAcknowledgement acknowledgement)
	{
		if (IsOwnerQuarantined(peer.PerkCharacter)) return;
		long sequence = acknowledgement.Sequence;
		Guid transaction = acknowledgement.Transaction;
		if (!Accounts.TryGetValue(peer.PerkCharacter, out var account) ||
			account.Sequence != sequence || account.Transaction != transaction || !ReferenceEquals(account.Peer, peer) || !account.Refunding) {
			DuplicateAcks++;
			if (SettledRecords.TryGetValue(transaction, out var settled) && settled.Owner == peer.PerkCharacter && settled.Sequence == sequence) {
				NetworkSession.Send(peer, PacketKind.NativeWalletPrepare,
					new NativeWalletPreparation(sequence, transaction, Guid.Empty, 0, 0, true).Write);
			}
			return;
		}

		if (acknowledgement.Outcome == NativeWalletAckOutcome.RefundRejected)
			return; // Retry on next PostUpdateWorld tick.

		Player player = Main.player[peer.Guard.Sender];
		var pendingHeld = account.Held;
		uint pendingInput = account.HeldInput;
		account.Held = null;

		Accounts.Remove(account.Owner);
		if (acknowledgement.GroundFallback) {
			if (account.Balance > 0)
				Credits.Add(new CreditLine { Owner = account.Owner, Copper = account.Balance });
			RecordSettled(account, account.Balance > 0 ? WalletEscrowStage.GroundCredit : WalletEscrowStage.Settled);
			PayCredits(player);
		}
		else {
			var (carriedRefund, bankRefund) = GoldEconomy.RefundSplit(account.Balance, account.BankDeposit);
			if (account.MirrorTainted) {
				NoteNominalCoins("native wallet credit", account.Balance);
			}
			else if (account.Balance > 0) {
				if (!SpellShopWallet.TryCreditSpellWallet(player, carriedRefund, bankRefund, recordLedger: true,
						"native wallet credit", "native wallet merge"))
					NoteNominalCoins("native wallet credit", account.Balance);
			}
			RecordSettled(account, WalletEscrowStage.Settled);
		}

		PersistJournal();
		NetworkSession.Send(peer, PacketKind.NativeWalletPrepare,
			new NativeWalletPreparation(sequence, transaction, Guid.Empty, 0, 0, true).Write);

		if (pendingHeld != null) {
			if (player.HeldItem.ModItem is NoitaWand wand && WorldReplication.InteractionReady(peer) && !player.dead) {
				int walletActions = WalletActions(player, wand.State);
				long planned = walletActions > 0
					? GoldEconomy.PlannedDeposit(SpellShopWallet.CarriedCopper(player), SpellShopWallet.BankCopper(player), walletActions)
					: 0;
				if (planned > 0 && SpellShopWallet.CanDebitSpellWallet(player, planned, out _, out _)) {
					Account next = Prepare(player, walletActions);
					if (next != null) {
						next.Held = pendingHeld;
						next.HeldInput = pendingInput;
						return;
					}
				}
				pendingHeld(pendingInput, true);
			}
			else {
				pendingHeld(pendingInput, false);
			}
		}
	}

	private static void StartRefund(Account account, NetworkPeer peer = null, bool forceSend = false)
	{
		if (!account.Paid) {
			if (Accounts.Remove(account.Owner)) {
				RecordSettled(account, WalletEscrowStage.Settled);
				PersistJournal();
				NetworkPeer unlockPeer = peer ?? account.Peer;
				if (unlockPeer != null && WorldReplication.InteractionReady(unlockPeer)) {
					NetworkSession.Send(unlockPeer, PacketKind.NativeWalletPrepare,
						new NativeWalletPreparation(account.Sequence, account.Transaction, Guid.Empty, 0, 0, true).Write);
				}
			}
			return;
		}
		if (!account.Refunding) {
			account.Refunding = true;
			account.Revision++;
			account.SentAt = 0;
			if (account.Balance > 0) Refunds++;
			PersistJournal();
		}
		NetworkPeer target = peer ?? account.Peer;
		if (target != null && WorldReplication.InteractionReady(target))
			SendPrepare(account, target, force: forceSend);
	}

	private static void RecordSettled(Account account, WalletEscrowStage stage)
	{
		account.Revision++;
		SettledRecords[account.Transaction] = new WalletEscrowRecord(
			account.Transaction, account.Owner, account.Sequence, account.Revision,
			account.Deposit, account.CarriedDeposit, account.BankDeposit,
			stage == WalletEscrowStage.Settled ? 0 : account.Balance,
			account.Hash, account.CoinHash, account.Wand, stage);
		TrimSettledInMemory();
	}

	private static void TrimSettledInMemory()
	{
		if (SettledRecords.Count <= WalletEscrowJournal.MaxRetainedSettled) return;
		foreach (var old in SettledRecords.Values.OrderBy(r => r.Sequence).Take(SettledRecords.Count - WalletEscrowJournal.MaxRetainedSettled).ToArray())
			SettledRecords.Remove(old.Transaction);
	}

	private static void RetireNominalCoins(string source, long copper)
	{
		foreach (var stack in GoldEconomy.Split(copper, Item.CommonMaxStack))
			Ledger.Retire(source, NominalCoinType(stack.Denomination), stack.Count);
	}

	private static void NoteNominalCoins(string source, long copper)
	{
		foreach (var stack in GoldEconomy.Split(copper, Item.CommonMaxStack))
			Ledger.Note(source, new Item(NominalCoinType(stack.Denomination), stack.Count));
	}

	private static int NominalCoinType(long denomination) => denomination switch {
		GoldEconomy.Platinum => ItemID.PlatinumCoin,
		GoldEconomy.Gold => ItemID.GoldCoin,
		GoldEconomy.Silver => ItemID.SilverCoin,
		_ => ItemID.CopperCoin,
	};

	private static void HeldResult(Account account, bool accepted)
	{
		var respond = account.Held;
		account.Held = null;
		respond?.Invoke(account.HeldInput, accepted);
	}

	private static void PayCredits(Player player)
	{
		Guid owner = NetworkPerkActions.CharacterId(player);
		if (owner == Guid.Empty || IsOwnerQuarantined(owner)) return;
		bool paidAny = false;
		for (int i = Credits.Count - 1; i >= 0; i--) {
			var credit = Credits[i];
			if (credit.Owner != owner || !Ledger.CanPayCoins(credit.Copper)) continue;
			Ledger.PayCoins("native wallet credit", player, credit.Copper);
			Credits.RemoveAt(i);
			paidAny = true;
		}
		if (paidAny) {
			foreach (var key in SettledRecords.Where(p => p.Value.Owner == owner && p.Value.Stage == WalletEscrowStage.GroundCredit).Select(p => p.Key).ToArray()) {
				var rec = SettledRecords[key];
				SettledRecords[key] = rec with { Stage = WalletEscrowStage.Settled, Balance = 0, Revision = rec.Revision + 1 };
			}
		}
	}

	public override void PostUpdateWorld()
	{
		if (!Authority.Write() || NativeGoldSaving.Active) return;
		foreach (var account in Accounts.Values.ToArray()) {
			if (IsOwnerQuarantined(account.Owner)) continue;
			Player player = Main.player.FirstOrDefault(p => p.active && NetworkPerkActions.CharacterId(p) == account.Owner);
			if (player == null || !NetworkSession.Peers.TryGetValue(player.whoAmI, out var peer) || !WorldReplication.InteractionReady(peer))
				continue;
			if (account.Refunding) {
				if (!player.dead && !player.ghost) SendPrepare(account, peer);
			}
			else if (!account.Confirmed || !ReferenceEquals(account.Peer, peer)) {
				SendPrepare(account, peer);
			}
			else if (!account.Casting && (player.dead || (player.HeldItem.ModItem as NoitaWand)?.NetworkId != account.Wand ||
				Environment.TickCount64 - account.UsedAt > 1000)) {
				StartRefund(account, peer, forceSend: !player.dead);
			}
		}
		bool paidCredits = false;
		foreach (Player player in Main.ActivePlayers) {
			if (!player.dead && (Main.netMode != NetmodeID.Server ||
				NetworkSession.Peers.TryGetValue(player.whoAmI, out var peer) && WorldReplication.InteractionReady(peer))) {
				int before = Credits.Count;
				PayCredits(player);
				if (Credits.Count != before) paidCredits = true;
			}
		}
		if (paidCredits) PersistJournal();
	}

	public override void OnWorldLoad()
	{
		_reconciledLoad = false;
		if (Main.netMode == NetmodeID.MultiplayerClient) return;
		if (_worldId == Guid.Empty)
			_worldId = Main.ActiveWorldFileData?.UniqueId ?? Guid.Empty;
	}

	public override void PostWorldLoad()
	{
		if (Main.netMode == NetmodeID.MultiplayerClient || _reconciledLoad) return;
		_reconciledLoad = true;
		ReconcileWithDiskJournal();
	}

	public override void ClearWorld()
	{
		lock (JournalStateGate) {
			Accounts.Clear();
			SettledRecords.Clear();
			Credits.Clear();
			Spending.Clear();
			QuarantinedAccounts.Clear();
			QuarantinedSettled.Clear();
			QuarantinedCredits.Clear();
			QuarantinedSpending.Clear();
			QuarantinedOwners.Clear();
			_hasUnattributedQuarantine = false;
			_sequence = 0;
			_worldId = Guid.Empty;
			_saveGeneration = Guid.Empty;
			_previousSaveGeneration = Guid.Empty;
			_hasPreviousSaveGeneration = false;
			_reconciledLoad = false;
			_lastJournalPath = null;
			_lastJournalSnapshot = null;
		}
		_clientPending = Guid.Empty;
		_casting = null;
		_caster = null;
		Deposits = FailedDeposits = PaidCasts = DuplicateAcks = Refunds = 0;
	}

	internal static Guid BeginWorldSaveGeneration(bool cloud)
	{
		if (cloud || Main.netMode == NetmodeID.MultiplayerClient) return Guid.Empty;
		lock (JournalStateGate) {
			_previousSaveGeneration = _saveGeneration;
			_hasPreviousSaveGeneration = true;
			_saveGeneration = Guid.NewGuid();
			PersistJournal();
			return _saveGeneration;
		}
	}

	internal static void CompleteWorldSaveGeneration(Guid generation)
	{
		if (generation == Guid.Empty || Main.netMode == NetmodeID.MultiplayerClient) return;
		lock (JournalStateGate) {
			if (_saveGeneration != generation) return;
			_hasPreviousSaveGeneration = false;
			_previousSaveGeneration = Guid.Empty;
			PersistCachedGenerationLocked();
		}
	}

	internal static void AbortWorldSaveGeneration(Guid generation)
	{
		if (generation == Guid.Empty || Main.netMode == NetmodeID.MultiplayerClient) return;
		lock (JournalStateGate) {
			if (_saveGeneration != generation || !_hasPreviousSaveGeneration) return;
			_saveGeneration = _previousSaveGeneration;
			_previousSaveGeneration = Guid.Empty;
			_hasPreviousSaveGeneration = false;
			PersistCachedGenerationLocked();
		}
	}

	public override void SaveWorldData(TagCompound tag)
	{
		if (NativeGoldSaving.CopySnapshot<NativeGoldWallet>(tag)) return;
		NativeGoldSaving.Capture(Capture);
		void Capture()
		{
			lock (JournalStateGate) {
				Guid world = ResolveWorldId();
				if (world != Guid.Empty) tag["world"] = world.ToString("N");
				if (_saveGeneration != Guid.Empty) tag["saveGeneration"] = _saveGeneration.ToString("N");
				tag["sequence"] = _sequence;
				var accounts = Accounts.Values.Select(a => new TagCompound {
					["owner"] = a.Owner.ToString("N"),
					["transaction"] = a.Transaction.ToString("N"),
					["sequence"] = a.Sequence,
					["revision"] = unchecked((long)a.Revision),
					["deposit"] = a.Deposit,
					["carriedDeposit"] = a.CarriedDeposit,
					["bankDeposit"] = a.BankDeposit,
					["balance"] = a.Balance,
					["hash"] = unchecked((long)a.Hash),
					["coinHash"] = unchecked((long)a.CoinHash),
					["paid"] = a.Paid,
					["refunding"] = a.Refunding,
					["recoverProposal"] = a.RecoverProposal,
					["wand"] = a.Wand.ToString("N"),
				}).Concat(QuarantinedAccounts).ToList();
				tag["accounts"] = accounts;
				var settled = SettledRecords.Values.OrderBy(r => r.Sequence).Select(r => new TagCompound {
					["owner"] = r.Owner.ToString("N"),
					["transaction"] = r.Transaction.ToString("N"),
					["sequence"] = r.Sequence,
					["revision"] = unchecked((long)r.Revision),
					["deposit"] = r.Deposit,
					["carriedDeposit"] = r.CarriedDeposit,
					["bankDeposit"] = r.BankDeposit,
					["balance"] = r.Balance,
					["hash"] = unchecked((long)r.Hash),
					["coinHash"] = unchecked((long)r.CoinHash),
					["wand"] = r.Wand.ToString("N"),
					["stage"] = (byte)r.Stage,
				}).Concat(QuarantinedSettled).ToList();
				tag["settled"] = settled;
				tag["credits"] = Credits.Select(c => new TagCompound { ["owner"] = c.Owner.ToString("N"), ["copper"] = c.Copper }).Concat(QuarantinedCredits).ToList();
				tag["spent"] = Spending.Select(p => new TagCompound { ["owner"] = p.Key.ToString("N"), ["gold"] = p.Value }).Concat(QuarantinedSpending).ToList();
			}
		}
	}

	public override void LoadWorldData(TagCompound tag)
	{
		lock (JournalStateGate) {
			Accounts.Clear();
			SettledRecords.Clear();
			Credits.Clear();
			Spending.Clear();
			QuarantinedAccounts.Clear();
			QuarantinedSettled.Clear();
			QuarantinedCredits.Clear();
			QuarantinedSpending.Clear();
			QuarantinedOwners.Clear();
			_hasUnattributedQuarantine = false;
			_worldId = Guid.TryParse(tag.GetString("world"), out var savedWorld) && savedWorld != Guid.Empty
				? savedWorld
				: Main.ActiveWorldFileData?.UniqueId ?? Guid.Empty;
			_saveGeneration = Guid.TryParse(tag.GetString("saveGeneration"), out var savedGen) ? savedGen : Guid.Empty;
			_previousSaveGeneration = Guid.Empty;
			_hasPreviousSaveGeneration = false;
			_sequence = Math.Max(0, tag.GetLong("sequence"));

			int quarantined = 0;
			var seenTransactions = new Dictionary<Guid, Guid>(); // tx -> first owner
			foreach (var saved in tag.GetList<TagCompound>("accounts")) {
				Guid owner = Guid.Empty;
				bool hasOwner = false;
				try {
					long deposit = saved.GetLong("deposit");
					long carriedDeposit = saved.ContainsKey("carriedDeposit") ? saved.GetLong("carriedDeposit") : deposit;
					long bankDeposit = saved.ContainsKey("bankDeposit") ? saved.GetLong("bankDeposit") : 0;
					ulong revision = saved.ContainsKey("revision") ? unchecked((ulong)saved.GetLong("revision")) : 1UL;
					bool paid = saved.GetBool("paid");
					bool refunding = saved.GetBool("refunding");
					hasOwner = Guid.TryParse(saved.GetString("owner"), out owner);
					bool hasTx = Guid.TryParse(saved.GetString("transaction"), out Guid tx);
					bool hasWand = Guid.TryParse(saved.GetString("wand"), out Guid wand);
					long seq = saved.GetLong("sequence");
					long balance = saved.GetLong("balance");
					bool sumOk = carriedDeposit >= 0 && bankDeposit >= 0 && carriedDeposit <= long.MaxValue - bankDeposit && carriedDeposit + bankDeposit == deposit;
					Guid priorOwner = Guid.Empty;
					bool dupTx = hasTx && tx != Guid.Empty && seenTransactions.TryGetValue(tx, out priorOwner);
					if (!hasOwner || !hasTx || !hasWand || owner == Guid.Empty || tx == Guid.Empty || seq <= 0 || seq > _sequence ||
						deposit <= 0 || !sumOk || balance < 0 || Accounts.ContainsKey(owner) || dupTx) {
						quarantined++;
						QuarantinedAccounts.Add(saved);
						if (hasOwner && owner != Guid.Empty) QuarantinedOwners.Add(owner);
						else _hasUnattributedQuarantine = true;
						if (dupTx && priorOwner != Guid.Empty)
							QuarantinedOwners.Add(priorOwner);
						continue;
					}
					var account = new Account {
						Owner = owner,
						Transaction = tx,
						Sequence = seq,
						Revision = Math.Max(1UL, revision),
						Deposit = deposit,
						CarriedDeposit = carriedDeposit,
						BankDeposit = bankDeposit,
						Balance = balance,
						Hash = unchecked((ulong)saved.GetLong("hash")),
						CoinHash = unchecked((ulong)saved.GetLong("coinHash")),
						Paid = paid,
						Refunding = refunding,
						RecoverProposal = !paid,
						Wand = wand,
					};
					account.ToRecord().Validate(_sequence);
					Accounts[owner] = account;
					seenTransactions[tx] = owner;
				}
				catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException or FormatException or OverflowException) {
					quarantined++;
					QuarantinedAccounts.Add(saved);
					if (hasOwner && owner != Guid.Empty) QuarantinedOwners.Add(owner);
					else _hasUnattributedQuarantine = true;
				}
			}

			foreach (var saved in tag.GetList<TagCompound>("settled")) {
				Guid owner = Guid.Empty;
				bool hasOwner = false;
				try {
					hasOwner = Guid.TryParse(saved.GetString("owner"), out owner);
					bool hasTx = Guid.TryParse(saved.GetString("transaction"), out Guid tx);
					bool hasWand = Guid.TryParse(saved.GetString("wand"), out Guid wand);
					if (!hasOwner || !hasTx || !hasWand || owner == Guid.Empty || tx == Guid.Empty) {
						quarantined++;
						QuarantinedSettled.Add(saved);
						if (hasOwner && owner != Guid.Empty) QuarantinedOwners.Add(owner);
						else _hasUnattributedQuarantine = true;
						continue;
					}
					var r = new WalletEscrowRecord(
						tx,
						owner,
						saved.GetLong("sequence"),
						Math.Max(1UL, unchecked((ulong)saved.GetLong("revision"))),
						saved.GetLong("deposit"),
						saved.GetLong("carriedDeposit"),
						saved.GetLong("bankDeposit"),
						saved.GetLong("balance"),
						unchecked((ulong)saved.GetLong("hash")),
						unchecked((ulong)saved.GetLong("coinHash")),
						wand,
						(WalletEscrowStage)saved.GetByte("stage"));
					r.Validate(_sequence);
					if (seenTransactions.TryGetValue(r.Transaction, out Guid priorOwner) || !SettledRecords.TryAdd(r.Transaction, r)) {
						if (priorOwner != Guid.Empty) QuarantinedOwners.Add(priorOwner);
						throw new InvalidDataException("Duplicate wallet transaction across accounts or settled records.");
					}
					seenTransactions[r.Transaction] = r.Owner;
				}
				catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException or FormatException or OverflowException) {
					quarantined++;
					QuarantinedSettled.Add(saved);
					if (hasOwner && owner != Guid.Empty) QuarantinedOwners.Add(owner);
					else _hasUnattributedQuarantine = true;
				}
			}

			foreach (var saved in tag.GetList<TagCompound>("credits")) {
				Guid owner = Guid.Empty;
				bool hasOwner = false;
				try {
					long copper = saved.GetLong("copper");
					hasOwner = Guid.TryParse(saved.GetString("owner"), out owner);
					if (!hasOwner || owner == Guid.Empty || copper <= 0) {
						quarantined++;
						QuarantinedCredits.Add(saved);
						if (hasOwner && owner != Guid.Empty) QuarantinedOwners.Add(owner);
						else _hasUnattributedQuarantine = true;
						continue;
					}
					Credits.Add(new CreditLine { Owner = owner, Copper = copper });
				}
				catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException or FormatException or OverflowException) {
					quarantined++;
					QuarantinedCredits.Add(saved);
					if (hasOwner && owner != Guid.Empty) QuarantinedOwners.Add(owner);
					else _hasUnattributedQuarantine = true;
				}
			}

			foreach (var saved in tag.GetList<TagCompound>("spent")) {
				Guid owner = Guid.Empty;
				bool hasOwner = false;
				try {
					long gold = saved.GetLong("gold");
					hasOwner = Guid.TryParse(saved.GetString("owner"), out owner);
					if (!hasOwner || owner == Guid.Empty || gold < 0 || !Spending.TryAdd(owner, gold)) {
						quarantined++;
						QuarantinedSpending.Add(saved);
						if (hasOwner && owner != Guid.Empty) QuarantinedOwners.Add(owner);
						else _hasUnattributedQuarantine = true;
						continue;
					}
				}
				catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException or FormatException or OverflowException) {
					quarantined++;
					QuarantinedSpending.Add(saved);
					if (hasOwner && owner != Guid.Empty) QuarantinedOwners.Add(owner);
					else _hasUnattributedQuarantine = true;
				}
			}

			if (quarantined > 0)
				(Mod ?? NoitaWorldMod.Instance)?.Logger.Warn($"NativeGoldWallet: quarantined {quarantined} unreadable or conflicting saved wallet records.");

			_reconciledLoad = true;
			ReconcileWithDiskJournal();
		}
	}

	private static Guid ResolveWorldId()
	{
		if (_worldId != Guid.Empty) return _worldId;
		Guid sessionMain = NetworkSession.Identity.Key.MainWorld;
		if (sessionMain != Guid.Empty) return _worldId = sessionMain;
		Guid fileId = Main.ActiveWorldFileData?.UniqueId ?? Guid.Empty;
		if (fileId != Guid.Empty) return _worldId = fileId;
		return Guid.Empty;
	}

	private static string ActiveJournalPath(out Guid worldId)
	{
		worldId = ResolveWorldId();
		if (Main.netMode == NetmodeID.MultiplayerClient || worldId == Guid.Empty)
			return null;
		var file = Main.ActiveWorldFileData;
		if (file is not { IsCloudSave: false } || string.IsNullOrWhiteSpace(file.Path))
			return null;
		return WalletEscrowJournal.PathForWorld(file.Path, worldId);
	}

	private static WalletJournalSnapshot CaptureJournalSnapshot(Guid worldId)
	{
		var records = Accounts.Values.Select(a => a.ToRecord())
			.Concat(SettledRecords.Values.Where(r => Accounts.Values.All(a => a.Transaction != r.Transaction)))
			.ToArray();
		var credits = Credits.Select(c => (c.Owner, c.Copper)).ToArray();
		return WalletEscrowJournal.TrimSettled(new WalletJournalSnapshot(
			worldId, _sequence, records, credits, new Dictionary<Guid, long>(Spending),
			_saveGeneration, _hasPreviousSaveGeneration, _hasPreviousSaveGeneration ? _previousSaveGeneration : Guid.Empty));
	}

	private static void ApplyReconciledSnapshot(WalletJournalSnapshot reconciled)
	{
		_worldId = reconciled.World;
		_saveGeneration = reconciled.SaveGeneration;
		_hasPreviousSaveGeneration = reconciled.HasPreviousSaveGeneration;
		_previousSaveGeneration = reconciled.HasPreviousSaveGeneration ? reconciled.PreviousSaveGeneration : Guid.Empty;
		_sequence = reconciled.Sequence;
		Accounts.Clear();
		SettledRecords.Clear();
		foreach (var r in reconciled.Records) {
			if (r.Stage is WalletEscrowStage.Settled or WalletEscrowStage.GroundCredit) {
				SettledRecords[r.Transaction] = r;
			}
			else {
				bool paid = r.Stage != WalletEscrowStage.Proposed;
				Accounts[r.Owner] = new Account {
					Owner = r.Owner,
					Transaction = r.Transaction,
					Sequence = r.Sequence,
					Revision = r.Revision,
					Deposit = r.Deposit,
					CarriedDeposit = r.CarriedDeposit,
					BankDeposit = r.BankDeposit,
					Balance = r.Balance,
					Hash = r.Hash,
					CoinHash = r.CoinHash,
					Paid = paid,
					Refunding = r.Stage == WalletEscrowStage.Refunding,
					RecoverProposal = !paid,
					Wand = r.Wand,
				};
			}
		}
		Credits.Clear();
		foreach (var (owner, copper) in reconciled.Credits)
			Credits.Add(new CreditLine { Owner = owner, Copper = copper });
		Spending.Clear();
		foreach (var (owner, gold) in reconciled.Spending)
			Spending[owner] = gold;
	}

	private static void ReconcileWithDiskJournal()
	{
		lock (JournalStateGate) {
			string path = ActiveJournalPath(out Guid worldId);
			if (string.IsNullOrEmpty(path)) return;
			var worldSnapshot = CaptureJournalSnapshot(worldId);
			_lastJournalPath = path;
			_lastJournalSnapshot = worldSnapshot;
			try {
				if (!WalletEscrowJournal.TryRead(path, worldId, out var diskJournal)) return;
				var reconciled = WalletEscrowJournal.Reconcile(worldSnapshot, diskJournal);
				ApplyReconciledSnapshot(reconciled);
				_lastJournalSnapshot = reconciled;
				WalletEscrowJournal.WriteAtomic(path, reconciled);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) {
				NoitaWorldMod.Instance?.Logger.Warn("Could not reconcile native gold wallet journal on world load.", ex);
			}
		}
	}

	private static void PersistJournal()
	{
		lock (JournalStateGate) {
			string path = ActiveJournalPath(out Guid worldId);
			if (string.IsNullOrEmpty(path)) return;
			var snapshot = CaptureJournalSnapshot(worldId);
			_lastJournalPath = path;
			_lastJournalSnapshot = snapshot;
			WriteJournalSafe(path, snapshot);
		}
	}

	/// <summary>Updates only the cached immutable snapshot header so background save threads never touch main-thread collections.</summary>
	private static void PersistCachedGenerationLocked()
	{
		if (string.IsNullOrEmpty(_lastJournalPath) || _lastJournalSnapshot == null) return;
		_lastJournalSnapshot = _lastJournalSnapshot with {
			SaveGeneration = _saveGeneration,
			HasPreviousSaveGeneration = _hasPreviousSaveGeneration,
			PreviousSaveGeneration = _hasPreviousSaveGeneration ? _previousSaveGeneration : Guid.Empty,
		};
		WriteJournalSafe(_lastJournalPath, _lastJournalSnapshot);
	}

	private static void WriteJournalSafe(string path, WalletJournalSnapshot snapshot)
	{
		try {
			WalletEscrowJournal.WriteAtomic(path, snapshot);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) {
			NoitaWorldMod.Instance?.Logger.Warn("Could not persist native gold wallet journal.", ex);
		}
	}
}

/// <summary>Saved with the same character snapshot as the removed or refunded coins.</summary>
public sealed class NativeWalletReceipt : ModPlayer
{
	internal readonly RoleWalletLedger Ledger = new();
	private readonly List<TagCompound> _quarantined = new();
	private readonly HashSet<Guid> _quarantinedWorlds = new();
	private bool _hasUnattributedQuarantine;
	internal int QuarantinedCount => _quarantined.Count;
	internal bool IsWorldQuarantined(Guid world) => _hasUnattributedQuarantine || (world != Guid.Empty && _quarantinedWorlds.Contains(world));

	internal IReadOnlyCollection<Guid> ForWorld(Guid world) =>
		Ledger.Settled(world).Concat(Ledger.Escrowed(world)).ToArray();

	public override void SaveData(TagCompound tag)
	{
		var rows = Ledger.Export().Select(row => new TagCompound {
			["world"] = row.World.ToString("N"),
			["escrowed"] = row.Escrowed.Select(id => id.ToString("N")).ToList(),
			["transactions"] = row.Settled.Select(id => id.ToString("N")).ToList(),
		}).Concat(_quarantined).ToList();
		tag["paid"] = rows;
	}

	public override void LoadData(TagCompound tag)
	{
		Ledger.Clear();
		_quarantined.Clear();
		_quarantinedWorlds.Clear();
		_hasUnattributedQuarantine = false;
		int quarantined = 0;
		foreach (var row in tag.GetList<TagCompound>("paid")) {
			Guid world = Guid.Empty;
			try {
				if (!Guid.TryParse(row.GetString("world"), out world) || world == Guid.Empty) {
					quarantined++;
					_quarantined.Add(row);
					_hasUnattributedQuarantine = true;
					continue;
				}
				var escrowed = new List<Guid>();
				var settled = new List<Guid>();
				bool ok = true;
				if (row.ContainsKey("escrowed")) {
					foreach (string s in row.GetList<string>("escrowed")) {
						if (!Guid.TryParse(s, out Guid id) || id == Guid.Empty) { ok = false; break; }
						escrowed.Add(id);
					}
				}
				if (ok) {
					foreach (string s in row.GetList<string>("transactions")) {
						if (!Guid.TryParse(s, out Guid id) || id == Guid.Empty) { ok = false; break; }
						settled.Add(id);
					}
				}
				if (!ok) {
					quarantined++;
					_quarantined.Add(row);
					_quarantinedWorlds.Add(world);
					continue;
				}
				Ledger.Import(world, escrowed, settled);
			}
			catch (Exception ex) when (ex is IOException or FormatException or ArgumentException or InvalidDataException) {
				quarantined++;
				_quarantined.Add(row);
				if (world != Guid.Empty) _quarantinedWorlds.Add(world);
				else _hasUnattributedQuarantine = true;
			}
		}
		if (quarantined > 0)
			NoitaWorldMod.Instance?.Logger.Warn($"NativeWalletReceipt: quarantined {quarantined} unreadable saved wallet receipt rows.");
	}
}
