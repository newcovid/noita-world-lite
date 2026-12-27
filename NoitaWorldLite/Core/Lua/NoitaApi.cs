using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MoonSharp.Interpreter;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Lua;

/// <summary>
/// The Noita engine Lua API (see Noita/tools_modding/lua_api_documentation.txt), implemented over a <see cref="EntityWorld"/>.
/// Functions not registered here fall through to <see cref="LuaHost"/>'s recording stub.
/// </summary>
public static partial class NoitaApi
{
	private const float MaxLuaCoordinate = 1e7f / WorldScale.WorldPixelsPerNoitaPixel;
	private const float MaxLuaScale = 1e5f;

	private static bool ValidCoordinate(float value) => float.IsFinite(value) && MathF.Abs(value) <= MaxLuaCoordinate;
	private static float? ValidOptionalCoordinate(float? value) => value is float v && !ValidCoordinate(v) ? null : value;
	private static float? ValidOptionalScale(float? value) => value is float v && (!float.IsFinite(v) || MathF.Abs(v) > MaxLuaScale) ? null : value;

	public static void Register(LuaHost lua, Func<EntityWorld> worldAccessor)
	{
		if (lua.PredictionWorld is { } bound) {
			if (worldAccessor() != bound) throw new InvalidOperationException("Lua cast world mismatch");
			worldAccessor = () => bound;
		}
		Script script = lua.Script;
		EntityWorld W()
		{
			if (lua.TrackPurity)
				lua.ImpureAccess = true;
			return worldAccessor();
		}

		// ---- frame, randomness, globals, flags -----------------------------------------------------------------
		lua.Register("GameGetFrameNum", (ctx, a) => DynValue.NewNumber(W().ScriptFrame));
		lua.Register("SetRandomSeed", (ctx, a) => {
			var w=W();
			w.Random.SetSeed(a.Count > 0 ? Num(a[0]) : 0, a.Count > 1 ? Num(a[1]) : 0);
			w.EndLuaRandom();
			return DynValue.Nil;
		});
		// The native pass reads integer bounds through lua_tointeger, which rounds ties to even.
		lua.Register("Random", (ctx, a) => {
			var w = W();
			using var access = w.UseLuaRandom();
			var r = w.Random;
			return a.Count switch {
				0 => DynValue.NewNumber(r.Next()),
				1 => DynValue.NewNumber(r.Next(0, NativeLuaInteger(Num(a[0])))),
				_ => DynValue.NewNumber(r.Next(NativeLuaInteger(Num(a[0])), NativeLuaInteger(Num(a[1])))),
			};
		});
		lua.Register("Randomf", (ctx, a) => {
			var w = W();
			using var access = w.UseLuaRandom();
			var r = w.Random;
			return a.Count switch {
				0 => DynValue.NewNumber(r.Next()),
				1 => DynValue.NewNumber(r.NextRange(0, (float)Num(a[0]))),
				_ => DynValue.NewNumber(r.NextRange((float)Num(a[0]), (float)Num(a[1]))),
			};
		});
		lua.Register("ProceduralRandom", (ctx, a) => ProceduralRandom(a, W().Random.Seed, threeArgs: Kind.Int, fourArgs: Kind.Float));
		lua.Register("ProceduralRandomf", (ctx, a) => ProceduralRandom(a, W().Random.Seed, threeArgs: Kind.Float, fourArgs: Kind.Float));
		lua.Register("ProceduralRandomi", (ctx, a) => ProceduralRandom(a, W().Random.Seed, threeArgs: Kind.Int, fourArgs: Kind.Int));
		lua.Register("GlobalsGetValue", (ctx, a) => {
			string key = Str(a, 0);
			return DynValue.NewString(W().ReadGlobal(key) ?? Str(a, 1));
		});
		lua.Register("GlobalsSetValue", (ctx, a) => {
			W().WriteGlobal(Str(a, 0), Str(a, 1));
			return DynValue.Nil;
		});
		lua.Register("HasFlagPersistent", (ctx, a) => DynValue.NewBoolean(W().HasFlagPersistent(Str(a, 0))));
		lua.Register("GameHasFlagRun", (ctx, a) => DynValue.NewBoolean(W().HasRunFlag(Str(a, 0))));
		lua.Register("GameAddFlagRun", (ctx, a) => {
			W().WriteRunFlag(Str(a, 0), true);
			return DynValue.Nil;
		});
		lua.Register("GameRemoveFlagRun", (ctx, a) => {
			W().WriteRunFlag(Str(a, 0), false);
			return DynValue.Nil;
		});
		lua.Register("GamePrint", (ctx, a) => {
			W().Print(Str(a, 0));
			return DynValue.Nil;
		});
		lua.Register("GamePrintImportant", (ctx, a) => {
			W().PrintImportant(Str(a, 0), Str(a, 1), Str(a, 2));
			return DynValue.Nil;
		});
		lua.Register("GameRegenItemActionsInPlayer", (ctx, a) => {
			var world = W();
			world.RefreshPlayerSpells(world.GetForQuery(Id(a, 0)));
			return DynValue.Nil;
		});

		// ---- entities --------------------------------------------------------------------------------------------
		lua.Register("GetUpdatedEntityID", (ctx, a) => DynValue.NewNumber(W().UpdatedEntity?.Id ?? 0));
		lua.Register("GetUpdatedComponentID", (ctx, a) => DynValue.NewNumber(W().UpdatedComponent?.Id ?? 0));
		lua.Register("EntityGetIsAlive", (ctx, a) => DynValue.NewBoolean(W().LuaPoseTarget(Id(a, 0)) != null));
		lua.Register("EntityGetTransform", (ctx, a) => {
			var world = W();
			NoitaEntity e = world.LuaPoseTarget(Id(a, 0));
			if (e == null)
				return DynValue.Nil;
			var (x, y, rotation, sx, sy) = world.ReadLuaTransform(e);
			return DynValue.NewTuple(DynValue.NewNumber(x), DynValue.NewNumber(y), DynValue.NewNumber(MathF.Atan2(MathF.Sin(rotation), MathF.Cos(rotation))),
				DynValue.NewNumber(sx), DynValue.NewNumber(sy));
		});
		lua.Register("EntitySetTransform", (ctx, a) => {
			var world = W();
			if (a.Count >= 2 && world.GetForQuery(Id(a, 0)) is { } e) {
				float rawX = (float)Num(a[1]);
				bool validX = ValidCoordinate(rawX);
				float? y = ValidOptionalCoordinate(Value(2));
				float? rotation = Value(3);
				// Coincident glue anchors have zero width and no angle. Keep the last orientation.
				if (rotation is float angle)
					rotation = float.IsFinite(angle) ? (MathF.Abs(angle) <= 1e4f ? angle : MathF.Atan2(MathF.Sin(angle), MathF.Cos(angle))) : null;
				float? scaleX = ValidOptionalScale(Value(4));
				float? scaleY = ValidOptionalScale(Value(5));
				if (validX || y.HasValue || rotation.HasValue || scaleX.HasValue || scaleY.HasValue)
					world.SetLuaTransform(e, validX ? rawX : world.ReadLuaTransform(e).X, y, rotation, scaleX, scaleY, apply: false);
			}
			return DynValue.Nil;
			float? Value(int i) => a.Count > i ? (float)Num(a[i]) : null;
		});
		lua.Register("EntityApplyTransform", (ctx, a) => {
			var world = W();
			if (a.Count >= 2 && world.LuaTransformTarget(Id(a, 0)) is { } e) {
				float rawX = (float)Num(a[1]);
				bool validX = ValidCoordinate(rawX);
				float? y = a.Count > 2 ? ValidOptionalCoordinate((float)Num(a[2])) : null;
				if (validX || y.HasValue)
					world.SetLuaTransform(e, validX ? rawX : world.ReadLuaTransform(e).X, y, null, null, null, apply: true);
			}
			return DynValue.Nil;
		});
		lua.Register("EntityGetName", (ctx, a) => DynValue.NewString(W().GetForQuery(Id(a, 0), "@node")?.Name ?? ""));
		lua.Register("EntitySetName", (ctx, a) => {
			if (W().GetForQuery(Id(a, 0)) is { } e)
				e.Name = Str(a, 1);
			return DynValue.Nil;
		});
		lua.Register("EntityGetFilename", (ctx, a) => DynValue.NewString(W().GetForQuery(Id(a, 0),"@node")?.FilePath ?? ""));
		lua.Register("EntityHasTag", (ctx, a) => DynValue.NewBoolean(W().GetForQuery(Id(a, 0),"@node")?.HasTag(Str(a, 1)) ?? false));
		lua.Register("EntityAddTag", (ctx, a) => {
			W().GetForQuery(Id(a, 0))?.Tags.Add(Str(a, 1));
			return DynValue.Nil;
		});
		lua.Register("EntityRemoveTag", (ctx, a) => {
			W().GetForQuery(Id(a, 0))?.Tags.Remove(Str(a, 1));
			return DynValue.Nil;
		});
		lua.Register("EntityGetTags", (ctx, a) => {
			NoitaEntity e = W().GetForQuery(Id(a, 0),"@node");
			return e == null ? DynValue.Nil : DynValue.NewString(string.Join(",", e.Tags));
		});
		lua.Register("EntityGetWithTag", (ctx, a) => {
			var t = new Table(script);
			int idx = 1;
			foreach (NoitaEntity e in W().WithTag(Str(a, 0)))
				if (!e.Wreck) t[idx++] = e.Id;
			return DynValue.NewTable(t);
		});
		lua.Register("EntityGetInRadiusWithTag", (ctx, a) => {
			var t = new Table(script);
			float x = (float)Num(a[0]), y = (float)Num(a[1]), r = (float)Num(a[2]);
			if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(r) || r < 0f)
				return DynValue.NewTable(t);
			int idx = 1;
			foreach (NoitaEntity e in W().InRadiusWithTag(x, y, r, Str(a, 3)))
				if (!e.Wreck) t[idx++] = e.Id;
			return DynValue.NewTable(t);
		});
		lua.Register("EntityGetInRadius", (ctx, a) => {
			float x = (float)Num(a[0]), y = (float)Num(a[1]), r = (float)Num(a[2]);
			var t = new Table(script);
			if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(r) || r < 0f)
				return DynValue.NewTable(t);
			float r2 = r * r;
			int idx = 1;
			foreach (NoitaEntity e in W().Entities)
				if (e.Alive && !e.Wreck && (e.X - x) * (e.X - x) + (e.Y - y) * (e.Y - y) <= r2)
					t[idx++] = e.Id;
			return DynValue.NewTable(t);
		});
		lua.Register("EntityGetClosestWithTag", (ctx, a) => {
			float x = (float)Num(a[0]), y = (float)Num(a[1]);
			if (!float.IsFinite(x) || !float.IsFinite(y))
				return DynValue.NewNumber(0);
			NoitaEntity best = null;
			float bestDist2 = float.PositiveInfinity;
			foreach (NoitaEntity e in W().WithTag(Str(a, 2))) {
				if (e.Wreck) continue;
				float d2 = (e.X - x) * (e.X - x) + (e.Y - y) * (e.Y - y);
				if (best == null || d2 < bestDist2) {
					bestDist2 = d2;
					best = e;
				}
			}
			return DynValue.NewNumber(best?.Id ?? 0);
		});
		lua.Register("EntityGetParent", (ctx, a) => DynValue.NewNumber(W().GetForQuery(Id(a, 0),"@node")?.Parent?.Id ?? 0));
		lua.Register("EntityGetRootEntity", (ctx, a) => DynValue.NewNumber(W().GetForQuery(Id(a, 0),"@node")?.Root.Id ?? 0));
		lua.Register("EntityGetAllChildren", (ctx, a) => {
			NoitaEntity e = W().GetForQuery(Id(a, 0),"@node");
			if (e == null || !e.HasChildren)
				return DynValue.Nil;
			string tag = a.Count > 1 && a[1].Type == DataType.String ? a[1].String : "";
			Table t = null;
			int idx = 1;
			foreach (NoitaEntity c in e.Children)
				if (c.Alive && (tag.Length == 0 || c.HasTag(tag)))
					(t ??= new Table(script))[idx++] = c.Id;
			return t == null ? DynValue.Nil : DynValue.NewTable(t);
		});
		lua.Register("EntityAddChild", (ctx, a) => {
			NoitaEntity parent = W().GetForQuery(Id(a, 0)), child = W().GetForQuery(Id(a, 1));
			if (parent != null && child != null)
				parent.AddChild(child);
			return DynValue.Nil;
		});
		lua.Register("EntityRemoveFromParent", (ctx, a) => {
			NoitaEntity e = W().GetForQuery(Id(a, 0));
			if (e?.Parent != null) {
				NoitaEntity oldParent = e.Parent;
				NoitaEntity oldRoot = oldParent.Root;
				if (oldParent.HasChildren)
					oldParent.Children.Remove(e);
				e.Parent = null;
				oldParent.NotifyHitboxDirty();
				if (oldRoot != oldParent)
					oldRoot.NotifyHitboxDirty();
				e.NotifyHitboxDirty();
			}
			return DynValue.Nil;
		});
		lua.Register("EntityKill", (ctx, a) => {
			var world = W();
			world.RequestLuaRemoval(world.GetForQuery(Id(a, 0)));
			return DynValue.Nil;
		});
		lua.Register("EntityLoad", (ctx, a) => {
			EntityWorld world = W();
			NoitaEntity caller = world.UpdatedEntity;
			string file = Str(a, 0);
			NoitaEntity e = world.Load(file, LoadCoordinate(a, 1), LoadCoordinate(a, 2));
			world.EntityLoadedByLua(caller, file, e);
			return DynValue.NewNumber(e?.Id ?? 0);
		});
		lua.Register("EntityLoadCameraBound", (ctx, a) => {
			W().LoadCameraBound(Str(a, 0), LoadCoordinate(a, 1), LoadCoordinate(a, 2));
			return DynValue.Nil;
		});
		// an empty entity (pickup scripts make the UI icon of an essence or perk with it and hang it on the player)
		lua.Register("EntityCreateNew", (ctx, a) => {
			var world=W(); var created=new NoitaEntity { Name=a.Count>0 ? Str(a,0) : "" };
			world.RegisterAuthored(created); world.FinishScriptBirth(created);
			return DynValue.NewNumber(created.Id);
		});
		// no daily runs in this port: an orb found before gives a heart for that reason only
		lua.Register("GameIsDailyRunOrDailyPracticeRun", (ctx, a) => DynValue.False);
		lua.Register("EntityInflictDamage", (ctx, a) => {
			// impulse_x, impulse_y, entity_who_is_responsible, world_pos_x, world_pos_y (both 0: the entity's position)
			float damage = (float)Num(a[1]);
			if (!float.IsFinite(damage))
				return DynValue.Nil;
			float? x = a.Count > 8 && float.IsFinite((float)Num(a[8])) ? (float)Num(a[8]) : null;
			float? y = a.Count > 9 && float.IsFinite((float)Num(a[9])) ? (float)Num(a[9]) : null;
			if (x == 0 && y == 0)
				x = y = null;
			float impulseX = a.Count > 5 ? FiniteFloat(Num(a[5])) : 0f;
			float impulseY = a.Count > 6 ? FiniteFloat(Num(a[6])) : 0f;
			W().InflictDamageWithFx(W().Get(Id(a, 0)), damage, Str(a, 2), Str(a, 3), Str(a, 4), a.Count > 7 ? W().Get(Id(a, 7)) : null,
				impulseX, impulseY, x, y);
			return DynValue.Nil;
		});

		// ---- components ------------------------------------------------------------------------------------------
		lua.Register("EntityGetComponent", (ctx, a) => ComponentList(script, W(), a, includeDisabled: false));
		lua.Register("EntityGetComponentIncludingDisabled", (ctx, a) => ComponentList(script, W(), a, includeDisabled: true));
		lua.Register("EntityGetFirstComponent", (ctx, a) => FirstComponent(W(), a, includeDisabled: false));
		lua.Register("EntityGetFirstComponentIncludingDisabled", (ctx, a) => FirstComponent(W(), a, includeDisabled: true));
		lua.Register("EntityGetAllComponents", (ctx, a) => {
			NoitaEntity e = W().GetForQuery(Id(a, 0));
			if (e == null) return DynValue.Nil;
			var t = new Table(script);
			int idx = 1;
			foreach (NoitaComponent c in e.Components)
				t[idx++] = c.Id;
			return DynValue.NewTable(t);
		});
		lua.Register("ComponentGetValue2", (ctx, a) => ToLua(ReadField(W(),a)));
		lua.Register("ComponentSetValue2", (ctx, a) => {
			SetField(W(), a, legacy: false);
			return DynValue.Nil;
		});
		lua.Register("ComponentGetValue", (ctx, a) => {
			object v = ReadField(W(),a);
			return v == null ? DynValue.Nil : DynValue.NewString(ToStringValue(v));
		});
		lua.Register("ComponentGetValueInt", (ctx, a) => DynValue.NewNumber(Math.Truncate(Num(ToLua(ReadField(W(),a))))));
		lua.Register("ComponentGetValueFloat", (ctx, a) => DynValue.NewNumber(Num(ToLua(ReadField(W(),a)))));
		lua.Register("ComponentGetValueBool", (ctx, a) => DynValue.NewBoolean(NoitaComponent.ToBool(ReadField(W(),a))));
		lua.Register("ComponentSetValue", (ctx, a) => {
			SetField(W(), a, legacy: true);
			return DynValue.Nil;
		});
		// The installed Lua API documentation aliases these legacy LensValue accessors to component value access.
		script.Globals["ComponentGetMetaCustom"] = script.Globals.Get("ComponentGetValue");
		script.Globals["ComponentSetMetaCustom"] = script.Globals.Get("ComponentSetValue");
		lua.Register("ComponentGetValueVector2", (ctx, a) => {
			object v = ReadField(W(),a);
			Vec2 p = v is Vec2 vv ? vv : default;
			return DynValue.NewTuple(DynValue.NewNumber(p.X), DynValue.NewNumber(p.Y));
		});
		lua.Register("ComponentSetValueVector2", (ctx, a) => {
			var world = W();
			if (world.GetComponentForQuery(Id(a, 0)) is { } component) {
				string field = Str(a, 1);
				Vec2 current = component.Get(field) is Vec2 existing ? existing : default;
				float x = (float)Num(a[2]), y = (float)Num(a[3]);
				world.SetScriptVector(component, field, new Vec2(float.IsFinite(x) ? x : current.X, float.IsFinite(y) ? y : current.Y));
			}
			return DynValue.Nil;
		});
		lua.Register("ComponentObjectGetValue2", (ctx, a) => {
			var component = W().GetComponentForQuery(Id(a, 0),Str(a, 1)+"."+Str(a, 2));
			string group = Str(a, 1), field = Str(a, 2);
			// The native projectile damage vector contains floats and zero-initializes omitted members.
			if (component?.TypeName == "ProjectileComponent" && group == "damage_by_type") return DynValue.NewNumber(component.OF(group, field));
			if (component?.TypeName == "DamageModelComponent" && group == "damage_multipliers" && Array.IndexOf(DamageModelRules.Types, field) >= 0)
				return DynValue.NewNumber(component.OF(group, field, 1));
			if (component != null && ConfigObjectDefaults.TryFloat(component.TypeName, group, field, out float fallback))
				return DynValue.NewNumber(component.OF(group, field, fallback));
			return ToLua(component?.GetObjectField(group, field));
		});
		lua.Register("ComponentObjectGetValue", (ctx, a) => {
			object v = ObjectValue(W().GetComponentForQuery(Id(a, 0),Str(a, 1)+"."+Str(a, 2)), Str(a, 1), Str(a, 2));
			return v == null ? DynValue.Nil : DynValue.NewString(ToStringValue(v));
		});
		lua.Register("ComponentObjectSetValue2", (ctx, a) => {
			NoitaComponent c = W().GetComponentForQuery(Id(a, 0));
			if (c == null) return DynValue.Nil;
			string group = Str(a, 1), field = Str(a, 2);
			object current = ObjectValue(c, group, field);
			if (ConfigObjectDefaults.IsLaserAudioSwitch(c.TypeName, group, field)) current = NoitaComponent.ToBool(current);
			c.SetObjectField(group, field, FromLua(a, 3, current));
			return DynValue.Nil;
		});
		lua.Register("ComponentObjectSetValue", (ctx, a) => {
			NoitaComponent c = W().GetComponentForQuery(Id(a, 0));
			c?.SetObjectField(Str(a, 1), Str(a, 2), Coerce(Str(a, 3), ObjectValue(c, Str(a, 1), Str(a, 2))));
			return DynValue.Nil;
		});
		lua.Register("ComponentGetIsEnabled", (ctx, a) => DynValue.NewBoolean(W().GetComponentForQuery(Id(a, 0),"@header")?.Enabled ?? false));
		lua.Register("EntitySetComponentIsEnabled", (ctx, a) => {
			NoitaComponent c = W().GetComponentForQuery(Id(a, 1));
			if (c != null)
				c.Enabled = a.Count > 2 && a[2].CastToBool();
			return DynValue.Nil;
		});
		lua.Register("EntitySetComponentsWithTagEnabled", (ctx, a) => {
			NoitaEntity e = W().GetForQuery(Id(a, 0));
			if (e != null)
				foreach (NoitaComponent c in e.Components.Where(c => c.Tags.Contains(Str(a, 1))))
					c.Enabled = a.Count > 2 && a[2].CastToBool();
			return DynValue.Nil;
		});
		lua.Register("ComponentHasTag", (ctx, a) => DynValue.NewBoolean(W().GetComponentForQuery(Id(a, 0),"@header")?.Tags.Contains(Str(a, 1)) ?? false));
		lua.Register("ComponentAddTag", (ctx, a) => { W().GetComponentForQuery(Id(a, 0))?.Tags.Add(Str(a, 1)); return DynValue.Nil; });
		lua.Register("ComponentRemoveTag", (ctx, a) => { W().GetComponentForQuery(Id(a, 0))?.Tags.Remove(Str(a, 1)); return DynValue.Nil; });
		lua.Register("ComponentGetTags", (ctx, a) => W().GetComponentForQuery(Id(a, 0),"@header") is { } c
			? DynValue.NewString(string.Join(",", c.Tags)) : DynValue.Nil);
		RegisterMore(lua, worldAccessor);

		lua.Register("EntityRemoveComponent", (ctx, a) => {
			if (W().GetComponentForQuery(Id(a, 1)) is { } c)
				W().RemoveComponent(c);
			return DynValue.Nil;
		});
	}

	// ---- value conversion ------------------------------------------------------------------------------------------

	private static object ReadField(EntityWorld world, CallbackArguments args)
	{
		string field=Str(args,1);
		var c=world.GetComponentForQuery(Id(args,0),field);
		return c==null ? null : world.ScriptClockField(c,field,DamageCallbackHealth.Read(c, field),write:false);
	}

	private static void SetField(EntityWorld world, CallbackArguments args, bool legacy)
	{
		if (world.GetComponentForQuery(Id(args, 0)) is not { } component) return;
		string field = Str(args, 1);
		object current = component.Get(field);
		object value = legacy ? Coerce(Str(args, 2), current) : FromLua(args, 2, current);
		component.Set(field, world.ScriptClockField(component, field, value, write: true));
		DamageCallbackHealth.Written(component, field);
	}

	private static int LoadCoordinate(CallbackArguments args, int index)
	{
		double coordinate = index < args.Count ? args[index].CastToNumber() ?? 0 : 0;
		if (!double.IsFinite(coordinate)) return 0;
		if (Math.Abs(coordinate) > MaxLuaCoordinate) return Math.Sign(coordinate) * (int)MaxLuaCoordinate;
		// The native passes call the installed 32-bit lua_tointeger before converting to float.
		return NativeLuaInteger(coordinate);
	}

	// The installed conversion rounds ties to even and returns the low word, including across the signed boundary.
	private static int NativeLuaInteger(double value) => unchecked((int)BitConverter.DoubleToInt64Bits(value + 6755399441055744d));

	public static double Num(DynValue v) => v.Type switch {
		DataType.Number => v.Number,
		DataType.Boolean => v.Boolean ? 1 : 0,
		DataType.String when double.TryParse(v.String, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) => d,
		_ => 0,
	};

	private static int FiniteInt(double d) => !double.IsFinite(d) ? 0 : d >= int.MaxValue ? int.MaxValue : d <= int.MinValue ? int.MinValue : (int)d;
	private static uint FiniteUInt(double d) => !double.IsFinite(d) || d <= 0d ? 0u : d >= uint.MaxValue ? uint.MaxValue : (uint)d;
	private static float FiniteFloat(double d, float fallback = 0f) => float.IsFinite((float)d) ? (float)d : fallback;

	public static int Id(CallbackArguments a, int i) => a.Count > i ? FiniteInt(Num(a[i])) : 0;

	public static string Str(CallbackArguments a, int i) => a.Count > i && !a[i].IsNil()
		? a[i].Type == DataType.Number ? a[i].Number.ToString(CultureInfo.InvariantCulture) : a[i].CastToString() ?? ""
		: "";

	public static DynValue IdTable(Script script, IEnumerable<int> ids)
	{
		var t = new Table(script);
		int i = 1;
		foreach (int id in ids)
			t[i++] = id;
		return DynValue.NewTable(t);
	}

	public static DynValue ToLua(object v) => v switch {
		null => DynValue.Nil,
		bool b => DynValue.NewBoolean(b),
		string s => DynValue.NewString(s),
		Vec2 p => DynValue.NewTuple(DynValue.NewNumber(p.X), DynValue.NewNumber(p.Y)),
		float or double or int or long or uint => DynValue.NewNumber(Convert.ToDouble(v, CultureInfo.InvariantCulture)),
		_ => DynValue.NewString(v.ToString()),
	};

	/// <summary>Converts Lua argument(s) starting at <paramref name="i"/> to a field value, keeping the field's current type.</summary>
	public static object FromLua(CallbackArguments a, int i, object current)
	{
		if (a.Count <= i)
			return current;
		DynValue v = a[i];
		return current switch {
			Vec2 prev => new Vec2(FiniteFloat(Num(v), prev.X), a.Count > i + 1 ? FiniteFloat(Num(a[i + 1]), prev.Y) : 0f),
			bool => v.Type == DataType.Boolean ? v.Boolean : Num(v) != 0,
			int => BoxInt(FiniteInt(Num(v))),
			uint => FiniteUInt(Num(v)),
			float => BoxFloat((float)Num(v)),
			double => Num(v),
			string => v.Type == DataType.String ? v.String : Str(a, i),
			_ => v.Type switch {
				DataType.Boolean => v.Boolean ? BoxedTrue : BoxedFalse,
				DataType.Number => a.Count > i + 1 && a[i + 1].Type == DataType.Number
					? new Vec2(FiniteFloat(v.Number), FiniteFloat(a[i + 1].Number))
					: BoxFloat((float)v.Number),
				_ => Str(a, i),
			},
		};
	}

	private static readonly object BoxedTrue = true, BoxedFalse = false;
	private static readonly object BoxedZeroInt = 0, BoxedOneInt = 1, BoxedMinusOneInt = -1;
	private static readonly object BoxedZeroFloat = 0f, BoxedOneFloat = 1f, BoxedMinusOneFloat = -1f;
	private static object BoxInt(int v) => v switch { 0 => BoxedZeroInt, 1 => BoxedOneInt, -1 => BoxedMinusOneInt, _ => v };
	private static object BoxFloat(float v) => v == 0f && !float.IsNegative(v) ? BoxedZeroFloat : v == 1f ? BoxedOneFloat : v == -1f ? BoxedMinusOneFloat : v;

	public static object Coerce(string s, object current) => current switch {
		bool => (s == "1" || s.Equals("true", StringComparison.OrdinalIgnoreCase)) ? BoxedTrue : BoxedFalse,
		int => BoxInt(int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i) ? i : FiniteInt(NoitaComponent.ToFloat(s))),
		uint => FiniteUInt(NoitaComponent.ToFloat(s)),
		float => BoxFloat(NoitaComponent.ToFloat(s)),
		double => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : 0d,
		Vec2 => ParseVec2(s),
		_ => s,
	};

	public static Vec2 ParseVec2(string s)
	{
		if (string.IsNullOrEmpty(s))
			return default;
		ReadOnlySpan<char> span = s.AsSpan();
		int i = 0;
		while (i < span.Length && (span[i] == ',' || span[i] == ' ')) i++;
		int s0 = i;
		while (i < span.Length && span[i] != ',' && span[i] != ' ') i++;
		float x = i > s0 && float.TryParse(span.Slice(s0, i - s0), NumberStyles.Float, CultureInfo.InvariantCulture, out float px) && float.IsFinite(px) ? px : 0f;
		while (i < span.Length && (span[i] == ',' || span[i] == ' ')) i++;
		int s1 = i;
		while (i < span.Length && span[i] != ',' && span[i] != ' ') i++;
		float y = i > s1 && float.TryParse(span.Slice(s1, i - s1), NumberStyles.Float, CultureInfo.InvariantCulture, out float py) && float.IsFinite(py) ? py : 0f;
		return new Vec2(x, y);
	}

	public static string ToStringValue(object v) => v switch {
		bool b => b ? "1" : "0",
		float f => f.ToString(CultureInfo.InvariantCulture),
		double d => d.ToString(CultureInfo.InvariantCulture),
		_ => Convert.ToString(v, CultureInfo.InvariantCulture),
	};

	private static DynValue ComponentList(Script script, EntityWorld w, CallbackArguments a, bool includeDisabled)
	{
		string type = Str(a, 1);
		NoitaEntity e = w.GetForQuery(Id(a, 0), type);
		if (e == null)
			return DynValue.Nil;
		string tag = a.Count > 2 && a[2].Type == DataType.String && a[2].String.Length > 0 ? a[2].String : null;
		Table t = null;
		int idx = 1;
		foreach (NoitaComponent c in e.ComponentsOf(type, includeDisabled, tag))
			(t ??= new Table(script))[idx++] = c.Id;
		return t == null ? DynValue.Nil : DynValue.NewTable(t);
	}

	private static DynValue FirstComponent(EntityWorld w, CallbackArguments a, bool includeDisabled)
	{
		NoitaEntity e = w.GetForQuery(Id(a, 0),Str(a, 1));
		string tag = a.Count > 2 && a[2].Type == DataType.String && a[2].String.Length > 0 ? a[2].String : null;
		NoitaComponent c = e?.First(Str(a, 1), includeDisabled, tag);
		return c == null ? DynValue.Nil : DynValue.NewNumber(c.Id);
	}

	private enum Kind { Int, Float }

	private static object ObjectValue(NoitaComponent component, string group, string field)
	{
		object value = component?.GetObjectField(group, field);
		// ConfigDamagesByType is initialized to one on DamageModel (zero on Projectile). XML omits neutral resistances,
		// but native perk callbacks still read and multiply those members through both ComponentObjectGetValue APIs.
		if (value == null && component?.TypeName == "DamageModelComponent" && group == "damage_multipliers" &&
			Array.IndexOf(DamageModelRules.Types, field) >= 0) return BoxedOneFloat;
		if (value == null && component?.TypeName == "ProjectileComponent" && group == "damage_by_type" &&
			Array.IndexOf(DamageModelRules.Types, field) >= 0) return BoxedZeroFloat;
		if (value == null && component != null && ConfigObjectDefaults.TryFloat(component.TypeName, group, field, out float fallback))
			return BoxFloat(fallback);
		return value;
	}

	/// <summary>
	/// ProceduralRandom with two arguments gives the state's first number (double), with three an integer in [0, a],
	/// and with four a float in [a, b). ProceduralRandomf uses a float range with lower bound zero when only
	/// the upper bound is supplied. ProceduralRandomi uses inclusive integer bounds [0, 1], [0, a], or [a, b].
	/// </summary>
	private static DynValue ProceduralRandom(CallbackArguments a, uint seed, Kind threeArgs, Kind fourArgs)
	{
		double x = a.Count > 0 ? Num(a[0]) : 0, y = a.Count > 1 ? Num(a[1]) : 0;
		if (a.Count >= 4 && fourArgs == Kind.Int)
			return DynValue.NewNumber(NoitaRandom.ProceduralInt(x, y, seed, (int)Num(a[2]), (int)Num(a[3])));
		if (a.Count >= 4 && fourArgs == Kind.Float)
			return DynValue.NewNumber(NoitaRandom.ProceduralRange(x, y, seed, (float)Num(a[2]), (float)Num(a[3])));
		if (a.Count == 3)
			return threeArgs == Kind.Int
				? DynValue.NewNumber(NoitaRandom.ProceduralInt(x, y, seed, 0, (int)Num(a[2])))
				: DynValue.NewNumber(NoitaRandom.ProceduralRange(x, y, seed, 0, (float)Num(a[2])));
		if (fourArgs == Kind.Int)
			return DynValue.NewNumber(NoitaRandom.ProceduralInt(x, y, seed, 0, 1));
		return DynValue.NewNumber(NoitaRandom.Procedural(x, y, seed));
	}
}
