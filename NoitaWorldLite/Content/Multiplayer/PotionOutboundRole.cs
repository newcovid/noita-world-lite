using System;
using System.Linq;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.World;
using Terraria;
using Terraria.IO;
using Terraria.ModLoader.IO;
using Journal = NoitaWorld.Content.Runtime.PotionCustodyJournal;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Proof of the local role's transfer, separate from the server's authority to build.</summary>
internal static class PotionOutboundRole
{
	internal sealed record Receipt(PotionThrowRoleEscrow.Held Held, string NativeSidecar, string IndependentRecord);

	internal static bool OwnsCurrent(Player player, NoitaThing bottle)
	{
		if (!TryBinding(player, out _, out var binding) || bottle.ContainerIdentity == Guid.Empty || bottle.OwnershipEpoch == Guid.Empty)
			return false;
		var role = Journal.Read(binding);
		return role.State == Journal.ReadState.Valid && OwnsEpoch(role.Snapshot, bottle.ContainerIdentity, bottle.OwnershipEpoch);
	}

	internal static bool OwnsEpoch(Journal.Snapshot current, Guid container, Guid epoch)
	{
		if (!current.Entries.Any(entry => entry.Container == container && entry.AfterEpoch == epoch &&
			entry.Stage is Journal.Stage.RolePublished or Journal.Stage.RoleReclaimed or
				Journal.Stage.RoleStoragePublished or Journal.Stage.RoleStorageReturned))
			return false;
		return !current.Entries.Any(entry => entry.Container == container && entry.BeforeEpoch == epoch &&
			entry.Stage is Journal.Stage.RoleOutbound or Journal.Stage.RoleOutboundSettled or Journal.Stage.RoleReclaimed or
				Journal.Stage.RoleStoragePrepared or Journal.Stage.RoleStorageStaged or Journal.Stage.RoleStorageSettled or
				Journal.Stage.RoleStoragePublished or Journal.Stage.RoleStorageReturned);
	}

	internal static Receipt Attest(Player player, Guid action)
	{
		if (!TryBinding(player, out _, out var binding)) return null;
		var state = player.GetModPlayer<PotionThrowRoleEscrow>();
		var held = state.ReadProvedHeld(action, out var nativeHash);
		if (held == null) return null;
		var record = Journal.Read(binding);
		if (record.State != Journal.ReadState.Valid) return null;

		var next = Entry(held, Journal.Stage.RoleOutbound, new TagCompound { ["held"] = held.Save() });
		var existing = record.Snapshot.Find(held.Action);
		if (existing == null && !OwnsEpoch(record.Snapshot, held.Container, held.Epoch))
			return null;
		if (existing is { Stage: Journal.Stage.RoleOutboundSettled } && Journal.SameTransaction(existing, next))
			return new(held, nativeHash, record.Sha256);
		var confirmed = Journal.Commit(binding, record, next);
		return confirmed.State == Journal.ReadState.Valid ? new(held, nativeHash, confirmed.Sha256) : null;
	}

	internal static bool Finish(Player player, Guid action)
	{
		if (!TryBinding(player, out _, out var binding)) return false;
		var state = player.GetModPlayer<PotionThrowRoleEscrow>();
		var held = state.ReadProvedHeld(action, out _);
		if (held == null) return false;
		var record = Journal.Read(binding);
		if (record.State != Journal.ReadState.Valid ||
			Journal.Commit(binding, record, Entry(held, Journal.Stage.RoleOutboundSettled, null)).State != Journal.ReadState.Valid)
			return false;
		return state.ReleaseSettledHold(action);
	}

	private static bool TryBinding(Player player, out PlayerFileData file, out Journal.Binding binding)
	{
		file = Main.ActivePlayerFileData;
		binding = null;
		if (!Program.IsMainThread || Main.dedServ || Main.gameMenu || !ReferenceEquals(Main.LocalPlayer, player) ||
			file is not { IsCloudSave: false, ServerSideCharacter: false } || !ReferenceEquals(file.Player, player) ||
			!SpellMoveCheckpoint.Available(player) || !System.IO.Path.IsPathFullyQualified(file.Path ?? ""))
			return false;
		Guid owner = player.GetModPlayer<PerkCharacterIdentity>().Id;
		if (owner == Guid.Empty) return false;
		binding = PotionIncomingRole.RoleBinding(file, owner);
		return true;
	}

	private static Journal.Entry Entry(PotionThrowRoleEscrow.Held held, Journal.Stage stage, TagCompound active) =>
		new(held.Action, held.World, held.Owner, held.Container, held.Epoch, NaturalPotionClaim.SourceEpoch(held.Action, held.Container),
			stage, held.Payload, active);
}
