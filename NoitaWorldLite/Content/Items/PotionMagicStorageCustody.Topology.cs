using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.World;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;
using Journal = NoitaWorld.Content.Runtime.PotionCustodyJournal;

namespace NoitaWorld.Content.Items;

public sealed partial class PotionMagicStorageCustody
{
	private readonly Dictionary<Guid, (TileEntity Heart, HashSet<TileEntity> Units)> _topologyPending = [];

	private void HoldTopology(TileEntity heart, PotionStorageLedger transfer) =>
		_topologyPending[transfer.Exchange.Action] = (heart, Units(heart).ToHashSet());

	private void RestorePendingTopology()
	{
		if (_getUnits == null || Main.netMode == NetmodeID.MultiplayerClient ||
			Main.ActiveWorldFileData is not { IsCloudSave: false } file || !Path.IsPathFullyQualified(file.Path ?? ""))
			return;
		try {
			var result = Journal.Read(Journal.Bind(Journal.Scope.World, file.Path, file.UniqueId));
			if (result.State != Journal.ReadState.Valid) return;
			foreach (var entry in result.Snapshot.Entries.Where(row => row.Stage == Journal.Stage.WorldStoragePrepared)) {
				var pending = PotionStorageLedger.Read(entry, out _);
				if (pending.Kind != PotionStorageLedger.StorageKind.MagicStorage) continue;
				var where = new Point16(pending.X, pending.Y);
				if (_generations.GetValueOrDefault(where) == pending.Endpoint &&
					TileEntity.ByPosition.TryGetValue(where, out var heart) && _getUnits.DeclaringType.IsInstanceOfType(heart))
					HoldTopology(heart, pending);
			}
		}
		catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
			Mod.Logger.Warn("The shared Heart is waiting for a complete native topology record.", error);
		}
	}

	private bool NeedsTopology(TileEntity component) => _topologyPending.Values.Any(path =>
		ReferenceEquals(path.Heart, component) || path.Units.Contains(component));

	private void RetireHeart(TileEntity heart) => _generations.Remove(heart.Position);
}