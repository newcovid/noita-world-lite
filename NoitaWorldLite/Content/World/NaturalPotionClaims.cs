using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NoitaWorld.Core.Entities;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.World;

internal enum NaturalPotionDeliveryStage
{
	Reserved,
	MayDeliver,
	Paid,
}

/// <summary>The ownership saved in the same NoitaSpawns snapshot as the source's finished call.</summary>
internal sealed record NaturalPotionClaim(Guid World, Guid Source, Guid Owner, Guid Transaction, string Payload,
	NaturalPotionDeliveryStage Stage, TagCompound Bottle, TagCompound Item, Guid Container, Guid BeforeEpoch)
{
	internal TagCompound Save()
	{
		var tag = new TagCompound {
			["world"] = World.ToString(), ["source"] = Source.ToString(), ["owner"] = Owner.ToString(),
			["id"] = Transaction.ToString(), ["stage"] = Stage.ToString(), ["payload"] = Payload,
			["beforeEpoch"] = BeforeEpoch.ToString("N"),
		};
		if (Container != Guid.Empty) tag["container"] = Container.ToString("N");
		if (Stage != NaturalPotionDeliveryStage.Paid) {
			tag["bottle"] = Bottle;
			tag["item"] = Item;
		}
		return tag;
	}

	internal static NaturalPotionClaim Read(TagCompound tag)
	{
		if (!Guid.TryParse(tag.GetString("world"), out var world) || !Guid.TryParse(tag.GetString("source"), out var source) ||
			!Guid.TryParse(tag.GetString("owner"), out var owner) || !Guid.TryParse(tag.GetString("id"), out var transaction) ||
			world == Guid.Empty || source == Guid.Empty || owner == Guid.Empty || transaction == Guid.Empty ||
			!Enum.TryParse(tag.GetString("stage"), out NaturalPotionDeliveryStage stage) || !Enum.IsDefined(stage) ||
			tag.GetString("stage") != stage.ToString())
			throw new InvalidDataException("Invalid natural potion ownership");
		Guid container = ReadContainer(tag, source);
		if (!Guid.TryParseExact(tag.GetString("beforeEpoch"), "N", out Guid beforeEpoch) || beforeEpoch != SourceEpoch(source, container))
			throw new InvalidDataException("The prior world potion epoch does not match its authorized source.");
		string payload = tag.GetString("payload");
		if (payload.Length != 64 || payload.Any(c => !Uri.IsHexDigit(c)))
			throw new InvalidDataException("Invalid natural potion payload digest");
		TagCompound bottle = null;
		TagCompound item = null;
		if (stage == NaturalPotionDeliveryStage.Paid) {
			if (tag.ContainsKey("bottle") || tag.ContainsKey("item"))
				throw new InvalidDataException("A paid natural potion retains a deliverable payload");
		}
		else {
			if (!tag.TryGet("bottle", out bottle) || !tag.TryGet("item", out item))
				throw new InvalidDataException("Missing reserved natural potion state");
			if (!Guid.TryParseExact(item.GetCompound("data").GetString("ownershipEpoch"), "N", out Guid epoch) ||
				epoch != DeliveryEpoch(transaction) ||
				!string.Equals(NaturalPotionPayload.BottleDigest(bottle), payload, StringComparison.OrdinalIgnoreCase) ||
				!string.Equals(NaturalPotionPayload.ItemDigest(item), payload, StringComparison.OrdinalIgnoreCase) ||
				!Guid.TryParse(item.GetCompound("data").GetString("containerIdentity"), out var actualContainer) ||
				actualContainer != (container == Guid.Empty ? source : container))
				throw new InvalidDataException("Natural potion item or physical contents do not match its persisted digest");
		}
		return new(world, source, owner, transaction, payload, stage, bottle, item, container, beforeEpoch);
	}

	internal static Guid DeliveryEpoch(Guid transaction) => SpawnIdentity.Derive(transaction, "potion role delivery");

	internal static Guid SourceEpoch(Guid source, Guid container) => SpawnIdentity.Derive(source,
		container == Guid.Empty ? "potion natural world" : "potion thrown world");

	internal static Guid ReadContainer(TagCompound tag, Guid source)
	{
		if (!tag.ContainsKey("container")) return Guid.Empty;
		if (!Guid.TryParseExact(tag.GetString("container"), "N", out Guid container) ||
			container == Guid.Empty || container == source)
			throw new InvalidDataException("The re-pickup claim requires a separate stable container identity.");
		return container;
	}
}

