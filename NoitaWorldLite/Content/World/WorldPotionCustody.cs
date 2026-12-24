using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NoitaWorld.Content.Runtime;
using Terraria;
using Terraria.IO;
using Terraria.ModLoader.IO;
using Journal = NoitaWorld.Content.Runtime.PotionCustodyJournal;

namespace NoitaWorld.Content.World;

/// <summary>Authority binding for the independent record paired with an ordinary Terraria world.</summary>
internal static class WorldPotionCustody
{
	internal const string RequiredField = "potionCustodyRequired";
	private static Journal.Binding _binding;
	private static readonly HashSet<Guid> PausedSources = new();
	private static readonly HashSet<Guid> PausedContainers = new();
	private static readonly HashSet<Guid> RegisteredSources = new();
	private static bool _quarantinePaused;
	internal static readonly object NativeSaveGate = new();
	internal static bool Required { get; private set; }
	internal static bool Paused { get; private set; }

	internal static void Clear()
	{
		_binding = null;
		PausedSources.Clear();
		PausedContainers.Clear();
		RegisteredSources.Clear();
		_quarantinePaused = false;
		Required = false;
		Paused = false;
	}

	internal static void PauseUnresolved(string reason)
	{
		bool first = !_quarantinePaused;
		_quarantinePaused = true;
		Paused = true;
		if (first)
			NoitaWorldMod.Instance?.Logger.Warn($"Potion custody paused world potion actions due to unattributable corrupted custody record ({reason}).");
	}

	internal static void PauseContainer(Guid container)
	{
		if (container != Guid.Empty && PausedContainers.Add(container))
			NoitaWorldMod.Instance?.Logger.Warn($"Potion custody paused a conflicting storage container {container}.");
	}

	internal static bool IsContainerPaused(Guid container) => Paused || container != Guid.Empty && PausedContainers.Contains(container);

	internal static void EnsureLoaded(WorldFileData file)
	{
		var next = Bind(file);
		if (next == null) return;
		if (_binding != null && _binding == next) return;
		Loaded(file, required: false);
	}

	internal static void Loaded(WorldFileData file, bool required)
	{
		_binding = Bind(file);
		Required = required;
		RegisteredSources.UnionWith(NoitaSpawns.Calls.Where(row => NoitaSpawns.IsCavePotion(row)).Select(row => row.Identity));
		var current = _binding == null ? null : Journal.Read(_binding, bypassCache: true);
		Paused = _quarantinePaused || (required && current?.State != Journal.ReadState.Valid) ||
			current?.State is Journal.ReadState.Conflict or Journal.ReadState.Unknown;
		if (Paused) {
			NoitaWorldMod.Instance?.Logger.Warn("Current world potion custody is unavailable. Managed sources wait for a verified read.");
			return;
		}
		if (current?.State == Journal.ReadState.Valid && current.Snapshot.Entries.Count > 0) {
			Required = true;
			Reconcile(current.Snapshot);
		}
	}

	internal static bool Suppresses(Guid source) => PausedSources.Contains(source) || Paused &&
		(PotionThrowWorldEscrow.Current(source) != null || RegisteredSources.Contains(source));

