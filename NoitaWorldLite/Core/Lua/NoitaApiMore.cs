using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using MoonSharp.Interpreter;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;

namespace NoitaWorld.Core.Lua;

/// <summary>A host can provide a bounded apparition source for the original Lua API.</summary>
public interface IApparitionHost
{
	(int State, NoitaEntity Entity) SpawnApparition(float x, float y, int level, bool spawnNow);
}

internal enum LuaPostFxValue { Grade, Exposure, PreExposureOverlay, Overlay, SkyColor, BlindnessOverlay }
internal enum LuaPostFxSampler { Noise, Perlin, Background, Foreground, UnfilteredGlow, Lights, SkyLight, Glow, Fog }

internal interface ILuaPostFxHost
{
	LuaPostFxImages LuaImages { get; }
	void SetLuaPostFxValue(LuaPostFxValue key, Vector4? value);
	void SetLuaPostFxTexture(LuaPostFxSampler key, string file, int filter, int wrap, bool update);
}

public static partial class NoitaApi
{
	private static void RegisterMore(LuaHost lua, Func<EntityWorld> worldAccessor)
	{
		Script script = lua.Script;
		EntityWorld W()
		{
			if (lua.TrackPurity)
				lua.ImpureAccess = true;
			return worldAccessor();
		}
		lua.Register("EntityGetHotspot", (ctx, a) => {
			if (a.Count < 3) throw new ScriptRuntimeException("EntityGetHotspot requires entity, hotspot tag and transformed.");
			var at = W().GetHotspot(W().GetForQuery(Id(a, 0), "HotspotComponent"), Str(a, 1), a[2].CastToBool(), a.Count > 3 && a[3].CastToBool());
			return DynValue.NewTuple(DynValue.NewNumber(at.X), DynValue.NewNumber(at.Y));
		});

		// ---- components: introspection & creation ---------------------------------------------------------------
		lua.Register("ComponentGetTypeName", (ctx, a) => DynValue.NewString(W().GetComponentForQuery(Id(a, 0), "@header")?.TypeName ?? ""));
		lua.Register("ComponentGetMembers", (ctx, a) => {
			NoitaComponent c = W().GetComponentForQuery(Id(a, 0));
			if (c == null)
				return DynValue.Nil;
			var t = new Table(script);
			foreach (var kv in c.EnumerateFields())
				t[kv.Key] = ToStringValue(W().ScriptClockField(c,kv.Key,kv.Value,write:false));
			return DynValue.NewTable(t);
		});
		lua.Register("EntityAddComponent", (ctx, a) => AddComponent(script, W(), a, typed: false));
		lua.Register("EntityAddComponent2", (ctx, a) => AddComponent(script, W(), a, typed: true));
		lua.Register("EntityLoadToEntity", (ctx, a) => {
			EntityWorld w = W();
			NoitaEntity target = w.GetForQuery(Id(a, 1));
			if (target == null || w.Factory == null)
				return DynValue.Nil;
			var added = new List<NoitaComponent>();
			if (w.Factory.LoadInto(w, Str(a, 0), target, added))
				foreach (NoitaComponent c in added)
					w.OnComponentAddedLive(c);
			return DynValue.Nil;
		});

		// ---- entity queries --------------------------------------------------------------------------------------
		lua.Register("StringToHerdId", (ctx, a) => DynValue.NewNumber(W().HerdRelations?.IdOf(Str(a, 0)) ?? -1));
		lua.Register("HerdIdToString", (ctx, a) => DynValue.NewString(W().HerdRelations?.NameOf(Id(a, 0)) ?? "-1"));
		lua.Register("EntityGetFirstHitboxCenter", (ctx, a) => {
			NoitaEntity e = W().GetForQuery(Id(a, 0), "HitboxComponent");
			if (e == null)
				return DynValue.Nil;
			NoitaComponent hb = e.First("HitboxComponent");
			float cx = 0, cy = 0;
			if (hb != null) {
				cx = (hb.F("aabb_min_x") + hb.F("aabb_max_x")) / 2 + hb.V("offset").X;
				cy = (hb.F("aabb_min_y") + hb.F("aabb_max_y")) / 2 + hb.V("offset").Y;
			}
			return DynValue.NewTuple(DynValue.NewNumber(e.X + cx), DynValue.NewNumber(e.Y + cy));
		});
		lua.Register("EntityGetHerdRelation", (ctx, a) => {
			NoitaEntity e1 = W().GetForQuery(Id(a, 0), "GenomeDataComponent"), e2 = W().GetForQuery(Id(a, 1), "GenomeDataComponent");
			return DynValue.NewNumber(W().HerdRelations?.Between(Herd(e1), Herd(e2)) ?? (Herd(e1) == Herd(e2) ? 100 : 0));
		});
		lua.Register("GameGetVelocityCompVelocity", (ctx, a) => {
			NoitaComponent v = W().GetForQuery(Id(a, 0), "VelocityComponent")?.First("VelocityComponent");
			Vec2 vel = v?.Get("mVelocity") is Vec2 p ? p : default;
			return DynValue.NewTuple(DynValue.NewNumber(vel.X), DynValue.NewNumber(vel.Y));
		});
		lua.Register("IsPlayer", (ctx, a) => DynValue.NewBoolean(W().IsPlayer(W().GetForQuery(Id(a, 0), "@node"))));
		// the nearest entry of this frame's worm attractor list (entity, x, y), and of the detractor list (with its radius)
		lua.Register("EntityGetClosestWormAttractor", (ctx, a) =>
			WormLures.Nearest(W().WormAttractors, (float)Num(a[0]), (float)Num(a[1])) is { } l
				? DynValue.NewTuple(DynValue.NewNumber(l.Id), DynValue.NewNumber(l.X), DynValue.NewNumber(l.Y)) : DynValue.Nil);
		lua.Register("EntityGetClosestWormDetractor", (ctx, a) =>
			WormLures.Nearest(W().WormDetractors, (float)Num(a[0]), (float)Num(a[1])) is { } l
				? DynValue.NewTuple(DynValue.NewNumber(l.Id), DynValue.NewNumber(l.X), DynValue.NewNumber(l.Y), DynValue.NewNumber(l.Radius)) : DynValue.Nil);

		// ---- game effects ----------------------------------------------------------------------------------------
		lua.Register("GameGetGameEffect", (ctx, a) => {
			NoitaComponent c = FindGameEffect(W().GetForQuery(Id(a, 0), "GameEffectComponent"), Str(a, 1));
			return DynValue.NewNumber(c?.Id ?? 0);
		});
		lua.Register("GameGetGameEffectCount", (ctx, a) => {
			NoitaEntity e = W().GetForQuery(Id(a, 0), "GameEffectComponent");
			return DynValue.NewNumber(e == null ? 0 : GameEffectComponents(e).Count(c => c.S("effect") == Str(a, 1)));
		});
		lua.Register("GetGameEffectLoadTo", (ctx, a) => {
			EntityWorld w = W();
			NoitaEntity e = w.GetForQuery(Id(a, 0));
			if (e == null || w.Factory == null)
				return DynValue.NewTuple(DynValue.NewNumber(0), DynValue.NewNumber(0));
			string effect = Str(a, 1);
			bool alwaysNew = a.Count > 2 && a[2].CastToBool();
			NoitaComponent existing = alwaysNew ? null : FindGameEffect(e, effect);
			if (existing != null)
				return DynValue.NewTuple(DynValue.NewNumber(existing.Id), DynValue.NewNumber(existing.Entity.Id));
			if (effect == "ON_FIRE") {
				var fire = StatusDamageRules.LoadFire(e);
				return DynValue.NewTuple(DynValue.NewNumber(fire?.Id ?? 0), DynValue.NewNumber(fire?.Entity.Id ?? 0));
			}
			var holder = w.RegisterAuthored(new NoitaEntity { Name = "effect_" + effect, X = e.X, Y = e.Y });
			w.FinishScriptBirth(holder);
			e.AddChild(holder);
			NoitaComponent ge = w.AddComponent(holder, w.Factory.CreateComponent("GameEffectComponent", new Dictionary<string, string> { ["effect"] = effect, ["frames"] = "-1" }));
			w.OnComponentAddedLive(ge);
			return DynValue.NewTuple(DynValue.NewNumber(ge.Id), DynValue.NewNumber(holder.Id));
		});
		lua.Register("LoadGameEffectEntityTo", (ctx, a) => {
			EntityWorld w = W();
			NoitaEntity e = w.GetForQuery(Id(a, 0));
			if (e == null)
				return DynValue.NewNumber(0);
			NoitaEntity child = w.Load(Str(a, 1), e.X, e.Y);
			if (child == null)
				return DynValue.NewNumber(0);
			e.AddChild(child);
			return DynValue.NewNumber(child.Id);
		});

		// ---- materials -------------------------------------------------------------------------------------------
		lua.Register("CellFactory_GetType", (ctx, a) => DynValue.NewNumber(MaterialId(W(), Str(a, 0))));
		lua.Register("EntityAddRandomStains", (ctx, a) => {
			var world = W();
			if (world.GetForQuery(Id(a, 0)) is { } entity && world.Materials?.AtIndex(Id(a, 1)) is { } mat)
				world.AddRandomStains(entity, mat.Name, Id(a, 2));
			return DynValue.Nil;
		});
		lua.Register("ConvertMaterialEverywhere", (ctx, a) => {
			var materials = W().Materials;
			if (materials?.AtIndex(Id(a, 0)) is { } fromMat && materials.AtIndex(Id(a, 1)) is { } toMat && W() is IMaterialConversionHost host)
				host.ConvertMaterialEverywhere(fromMat.Name, toMat.Name);
			return DynValue.Nil;
		});
		lua.Register("CellFactory_GetName", (ctx, a) =>
			DynValue.NewString(W().Materials?.AtIndex(Id(a, 0))?.Name ?? ""));
		lua.Register("CellFactory_GetUIName", (ctx, a) =>
			DynValue.NewString(W().Materials?.AtIndex(Id(a, 0))?.UiName ?? ""));

		// ---- world queries (host) --------------------------------------------------------------------------------
		DynValue Ray(CallbackArguments a, int mode)
		{
			var (hit, x, y) = W().Raytrace((float)Num(a[0]), (float)Num(a[1]), (float)Num(a[2]), (float)Num(a[3]), mode);
			return DynValue.NewTuple(DynValue.NewBoolean(hit), DynValue.NewNumber(x), DynValue.NewNumber(y));
		}
		lua.Register("RaytraceSurfaces", (ctx, a) => Ray(a, 0));
		lua.Register("RaytraceSurfacesAndLiquiform", (ctx, a) => Ray(a, 1));
		lua.Register("RaytracePlatforms", (ctx, a) => Ray(a, 2));
		lua.Register("Raytrace", (ctx, a) => Ray(a, 3));
		lua.Register("GetSurfaceNormal", (ctx, a) => {
			var (found, nx, ny, d) = W().SurfaceNormal((float)Num(a[0]), (float)Num(a[1]), a.Count > 2 ? (float)Num(a[2]) : 8, a.Count > 3 ? (int)Num(a[3]) : 8);
			return DynValue.NewTuple(DynValue.NewBoolean(found), DynValue.NewNumber(nx), DynValue.NewNumber(ny), DynValue.NewNumber(d));
		});
		lua.Register("GameGetSkyVisibility", (ctx, a) => DynValue.NewNumber(W().SkyVisibility((float)Num(a[0]), (float)Num(a[1]))));
		lua.Register("GameGetCameraBounds", (ctx, a) => {
			var (x, y, w, h) = W().CameraBounds();
			return DynValue.NewTuple(DynValue.NewNumber(x), DynValue.NewNumber(y), DynValue.NewNumber(w), DynValue.NewNumber(h));
		});
		lua.Register("BiomeMapGetSize", (ctx, a) => {
			var (width, height) = W().BiomeMapSize;
			return DynValue.NewTuple(DynValue.NewNumber(width), DynValue.NewNumber(height));
		});
		lua.Register("BiomeMapGetName", (ctx, a) =>
			DynValue.NewString(W().BiomeNameAt(a.Count > 0 ? (float)Num(a[0]) : 0, a.Count > 1 ? (float)Num(a[1]) : 0)));
		lua.Register("GetParallelWorldPosition", (ctx, a) => {
			var (x, y) = W().ParallelPosition(Num(a[0]), Num(a[1]));
			return DynValue.NewTuple(DynValue.NewNumber(x), DynValue.NewNumber(y));
		});
		lua.Register("GameGetWorldStateEntity", (ctx, a) => DynValue.NewNumber(W().WorldState()?.Id ?? 0));
		lua.Register("GameGetIsTrailerModeEnabled", (ctx, a) => DynValue.False);
		lua.Register("GameGetAllInventoryItems", (ctx, a) => {
			var items = W().InventoryItems(W().GetForQuery(Id(a, 0)));
			return items.Count == 0 ? DynValue.Nil : IdTable(script, items.Select(e => e.Id));
		});
		lua.Register("GamePickUpInventoryItem", (ctx, a) => {
			W().PickUpInventoryItem(W().GetForQuery(Id(a, 0)), W().GetForQuery(Id(a, 1)), a.Count < 3 || a[2].CastToBool());
			return DynValue.Nil;
		});
		lua.Register("GameDropAllItems", (ctx, a) => { W().DropInventoryItems(W().GetForQuery(Id(a, 0))); return DynValue.Nil; });

		// ---- effects (host) --------------------------------------------------------------------------------------
		lua.Register("GameCutThroughWorldVertical", (ctx, a) => {
			W().CutThroughWorldVertical((float)Num(a[0]), (float)Num(a[1]), (float)Num(a[2]), (int)Num(a[3]), (float)Num(a[4]));
			return DynValue.Nil;
		});
		lua.Register("LooseChunk", (ctx, a) => {
			if (a.Count < 3)
				return DynValue.Nil;
			float x = (float)Num(a[0]);
			float y = (float)Num(a[1]);
			string imageFile = Str(a, 2);
			int maxDurability = int.MaxValue;
			if (a.Count > 3 && !a[3].IsNil()) {
				double raw = Num(a[3]);
				if (double.IsNaN(raw) || raw >= int.MaxValue)
					maxDurability = int.MaxValue;
				else if (raw <= int.MinValue)
					maxDurability = int.MinValue;
				else
					maxDurability = (int)raw;
			}
			if (float.IsFinite(x) && float.IsFinite(y) && !string.IsNullOrEmpty(imageFile))
				W().LooseChunk(x, y, imageFile, maxDurability);
			return DynValue.Nil;
		});
		lua.Register("GameScreenshake", (ctx, a) => {
			// as Noita: without both x and y the shake is at the camera (NaN here)
			W().Screenshake((float)Num(a[0]), a.Count > 2 ? (float)Num(a[1]) : float.NaN, a.Count > 2 ? (float)Num(a[2]) : float.NaN);
			return DynValue.Nil;
		});
		lua.Register("GameCreateSpriteForXFrames", (ctx, a) => {
			W().CreateSpriteForFrames(Str(a, 0), (float)Num(a[1]), (float)Num(a[2]), a.Count <= 3 || a[3].CastToBool(),
				a.Count > 4 ? (float)Num(a[4]) : 0, a.Count > 5 ? (float)Num(a[5]) : 0, a.Count > 6 ? (int)Num(a[6]) : 1, a.Count > 7 && a[7].CastToBool());
			return DynValue.Nil;
		});
		lua.Register("GamePlaySound", (ctx, a) => {
			W().PlaySound(Str(a, 0), Str(a, 1), a.Count > 2 ? (float)Num(a[2]) : 0, a.Count > 3 ? (float)Num(a[3]) : 0);
			return DynValue.Nil;
		});
		lua.Register("GameCreateParticle", (ctx, a) => {
			W().CreateParticles(Str(a, 0), (float)Num(a[1]), (float)Num(a[2]), Id(a, 3), (float)Num(a[4]), (float)Num(a[5]),
				a.Count > 6 && a[6].CastToBool(), a.Count > 7 && a[7].CastToBool(), a.Count <= 8 || a[8].CastToBool());
			return DynValue.Nil;
		});
		lua.Register("GameEntityPlaySound", (ctx, a) => {
			EntityWorld world = W();
			world.PlayEntitySound(world.GetForQuery(Id(a, 0)), Str(a, 1));
			return DynValue.Nil;
		});
		lua.Register("GameEntityPlaySoundLoop", (ctx, a) => {
			EntityWorld world = W();
			world.PlayEntitySoundLoop(world.GetForQuery(Id(a, 0)), Str(a, 1), (float)Num(a[2]),
				a.Count > 3 ? (float)Num(a[3]) : 0);
			return DynValue.Nil;
		});
		lua.Register("GameShootProjectile", (ctx, a) => {
			EntityWorld w = W();
			float x = (float)Num(a[1]), y = (float)Num(a[2]), tx = (float)Num(a[3]), ty = (float)Num(a[4]);
			if (!ValidCoordinate(x) || !ValidCoordinate(y)) return DynValue.Nil;
			if (!float.IsFinite(tx) || !float.IsFinite(ty)) (tx, ty) = (x, y);
			w.ShootProjectile(w.Get(Id(a, 0)), x, y, tx, ty,
				w.Get(Id(a, 5)), sendMessage: a.Count < 7 || a[6].CastToBool(),
				verletParent: a.Count > 7 ? w.Get(Id(a, 7)) : null);
			return DynValue.Nil;
		});
		lua.Register("PhysicsApplyForce", (ctx, a) => {
			W().ApplyForce(W().GetForQuery(Id(a, 0)), (float)Num(a[1]), (float)Num(a[2]));
			return DynValue.Nil;
		});
		lua.Register("PhysicsApplyForceOnArea", (ctx, a) => {
			if (a.Count < 6 || a[0].Type != DataType.Function)
				return DynValue.Nil;
			DynValue fn = a[0];
			W().ApplyForceOnArea(W().GetForQuery(Id(a, 1)), (float)Num(a[2]), (float)Num(a[3]), (float)Num(a[4]), (float)Num(a[5]), (entity, mass, x, y, vx, vy, va) => {
				// Noita calls it protected: an error leaves nils, read as zeros
				DynValue r;
				try {
					r = ctx.Call(fn, DynValue.NewNumber(entity), DynValue.NewNumber(mass), DynValue.NewNumber(x), DynValue.NewNumber(y),
						DynValue.NewNumber(vx), DynValue.NewNumber(vy), DynValue.NewNumber(va));
				}
				catch (InterpreterException) {
					return (0, 0, 0, 0, 0);
				}
				float At(int i) => r.Type == DataType.Tuple && i < r.Tuple.Length ? (float)Num(r.Tuple[i]) : i == 0 ? (float)Num(r) : 0;
				return (At(0), At(1), At(2), At(3), At(4));
			});
			return DynValue.Nil;
		});
		lua.Register("PhysicsApplyTorque", (ctx, a) => {
			W().ApplyTorque(W().GetForQuery(Id(a, 0)), (float)Num(a[1]));
			return DynValue.Nil;
		});
		lua.Register("PhysicsSetStatic", (ctx, a) => {
			W().SetPhysicsStatic(W().GetForQuery(Id(a, 0)), a.Count > 1 && a[1].CastToBool());
			return DynValue.Nil;
		});
		lua.Register("GamePlayAnimation", (ctx, a) => {
			if (W().GetForQuery(Id(a, 0)) is { } e)
				foreach (NoitaComponent c in e.ComponentsOf("SpriteComponent")) {
					c.Set("rect_animation", Str(a, 1));
					c.Set("next_rect_animation", Str(a, 3));
				}
			return DynValue.Nil;
		});
		lua.Register("EntitySetDamageFromMaterial", (ctx, a) => {
			if (W().GetForQuery(Id(a, 0))?.First("DamageModelComponent") is { } c) {
				var materials = c.S("materials_that_damage").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
				var damage = c.S("materials_how_much_damage").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
				while (damage.Count < materials.Count) damage.Add("0");
				int i = materials.IndexOf(Str(a, 1));
				if (i < 0) { i = materials.Count; materials.Add(Str(a, 1)); damage.Add("0"); }
				damage[i] = Str(a, 2);
				c.Set("materials_that_damage", string.Join(',', materials));
				c.Set("materials_how_much_damage", string.Join(',', damage));
			}
			return DynValue.Nil;
		});

		// ---- spells ------------------------------------------------------------------------------------------------
		lua.Register("GetRandomAction", (ctx, a) => DynValue.NewString(W().RandomAction(Num(a[0]), Num(a[1]), (int)Num(a[2]), a.Count > 3 ? (int)Num(a[3]) : 0)));
		lua.Register("GetRandomActionWithType", (ctx, a) => DynValue.NewString(W().RandomAction(Num(a[0]), Num(a[1]), (int)Num(a[2]),
			a.Count > 4 ? (int)Num(a[4]) : 0, (Wand.ActionType)(int)Num(a[3]))));
		lua.Register("CreateItemActionEntity", (ctx, a) => {
			float x = a.Count > 1 ? (float)Num(a[1]) : 0, y = a.Count > 2 ? (float)Num(a[2]) : 0;
			if (!ValidCoordinate(x) || !ValidCoordinate(y)) return DynValue.NewNumber(0);
			return DynValue.NewNumber(W().CreateActionItem(Str(a, 0), x, y)?.Id ?? 0);
		});

		// ---- stats (the world keeps them as strings, like Noita) ---------------------------------------------------
		lua.Register("StatsGetValue", (ctx, a) => DynValue.NewString(W().ReadStat(Str(a, 0))));
		lua.Register("StatsGlobalGetValue", (ctx, a) => DynValue.NewString(W().ReadRawStat("global." + Str(a, 0))));
		lua.Register("StatsBiomeGetValue", (ctx, a) => DynValue.NewString(W().ReadRawStat("biome." + Str(a, 0))));
		lua.Register("StatsBiomeReset", (ctx, a) => DynValue.Nil);
		lua.Register("StatsLogPlayerKill", (ctx, a) => DynValue.Nil);

		// ---- distributions ---------------------------------------------------------------------------------------
		lua.Register("RandomDistribution", (ctx, a) => {
			var w=W(); using var access=w.UseLuaRandom();
			return DynValue.NewNumber(w.Random.Distribution((int)Num(a[0]), (int)Num(a[1]), (int)Num(a[2]),
			Opt(a, 3, 1f), Opt(a, 4, 0.005f)));
		});
		lua.Register("RandomDistributionf", (ctx, a) => {
			var w=W(); using var access=w.UseLuaRandom();
			return DynValue.NewNumber(w.Random.Distribution((float)Num(a[0]), (float)Num(a[1]), (float)Num(a[2]),
			Opt(a, 3, 1f), Opt(a, 4, 0.005f)));
		});
		// not in Noita's API (older scripts and mods): the same distribution on a state seeded by (x, y)
		lua.Register("ProceduralRandomDistribution", (ctx, a) => DynValue.NewNumber(ProceduralDistribution(W(), a, integer: true)));
		lua.Register("ProceduralRandomDistributionf", (ctx, a) => DynValue.NewNumber(ProceduralDistribution(W(), a, integer: false)));

		// ---- items, potions, text ------------------------------------------------------------------------------
		lua.Register("AddFlagPersistent", (ctx, a) => {
			W().AddFlagPersistent(Str(a, 0));
			return DynValue.Nil;
		});
		DynValue LiquidMaterials(CallbackArguments args, bool sand) => StringTable(script, W().Materials?.FactoryLiquids(sand,
			includeStatic: args.Count == 0 || args[0].CastToBool(), includeParticleFx: args.Count > 1 && args[1].CastToBool()));
		lua.Register("CellFactory_GetAllLiquids", (ctx, a) => LiquidMaterials(a, sand: false));
		lua.Register("CellFactory_GetAllSands", (ctx, a) => LiquidMaterials(a, sand: true));
		lua.Register("AddMaterialInventoryMaterial", (ctx, a) => {
			// Script-supplied contents share the component's bag with emitters, leaking and spilling.
			NoitaComponent inv = W().GetForQuery(Id(a, 0))?.First("MaterialInventoryComponent", includeDisabled: true);
			inv?.SetObjectField("count_per_material_type", Str(a, 1), (a.Count > 2 ? Num(a[2]) : 0).ToString(System.Globalization.CultureInfo.InvariantCulture));
			return DynValue.Nil;
		});
		lua.Register("GetMaterialInventoryMainMaterial", (ctx, a) => DynValue.NewNumber(
			InventoryMainMaterial(W(),W().GetForQuery(Id(a,0)),a.Count<2 || a[1].CastToBool())));
		lua.Register("GameGetPotionColorUint", (ctx, a) => DynValue.NewNumber(PotionColor(W(), W().GetForQuery(Id(a, 0)))));
		// Native biome_scripts.lua defines state 3 as Spawn; a host without an apparition source returns state 0.
		lua.Register("SpawnApparition", (ctx, a) => {
			var result = W() is IApparitionHost host
				? host.SpawnApparition(Opt(a, 0, 0), Opt(a, 1, 0), (int)Opt(a, 2, 0), a.Count > 3 && a[3].CastToBool())
				: (State: 0, Entity: (NoitaEntity)null);
			return DynValue.NewTuple(DynValue.NewNumber(result.State), DynValue.NewNumber(result.Entity?.Id ?? 0));
		});
		// orbs of knowledge: none taken yet (the orbs themselves come with the lore elements). The holy mountain's
		// fish pond counts them; the total is Noita's 11 (33 with the parallel worlds)
		lua.Register("GameGetOrbCountAllTime", (ctx, a) => DynValue.NewNumber(W().OrbsTaken));
		lua.Register("GameGetOrbCountThisRun", (ctx, a) => DynValue.NewNumber(W().OrbsTakenHere));
		lua.Register("GameGetOrbCountTotal", (ctx, a) => DynValue.NewNumber(11));
		lua.Register("GameGetOrbCollectedThisRun", (ctx, a) => DynValue.NewBoolean(W().OrbTaken((int)Num(a[0]), true)));
		lua.Register("GameGetOrbCollectedAllTime", (ctx, a) => DynValue.NewBoolean(W().OrbTaken((int)Num(a[0]), false)));
		lua.Register("MagicNumbersGetValue", (ctx, a) => DynValue.NewString(W()?.MagicNumberOverride(Str(a, 0)) ?? MagicNumber(lua.Vfs, Str(a, 0))));
		// the world is always there: Terraria keeps it whole in memory
		lua.Register("DoesWorldExistAt", (ctx, a) => DynValue.True);
		// the mountain hall's control hints: keyboard and mouse (Terraria's too); no intro
		lua.Register("GameGetIsGamepadConnected", (ctx, a) => DynValue.False);
		lua.Register("GameIsIntroPlaying", (ctx, a) => DynValue.False);
		lua.Register("SessionNumbersGetValue", (ctx, a) => DynValue.NewString(NewGamePlusRules.SessionNumber(W().NewGamePlusCount, Str(a, 0))));
		// chains, wires and lanterns build their body after setting it up (the body behaviour builds it from the components
		// on the entity's next update); a manual_init body (the lava lake's bridge) waits for this call
		lua.Register("PhysicsBody2InitFromComponents", (ctx, a) => {
			if (W().GetForQuery(Id(a, 0)) is { } e)
				W().PhysicsInitFromComponents(e);
			return DynValue.Nil;
		});
		lua.Register("PhysicsAddBodyCreateBox", (ctx, a) => {
			NoitaEntity e = W().GetForQuery(Id(a, 0));
			int id = e == null || a.Count < 6 ? 0 : W().PhysicsAddBodyBox(e, Str(a, 1), (float)Num(a[2]), (float)Num(a[3]), (float)Num(a[4]), (float)Num(a[5]),
				a.Count > 6 && a[6].CastToBool());
			return id == 0 ? DynValue.Nil : DynValue.NewNumber(id);
		});
		// chains and chandeliers build extra bodies and joints in Lua (the host keeps them)
		lua.Register("PhysicsAddBodyImage", (ctx, a) => {
			NoitaEntity e = W().GetForQuery(Id(a, 0));
			int id = e == null ? 0 : W().PhysicsAddBodyImage(e, Str(a, 1), a.Count > 2 ? Str(a, 2) : "", a.Count > 3 ? (float)Num(a[3]) : 0,
				a.Count > 4 ? (float)Num(a[4]) : 0, a.Count > 5 && a[5].CastToBool(), a.Count > 6 && a[6].CastToBool(),
				a.Count > 7 ? Str(a, 7) : "", a.Count <= 8 || a[8].CastToBool());
			return id == 0 ? DynValue.Nil : DynValue.NewNumber(id);
		});
		lua.Register("PhysicsAddJoint", (ctx, a) => {
			if (W().GetForQuery(Id(a, 0)) is { } e && a.Count > 2)
				W().PhysicsAddJoint(e, (int)Num(a[1]), (int)Num(a[2]), a.Count > 3 ? (float)Num(a[3]) : 0, a.Count > 4 ? (float)Num(a[4]) : 0,
					a.Count > 4, a.Count > 5 ? Str(a, 5) : "REVOLUTE_JOINT", a.Count <= 6 || a[6].CastToBool());
			return DynValue.Nil;
		});
		lua.Register("GameGetDateAndTimeLocal", (ctx, a) => NativeCalendar.LocalTime(W().LocalCalendar));
		lua.Register("GameTextGet", (ctx, a) => {
			string text = W().Translate(Str(a, 0));
			for (int i = 1; i < a.Count; i++)
				text = text.Replace("$" + (i - 1), a[i].CastToString() ?? "");
			return DynValue.NewString(text);
		});
		lua.Register("GameTextGetTranslatedOrNot", (ctx, a) => {
			string s = Str(a, 0);
			return DynValue.NewString(s.StartsWith('$') ? W().Translate(s) : s);
		});
		// Native vector conversion uses the same 10-pixel unit as the fixture solver.
		lua.Register("PhysicsBodyIDGetFromEntity", (ctx, a) => IdTable(script, a.Count > 1 && Id(a,1)==0 ? Array.Empty<int>() :
			W().PhysicsBodyIds(Id(a, 0), a.Count > 1 ? Id(a, 1) : 0)));
		lua.Register("PhysicsBodyIDGetTransform", (ctx, a) => W().PhysicsBodyTransform(Id(a, 0)) is { } body
			? DynValue.NewTuple(DynValue.NewNumber(body.Position.X), DynValue.NewNumber(body.Position.Y), DynValue.NewNumber(body.Angle),
				DynValue.NewNumber(body.Velocity.X), DynValue.NewNumber(body.Velocity.Y), DynValue.NewNumber(body.AngularVelocity)) : DynValue.Nil);
		lua.Register("PhysicsBodyIDSetTransform", (ctx, a) => {
			if (a.Count >= 3) {
				float? Optional(int i) => a.Count > i && !a[i].IsNil() ? (float)Num(a[i]) : null;
				W().SetPhysicsBodyTransform(Id(a, 0), (float)Num(a[1]), (float)Num(a[2]), Optional(3), Optional(4), Optional(5), Optional(6));
			}
			return DynValue.Nil;
		});
		// The host physics world has origin zero. Positions use that origin consistently with body-ID transforms.
		lua.Register("GamePosToPhysicsPos", (ctx, a) => DynValue.NewTuple(DynValue.NewNumber(Num(a[0]) / Physics.PhysicsWorld.PxPerMeter),
			DynValue.NewNumber((a.Count > 1 ? Num(a[1]) : 0) / Physics.PhysicsWorld.PxPerMeter)));
		lua.Register("PhysicsPosToGamePos", (ctx, a) => DynValue.NewTuple(DynValue.NewNumber(Num(a[0]) * Physics.PhysicsWorld.PxPerMeter),
			DynValue.NewNumber((a.Count > 1 ? Num(a[1]) : 0) * Physics.PhysicsWorld.PxPerMeter)));
		lua.Register("GameVecToPhysicsVec", (ctx, a) => DynValue.NewTuple(DynValue.NewNumber(Num(a[0]) / Physics.BodyCellRule.PxPerUnit), DynValue.NewNumber(Num(a[1]) / Physics.BodyCellRule.PxPerUnit)));
		lua.Register("PhysicsVecToGameVec", (ctx, a) => DynValue.NewTuple(DynValue.NewNumber(Num(a[0]) * Physics.BodyCellRule.PxPerUnit), DynValue.NewNumber(Num(a[1]) * Physics.BodyCellRule.PxPerUnit)));
		lua.Register("EntityLoadEndGameItem", (ctx, a) => DynValue.NewNumber(0));

		ILuaPostFxHost PostFxHost() => lua.Phase == LuaPhase.Gameplay ? W() as ILuaPostFxHost : null;
		RegisterPostFx(lua.Register, PostFxHost);
		LuaPostFxImages.Register(script, () => PostFxHost()?.LuaImages, lua.Vfs, allowCreate: false);
		lua.Register("EntityRefreshSprite", (ctx, a) => {
			NoitaComponent component = W().GetComponentForQuery(Id(a, 1));
			if (component?.Entity == W().GetForQuery(Id(a, 0)) && component is IRefreshableSprite sprite)
				sprite.RefreshSprite();
			return DynValue.Nil;
		});

		lua.Register("GameTriggerMusicEvent", (ctx, a) => {
			// The original accepts x and y but discards them before queuing the track.
			if (a.Count == 4 && Str(a, 0) is { Length: > 0 } eventPath)
				W().TriggerMusicEvent(eventPath, a[1].CastToBool());
			return DynValue.Nil;
		});
		lua.Register("GameTriggerMusicFadeOutAndDequeueAll", (ctx, a) => {
			if (a.Count <= 1) {
				float speed = a.Count == 0 ? 1f : a[0].Type is DataType.Number or DataType.String ? (float)Num(a[0]) : 0f;
				W().FadeOutAndDequeueMusic(speed);
			}
			return DynValue.Nil;
		});

		// ---- no-ops ----------------------------------------------------------------------------------------------
		foreach (string noop in new[] { "NOTE", "GameTriggerMusicCue" })
			lua.Register(noop, (ctx, a) => DynValue.Nil);
	}