/// <summary>Owner-thread state for one ordinary world. A persisted claim never restores a live source alongside itself.</summary>
internal static class NaturalPotionClaims
{
	internal const string TagName = "naturalPotionClaims";
	private static readonly Dictionary<Guid, NaturalPotionClaim> Claims = new();
	private static readonly List<TagCompound> Quarantined = new();
	internal static int QuarantinedCount => Quarantined.Count;

	internal static NaturalPotionClaim Find(Guid source) => Claims.GetValueOrDefault(source);
	internal static IEnumerable<NaturalPotionClaim> Waiting() =>
		Claims.Values.Where(claim => claim.Stage != NaturalPotionDeliveryStage.Paid);
	internal static void Clear()
	{
		Claims.Clear();
		Quarantined.Clear();
	}

	internal static bool CanRecover(NaturalPotionClaim claim) =>
		Claims.TryGetValue(claim.Source, out var native)
			? native.World == claim.World && native.Container == claim.Container && native.Owner == claim.Owner &&
				native.BeforeEpoch == claim.BeforeEpoch && native.Transaction == claim.Transaction && native.Payload == claim.Payload
			: !Claims.Values.Any(other => other.Transaction == claim.Transaction);

	internal static void Recover(NaturalPotionClaim claim)
	{
		if (Claims.GetValueOrDefault(claim.Source) is not { Stage: NaturalPotionDeliveryStage.Paid })
			Claims[claim.Source] = claim;
	}

	internal static bool Reserve(NaturalPotionClaim claim)
	{
		if (claim.Stage != NaturalPotionDeliveryStage.Reserved || Claims.ContainsKey(claim.Source))
			return false;
		Claims.Add(claim.Source, claim);
		return true;
	}

	internal static NaturalPotionClaim Advance(NaturalPotionClaim expected, NaturalPotionDeliveryStage stage)
	{
		if (Claims.GetValueOrDefault(expected.Source) != expected ||
			!(expected.Stage == NaturalPotionDeliveryStage.Reserved && stage == NaturalPotionDeliveryStage.MayDeliver ||
			expected.Stage == NaturalPotionDeliveryStage.MayDeliver && stage == NaturalPotionDeliveryStage.Paid))
			return null;
		var next = expected with { Stage = stage };
		if (stage == NaturalPotionDeliveryStage.Paid)
			next = next with { Bottle = null, Item = null };
		Claims[expected.Source] = next;
		return next;
	}

	internal static bool ReleaseReservation(NaturalPotionClaim expected) => expected.Stage == NaturalPotionDeliveryStage.Reserved &&
		Claims.GetValueOrDefault(expected.Source) == expected && Claims.Remove(expected.Source);

	internal static NaturalPotionClaim ReturnToReserved(NaturalPotionClaim expected)
	{
		if (expected.Stage != NaturalPotionDeliveryStage.MayDeliver ||
			Claims.GetValueOrDefault(expected.Source) != expected)
			return null;
		var reserved = expected with { Stage = NaturalPotionDeliveryStage.Reserved };
		Claims[expected.Source] = reserved;
		return reserved;
	}

