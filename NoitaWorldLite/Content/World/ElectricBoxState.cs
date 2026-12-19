using System;
using System.Linq;
using Box2D.NetStandard.Dynamics.Bodies;
using Box2D.NetStandard.Numerics;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Entities;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.World;

internal static class ElectricBoxState
{
	private const string Token = "etLiveR3";
	private const int Version = 1;

	internal sealed record Saved(Guid Source, Guid World, float X, float Y, float Rotation, float PivotX, float PivotY, double BodyX, double BodyY,
		double Angle, double VX, double VY, double Spin, bool Awake, bool AllowSleep, double HP, long Age,
		int Phase, int Times, bool Done, bool Enabled, Rectangle Bounds)
	{
		internal TagCompound Tag() => new() {
			[Token] = Version, ["source"] = Source.ToString("D"), ["world"] = World.ToString("D"),
			["x"] = X, ["y"] = Y, ["rotation"] = Rotation, ["pivotX"] = PivotX, ["pivotY"] = PivotY,
			["bodyX"] = BodyX, ["bodyY"] = BodyY, ["angle"] = Angle, ["vx"] = VX, ["vy"] = VY, ["spin"] = Spin,
			["awake"] = Awake, ["sleep"] = AllowSleep, ["hp"] = HP, ["age"] = Age,
			["phase"] = Phase, ["times"] = Times, ["done"] = Done, ["enabled"] = Enabled,
			["left"] = Bounds.Left, ["top"] = Bounds.Top, ["width"] = Bounds.Width, ["height"] = Bounds.Height,
		};
	}

	internal static bool IsDormantBox(in NoitaSpawns.Stored call) => NoitaSpawns.IsStash(call) &&
		NoitaSpawns.Name(call.Function) == ElectricBoxSites.File && NoitaSpawns.HasCompletedElectricBox(call.Identity);

	internal static LuaScriptComponent Emitter(NoitaEntity entity)
	{
		var scripts = entity?.Components.OfType<LuaScriptComponent>().Where(c =>
			c.S("script_source_file") == ElectricBoxLive.Pulse && c.I("execute_every_n_frame") == 128 && !c.B("execute_on_added")).ToArray();
		return scripts is [var one] ? one : null;
	}

	internal static bool TryCapture(NoitaEntity entity, out NoitaSpawns.Stored call)
	{
		call = default;
		try { return TryCaptureCore(entity, out call); }
		catch (Exception error) when (error is not OutOfMemoryException) {
			call = default;
			return false;
		}
	}

	private static bool TryCaptureCore(NoitaEntity entity, out NoitaSpawns.Stored call)
	{
		call = default;
		var mortal = entity.First<MortalBehaviour>();
		var root = entity.First<PhysicsBodyBehaviour>();
		if (!ElectricBoxLive.Owns(entity) || root?.TypeName != "PhysicsBodyComponent" || root.OwnedBody is not { } body ||
			body.UserData != entity || ElectricBoxLive.FixtureShape(body) is not { Fixtures: 1 } shape ||
			mortal is not { Dead: false } || Emitter(entity) is not { } script || BodyKeep.Capture(entity, complete: true) is not { } fixture)
			return false;
		var p = body.GetPositionPrecise();
		var v = body.GetLinearVelocityPrecise();
		var tick = script.Progress;
		var bounds = RectangleOf(shape);
		var state = new Saved(entity.PersistentId, ElectricBoxLive.WorldIdentity, entity.X, entity.Y, entity.Rotation, root.ImagePivot.X, root.ImagePivot.Y, p.X, p.Y,
			body.GetAnglePrecise(), v.X, v.Y, body.GetAngularVelocity(), body.IsAwake(), body.IsSleepingAllowed(),
			mortal.PreciseHp, mortal.LivingAge, tick.Frame & 127, tick.Times, tick.Done, script.Enabled, bounds);
		if (!Valid(state)) return false;
		call = NoitaSpawns.StashCall(entity.FilePath, (int)entity.X, (int)entity.Y,
			body: fixture, stains: Stains.Capture(entity), identity: entity.PersistentId, prop: state.Tag());
		return true;
	}