	internal static void RegisterPostFx(Action<string, Func<ScriptExecutionContext, CallbackArguments, DynValue>> register,
		Func<ILuaPostFxHost> current)
	{
		register("GameSetPostFxParameter", (ctx, a) => {
			if (current() is { } host && PostFxKey(a, "GameSetPostFxParameter") is { } key && a.Count >= 5 &&
				PostFxNumber(a[1], out float x) && PostFxNumber(a[2], out float y) &&
				PostFxNumber(a[3], out float z) && PostFxNumber(a[4], out float w) && ValidPostFx(key, x, y, z, w))
				host.SetLuaPostFxValue(key, new Vector4(x, y, z, w));
			return DynValue.Nil;
		});
		register("GameUnsetPostFxParameter", (ctx, a) => {
			if (current() is { } host && PostFxKey(a, "GameUnsetPostFxParameter") is { } key)
				host.SetLuaPostFxValue(key, null);
			return DynValue.Nil;
		});
		register("GameSetPostFxTextureParameter", (ctx, a) => {
			if (current() is not { } host || a.Count < 4)
				return DynValue.Nil;
			LuaPostFxSampler? key = Str(a, 0) switch {
				"tex_noise" => LuaPostFxSampler.Noise,
				"tex_perlin_noise" => LuaPostFxSampler.Perlin,
				"tex_bg" => LuaPostFxSampler.Background,
				"tex_fg" => LuaPostFxSampler.Foreground,
				"tex_glow_unfiltered" => LuaPostFxSampler.UnfilteredGlow,
				"tex_lights" => LuaPostFxSampler.Lights,
				"tex_skylight" => LuaPostFxSampler.SkyLight,
				"tex_glow" => LuaPostFxSampler.Glow,
				"tex_fog" => LuaPostFxSampler.Fog,
				_ => null,
			};
			if (key == null)
				LuaHost.ReportMissingApi("GameSetPostFxTextureParameter (sampler)");
			else if (PostFxNumber(a[2], out float filter) && filter is >= 0 and <= 2 && filter == (int)filter &&
				PostFxNumber(a[3], out float wrap) && wrap is >= 0 and <= 4 && wrap == (int)wrap)
				host.SetLuaPostFxTexture(key.Value, Str(a, 1), (int)filter, (int)wrap, a.Count > 4 && a[4].CastToBool());
			return DynValue.Nil;
		});
	}

