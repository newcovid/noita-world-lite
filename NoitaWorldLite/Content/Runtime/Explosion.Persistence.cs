using System;
using System.Collections.Generic;
using System.Linq;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime;

public static partial class Explosion
{
	private const string PropBlastConfig = "config_explosion";
	private const string PropBlastComponent = "ExplodeOnDamageComponent";

	private static Guid NaturalPropBlastId(EntityWorld world, NoitaEntity source, NoitaComponent config, string obj)
	{
		// Only the installed, world-owned natural prop has one terminal request per persistent identity.
		if (source is not { DeathSent: true } || source.World != world || source.FilePath == BodyDamage.ExplosiveCrateFile ||
			!NaturalPropState.IsWorldOwned(source) ||
			config.Entity != source || config.TypeName != PropBlastComponent || obj != PropBlastConfig)
			return Guid.Empty;
		return source.PersistentId;
	}

	internal static bool CaptureCrateDeath(NoitaEntity source, out byte origin, out bool environment)
	{
		origin = 0;
		environment = false;
		if (source.FilePath != BodyDamage.ExplosiveCrateFile || source.PersistentId == Guid.Empty ||
			!Queues.TryGetValue(source.World, out var queue))
			return false;
		var request = queue.Waiting.FirstOrDefault(item => item.ColdCrateId == source.PersistentId && source.PersistentId != Guid.Empty &&
			ReferenceEquals(item.Blast?.Source, source));
		if (request.Blast == null)
			return false;
		origin = request.Blast.Origin;
		environment = request.Blast.Environment;
		return true;
	}

	internal static TagCompound CaptureNaturalBlasts(EntityWorld world)
	{
		if (world == null || !Queues.TryGetValue(world, out var queue)) return null;
		var pending = queue.Waiting.Where(item => item.NaturalId != Guid.Empty).ToArray();
		var naturalGroups = queue.NaturalReservations.Where(pair => pair.Value >= world.Frame).Select(pair => pair.Key);
		var groups = new List<TagCompound>();
		foreach (int group in pending.Select(item => item.Group).Concat(naturalGroups).Where(group => group >= 0).Distinct()) {
			long natural = queue.NaturalReservations.GetValueOrDefault(group, world.Frame - 1);
			long frame = queue.Groups.GetValueOrDefault(group, world.Frame - 1);
			if (frame >= world.Frame && queue.CrateAffectedGroups.Contains(group))
				frame = Math.Max(natural, pending.Where(item => item.Group == group).Select(item => item.Frame)
					.DefaultIfEmpty(world.Frame - 1).Max());
			if (frame >= world.Frame)
				groups.Add(new TagCompound { ["group"] = group, ["wait"] = frame - world.Frame,
					["naturalWait"] = natural - world.Frame });
		}
		if (pending.Length == 0 && groups.Count == 0) return null;
		return new TagCompound {
			["groups"] = groups,
			["events"] = pending.Select(item => SaveNaturalBlast(item, world.Frame)).ToList(),
		};
	}

	private static TagCompound SaveNaturalBlast(PendingBlast item, long captureFrame)
	{
		var blast = item.Blast;
		var saved = new TagCompound {
			["id"] = item.NaturalId.ToString(), ["wait"] = item.Frame - captureFrame, ["group"] = item.Group,
			["x"] = blast.X, ["y"] = blast.Y, ["origin"] = blast.Origin, ["name"] = blast.Source.Name,
			["file"] = blast.Source.FilePath,
			["config"] = InventoryKeep.SaveComponent(blast.Config), ["damageScale"] = blast.DamageScale,
			["extraRadius"] = blast.ExtraRadius, ["extraDamage"] = blast.ExtraDamage, ["durabilityBonus"] = blast.DurabilityBonus,
			["dontDamageShooter"] = blast.DontDamageShooter, ["damageAllowed"] = blast.DamageAllowed,
		};
		if (item.Cached) saved["cached"] = true;
		return saved;
	}

	internal static void RestoreNaturalBlasts(EntityWorld world, TagCompound saved)
	{
		var queue = Queues.GetValue(world, _ => new Scheduled());
		// This is the first resumed simulation update, corresponding to capture + 1.
		long anchor = world.Frame - 1;
		foreach (TagCompound reservation in saved.GetList<TagCompound>("groups")) {
			int group = reservation.GetInt("group");
			long frame = anchor + reservation.GetLong("wait");
			queue.Groups[group] = Math.Max(frame, queue.Groups.GetValueOrDefault(group));
			queue.NaturalReservations[group] = anchor + reservation.GetLong("naturalWait");
		}
		foreach (TagCompound entry in saved.GetList<TagCompound>("events")) {
			Guid id = Guid.Parse(entry.GetString("id"));
			if (queue.Waiting.Any(item => item.NaturalId == id)) continue;
			var config = new NoitaComponent(PropBlastComponent);
			foreach (TagCompound obj in entry.GetCompound("config").GetList<TagCompound>("objects"))
				foreach (TagCompound field in obj.GetList<TagCompound>("fields"))
					if (InventoryKeep.Value(field) is { } value)
						config.SetObjectField(obj.GetString("name"), field.GetString("name"), value);
			byte origin = entry.GetByte("origin");
			float x = entry.GetFloat("x"), y = entry.GetFloat("y");
			// The execution path still reads a source for damage and terrain. Keep its identity, outside the entity registry.
			var source = new NoitaEntity { World = world, PersistentId = id,
				FilePath = entry.GetString("file"),
				Name = entry.GetString("name"), X = x, Y = y, Alive = false, DeathSent = true };
			using (CellOrigin.Enter(origin)) TerrainProtection.Inherit(source, null);
			var blast = BlastRequest.Acquire(x, y, config, PropBlastConfig, source, entry.GetFloat("damageScale"), entry.GetFloat("extraRadius"),
				entry.GetFloat("extraDamage"), entry.GetInt("durabilityBonus"), entry.GetBool("dontDamageShooter"), origin, entry.GetBool("damageAllowed"), environment: true);
			bool cached = entry.GetBool("cached");
			var request = new PendingBlast(anchor + entry.GetLong("wait"), source, blast, entry.GetInt("group"), id, Cached: cached);
			if (cached) queue.Cached.Enqueue(request);
			else queue.Pending.Add(request);
		}
	}
}