	internal static bool TryRead(in NoitaSpawns.Stored call, out Saved state)
	{
		state = null;
		if (!IsDormantBox(call) || call.Done || NoitaSpawns.Name(call.Function) != ElectricBoxSites.File ||
			call.Body is not { } body || body.GetList<TagCompound>("parts") is not [var root] || root.GetInt("id") != -1 ||
			!body.GetBool("complete") || call.Prop is not { } t || t.GetInt(Token) != Version ||
			!Guid.TryParse(t.GetString("source"), out Guid source) || !Guid.TryParse(t.GetString("world"), out Guid world) ||
			!new[] { "x","y","rotation","pivotX","pivotY","bodyX","bodyY","angle","vx","vy","spin","awake","sleep","hp","age","phase","times","done","enabled",
				"left","top","width","height" }.All(t.ContainsKey))
			return false;
		Saved decoded = new(source, world, t.GetFloat("x"), t.GetFloat("y"), t.GetFloat("rotation"), t.GetFloat("pivotX"), t.GetFloat("pivotY"),
			t.GetDouble("bodyX"), t.GetDouble("bodyY"), t.GetDouble("angle"), t.GetDouble("vx"), t.GetDouble("vy"), t.GetDouble("spin"),
			t.GetBool("awake"), t.GetBool("sleep"), t.GetDouble("hp"), t.GetLong("age"), t.GetInt("phase"), t.GetInt("times"),
			t.GetBool("done"), t.GetBool("enabled"), new Rectangle(t.GetInt("left"), t.GetInt("top"), t.GetInt("width"), t.GetInt("height")));
		if (!Valid(decoded) || decoded.Source != call.Identity || (int)decoded.X != call.X || (int)decoded.Y != call.Y || call.Dx != 0 || call.Dy != 0)
			return false;
		state = decoded;
		return true;
	}

	internal static bool RestorePhysics(NoitaEntity entity, Body body, Saved saved)
	{
		if (entity.PersistentId != saved.Source || body.UserData != entity || !Valid(saved) ||
			entity.First<PhysicsBodyBehaviour>() is not { TypeName: "PhysicsBodyComponent" } root) return false;
		body.SetTransform(new Vector2d(saved.BodyX, saved.BodyY), saved.Angle);
		body.SetLinearVelocity(new Vector2d(saved.VX, saved.VY));
		body.SetAngularVelocity(saved.Spin);
		body.SetSleepingAllowed(saved.AllowSleep);
		body.SetAwake(saved.Awake);
		TWorld.SafeCall(root, root.PrepareForScripts);
		return root.ImagePivot == new Vector2(saved.PivotX, saved.PivotY) && RectangleOf(ElectricBoxLive.FixtureShape(body)) == saved.Bounds &&
			entity.X == saved.X && entity.Y == saved.Y && entity.Rotation == saved.Rotation &&
			body.GetPositionPrecise() == new Vector2d(saved.BodyX, saved.BodyY) &&
			body.GetLinearVelocityPrecise() == new Vector2d(saved.VX, saved.VY) &&
			body.GetAnglePrecise() == saved.Angle && body.GetAngularVelocity() == saved.Spin && body.IsAwake() == saved.Awake;
	}

	internal static bool RestoreOwnerState(NoitaEntity entity, Saved saved)
	{
		if (Emitter(entity) is not { } script || entity.First<MortalBehaviour>() is not { Dead: false } mortal)
			return false;
		mortal.RestoreLivingState(saved.HP, saved.Age);
		script.RestoreProgress(saved.Phase, saved.Times, saved.Done);
		script.Set("mTimesExecuted", saved.Times);
		script.Enabled = saved.Enabled;
		return true;
	}

	internal static Rectangle RectangleOf(ElectricBoxLive.Shape shape)
	{
		if (shape == null) return Rectangle.Empty;
		int left = (int)MathF.Floor(shape.Left), top = (int)MathF.Floor(shape.Top);
		return new(left, top, (int)MathF.Ceiling(shape.Right) - left, (int)MathF.Ceiling(shape.Bottom) - top);
	}

	private static bool Valid(Saved s) => s.Source != Guid.Empty && s.World != Guid.Empty && s.World == ElectricBoxLive.WorldIdentity &&
		s.Phase is >= 0 and < 128 && s.Times >= 0 && s.Age >= 0 && s.HP is > 0 and <= 30 &&
		double.IsFinite(s.BodyX) && double.IsFinite(s.BodyY) && double.IsFinite(s.Angle) &&
		double.IsFinite(s.VX) && double.IsFinite(s.VY) && double.IsFinite(s.Spin) && double.IsFinite(s.HP) &&
		float.IsFinite(s.X) && float.IsFinite(s.Y) && float.IsFinite(s.Rotation) && float.IsFinite(s.PivotX) && float.IsFinite(s.PivotY) &&
		Math.Abs(s.PivotX) <= 15 && Math.Abs(s.PivotY) <= 15 &&
		Terraria.WorldGen.InWorld((int)s.X / WorldScale.NoitaPixelsPerTile, (int)s.Y / WorldScale.NoitaPixelsPerTile, NaturalFloorProps.LiveWorldMargin) &&
		s.Bounds.Width is > 0 and <= 100 && s.Bounds.Height is > 0 and <= 100 &&
		s.Bounds.Contains((int)(s.X * WorldScale.WorldPixelsPerNoitaPixel), (int)(s.Y * WorldScale.WorldPixelsPerNoitaPixel)) &&
		(s.Awake || s.AllowSleep && s.VX == 0 && s.VY == 0 && s.Spin == 0);
}