	private static LuaPostFxValue? PostFxKey(CallbackArguments args, string operation)
	{
		string name = args.Count > 0 && args[0].Type == DataType.String ? args[0].String : null;
		LuaPostFxValue? key = name switch {
			"color_grading" => LuaPostFxValue.Grade,
			"brightness_contrast_gamma" => LuaPostFxValue.Exposure,
			"additive_overlay_color" => LuaPostFxValue.PreExposureOverlay,
			"overlay_color" => LuaPostFxValue.Overlay,
			"overlay_color_blindness" => LuaPostFxValue.BlindnessOverlay,
			"sky_light_color" => LuaPostFxValue.SkyColor,
			_ => null,
		};
		if (key == null && !(operation == "GameUnsetPostFxParameter" && name is "tex_noise" or "tex_perlin_noise"))
			LuaHost.ReportMissingApi(operation + " (uniform)");
		return key;
	}

	private static bool PostFxNumber(DynValue arg, out float value)
	{
		double number = arg.CastToNumber() ?? double.NaN;
		value = (float)number;
		return float.IsFinite(value);
	}

	private static bool ValidPostFx(LuaPostFxValue key, float x, float y, float z, float w) => key switch {
		LuaPostFxValue.Exposure => x is >= -1 and <= 1 && y is >= 0 and <= 4 && z is >= .01f and <= 4,
		LuaPostFxValue.Grade or LuaPostFxValue.SkyColor => x is >= 0 and <= 4 && y is >= 0 and <= 4 && z is >= 0 and <= 4 && w is >= 0 and <= 1,
		_ => x is >= 0 and <= 1 && y is >= 0 and <= 1 && z is >= 0 and <= 1 && w is >= 0 and <= 1,
	};

