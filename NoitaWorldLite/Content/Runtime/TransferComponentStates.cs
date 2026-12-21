using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime;

// Each partial is owned by the behaviour it accompanies. Only derived caches/resources are rebuilt.
public sealed partial class IKLimbBehaviour : IEntityTransferState
{
	private static readonly string[] PositionFields = ["end_position", "mJointWorldPos", "mEndPrevPos", "mPart0PrevPos", "mPart1PrevPos"];
	public Dictionary<string, object> CaptureTransferState()
	{
		var state = new Dictionary<string, object>(StringComparer.Ordinal);
		foreach (string name in PositionFields) state.Add(name, V(name));
		return state;
	}
	public void RestoreTransferState(Dictionary<string, object> state, EntityTransferSnapshot.RestoreContext context)
	{
		foreach (string name in PositionFields) {
			var position = (Vec2)state[name];
			Set(name, new Vec2(position.X + context.OffsetX, position.Y + context.OffsetY));
		}
	}
}

public sealed partial class VelocityBehaviour : IEntityTransferState
{
	public Dictionary<string, object> CaptureTransferState() => new() { ["x"] = _prevX, ["y"] = _prevY, ["thrown"] = ThrownFrame };
	public void RestoreTransferState(Dictionary<string, object> s, EntityTransferSnapshot.RestoreContext c)
	{
		_prevX = (int)s["x"] == int.MinValue ? int.MinValue : (int)((int)s["x"] + c.OffsetX);
		_prevY = (int)s["y"] == int.MinValue ? int.MinValue : (int)((int)s["y"] + c.OffsetY);
		ThrownFrame = (long)s["thrown"] == long.MinValue ? long.MinValue : (long)s["thrown"] + c.FrameDelta;
	}
}
public sealed partial class LifetimeBehaviour : IEntityTransferState
{
	public Dictionary<string, object> CaptureTransferState() => new() { ["left"] = _left };
	public void RestoreTransferState(Dictionary<string, object> s, EntityTransferSnapshot.RestoreContext c) => _left = (int)s["left"];
}
public sealed partial class ExplosionBehaviour : IEntityTransferState
{
	public Dictionary<string, object> CaptureTransferState() => new() { ["at"] = _at, ["done"] = _done };
	public void RestoreTransferState(Dictionary<string, object> s, EntityTransferSnapshot.RestoreContext c)
	{ _at = (long)s["at"] < 0 ? -1 : (long)s["at"] + c.FrameDelta; _done = (bool)s["done"]; }
}
public sealed partial class MortalBehaviour : IEntityTransferState
{
	public Dictionary<string, object> CaptureTransferState() => new() { ["hp"] = PreciseHp, ["born"] = _born, ["explode"] = _explode, ["dead"] = _dead };
	public void RestoreTransferState(Dictionary<string, object> s, EntityTransferSnapshot.RestoreContext c)
	{
		PreciseHp = (double)s["hp"]; _born = (long)s["born"] + c.FrameDelta; _explode = (bool)s["explode"]; _dead = (bool)s["dead"];
		// Cell samples belong to the old terrain. The first destination scan must observe the new world.
		Set("mLastCheckX", int.MinValue);
		if (LifecycleAdded) All.Add(this);
	}
}
public sealed partial class SpriteBehaviour : IEntityTransferState
{
	public Dictionary<string, object> CaptureTransferState() => new() { ["name"] = _animName, ["frame"] = _frame, ["timer"] = _timer, ["finished"] = _finished, ["priority"] = _animationPriority, ["restart"] = _restartAnimation };
	public void RestoreTransferState(Dictionary<string, object> s, EntityTransferSnapshot.RestoreContext c)
	{
		if (LifecycleAdded) Reload();
		_animName = (string)s["name"]; _anim = Def?.Get(_animName ?? ""); _frame = (int)s["frame"]; _timer = (float)s["timer"];
		_finished = (bool)s["finished"]; _animationPriority = (int)s["priority"]; _restartAnimation = (bool)s["restart"];
	}
}
public sealed partial class ProjectileBehaviour : IEntityTransferState
{
	public Dictionary<string, object> CaptureTransferState()
	{
		if (Shot != null || _hitFrames is { Count: > 0 } || Shooter != null && I("mWhoShot") != Shooter.Id)
			throw new InvalidDataException("ProjectileComponent: active shot payload/hit references require an adapter");
		return new() { ["age"] = Age, ["hits"] = HitCount, ["life"] = _life, ["triggered"] = _triggered, ["dying"] = _dying,
			["velocity"] = new Vec2(_lastVel.X, _lastVel.Y), ["initialized"] = Initialized, ["scale"] = DamageScale,
			["strength"] = HostileStrength, ["durability"] = DurabilityBonus, ["childSpeed"] = ChildSpeedMultiplier };
	}
	public void RestoreTransferState(Dictionary<string, object> s, EntityTransferSnapshot.RestoreContext c)
	{
		Age = (int)s["age"]; HitCount = (int)s["hits"]; _life = (int)s["life"]; _triggered = (bool)s["triggered"]; _dying = (bool)s["dying"];
		var v = (Vec2)s["velocity"]; _lastVel = new(v.X, v.Y); Initialized = (bool)s["initialized"];
		DamageScale = (float)s["scale"]; HostileStrength = (float)s["strength"]; DurabilityBonus = (int)s["durability"]; ChildSpeedMultiplier = (float)s["childSpeed"];
		Shooter = World.Get(I("mWhoShot"));
	}
}
public sealed partial class ParticleEmitterBehaviour : IEntityTransferState
{
	public Dictionary<string, object> CaptureTransferState()
	{
		var s = _run.CaptureTransfer();
		s["delay"] = _delay;
		s["firstPulse"] = _firstPulseAt;
		s["clock"] = _clock;
		s["fed"] = _fedName;
		return s;
	}
	public void RestoreTransferState(Dictionary<string, object> s, EntityTransferSnapshot.RestoreContext c)
	{
		_delay = (int)s["delay"]; _clock = unchecked((uint)((uint)s["clock"] + c.FrameDelta)); _fedName = (string)s["fed"];
		_firstPulseAt = (long)s["firstPulse"] + c.FrameDelta;
		_fed = Cells.Matter.Id(_fedName ?? "");
		_run.RestoreTransfer(s, c, S("image_animation_file"));
	}
}
public sealed partial class ParticleEmission
{
	internal Dictionary<string, object> CaptureTransfer()
	{
		var state = new Dictionary<string, object> { ["timer"] = _timer, ["last"] = new Vec2(_last.X, _last.Y),
			["hasLast"] = _hasLast, ["imageLoaded"] = _imageLoaded, ["imageTime"] = _time };
		if (_occlusion?.Capture() is { Length: > 0 } occlusion) state["occlusion"] = occlusion;
		return state;
	}
	internal void RestoreTransfer(Dictionary<string, object> s, EntityTransferSnapshot.RestoreContext c, string file)
	{
		_timer = (int)s["timer"]; var v = (Vec2)s["last"]; _last = new(v.X + c.OffsetX * NoitaScale.Px, v.Y + c.OffsetY * NoitaScale.Px);
		_hasLast = (bool)s["hasLast"]; _imageLoaded = (bool)s["imageLoaded"];
		_image = _imageLoaded && !string.IsNullOrEmpty(file) ? ImageAnimation.Load(file) : null;
		_time = (float)s["imageTime"];
		_occlusion = s.TryGetValue("occlusion", out object packed) && packed is byte[] bytes
			? Core.Cells.ImageEmitterOcclusion.Restore(bytes) : null;
	}
}
public sealed partial class PhysicsBodyBehaviour : IEntityTransferState
{
	public Dictionary<string, object> CaptureTransferState()
	{
		if (!_p2Init) throw new InvalidDataException("PhysicsBodyComponent: wait for body initialization before transfer");
		if (_stamp != null || _cleaned) throw new InvalidDataException("PhysicsBodyComponent: terrain stamp or pending body cleanup is owned by the source world");
		return new() { ["init"] = _init, ["angular"] = _angVel, ["shape"] = _shapeId ?? int.MinValue, ["manual"] = ManualReady,
			["freed"] = _freedByAi, ["cleaned"] = _cleaned, ["built"] = _p2Init, ["autoClean"] = BridgeAutoClean, ["pivot"] = new Vec2(ImagePivot.X, ImagePivot.Y) };
	}
	public void RestoreTransferState(Dictionary<string, object> s, EntityTransferSnapshot.RestoreContext c)
	{
		_init = (bool)s["init"]; _angVel = (float)s["angular"]; _shapeId = (int)s["shape"] == int.MinValue ? null : (int)s["shape"];
		ManualReady = (bool)s["manual"]; _freedByAi = (bool)s["freed"]; _cleaned = (bool)s["cleaned"]; BridgeAutoClean = (bool)s["autoClean"];
		var pivot = (Vec2)s["pivot"]; ImagePivot = new(pivot.X, pivot.Y);
		// Rebuild host resources after all fields/images/relations have been restored.
		_transferBuild = (bool)s["built"] && !_cleaned;
		if (!_transferBuild && LifecycleAdded && !_cleaned) Unbuilt.Add(this);
	}
	private bool _transferBuild;
	internal void BuildTransferred() { if (_transferBuild) { _transferBuild = false; UpdatePhase2(); } }
}
public sealed partial class PhysicsImageShapeBehaviour : IEntityTransferState
{
	public Dictionary<string, object> CaptureTransferState()
	{
		if (LuaAdded) throw new InvalidDataException("PhysicsImageShapeComponent: Lua-created body requires geometry adapter");
		var s = new Dictionary<string, object> { ["pivot"] = new Vec2(Pivot.X, Pivot.Y) };
		if (Mask is { } mask) { s["w"] = mask.GetLength(0); s["h"] = mask.GetLength(1); s["pixels"] = BodyPixels.Pack(mask); }
		if (Mask is { } fireMask) s["fire"] = FirePixels.Pack(fireMask);
		if (_pixelDamage is { Count: > 0 }) { using var bytes = new MemoryStream(); using var writer = new BinaryWriter(bytes); writer.Write(_pixelDamage.Count); foreach (var (index, amount) in _pixelDamage) { writer.Write(index); writer.Write(amount); } s["damage"] = bytes.ToArray(); }
		if (_colour != null) { using var bytes = new MemoryStream(); using var writer = new BinaryWriter(bytes); writer.Write(_colour.Count); foreach (var (k, v) in _colour) { writer.Write(k); writer.Write(v); } s["colors"] = bytes.ToArray(); }
		return s;
	}
	public void RestoreTransferState(Dictionary<string, object> s, EntityTransferSnapshot.RestoreContext c)
	{
		var pivot = (Vec2)s["pivot"]; Pivot = new(pivot.X, pivot.Y);
		if (!s.TryGetValue("w", out var width)) return;
		int w = (int)width, h = (int)s["h"]; EntityTransferHost.CheckImage(w, h);
		Live = BodyPixels.Unpack((byte[])s["pixels"], w, h);
		FirePixels = Core.Cells.BodyFirePixels.Unpack((byte[])s["fire"], Live);
		if (s.TryGetValue("damage", out var damage)) {
			using var bytes = new MemoryStream((byte[])damage); using var reader = new BinaryReader(bytes);
			int count = reader.ReadInt32(); if (count < 1 || count > w * h) throw new InvalidDataException("image damage count");
			var indices = new int[count]; var amounts = new int[count];
			for (int i = 0; i < count; i++) { indices[i] = reader.ReadInt32(); amounts[i] = reader.ReadInt32(); }
			if (bytes.Position != bytes.Length) throw new InvalidDataException("image damage bytes");
			RestoreDamage(new TagCompound { ["indices"] = indices, ["damage"] = amounts });
		}
		if (s.TryGetValue("colors", out var colors)) {
			using var bytes = new MemoryStream((byte[])colors); using var reader = new BinaryReader(bytes);
			int count = reader.ReadInt32(); if (count < 0 || count > w * h) throw new InvalidDataException("image color count");
			_colour = new(); for (int i = 0; i < count; i++) { int k = reader.ReadInt32(); if (k < 0 || k >= w * h || !_colour.TryAdd(k, reader.ReadUInt32())) throw new InvalidDataException("image color index"); }
		}
		Redraw();
	}
}
public sealed partial class PixelSpriteBehaviour : IEntityTransferState
{
	public Dictionary<string, object> CaptureTransferState()
	{
		TagCompound pixels = null;
		if (_mask != null) {
			int w = _mask.GetLength(0), h = _mask.GetLength(1); var colors = new int[_rgba.Length];
			for (int k = 0; k < colors.Length; k++) colors[k] = unchecked((int)_rgba[k]);
			pixels = new() { ["w"] = w, ["h"] = h, ["bits"] = BodyPixels.Pack(_mask), ["rgba"] = colors };
		}
		return new() { ["pixels"] = EntityTransferHost.Pack(pixels), ["split"] = _split, ["dead"] = _dead, ["touched"] = _touched };
	}
	public void RestoreTransferState(Dictionary<string, object> s, EntityTransferSnapshot.RestoreContext c)
	{
		_material = Cells.Matter.Id(S("material", "wood_loose"));
		if (EntityTransferHost.Unpack((byte[])s["pixels"]) is { } pixels) {
			int w = pixels.GetInt("w"), h = pixels.GetInt("h"); EntityTransferHost.CheckImage(w, h);
			_mask = BodyPixels.Unpack(pixels.GetByteArray("bits"), w, h);
			var colors = pixels.GetIntArray("rgba"); if (colors.Length != w * h) throw new InvalidDataException("pixel sprite color length");
			_rgba = new uint[colors.Length]; for (int k = 0; k < colors.Length; k++) _rgba[k] = unchecked((uint)colors[k]);
			_changed = true;
			if (LifecycleAdded && World is SpellWorld spells) spells.PixelSprites.Add(this);
		}
		_split = (bool)s["split"]; _dead = (bool)s["dead"]; _touched = (bool)s["touched"];
	}
}