	private static void Reconcile(Journal.Snapshot snapshot)
	{
		// Offers retire the previous owner before a subsequent throw of the same container can be restored.
		var holds = new Dictionary<Guid, (Journal.Entry Entry, PotionThrowWorldEscrow.Plan Plan)>();
		var throwingEpochs = new Dictionary<(Guid Container, Guid Epoch), Guid>();
		var offers = new List<(Journal.Entry Entry, NaturalPotionClaim Reserved)>();
		try {
			foreach (var entry in snapshot.Entries) {
				if (entry.Stage is Journal.Stage.WorldThrowPrepared or Journal.Stage.WorldThrowHeld) {
					var plan = PotionThrowWorldEscrow.Plan.Read(Active(entry).GetCompound("plan"));
					var role = plan.Role;
					if (role.Action != entry.Action || role.Container != entry.Container || role.World != entry.World ||
						role.Owner != entry.Owner || role.Epoch != entry.BeforeEpoch || role.Payload != entry.Payload ||
						!throwingEpochs.TryAdd((entry.Container, NaturalPotionClaim.SourceEpoch(entry.Action, entry.Container)), entry.Action))
						throw new InvalidDataException("The independent throw plan disagrees with its native action.");
					holds.Add(entry.Action, (entry, plan));
				}
				else if (entry.Stage == Journal.Stage.WorldOfferReserved) {
					var claim = NaturalPotionClaim.Read(Active(entry).GetCompound("claim"));
					if (claim.Stage != NaturalPotionDeliveryStage.MayDeliver ||
						!Journal.SameTransaction(entry, OfferEntry(claim, entry.Stage)))
						throw new InvalidDataException("The independent potion reservation disagrees with its native claim.");
					offers.Add((entry, claim));
				}
				else if (entry.Stage == Journal.Stage.WorldOfferPaid) {
					if (entry.AfterEpoch != NaturalPotionClaim.DeliveryEpoch(entry.Action))
						throw new InvalidDataException("The independent potion publication points to a foreign role epoch.");
					offers.Add((entry, null));
				}
			}
			if (offers.GroupBy(o => (o.Entry.Container, o.Entry.BeforeEpoch)).Any(group => group.Count() != 1))
				throw new InvalidDataException("The independent potion record paid or reserved one world epoch twice.");
		}
		catch (Exception ex) when (ex is InvalidDataException or ArgumentException or FormatException or InvalidOperationException) {
			Paused = true;
			NoitaWorldMod.Instance?.Logger.Warn("Current world potion custody contains an inconsistent action.", ex);
			return;
		}

		foreach (var (entry, reserved) in offers) {
			bool natural = entry.BeforeEpoch == NaturalPotionClaim.SourceEpoch(entry.Container, Guid.Empty);
			Guid source = natural ? entry.Container : reserved?.Source ??
				throwingEpochs.GetValueOrDefault((entry.Container, entry.BeforeEpoch));
			if (source == Guid.Empty)
				source = PotionThrowWorldEscrow.FindActionForWorldEpoch(entry.Container, entry.BeforeEpoch);
			if (source == Guid.Empty) {
				Paused = true;
				NoitaWorldMod.Instance?.Logger.Warn($"Potion custody could not identify the previous world source for {entry.Action}.");
				continue;
			}
			var claim = reserved ?? new NaturalPotionClaim(entry.World, source, entry.Owner, entry.Action, entry.Payload,
				NaturalPotionDeliveryStage.Paid, null, null, natural ? Guid.Empty : entry.Container, entry.BeforeEpoch);
			if (!ReconcileOffer(claim, holds.GetValueOrDefault(source).Plan, out string offerReason))
				PauseSource(source, offerReason);
		}

		foreach (var entry in snapshot.Entries.Where(row => row.Stage == Journal.Stage.WorldCanceled)) {
			if (PotionThrowWorldEscrow.Current(entry.Action) is { } old) {
				if (!Journal.SameTransaction(entry, ThrowEntry(old, entry.Stage, null)))
					PauseSource(entry.Action, "canceled throw journal tuple mismatch");
				else if (!PotionThrowWorldEscrow.RecoverCanceled(entry.Action))
					PauseSource(entry.Action, "canceled throw could not retire live escrow state");
			}
		}

		foreach (var (entry, plan) in holds.Values) {
			if (!PotionThrowWorldEscrow.Recover(plan, entry.Stage == Journal.Stage.WorldThrowPrepared))
				PauseSource(entry.Action, "held throw recovery conflicted with active or consumed escrow state");
			else if (entry.Stage == Journal.Stage.WorldThrowHeld)
				PotionThrowWorldEscrow.QueueRecoveredHold(PotionThrowWorldEscrow.Current(entry.Action));
		}
	}

	private static TagCompound Active(Journal.Entry entry) =>
		entry.Active ?? throw new InvalidDataException("An active potion custody record must retain its verified payload.");

	private static bool ReconcileOffer(NaturalPotionClaim claim, PotionThrowWorldEscrow.Plan archivedPlan, out string reason)
	{
		reason = null;
		if (!NaturalPotionClaims.CanRecover(claim)) {
			reason = "conflicting native claim in world save";
			return false;
		}
		if (NoitaSpawns.HasPendingSpill(claim.Source)) {
			reason = "pending death spill exists for source";
			return false;
		}
		var rows = NoitaSpawns.Calls.Select((row, index) => (row, index)).Where(pair => pair.row.Identity == claim.Source).ToArray();
		var marker = rows.Where(pair => NoitaSpawns.IsCavePotion(pair.row) &&
			NoitaSpawns.Name(pair.row.Function) == NaturalCavePotions.Bottle).ToArray();
		var body = rows.Where(pair => NoitaSpawns.IsStash(pair.row) && !pair.row.Done &&
			NoitaSpawns.Name(pair.row.Function) == NaturalCavePotions.Bottle && pair.row.Body != null && pair.row.Prop != null).ToArray();
		if (rows.Length != marker.Length + body.Length) {
			reason = $"unexpected spawn rows for source (total={rows.Length}, markers={marker.Length}, bodies={body.Length})";
			return false;
		}
		if (body.Length > 1) {
			reason = $"duplicate stashed bottle bodies ({body.Length})";
			return false;
		}
		if (claim.Container == Guid.Empty) {
			if (marker is not [var native]) {
				reason = marker.Length == 0 ? "missing native cave potion marker in world save" : $"duplicate native cave potion markers ({marker.Length})";
				return false;
			}
			NoitaSpawns.Calls[native.index] = native.row with { Done = true };
		}
		else if (marker.Length != 0) {
			reason = "unexpected native cave marker for thrown bottle claim";
			return false;
		}
		else if (!PotionThrowWorldEscrow.Archive(claim, archivedPlan, body.Length == 1)) {
			reason = "throw escrow archive state mismatch";
			return false;
		}
		if (body is [var duplicate]) NoitaSpawns.Calls.RemoveAt(duplicate.index);
		NaturalPotionClaims.Recover(claim);
		return true;
	}