	private static float Opt(CallbackArguments a, int i, float fallback) => a.Count > i && !a[i].IsNil() ? (float)Num(a[i]) : fallback;

	/// <summary>ProceduralRandomDistribution(f)(x, y, min, max, mean, sharpness, baseline): RandomDistribution on a state seeded by (x, y).</summary>
	private static double ProceduralDistribution(EntityWorld w, CallbackArguments a, bool integer)
	{
		double s = NoitaRandom.Seeded(Num(a[0]), Num(a[1]), w.Random.Seed);
		float min = (float)Num(a[2]), max = (float)Num(a[3]), mean = (float)Num(a[4]), sharp = Opt(a, 5, 1f), baseline = Opt(a, 6, 0.005f);
		if (integer) {
			int lo = (int)min, hi = (int)max;
			if (sharp == 0f)
				return NoitaRandom.Range(ref s, lo, hi);
			float x = NoitaRandom.Distribution(ref s, (float)((int)mean - lo) / (hi - lo), sharp, baseline);
			return (int)MathF.Round(x * (hi - lo), MidpointRounding.AwayFromZero) + lo;
		}
		if (sharp == 0f)
			return NoitaRandom.RangeF(ref s, min, max);
		return NoitaRandom.Distribution(ref s, (mean - min) / (max - min), sharp, baseline) * (max - min) + min;
	}