	internal static void Save(TagCompound tag, Guid world, IReadOnlyList<NoitaSpawns.Stored> calls)
	{
		if (Claims.Count == 0 && Quarantined.Count == 0) return;
		var rows = new List<TagCompound>(Claims.Count + Quarantined.Count);
		int invalid = 0;
		foreach (var claim in Claims.Values) {
			try {
				CheckSource(claim, world, calls);
				rows.Add(claim.Save());
			}
			catch (Exception ex) when (ex is InvalidDataException or ArgumentException or FormatException or InvalidOperationException) {
				invalid++;
				rows.Add(claim.Save());
				WorldPotionCustody.PauseSource(claim.Source, "inconsistent natural potion claim during world save");
				if (claim.Container != Guid.Empty) WorldPotionCustody.PauseContainer(claim.Container);
			}
		}
		foreach (var raw in Quarantined) rows.Add(raw);
		if (rows.Count > 0) tag[TagName] = rows;
		if (invalid > 0)
			NoitaWorldMod.Instance?.Logger.Warn($"NaturalPotionClaims: preserved {invalid} inconsistent claim entries in quarantine during world save.");
	}

	internal static void Load(TagCompound tag, Guid world, IReadOnlyList<NoitaSpawns.Stored> calls)
	{
		Quarantined.Clear();
		var restored = new Dictionary<Guid, NaturalPotionClaim>();
		var transactions = new HashSet<Guid>();
		int quarantined = 0;
		foreach (TagCompound row in tag.GetList<TagCompound>(TagName)) {
			try {
				var claim = NaturalPotionClaim.Read(row);
				CheckSource(claim, world, calls);
				if (!transactions.Add(claim.Transaction) || !restored.TryAdd(claim.Source, claim))
					throw new InvalidDataException("Duplicate natural potion source or transaction");
			}
			catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException or FormatException or KeyNotFoundException or InvalidOperationException) {
				quarantined++;
				Quarantined.Add(row);
				QuarantineRowTargets(row, ex.Message);
			}
		}
		foreach (var pair in restored)
			Claims[pair.Key] = pair.Value;
		if (quarantined > 0)
			NoitaWorldMod.Instance?.Logger.Warn($"NaturalPotionClaims: quarantined {quarantined} unreadable or conflicting saved potion claim entries.");
	}

	private static void QuarantineRowTargets(TagCompound row, string reason)
	{
		bool attributed = false;
		if (row != null) {
			try {
				if (Guid.TryParse(row.GetString("source"), out Guid source) && source != Guid.Empty) {
					WorldPotionCustody.PauseSource(source, $"quarantined claim: {reason}");
					attributed = true;
				}
			}
			catch (Exception ex) when (ex is IOException or FormatException or ArgumentException or InvalidOperationException) { }
			try {
				if (Guid.TryParse(row.GetString("container"), out Guid container) && container != Guid.Empty) {
					WorldPotionCustody.PauseContainer(container);
					attributed = true;
				}
			}
			catch (Exception ex) when (ex is IOException or FormatException or ArgumentException or InvalidOperationException) { }
		}
		if (!attributed)
			WorldPotionCustody.PauseUnresolved($"claim: {reason}");
	}

	private static void CheckSource(NaturalPotionClaim claim, Guid world, IReadOnlyList<NoitaSpawns.Stored> calls)
	{
		if (world == Guid.Empty || claim.World != world)
			throw new InvalidDataException("A natural potion claim belongs to another world");
		var rows = calls.Where(call => call.Identity == claim.Source).ToArray();
		if (claim.Container != Guid.Empty) {
			if (rows.Length != 0 || !PotionThrowWorldEscrow.IsReturned(claim.Source, claim.Container))
				throw new InvalidDataException("A re-picked potion requires a completed throw owner without a duplicate bottle.");
			return;
		}
		if (rows is not [var row] || !row.Done || !NoitaSpawns.IsCavePotion(row) ||
			NoitaSpawns.Name(row.Function) != NaturalCavePotions.Bottle)
			throw new InvalidDataException("A reserved potion needs exactly one completed source and no world bottle");
	}
}