	internal static void PauseSource(Guid source, string reason = null)
	{
		if (source != Guid.Empty && PausedSources.Add(source))
			NoitaWorldMod.Instance?.Logger.Warn(string.IsNullOrEmpty(reason)
				? $"Potion custody preserved an unresolved native source {source}."
				: $"Potion custody preserved an unresolved native source {source} ({reason}).");
	}

	internal static bool Initialize(WorldFileData file)
	{
		var next = Bind(file);
		if (next == null || Paused || Required && !IsReadable(next))
			return false;
		if (Journal.Initialize(next).State != Journal.ReadState.Valid)
			return false;
		_binding = next;
		Required = true;
		return true;
	}

	internal static bool Readable => TryRead(out _, out _);

	internal static bool TryRead(out Journal.Binding binding, out Journal.Result current, bool bypassCache = false)
	{
		binding = _binding;
		current = null;
		if (Paused || binding == null || Main.ActiveWorldFileData?.UniqueId != binding.Identity)
			return false;
		current = Journal.Read(binding, bypassCache);
		return current.State == Journal.ReadState.Valid;
	}

	/// <summary>True only when the bound world journal is explicitly proven Missing (while !Required) or Valid with zero entries for <paramref name="action"/>.</summary>
	internal static bool IsExplicitlyAbsentFromWorld(Guid action)
	{
		var binding = _binding;
		if (Paused || action == Guid.Empty || binding == null || Main.ActiveWorldFileData?.UniqueId != binding.Identity)
			return false;
		var result = Journal.Read(binding, bypassCache: true);
		if (result.State == Journal.ReadState.Missing)
			return !Required;
		if (result.State != Journal.ReadState.Valid || result.Snapshot == null)
			return false;
		string key = action.ToString("N");
		foreach (var row in result.Snapshot.Entries) {
			if (row.Action == action) return false;
			if (row.Stage is not (Journal.Stage.WorldStoragePrepared or Journal.Stage.WorldStorageCommitted or Journal.Stage.WorldStorageCanceled))
				continue;
			if (row.Active == null) continue;
			try {
				if (row.Active.GetCompound("transaction").GetCompound("exchange").GetString("action") == key)
					return false;
			}
			catch (Exception ex) when (ex is InvalidDataException or ArgumentException or KeyNotFoundException or InvalidOperationException) {
				return false;
			}
		}
		return true;
	}

	internal static bool Commit(Journal.Entry entry) =>
		TryRead(out var binding, out var existing) && Journal.Commit(binding, existing, entry).State == Journal.ReadState.Valid;

	internal static Journal.Entry Find(Guid action) =>
		TryRead(out _, out var existing) ? existing.Snapshot.Find(action) : null;

	internal static bool RecordsOffer(NaturalPotionClaim claim, Journal.Stage stage) =>
		!Suppresses(claim.Source) && Find(claim.Transaction) is { } saved && saved.Stage == stage &&
		Journal.SameTransaction(saved, OfferEntry(claim, stage));

	internal static bool RecordsThrow(PotionThrowWorldEscrow.Plan plan, Journal.Stage stage) =>
		!Suppresses(plan.Role.Action) && Find(plan.Role.Action) is { } saved && saved.Stage == stage &&
		Journal.SameTransaction(saved, ThrowEntry(plan, stage, null));

	internal static Journal.Entry ThrowEntry(PotionThrowWorldEscrow.Plan plan, Journal.Stage stage,
		PotionThrowWorldEscrow.WorldProof proof, string roleSidecar = null, string roleRecord = null)
	{
		var held = plan.Role;
		TagCompound active = null;
		if (proof != null) {
			active = new TagCompound { ["plan"] = plan.Save(), ["world"] = proof.Primary, ["sidecar"] = proof.Sidecar };
			if (roleSidecar != null) active["roleSidecar"] = roleSidecar;
			if (roleRecord != null) active["roleRecord"] = roleRecord;
		}
		return new(held.Action, held.World, held.Owner, held.Container, held.Epoch,
			NaturalPotionClaim.SourceEpoch(held.Action, held.Container), stage, held.Payload, active);
	}

	internal static Journal.Entry OfferEntry(NaturalPotionClaim claim, Journal.Stage stage) =>
		new(claim.Transaction, claim.World, claim.Owner, claim.Container == Guid.Empty ? claim.Source : claim.Container,
			claim.BeforeEpoch, NaturalPotionClaim.DeliveryEpoch(claim.Transaction), stage, claim.Payload,
			stage == Journal.Stage.WorldOfferReserved ? new TagCompound { ["claim"] = claim.Save() } : null);

	private static bool IsReadable(Journal.Binding binding) =>
		binding != null && Journal.Read(binding).State == Journal.ReadState.Valid;

	private static Journal.Binding Bind(WorldFileData file)
	{
		if (file is not { IsCloudSave: false } || file.UniqueId == Guid.Empty || !System.IO.Path.IsPathFullyQualified(file.Path ?? ""))
			return null;
		return Journal.Bind(Journal.Scope.World, file.Path, file.UniqueId);
	}
}