	private static DynValue StringTable(Script script, IEnumerable<string> items)
	{
		var t = new Table(script);
		int i = 1;
		foreach (string s in items ?? Enumerable.Empty<string>())
			t[i++] = s;
		return DynValue.NewTable(t);
	}

	private static string Herd(NoitaEntity e)
	{
		if (e == null)
			return "";
		NoitaEntity root = e.Root;
		return root.First("GenomeDataComponent")?.S("herd_id") is { Length: > 0 } h ? h : root.HasTag("player_unit") || root.HasTag("projectile_player") ? "player" : "monster";
	}

	private static IEnumerable<NoitaComponent> GameEffectComponents(NoitaEntity e) =>
		e.ComponentsOf("GameEffectComponent").Concat(e.Children.SelectMany(GameEffectComponents));

	private static NoitaComponent FindGameEffect(NoitaEntity e, string effect) =>
		e == null ? null : effect == "ON_FIRE" ? StatusDamageRules.FireHolder(e) :
			GameEffectComponents(e).FirstOrDefault(c => c.S("effect") == effect);

	private static int InventoryMainMaterial(EntityWorld w,NoitaEntity entity,bool ignoreBox2d)
	{
		// Native: strictly largest positive double count; the material table order breaks ties.
		if(entity?.First("MaterialInventoryComponent",includeDisabled:true) is not { } inventory || w.Materials==null ||
			!inventory.Objects.TryGetValue("count_per_material_type",out var bag))return 0;
		double highest=0;int best=0,id=0;
		foreach(var material in w.Materials.All) {
			if(bag.TryGetValue(material.Name,out var value)) {
				double count=Num(ToLua(value));
				if(count>highest && (id==0 || !ignoreBox2d || material.CellType!="solid")) {highest=count;best=id;}
			}
			id++;
		}
		return best;
	}

