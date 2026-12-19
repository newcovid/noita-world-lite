using System;
using MoonSharp.Interpreter;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lua;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Runtime;

public abstract partial class SpellWorld
{
	private const string CursorHomingFile = "data/scripts/projectiles/homing_cursor.lua";
	private const string CursorHeldAngle = "__lite_cursor_held_wand_angle";
	private const string CursorWandLookup = "\tif ( wand_id ~= nil ) and ( wand_id ~= NULL_ENTITY ) then\n" +
		"\t\tpx,py,dir = EntityGetTransform( wand_id )\n\tend";

	private void ConfigureCursorHoming(string file, LuaHost host)
	{
		if (file != CursorHomingFile) return;

		var adapt = host.SourceTransform;
		host.SourceTransform = (path, text) => {
			string source = adapt?.Invoke(path, text) ?? text;
			if (path != CursorHomingFile) return source;

			// Keep the installed wand lookup and RNG draw. Only extend the absent-wand branch.
			string lines = source.ReplaceLineEndings("\n");
			int lookup = lines.IndexOf(CursorWandLookup, StringComparison.Ordinal);
			if (lookup < 0 || lookup != lines.LastIndexOf(CursorWandLookup, StringComparison.Ordinal)) return source;
			return lines.Insert(lookup + CursorWandLookup.Length - "\n\tend".Length,
				"\n\telse\n\t\tdir = " + CursorHeldAngle + "(shooter) or dir");
		};
		host.Register(CursorHeldAngle, (_, args) => {
			if (UpdatedComponent is not LuaScriptComponent callback || callback.S("script_source_file") != CursorHomingFile ||
				callback.Entity.First<ProjectileBehaviour>() is not { } projectile)
				return DynValue.Nil;
			int id = projectile.I("mWhoShot");
			if (id == 0 || args[0].Number != id) return DynValue.Nil;
			var shooter = Get(id);
			Player holder = shooter switch {
				PlayerProxy proxy => proxy.Player,
				CastActor { PlayerActor: true } actor when this is OwnerSpellWorld owner &&
					ReferenceEquals(actor, owner.Caster) && actor.HostSlot == Main.myPlayer => Main.LocalPlayer,
				_ => null,
			};
			if (holder is not { active: true, ghost: false, noItems: false, CCed: false } ||
				!HeldWandLayer.CanPoseHeldItem(holder) || holder.HeldItem is not { IsAir: false, ModItem: NoitaWand })
				return DynValue.Nil;
			if (Main.netMode == NetmodeID.Server &&
				(!NetworkSession.Peers.TryGetValue(holder.whoAmI, out var peer) || peer.Guard?.Ready != true))
				return DynValue.Nil;
			float angle = HeldWandLayer.AimAngle(holder);
			return float.IsFinite(angle) ? DynValue.NewNumber(angle) : DynValue.Nil;
		});
	}
}
