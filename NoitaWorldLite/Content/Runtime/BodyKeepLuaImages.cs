using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using NoitaWorld.Core.Entities;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime;

public static partial class BodyKeep
{
	private static readonly ConditionalWeakTable<NoitaEntity, Queue<PhysicsImageShapeBehaviour>> RestoredLuaImages = new();

	private static List<TagCompound> SaveLuaImages(List<PhysicsImageShapeBehaviour> images)
	{
		var saved = new List<TagCompound>();
		for (int i = 0; i < images.Count; i++) if (images[i].LuaAdded) {
			var entry = InventoryKeep.SaveComponent(images[i]); entry["imageIndex"] = i; saved.Add(entry);
		}
		return saved;
	}

	private static bool PrepareLuaImages(NoitaEntity entity, TagCompound state)
	{
		var saved = state.GetList<TagCompound>("luaImages");
		if (saved.Count == 0) return false;
		var images = entity.Components.OfType<PhysicsImageShapeBehaviour>().ToList();
		var pending = new Queue<PhysicsImageShapeBehaviour>();
		foreach (var entry in saved) {
			int index = entry.GetInt("imageIndex");
			if (index < 0 || index > images.Count) throw new InvalidDataException("Lua body image order");
			PhysicsImageShapeBehaviour image;
			if (index < images.Count) image = images[index];
			else {
				image = new PhysicsImageShapeBehaviour();
				entity.World.AddComponent(entity, image); images.Add(image);
			}
			image.LuaAdded = true;
			foreach (var field in entry.GetList<TagCompound>("fields"))
				if (InventoryKeep.Value(field) is { } value) image.Fields[field.GetString("name")] = value;
			BodyRig.For(entity).ReserveLuaId(image.I("body_id")); pending.Enqueue(image);
		}
		if (!state.GetBool("complete")) RestoredLuaImages.AddOrUpdate(entity, pending);
		else RestoredLuaImages.Remove(entity);
		return true;
	}

	/// <summary>File initialization binds each saved script-created body once, preserving its current cells and joints.</summary>
	internal static bool BindRestoredLuaImage(NoitaEntity entity, string file, string material, float x, float y, bool centered,
		bool circle, string materialImage, bool colours, out int uid)
	{
		uid = 0;
		if (!RestoredLuaImages.TryGetValue(entity, out var pending)) return false;
		var image = pending.Peek();
		if (image.S("image_file") != file || image.S("material") != (material ?? "") || image.F("offset_x") != x || image.F("offset_y") != y ||
			image.B("centered") != centered || image.B("is_circle") != circle || image.S("material_image_file") != (materialImage ?? "") || image.B("use_image_as_colors", true) != colours)
			throw new InvalidDataException("Restored Lua body arguments differ from its current source");
		uid = pending.Dequeue().I("body_id");
		if (pending.Count == 0) RestoredLuaImages.Remove(entity);
		return true;
	}
}