	private static int MaterialId(EntityWorld w, string name) =>
		w.Materials?.IndexOf(name) ?? -1;

	private static DynValue AddComponent(Script script, EntityWorld w, CallbackArguments a, bool typed)
	{
		NoitaEntity e = w.GetForQuery(Id(a, 0));
		if (e == null || w.Factory == null)
			return DynValue.NewNumber(0);
		string type = Str(a, 1);
		var attrs = new Dictionary<string, string>(StringComparer.Ordinal);
		var later = new List<(string, DynValue)>();
		if (a.Count > 2 && a[2].Type == DataType.Table) {
			foreach (TablePair kv in a[2].Table.Pairs) {
				string key = kv.Key.CastToString();
				if (key == null)
					continue;
				if (kv.Value.Type == DataType.Table) {
					later.Add((key, kv.Value));
					continue;
				}
				attrs[key] = kv.Value.Type switch {
					DataType.Boolean => kv.Value.Boolean ? "1" : "0",
					DataType.Number => kv.Value.Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
					_ => kv.Value.CastToString() ?? "",
				};
			}
		}
		NoitaComponent c = w.Factory.CreateComponent(type, attrs);
		foreach (var (key, table) in later) {
			// EntityAddComponent2 accepts vec2 fields as {x, y}
			var vals = table.Table.Values.Select(v => (float)Num(v)).ToArray();
			if (vals.Length >= 2)
				c.Set(key, new Vec2(vals[0], vals[1]));
		}
		c=w.AddAuthoredComponent(e,c);
		w.OnComponentAddedLive(c);
		return DynValue.NewNumber(c.Id);
	}

	private static Dictionary<string, string> _magic;

	/// <summary>Noita's design switches and constants (data/magic_numbers.xml), as the strings the scripts compare.</summary>
	internal static string MagicNumber(global::NoitaWorld.Core.Data.NoitaVfs vfs, string key)
	{
		if (_magic == null) {
			var m = new Dictionary<string, string>(StringComparer.Ordinal);
			try {
				foreach (var attr in EntityXml.ParseXml(vfs.ReadText("data/magic_numbers.xml")).Attributes())
					m[attr.Name.LocalName] = attr.Value;
			}
			catch (Exception e) when (e is System.IO.IOException or System.Xml.XmlException) {
			}
			_magic = m;
		}
		return key != null && _magic.TryGetValue(key, out string v) ? v : "";
	}

	/// <summary>
	/// GameGetPotionColorUint: the colour of the potion's main material (the most of its MaterialInventoryComponent's
	/// count_per_material_type; white without one) at full alpha, scaled down so that no channel is above
	/// RENDER_POTION_PARTICLE_MAX_COLOR_COMPONENT (0.65, alpha scaled with them); 0xAABBGGRR, red in the low byte as
	/// Noita keeps its colours (a particle emitter's color takes it as it is).
	/// </summary>
	internal static uint PotionColor(EntityWorld world, NoitaEntity potion)
	{
		uint rgba = PotionMaterialColor(world, potion);
		uint c = (rgba & 0xFF00FF00u) | (rgba & 255) << 16 | (rgba >> 16 & 255);
		float r = (c >> 16 & 0xFF) / 255f, g = (c >> 8 & 0xFF) / 255f, b = (c & 0xFF) / 255f, alpha = (c >> 24) / 255f;
		const float Max = 0.65f;
		float top = Math.Max(r, Math.Max(g, b));
		if (top > Max) {
			float k = top / Max;
			r /= k; g /= k; b /= k; alpha /= k;
		}
		return (uint)(alpha * 255) << 24 | (uint)(b * 255) << 16 | (uint)(g * 255) << 8 | (uint)(r * 255);
	}

	/// <summary>Noita's full-strength body colour, in packed RGBA; potion particle API applies its own cap.</summary>
	public static uint PotionMaterialColor(EntityWorld world, NoitaEntity potion)
	{
		uint c = 0xFFFFFFFF;
		string main = null;
		float most = 0;
		var inv = potion?.First("MaterialInventoryComponent", includeDisabled: true);
		if (inv != null && inv.Objects.TryGetValue("count_per_material_type", out var counts))
			foreach (var (m, n) in counts)
				if (NoitaComponent.ToFloat(n) is var amount && amount > most) {
					most = amount;
					main = m;
				}
		if (main != null && world.Materials?[main] is { } info)
			c = info.Color | 0xFF000000;
		if ((c != 0xFFFFFFFF || inv == null) && potion?.First("PotionComponent", includeDisabled: true) is { } component &&
			component.S("custom_color_material") is { Length: > 0 } custom) {
			var overrideColor = world.Materials?[custom];
			if (overrideColor == null && int.TryParse(custom, out int id) && id > 0) overrideColor = world.Materials?.All.ElementAtOrDefault(id);
			if (overrideColor != null) c = overrideColor.Color | 0xFF000000;
		}
		return (c & 0xFF00FF00u) | (c & 255) << 16 | (c >> 16 & 255);
	}
}
