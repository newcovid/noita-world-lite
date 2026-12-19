using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Lua;

/// <summary>
/// C# specializations for verified hot-path projectile Lua scripts, matching the installed scripts and
/// <c>data/scripts/lib/utilities.lua</c> line-for-line while routing every query, transform, clock,
/// RNG and physics mutation through <see cref="EntityWorld"/>.
/// </summary>
internal static class ProjectionSpellScripts
{
	private const string Utilities = "data/scripts/lib/utilities.lua";
	private const string UtilitiesHash = "54B5F6344CF4DAE24F570FC8C8471A4AB90B4DD295CA8D1FA65DBCDDB8005410";

	private const string OrbitShotInitFile = "data/scripts/projectiles/orbit_shot_init.lua";
	private const string OrbitShotInitHash = "73548033D142010B0C5F2E5B538A10FB5E892554964EDAE49149C171F13D8818";

	private const string OrbitShotFile = "data/scripts/projectiles/orbit_shot.lua";
	private const string OrbitShotHash = "988E7EF0DAC0C894FA67C0732E794692ED5353AF8CF7F04B8CDA27604E8B1F33";

	private const string SpiralingShotFile = "data/scripts/projectiles/spiraling_shot.lua";
	private const string SpiralingShotHash = "C72AF97F7A510895D4501064574A0BA5DF63748A389D4ABA96A75E428AC2648A";

	private const string ColourSpellFile = "data/scripts/projectiles/colour_spell.lua";
	private const string ColourSpellHash = "3577865DA90E71237CF4CFB05090C5DF0E6F0ED42B94CA3AFCF10669CD671EFB";

	private const string ClippingShotFile = "data/scripts/projectiles/clipping_shot.lua";
	private const string ClippingShotHash = "B34545358B6AB12B72A30C61E48A9DCC81ECF4CF9AC210C6C541D5C077200817";

	private const string DeceleratingShotFile = "data/scripts/projectiles/decelerating_shot.lua";
	private const string DeceleratingShotHash = "67E881E16E16B5371E0C075388C849D8F873DE52DF52EE8B1E1884FE15F1DAA8";

	private const string AcceleratingShotFile = "data/scripts/projectiles/accelerating_shot.lua";
	private const string AcceleratingShotHash = "1A9300ACE6624683F9812F9C6CAAB2DC94C4BE6D2BA9894ED17FE5CD9324D550";

	private const string CasterCastFile = "data/scripts/projectiles/caster_cast.lua";
	private const string CasterCastHash = "EE9591E226E196004A2032CCEBDCCBA5969D2D40217FEC34124B8C394471FEE3";

	private const string BlackHoleGravityFile = "data/scripts/projectiles/black_hole_gravity.lua";
	private const string BlackHoleGravityHash = "4F39E8885E24E68412A518CC07B1CD83607B29DFCE5FD789D2B62660DAF1DC1A";

	private const float MaxLuaCoordinate = 1e7f / WorldScale.WorldPixelsPerNoitaPixel;

	private static readonly string[] RainbowParticles =
	{
		"spark_red",
		"spark",
		"spark_yellow",
		"spark_green",
		"plasma_fading",
		"spark_purple_bright",
	};

	private static readonly object BoxedFalse = false;
	private static readonly object BoxedTrue = true;
	private static readonly object BoxedZeroInt = 0;
	private static readonly object BoxedZeroFloat = 0f;

	internal delegate bool FastStep(EntityWorld world, NoitaComponent caller);

	internal struct PureTransformState
	{
		public NoitaComponent VelocityComponent;
		public NoitaComponent ProjectileComponent;
		public bool HasVelocity, WriteVelocity;
		public float Vx, Vy;
		public bool HasAirFriction, WriteAirFriction;
		public double AirFriction;
		public bool WriteClippingProj;
		public double ClippingFriction;
	}

	internal static void PreWarmPureScriptCache(EntityWorld world, LuaScriptComponent script)
	{
		if (script?.Entity is not { Alive: true, RegisteredInWorld: true } entity || !ReferenceEquals(entity.World, world))
			return;
		entity.EnsureComponentCache();
		string file = script.CachedFile;
		if (file == OrbitShotFile) {
			OrbitCache cache = script.FastScriptCache as OrbitCache ?? (OrbitCache)(script.FastScriptCache = new OrbitCache());
			if (!cache.Valid || cache.Entity != entity || cache.EntityVersion != entity.ComponentStateVersion ||
				FieldChanged(cache.OxComp, cache.OxVer) || FieldChanged(cache.OyComp, cache.OyVer) ||
				FieldChanged(cache.SpdComp, cache.SpdVer) || FieldChanged(cache.RspdComp, cache.RspdVer)) {
				RefreshOrbitCache(entity, cache);
			}
			cache.Velocity?.TryGetFastVelocity(out _, out _);
		}
		else if (file == SpiralingShotFile) {
			SpiralingCache cache = script.FastScriptCache as SpiralingCache ?? (SpiralingCache)(script.FastScriptCache = new SpiralingCache());
			if (cache.Entity != entity || cache.EntityVersion != entity.ComponentStateVersion ||
				(cache.Projectile != null && (cache.Projectile.HasDirectFieldBagAccess || cache.Projectile.FieldVersion != cache.ProjectileFieldVersion))) {
				cache.Entity = entity;
				cache.EntityVersion = entity.ComponentStateVersion;
				cache.Projectile = entity.FastProjectileComponent;
				cache.Velocity = entity.FastVelocityComponent;
				cache.Owner = null;
				if (cache.Projectile != null) {
					cache.ProjectileFieldVersion = cache.Projectile.FieldVersion;
					object raw = cache.Projectile.Get("mWhoShot");
					if (raw == null) {
						cache.HasOwner = false;
						cache.OwnerId = 0;
					}
					else {
						cache.OwnerId = ToLuaInt(raw);
						cache.HasOwner = cache.OwnerId != 0;
					}
				}
				else {
					cache.HasOwner = false;
					cache.OwnerId = 0;
				}
			}
			if (cache.HasOwner && cache.Velocity != null) {
				cache.Velocity.TryGetFastVelocity(out _, out _);
				NoitaEntity owner = cache.Owner;
				if (owner == null || !owner.Alive || !owner.RegisteredInWorld || !ReferenceEquals(owner.World, world) || owner.Id != cache.OwnerId)
					cache.Owner = world.LuaPoseTarget(cache.OwnerId);
			}
		}
		else if (file is ClippingShotFile or DeceleratingShotFile or AcceleratingShotFile) {
			entity.FastVelocityComponent?.TryGetFastVelocity(out _, out _);
		}
	}

	internal static bool TryComputePureStep(EntityWorld world, LuaScriptComponent caller, string file, ref PureTransformState state)
	{
		NoitaEntity entity = caller?.Entity;
		if (entity == null || world.IsPrivateCast || !entity.Alive || !entity.RegisteredInWorld ||
			!ReferenceEquals(entity.World, world) || world.HasDirectTransformOverride)
			return false;

		switch (file) {
			case OrbitShotFile: {
				OrbitCache cache = caller.FastScriptCache as OrbitCache;
				if (cache == null || cache.Entity != entity || cache.EntityVersion != entity.ComponentStateVersion ||
					FieldChanged(cache.OxComp, cache.OxVer) || FieldChanged(cache.OyComp, cache.OyVer) ||
					FieldChanged(cache.SpdComp, cache.SpdVer) || FieldChanged(cache.RspdComp, cache.RspdVer))
					return false;
				if (!cache.Valid || cache.Velocity == null)
					return true;
				float x = entity.X, y = entity.Y;
				double dir = Math.PI - Math.Atan2(cache.Oy - y, cache.Ox - x);
				var (sin, cos) = Math.SinCos(dir + cache.Rad);
				float vx = (float)(cos * cache.Rspd);
				float vy = (float)(-sin * cache.Rspd);
				if (!float.IsFinite(vx) || !float.IsFinite(vy)) {
					if (!state.HasVelocity) {
						if (!cache.Velocity.TryGetFastVelocity(out float curX, out float curY)) {
							Vec2 cur = cache.Velocity.Get("mVelocity") is Vec2 existing ? existing : default;
							curX = cur.X;
							curY = cur.Y;
						}
						state.Vx = curX;
						state.Vy = curY;
						state.HasVelocity = true;
					}
					if (!float.IsFinite(vx)) vx = state.Vx;
					if (!float.IsFinite(vy)) vy = state.Vy;
				}
				state.VelocityComponent = cache.Velocity;
				state.Vx = vx;
				state.Vy = vy;
				state.HasVelocity = true;
				state.WriteVelocity = true;
				return true;
			}
			case SpiralingShotFile: {
				SpiralingCache cache = caller.FastScriptCache as SpiralingCache;
				if (cache == null || cache.Entity != entity || cache.EntityVersion != entity.ComponentStateVersion ||
					(cache.Projectile != null && (cache.Projectile.HasDirectFieldBagAccess || cache.Projectile.FieldVersion != cache.ProjectileFieldVersion)))
					return false;
				if (!cache.HasOwner || cache.Velocity == null)
					return true;
				NoitaEntity owner = cache.Owner;
				if (owner == null || !owner.Alive || !owner.RegisteredInWorld || !ReferenceEquals(owner.World, world) || owner.Id != cache.OwnerId)
					return false;
				if (!state.HasVelocity) {
					if (!cache.Velocity.TryGetFastVelocity(out float velX, out float velY)) {
						Vec2 v = cache.Velocity.Get("mVelocity") is Vec2 ev ? ev : default;
						velX = v.X;
						velY = v.Y;
					}
					state.Vx = velX;
					state.Vy = velY;
					state.HasVelocity = true;
				}
				float psx = owner.ScaleX;
				double vx = state.Vx, vy = state.Vy;
				double angle = -Math.Atan2(vy, vx);
				double dist = Math.Sqrt(vy * vy + vx * vx);
				var (sin, cos) = Math.SinCos(angle + (double)psx * 0.33);
				float nvx = (float)(cos * dist);
				float nvy = (float)(-sin * dist);
				if (!float.IsFinite(nvx)) nvx = state.Vx;
				if (!float.IsFinite(nvy)) nvy = state.Vy;
				state.VelocityComponent = cache.Velocity;
				state.Vx = nvx;
				state.Vy = nvy;
				state.WriteVelocity = true;
				return true;
			}
			case ClippingShotFile: {
				if (entity.Parent != null)
					return false;
				NoitaComponent projComp = entity.FastProjectileComponent;
				if (projComp == null)
					return true;
				if (projComp.HasDirectFieldBagAccess || !TryReadLegacyNumber(world, projComp, "friction", out double friction))
					return false;
				state.ProjectileComponent = projComp;
				state.ClippingFriction = Math.Max(0.0, friction);
				state.WriteClippingProj = true;
				NoitaComponent velComp = entity.FastVelocityComponent;
				if (velComp == null)
					return true;
				if (velComp.HasDirectFieldBagAccess)
					return false;
				double airFriction;
				if (state.HasAirFriction)
					airFriction = state.AirFriction;
				else if (!TryReadLegacyNumber(world, velComp, "air_friction", out airFriction))
					return false;
				state.VelocityComponent = velComp;
				state.AirFriction = Math.Max(0.0, airFriction);
				state.HasAirFriction = true;
				state.WriteAirFriction = true;
				return true;
			}
			case DeceleratingShotFile:
			case AcceleratingShotFile: {
				if (entity.Parent != null)
					return false;
				if (entity.FastProjectileComponent == null)
					return true;
				NoitaComponent velComp = entity.FastVelocityComponent;
				if (velComp == null)
					return true;
				if (velComp.HasDirectFieldBagAccess)
					return false;
				double airFriction;
				if (state.HasAirFriction)
					airFriction = state.AirFriction;
				else if (!TryReadLegacyNumber(world, velComp, "air_friction", out airFriction))
					return false;
				double delta = file == DeceleratingShotFile ? 6.0 : -3.0;
				state.VelocityComponent = velComp;
				state.AirFriction = airFriction + delta;
				state.HasAirFriction = true;
				state.WriteAirFriction = true;
				return true;
			}
			default:
				return false;
		}
	}

	internal static void CommitPureTransformState(EntityWorld world, in PureTransformState state)
	{
		if (state.WriteClippingProj && state.ProjectileComponent != null) {
			SetFieldLegacyNumber(world, state.ProjectileComponent, "penetrate_world", 1.0);
			SetFieldLegacyNumber(world, state.ProjectileComponent, "penetrate_world_velocity_coeff", 0.1);
			SetFieldLegacyNumber(world, state.ProjectileComponent, "friction", state.ClippingFriction);
		}
		if (state.WriteAirFriction && state.VelocityComponent != null)
			SetFieldLegacyNumber(world, state.VelocityComponent, "air_friction", state.AirFriction);
		if (state.WriteVelocity && state.VelocityComponent != null) {
			if (!state.VelocityComponent.TrySetFastVelocity(state.Vx, state.Vy))
				world.SetScriptVector(state.VelocityComponent, "mVelocity", new Vec2(state.Vx, state.Vy));
		}
	}

	private sealed class SpiralingCache
	{
		internal NoitaEntity Entity;
		internal uint EntityVersion = uint.MaxValue;
		internal NoitaComponent Projectile;
		internal NoitaComponent Velocity;
		internal uint ProjectileFieldVersion;
		internal bool HasOwner;
		internal int OwnerId;
		internal NoitaEntity Owner;
	}

	private sealed class OrbitCache
	{
		internal NoitaEntity Entity;
		internal uint EntityVersion = uint.MaxValue;
		internal bool Valid;
		internal NoitaComponent Velocity;
		internal NoitaComponent OxComp, OyComp, SpdComp, RspdComp;
		internal uint OxVer, OyVer, SpdVer, RspdVer;
		internal double Ox, Oy, Rad, Rspd;
	}

	private static bool FieldChanged(NoitaComponent c, uint version) =>
		c != null && (c.HasDirectFieldBagAccess || c.FieldVersion != version);

	internal static bool IsCandidate(string file) => file switch {
		OrbitShotInitFile or OrbitShotFile or SpiralingShotFile or ColourSpellFile or
		ClippingShotFile or DeceleratingShotFile or AcceleratingShotFile or CasterCastFile or
		BlackHoleGravityFile => true,
		_ => false,
	};

	internal static bool IsPureTransformScript(string file) => file switch {
		OrbitShotFile or SpiralingShotFile or OrbitShotInitFile or
		AcceleratingShotFile or DeceleratingShotFile or ClippingShotFile or
		CasterCastFile => true,
		_ => false,
	};

	internal static bool TryBind(LuaHost host, string file, bool confined, out FastStep step)
	{
		(string expectedHash, FastStep candidate) = file switch {
			OrbitShotInitFile => (OrbitShotInitHash, (FastStep)OrbitShotInit),
			OrbitShotFile => (OrbitShotHash, (FastStep)OrbitShot),
			SpiralingShotFile => (SpiralingShotHash, (FastStep)SpiralingShot),
			ColourSpellFile => (ColourSpellHash, (FastStep)ColourSpell),
			ClippingShotFile => (ClippingShotHash, (FastStep)ClippingShot),
			DeceleratingShotFile => (DeceleratingShotHash, (FastStep)DeceleratingShot),
			AcceleratingShotFile => (AcceleratingShotHash, (FastStep)AcceleratingShot),
			CasterCastFile => (CasterCastHash, (FastStep)CasterCast),
			BlackHoleGravityFile => (BlackHoleGravityHash, (FastStep)BlackHoleGravity),
			_ => default,
		};
		if (candidate == null) {
			step = null;
			return false;
		}
		if (!TryReadVfs(host, file, confined, out string rawScript) ||
			!TryReadVfs(host, Utilities, confined, out string rawUtilities)) {
			step = null;
			return false;
		}
		string script = SampoPickupScript.Adapt(file, host.TransformSource(file, rawScript));
		string utilities = host.TransformSource(Utilities, rawUtilities);
		if (Hash(script) != expectedHash || Hash(utilities) != UtilitiesHash) {
			step = null;
			return false;
		}
		step = candidate;
		return true;
	}

	private static bool TryReadVfs(LuaHost host, string path, bool confined, out string text)
	{
		if (confined) {
			if (host.Vfs.ExistsConfined(path)) {
				text = host.Vfs.ReadTextConfined(path);
				return text != null;
			}
			text = null;
			return false;
		}
		return host.Vfs.TryReadText(path, out text) && text != null;
	}

	private static string Hash(string source) =>
		Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)));

	private static bool OrbitShotInit(EntityWorld world, NoitaComponent caller)
	{
		NoitaEntity entity = caller?.Entity ?? world.UpdatedEntity;
		if (entity == null || world.LuaPoseTarget(entity.Id) is not { } posed)
			return false;

		var (x, y, _, _, _) = world.ReadLuaTransform(posed);
		_ = world.GetForQuery(entity.Id, "VariableStorageComponent");

		NoitaEntity tagged = world.GetForQuery(entity.Id, "@node");
		if (tagged == null || !tagged.HasTag("orbit_shot")) {
			AddVariableStorageFloat(world, entity.Id, "origin_x", x);
			AddVariableStorageFloat(world, entity.Id, "origin_y", y);

			long frame = world.ScriptFrame;
			world.Random.SetSeed((double)x - 353.0, (double)y * frame);
			world.EndLuaRandom();

			int r1, r2;
			using (world.UseLuaRandom())
				r1 = world.Random.Next(30, 70);
			using (world.UseLuaRandom())
				r2 = world.Random.Next(0, 1);
			int orbitSpeed = r1 * (r2 * 2 - 1);

			AddVariableStorageInt(world, entity.Id, "orbit_speed", orbitSpeed);

			double velX = 10.0, velY = 10.0;
			NoitaComponent velComp = world.GetForQuery(entity.Id, "VelocityComponent")?.First("VelocityComponent");
			if (velComp != null) {
				if (!world.IsPrivateCast && velComp.TryGetFastVelocity(out float fx, out float fy)) {
					velX = fx;
					velY = fy;
				}
				else {
					object raw = ReadField2(world, velComp, "mVelocity");
					Vec2 vel = raw is Vec2 v ? v : default;
					velX = vel.X;
					velY = vel.Y;
				}
			}
			double spd = Math.Sqrt(velY * velY + velX * velX);

			AddVariableStorageFloat(world, entity.Id, "rot_speed", (float)spd);

			world.GetForQuery(entity.Id)?.Tags.Add("orbit_shot");
		}
		return true;
	}

	private static bool OrbitShot(EntityWorld world, NoitaComponent caller)
	{
		NoitaEntity entity = caller?.Entity ?? world.UpdatedEntity;
		if (entity == null)
			return false;

		if (!world.IsPrivateCast && entity.Alive && entity.RegisteredInWorld && ReferenceEquals(entity.World, world)) {
			float x, y;
			if (!world.HasDirectTransformOverride) {
				x = entity.X;
				y = entity.Y;
			}
			else {
				(x, y, _, _, _) = world.ReadLuaTransform(entity);
			}
			double ox, oy, rad, rspd;
			NoitaComponent velComp;
			if (caller is LuaScriptComponent script) {
				OrbitCache cache = script.FastScriptCache as OrbitCache ?? (OrbitCache)(script.FastScriptCache = new OrbitCache());
				if (!cache.Valid || cache.Entity != entity || cache.EntityVersion != entity.ComponentStateVersion ||
					FieldChanged(cache.OxComp, cache.OxVer) || FieldChanged(cache.OyComp, cache.OyVer) ||
					FieldChanged(cache.SpdComp, cache.SpdVer) || FieldChanged(cache.RspdComp, cache.RspdVer)) {
					RefreshOrbitCache(entity, cache);
				}
				if (!cache.Valid)
					return true;
				ox = cache.Ox;
				oy = cache.Oy;
				rad = cache.Rad;
				rspd = cache.Rspd;
				velComp = cache.Velocity;
			}
			else {
				double? lox = null, loy = null, lspd = null, lrspd = null;
				foreach (NoitaComponent v in entity.ComponentsOf("VariableStorageComponent")) {
					object rawName = v.Get("name");
					if (rawName == null)
						continue;
					string name = rawName is string s ? s : NoitaApi.ToStringValue(rawName);
					switch (name) {
						case "origin_x": lox = ToNullableLuaNumber(v.Get("value_float")); break;
						case "origin_y": loy = ToNullableLuaNumber(v.Get("value_float")); break;
						case "orbit_speed": lspd = ToNullableLuaNumber(v.Get("value_int")); break;
						case "rot_speed": lrspd = ToNullableLuaNumber(v.Get("value_float")); break;
					}
				}
				if (!lox.HasValue || !loy.HasValue || !lspd.HasValue || !lrspd.HasValue)
					return true;
				ox = lox.Value;
				oy = loy.Value;
				rad = lspd.Value * (Math.PI / 180.0);
				rspd = lrspd.Value;
				velComp = entity.FastVelocityComponent;
			}

			if (velComp != null) {
				double dir = Math.PI - Math.Atan2(oy - y, ox - x);
				var (sin, cos) = Math.SinCos(dir + rad);
				float vx = (float)(cos * rspd);
				float vy = (float)(-sin * rspd);
				if (!float.IsFinite(vx) || !float.IsFinite(vy)) {
					if (!velComp.TryGetFastVelocity(out float curX, out float curY)) {
						Vec2 cur = velComp.Get("mVelocity") is Vec2 existing ? existing : default;
						curX = cur.X;
						curY = cur.Y;
					}
					if (!float.IsFinite(vx)) vx = curX;
					if (!float.IsFinite(vy)) vy = curY;
				}
				if (!velComp.TrySetFastVelocity(vx, vy))
					world.SetScriptVector(velComp, "mVelocity", new Vec2(vx, vy));
			}
			return true;
		}

		if (world.LuaPoseTarget(entity.Id) is not { } posed)
			return false;

		var (px, py, _, _, _) = world.ReadLuaTransform(posed);
		double? qox = null, qoy = null, qspd = null, qrspd = null;

		if (world.GetForQuery(entity.Id, "VariableStorageComponent") is { } owner) {
			foreach (NoitaComponent v in owner.ComponentsOf("VariableStorageComponent")) {
				object rawName = ReadField2(world, v, "name");
				if (rawName == null)
					continue;
				string name = rawName is string s ? s : NoitaApi.ToStringValue(rawName);
				switch (name) {
					case "origin_x":
						qox = ToNullableLuaNumber(ReadField2(world, v, "value_float"));
						break;
					case "origin_y":
						qoy = ToNullableLuaNumber(ReadField2(world, v, "value_float"));
						break;
					case "orbit_speed":
						qspd = ToNullableLuaNumber(ReadField2(world, v, "value_int"));
						break;
					case "rot_speed":
						qrspd = ToNullableLuaNumber(ReadField2(world, v, "value_float"));
						break;
				}
			}
		}

		if (qox.HasValue && qoy.HasValue && qspd.HasValue && qrspd.HasValue) {
			NoitaComponent velComp = world.GetForQuery(entity.Id, "VelocityComponent")?.First("VelocityComponent");
			if (velComp != null) {
				_ = ReadField2(world, velComp, "mVelocity");
				double dir = Math.PI - Math.Atan2(qoy.Value - py, qox.Value - px);
				double rad = qspd.Value * (Math.PI / 180.0);
				var (sin, cos) = Math.SinCos(dir + rad);
				float vx = (float)(cos * qrspd.Value);
				float vy = (float)(-sin * qrspd.Value);
				SetVector2(world, velComp, "mVelocity", vx, vy);
			}
		}
		return true;
	}

	private static void RefreshOrbitCache(NoitaEntity entity, OrbitCache cache)
	{
		cache.Entity = entity;
		cache.EntityVersion = entity.ComponentStateVersion;
		cache.Valid = false;
		cache.Velocity = entity.FastVelocityComponent;
		cache.OxComp = cache.OyComp = cache.SpdComp = cache.RspdComp = null;

		double? ox = null, oy = null, spd = null, rspd = null;
		foreach (NoitaComponent v in entity.ComponentsOf("VariableStorageComponent")) {
			object rawName = v.Get("name");
			if (rawName == null)
				continue;
			string name = rawName is string s ? s : NoitaApi.ToStringValue(rawName);
			switch (name) {
				case "origin_x":
					ox = ToNullableLuaNumber(v.Get("value_float"));
					cache.OxComp = v;
					cache.OxVer = v.FieldVersion;
					break;
				case "origin_y":
					oy = ToNullableLuaNumber(v.Get("value_float"));
					cache.OyComp = v;
					cache.OyVer = v.FieldVersion;
					break;
				case "orbit_speed":
					spd = ToNullableLuaNumber(v.Get("value_int"));
					cache.SpdComp = v;
					cache.SpdVer = v.FieldVersion;
					break;
				case "rot_speed":
					rspd = ToNullableLuaNumber(v.Get("value_float"));
					cache.RspdComp = v;
					cache.RspdVer = v.FieldVersion;
					break;
			}
		}
		if (ox.HasValue && oy.HasValue && spd.HasValue && rspd.HasValue) {
			cache.Ox = ox.Value;
			cache.Oy = oy.Value;
			cache.Rad = spd.Value * (Math.PI / 180.0);
			cache.Rspd = rspd.Value;
			cache.Valid = true;
		}
	}

	private static bool SpiralingShot(EntityWorld world, NoitaComponent caller)
	{
		NoitaEntity entity = caller?.Entity ?? world.UpdatedEntity;
		if (entity == null)
			return false;

		if (!world.IsPrivateCast && entity.Alive && entity.RegisteredInWorld && ReferenceEquals(entity.World, world)) {
			int directOwnerId = 0;
			NoitaEntity owner = null;
			NoitaComponent velFast;
			if (caller is LuaScriptComponent script) {
				SpiralingCache cache = script.FastScriptCache as SpiralingCache ?? (SpiralingCache)(script.FastScriptCache = new SpiralingCache());
				if (cache.Entity != entity || cache.EntityVersion != entity.ComponentStateVersion ||
					(cache.Projectile != null && (cache.Projectile.HasDirectFieldBagAccess || cache.Projectile.FieldVersion != cache.ProjectileFieldVersion))) {
					cache.Entity = entity;
					cache.EntityVersion = entity.ComponentStateVersion;
					cache.Projectile = entity.FastProjectileComponent;
					cache.Velocity = entity.FastVelocityComponent;
					cache.Owner = null;
					if (cache.Projectile != null) {
						cache.ProjectileFieldVersion = cache.Projectile.FieldVersion;
						object raw = cache.Projectile.Get("mWhoShot");
						if (raw == null) {
							cache.HasOwner = false;
							cache.OwnerId = 0;
						}
						else {
							cache.OwnerId = ToLuaInt(raw);
							cache.HasOwner = cache.OwnerId != 0;
						}
					}
					else {
						cache.HasOwner = false;
						cache.OwnerId = 0;
					}
				}
				if (!cache.HasOwner)
					return true;
				velFast = cache.Velocity;
				if (velFast == null)
					return true;
				directOwnerId = cache.OwnerId;
				owner = cache.Owner;
				if (owner == null || !owner.Alive || !owner.RegisteredInWorld || !ReferenceEquals(owner.World, world) || owner.Id != directOwnerId) {
					owner = world.LuaPoseTarget(directOwnerId);
					if (owner == null)
						return false;
					cache.Owner = owner;
				}
			}
			else {
				NoitaComponent projFast = entity.FastProjectileComponent;
				if (projFast != null) {
					object raw = projFast.Get("mWhoShot");
					if (raw == null)
						return true;
					directOwnerId = ToLuaInt(raw);
				}
				if (directOwnerId == 0)
					return true;
				velFast = entity.FastVelocityComponent;
				if (velFast == null)
					return true;
				owner = world.LuaPoseTarget(directOwnerId);
				if (owner == null)
					return false;
			}

			if (!velFast.TryGetFastVelocity(out float velX, out float velY)) {
				Vec2 v = velFast.Get("mVelocity") is Vec2 ev ? ev : default;
				velX = v.X;
				velY = v.Y;
			}
			float psx = !world.HasDirectTransformOverride ? owner.ScaleX : world.ReadLuaTransform(owner).ScaleX;
			double vx = velX, vy = velY;
			double angle = -Math.Atan2(vy, vx);
			double dist = Math.Sqrt(vy * vy + vx * vx);
			var (sin, cos) = Math.SinCos(angle + (double)psx * 0.33);
			float nvx = (float)(cos * dist);
			float nvy = (float)(-sin * dist);
			if (!float.IsFinite(nvx)) nvx = velX;
			if (!float.IsFinite(nvy)) nvy = velY;
			if (!velFast.TrySetFastVelocity(nvx, nvy))
				world.SetScriptVector(velFast, "mVelocity", new Vec2(nvx, nvy));
			return true;
		}

		if (world.LuaPoseTarget(entity.Id) is null)
			return false;

		int ownerId = 0;
		bool ownerNil = false;
		NoitaComponent proj = world.GetForQuery(entity.Id, "ProjectileComponent")?.First("ProjectileComponent");
		if (proj != null) {
			object raw = ReadField2(world, proj, "mWhoShot");
			if (raw == null)
				ownerNil = true;
			else
				ownerId = ToLuaInt(raw);
		}

		if (!ownerNil && ownerId != 0) {
			NoitaComponent velComp = world.GetForQuery(entity.Id, "VelocityComponent")?.First("VelocityComponent");
			if (velComp != null) {
				object rawVel = ReadField2(world, velComp, "mVelocity");
				Vec2 vel = rawVel is Vec2 v ? v : default;

				NoitaEntity owner = world.LuaPoseTarget(ownerId);
				if (owner == null)
					return false;

				var (_, _, _, psx, _) = world.ReadLuaTransform(owner);
				double vx = vel.X, vy = vel.Y;
				double angle = -Math.Atan2(vy, vx);
				double dist = Math.Sqrt(vy * vy + vx * vx);
				var (sin, cos) = Math.SinCos(angle + (double)psx * 0.33);
				float nvx = (float)(cos * dist);
				float nvy = (float)(-sin * dist);
				SetVector2(world, velComp, "mVelocity", nvx, nvy);
			}
		}
		return true;
	}

	private static bool ColourSpell(EntityWorld world, NoitaComponent caller)
	{
		NoitaEntity entity = caller?.Entity ?? world.UpdatedEntity;
		if (entity == null)
			return false;

		if (!world.IsPrivateCast && entity.Alive && entity.RegisteredInWorld && ReferenceEquals(entity.World, world)) {
			string colour = null;
			var comps = entity.Components;
			int count = comps.Count;
			for (int i = 0; i < count; i++) {
				NoitaComponent v = comps[i];
				if (!v.Enabled || v.TypeName != "VariableStorageComponent")
					continue;
				object rawName = v.Get("name");
				if (rawName != null && (rawName is string ns ? ns : NoitaApi.ToStringValue(rawName)) == "colour_name") {
					object rawColour = v.Get("value_string");
					colour = rawColour == null ? null : rawColour is string cs ? cs : NoitaApi.ToStringValue(rawColour);
				}
			}

			if (colour == null)
				return true;

			string particle = colour switch {
				"red" => "spark_red",
				"orange" => "spark",
				"yellow" => "spark_yellow",
				"green" => "spark_green",
				"blue" => "plasma_fading",
				"purple" => "spark_purple_bright",
				_ => null,
			};

			if (colour == "rainbow") {
				world.Random.SetSeed(entity.Id, entity.Id);
				world.EndLuaRandom();
				int rnd;
				using (world.UseLuaRandom())
					rnd = world.Random.Next(1, RainbowParticles.Length);
				particle = RainbowParticles[rnd - 1];
			}

			for (int i = 0; i < count; i++) {
				NoitaComponent c = comps[i];
				if (!c.Enabled)
					continue;
				switch (c.TypeName) {
					case "ParticleEmitterComponent": {
						object rawCosmetic = c.Get("emit_cosmetic_particles");
						bool cosmetic = NoitaComponent.ToBool(rawCosmetic);
						if (cosmetic) {
							if (particle != null)
								SetDirectString(c, "emitted_material_name", particle);
							else
								SetDirectBool(c, "is_emitting", false);
						}
						break;
					}
					case "SpriteParticleEmitterComponent":
						SetDirectBool(c, "is_emitting", false);
						break;
					case "SpriteComponent":
						SetDirectBool(c, "visible", false);
						break;
					case "ProjectileComponent":
						SetDirectObjectString(c, "config_explosion", "explosion_sprite", "");
						if (particle != null) {
							SetDirectObjectString(c, "config_explosion", "spark_material", particle);
						}
						else {
							SetDirectObjectBool(c, "config_explosion", "material_sparks_enabled", false);
							SetDirectObjectBool(c, "config_explosion", "sparks_enabled", false);
						}
						break;
				}
			}
			return true;
		}

		string qColour = null;
		if (world.GetForQuery(entity.Id, "VariableStorageComponent") is { } storageOwner) {
			foreach (NoitaComponent v in storageOwner.ComponentsOf("VariableStorageComponent")) {
				object rawName = ReadField2(world, v, "name");
				if (rawName != null && (rawName is string ns ? ns : NoitaApi.ToStringValue(rawName)) == "colour_name") {
					object rawColour = ReadField2(world, v, "value_string");
					qColour = rawColour == null ? null : rawColour is string cs ? cs : NoitaApi.ToStringValue(rawColour);
				}
			}
		}

		if (qColour == null)
			return true;

		string qParticle = qColour switch {
			"red" => "spark_red",
			"orange" => "spark",
			"yellow" => "spark_yellow",
			"green" => "spark_green",
			"blue" => "plasma_fading",
			"purple" => "spark_purple_bright",
			_ => null,
		};

		if (qColour == "rainbow") {
			world.Random.SetSeed(entity.Id, entity.Id);
			world.EndLuaRandom();
			int rnd;
			using (world.UseLuaRandom())
				rnd = world.Random.Next(1, RainbowParticles.Length);
			qParticle = RainbowParticles[rnd - 1];
		}

		if (world.GetForQuery(entity.Id, "ParticleEmitterComponent") is { } particleOwner) {
			foreach (NoitaComponent v in particleOwner.ComponentsOf("ParticleEmitterComponent")) {
				object rawCosmetic = ReadField2(world, v, "emit_cosmetic_particles");
				bool cosmetic = NoitaComponent.ToBool(rawCosmetic);
				if (cosmetic) {
					if (qParticle != null)
						SetField2String(world, v, "emitted_material_name", qParticle);
					else
						SetField2Bool(world, v, "is_emitting", false);
				}
			}
		}

		if (world.GetForQuery(entity.Id, "SpriteParticleEmitterComponent") is { } spriteParticleOwner) {
			foreach (NoitaComponent v in spriteParticleOwner.ComponentsOf("SpriteParticleEmitterComponent"))
				SetField2Bool(world, v, "is_emitting", false);
		}

		if (world.GetForQuery(entity.Id, "SpriteComponent") is { } spriteOwner) {
			foreach (NoitaComponent v in spriteOwner.ComponentsOf("SpriteComponent"))
				SetField2Bool(world, v, "visible", false);
		}

		if (world.GetForQuery(entity.Id, "ProjectileComponent") is { } projOwner) {
			foreach (NoitaComponent v in projOwner.ComponentsOf("ProjectileComponent")) {
				SetObjectField2String(world, v, "config_explosion", "explosion_sprite", "");
				if (qParticle != null) {
					SetObjectField2String(world, v, "config_explosion", "spark_material", qParticle);
				}
				else {
					SetObjectField2Bool(world, v, "config_explosion", "material_sparks_enabled", false);
					SetObjectField2Bool(world, v, "config_explosion", "sparks_enabled", false);
				}
			}
		}

		return true;
	}

	private static void SetDirectString(NoitaComponent target, string field, string value)
	{
		object current = target.Get(field);
		object converted = current switch {
			string or null => value,
			float => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double fd) ? (float)fd : BoxedZeroFloat,
			int => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double id) ? (int)id : BoxedZeroInt,
			uint => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double ud) ? (uint)ud : 0u,
			double => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double dd) ? dd : 0.0,
			bool => BoxedFalse,
			_ => value,
		};
		target.Set(field, converted);
	}

	private static void SetDirectBool(NoitaComponent target, string field, bool value)
	{
		object current = target.Get(field);
		object boxed = value ? BoxedTrue : BoxedFalse;
		object converted = current switch {
			bool => boxed,
			int => value ? 1 : BoxedZeroInt,
			uint => value ? 1u : 0u,
			float => value ? 1f : BoxedZeroFloat,
			double => value ? 1.0 : 0.0,
			string => value ? "true" : "false",
			Vec2 => new Vec2(value ? 1f : 0f, 0f),
			_ => boxed,
		};
		target.Set(field, converted);
	}

	private static void SetDirectObjectString(NoitaComponent target, string group, string field, string value)
	{
		object current = target.GetObjectField(group, field);
		object converted = current switch {
			string or null => value,
			float => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double fd) ? (float)fd : BoxedZeroFloat,
			int => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double id) ? (int)id : BoxedZeroInt,
			uint => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double ud) ? (uint)ud : 0u,
			double => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double dd) ? dd : 0.0,
			bool => BoxedFalse,
			_ => value,
		};
		target.SetObjectField(group, field, converted);
	}

	private static void SetDirectObjectBool(NoitaComponent target, string group, string field, bool value)
	{
		object current = target.GetObjectField(group, field);
		object boxed = value ? BoxedTrue : BoxedFalse;
		object converted = current switch {
			bool => boxed,
			string => value ? "true" : "false",
			int => value ? 1 : BoxedZeroInt,
			uint => value ? 1u : 0u,
			float => value ? 1f : BoxedZeroFloat,
			double => value ? 1.0 : 0.0,
			_ => boxed,
		};
		target.SetObjectField(group, field, converted);
	}

	private static bool ClippingShot(EntityWorld world, NoitaComponent caller)
	{
		NoitaEntity entity = caller?.Entity ?? world.UpdatedEntity;
		if (entity == null)
			return false;
		_ = world.LuaPoseTarget(entity.Id);

		int parentId = world.GetForQuery(entity.Id, "@node")?.Parent?.Id ?? 0;
		int targetId = parentId != 0 ? parentId : entity.Id;

		if (targetId != 0) {
			NoitaComponent projComp = world.GetForQuery(targetId, "ProjectileComponent")?.First("ProjectileComponent");
			NoitaComponent velComp = world.GetForQuery(targetId, "VelocityComponent")?.First("VelocityComponent");
			if (projComp == null)
				return true;

			NoitaComponent editProj = world.GetForQuery(targetId, "ProjectileComponent")?.First("ProjectileComponent");
			if (editProj != null) {
				if (!TryReadLegacyNumber(world, editProj, "friction", out double friction))
					return false;
				friction = Math.Max(0.0, friction);
				SetFieldLegacyNumber(world, editProj, "penetrate_world", 1.0);
				SetFieldLegacyNumber(world, editProj, "penetrate_world_velocity_coeff", 0.1);
				SetFieldLegacyNumber(world, editProj, "friction", friction);
			}

			if (velComp == null)
				return true;

			NoitaComponent editVel = world.GetForQuery(targetId, "VelocityComponent")?.First("VelocityComponent");
			if (editVel != null) {
				if (!TryReadLegacyNumber(world, editVel, "air_friction", out double airFriction))
					return false;
				airFriction = Math.Max(0.0, airFriction);
				SetFieldLegacyNumber(world, editVel, "air_friction", airFriction);
			}
		}
		return true;
	}

	private static bool DeceleratingShot(EntityWorld world, NoitaComponent caller) => AdjustAirFriction(world, caller, 6.0);

	private static bool AcceleratingShot(EntityWorld world, NoitaComponent caller) => AdjustAirFriction(world, caller, -3.0);

	private static bool AdjustAirFriction(EntityWorld world, NoitaComponent caller, double delta)
	{
		NoitaEntity entity = caller?.Entity ?? world.UpdatedEntity;
		if (entity == null)
			return false;
		_ = world.LuaPoseTarget(entity.Id);

		int parentId = world.GetForQuery(entity.Id, "@node")?.Parent?.Id ?? 0;
		int targetId = parentId != 0 ? parentId : entity.Id;

		if (targetId != 0) {
			NoitaComponent projComp = world.GetForQuery(targetId, "ProjectileComponent")?.First("ProjectileComponent");
			if (projComp == null)
				return true;

			NoitaComponent velComp = world.GetForQuery(targetId, "VelocityComponent")?.First("VelocityComponent");
			if (velComp != null) {
				if (!TryReadLegacyNumber(world, velComp, "air_friction", out double airFriction))
					return false;
				SetFieldLegacyNumber(world, velComp, "air_friction", airFriction + delta);
			}
		}
		return true;
	}

	private static bool CasterCast(EntityWorld world, NoitaComponent caller)
	{
		NoitaEntity entity = caller?.Entity ?? world.UpdatedEntity;
		if (entity == null)
			return false;
		_ = world.LuaPoseTarget(entity.Id);

		int ownerId = 0;
		bool ownerNil = false;
		NoitaComponent comp = world.GetForQuery(entity.Id, "ProjectileComponent")?.First("ProjectileComponent");
		if (comp != null) {
			object raw = ReadField2(world, comp, "mWhoShot");
			if (raw == null)
				ownerNil = true;
			else
				ownerId = ToLuaInt(raw);
		}

		if (!ownerNil && ownerId != 0) {
			float tx = 0f, ty = 0f;
			NoitaEntity owner = world.GetForQuery(ownerId, "HitboxComponent");
			if (owner != null) {
				NoitaComponent hb = owner.First("HitboxComponent");
				float cx = 0f, cy = 0f;
				if (hb != null) {
					cx = (hb.F("aabb_min_x") + hb.F("aabb_max_x")) / 2f + hb.V("offset").X;
					cy = (hb.F("aabb_min_y") + hb.F("aabb_max_y")) / 2f + hb.V("offset").Y;
				}
				tx = owner.X + cx;
				ty = owner.Y + cy;
			}

			if (world.GetForQuery(entity.Id) is { } target) {
				bool validX = ValidCoordinate(tx);
				float? validY = ValidCoordinate(ty) ? ty : null;
				if (validX || validY.HasValue)
					world.SetLuaTransform(target, validX ? tx : world.ReadLuaTransform(target).X, validY, null, null, null, apply: false);
			}
		}
		return true;
	}

	private static bool BlackHoleGravity(EntityWorld world, NoitaComponent caller)
	{
		NoitaEntity entity = caller?.Entity ?? world.UpdatedEntity;
		if (entity == null)
			return false;

		float x, y;
		if (!world.IsPrivateCast && !world.HasDirectTransformOverride && entity.Alive && entity.RegisteredInWorld && ReferenceEquals(entity.World, world)) {
			x = entity.X;
			y = entity.Y;
		}
		else if (world.LuaPoseTarget(entity.Id) is { } posed) {
			(x, y, _, _, _) = world.ReadLuaTransform(posed);
		}
		else {
			return false;
		}
		const float distanceFull = 150f;

		if (world.IsDefaultTagQuery) {
			foreach (NoitaEntity cand in world.RawInRadiusWithTag(x, y, distanceFull, "projectile"))
				if (!cand.Wreck && !AttractProjectile(world, x, y, cand))
					return false;
		}
		else {
			foreach (NoitaEntity cand in world.InRadiusWithTag(x, y, distanceFull, "projectile"))
				if (!cand.Wreck && !AttractProjectile(world, x, y, cand))
					return false;
		}

		float size = distanceFull * 0.5f;
		NoitaEntity ignore = world.GetForQuery(entity.Id);
		world.ApplyForceOnArea(ignore, (float)(x - (double)size), (float)(y - (double)size),
			(float)(x + (double)size), (float)(y + (double)size),
			(_, bodyMass, bodyX, bodyY, _, _, _) => {
				CalculateBlackHoleForce(x, y, bodyX, bodyY, out double fx, out double fy);
				fx = fx * 0.2 * bodyMass;
				fy = fy * 0.2 * bodyMass;
				return (bodyX, bodyY, (float)fx, (float)fy, 0f);
			});

		return true;
	}

	private static bool AttractProjectile(EntityWorld world, float x, float y, NoitaEntity cand)
	{
		NoitaComponent physicsComp =
			world.GetForQuery(cand.Id, "PhysicsBody2Component")?.First("PhysicsBody2Component") ??
			world.GetForQuery(cand.Id, "PhysicsBodyComponent")?.First("PhysicsBodyComponent");
		if (physicsComp != null)
			return true;

		if (world.GetForQuery(cand.Id, "@node")?.HasTag("black_hole") == true)
			return true;

		float px, py;
		if (!world.IsPrivateCast && !world.HasDirectTransformOverride && cand.Alive && cand.RegisteredInWorld && ReferenceEquals(cand.World, world)) {
			px = cand.X;
			py = cand.Y;
		}
		else {
			NoitaEntity posedCand = world.LuaPoseTarget(cand.Id);
			if (posedCand == null)
				return false;
			(px, py, _, _, _) = world.ReadLuaTransform(posedCand);
		}

		NoitaComponent velocityComp = world.GetForQuery(cand.Id, "VelocityComponent")?.First("VelocityComponent");
		if (velocityComp == null)
			return true;

		CalculateBlackHoleForce(x, y, px, py, out double fx, out double fy);

		NoitaComponent editVel = world.GetForQuery(cand.Id, "VelocityComponent")?.First("VelocityComponent");
		if (editVel != null) {
			if (!world.IsPrivateCast && editVel.TryGetFastVelocity(out float vx, out float vy)) {
				float nvx = (float)(vx + fx);
				float nvy = (float)(vy + fy);
				if (!float.IsFinite(nvx)) nvx = vx;
				if (!float.IsFinite(nvy)) nvy = vy;
				if (!editVel.TrySetFastVelocity(nvx, nvy))
					world.SetScriptVector(editVel, "mVelocity", new Vec2(nvx, nvy));
			}
			else {
				object rawVel = ReadField2(world, editVel, "mVelocity");
				Vec2 vel = rawVel is Vec2 v ? v : default;
				SetVector2(world, editVel, "mVelocity", (float)(vel.X + fx), (float)(vel.Y + fy));
			}
		}
		return true;
	}

	private static void CalculateBlackHoleForce(double x, double y, double bodyX, double bodyY, out double fx, out double fy)
	{
		double dx = x - bodyX;
		double dy = y - bodyY;
		double distance = Math.Sqrt(dx * dx + dy * dy);
		double direction = -Math.Atan2(dy, dx);
		double gravityPercent = (150.0 - distance) / 150.0;
		double mag = 196.0 * gravityPercent;
		fx = Math.Cos(direction) * mag;
		fy = -Math.Sin(direction) * mag;
	}

	private static bool ValidCoordinate(float value) => float.IsFinite(value) && MathF.Abs(value) <= MaxLuaCoordinate;

	private static readonly ConditionalWeakTable<ComponentSchema, Dictionary<string, object>> VariableStorageDefaults = new();

	private static NoitaComponent CreateVariableStorage(EntityFactory factory)
	{
		if (factory.IsImplemented("VariableStorageComponent"))
			return factory.CreateComponent("VariableStorageComponent", null);
		EntityFactory.GenericComponents.AddOrUpdate("VariableStorageComponent", 1, static (_, n) => n + 1);
		var c = new NoitaComponent("VariableStorageComponent");
		if (factory.Schema is { } schema) {
			Dictionary<string, object> defaults = VariableStorageDefaults.GetValue(schema, static s => {
				var dict = new Dictionary<string, object>(StringComparer.Ordinal);
				if (s["VariableStorageComponent"] is { } typeSchema) {
					dict.EnsureCapacity(typeSchema.Fields.Count);
					foreach (FieldSchema f in typeSchema.Fields.Values)
						dict[f.Name] = f.DefaultValue;
				}
				return dict;
			});
			if (defaults.Count > 0)
				c.SeedAuthoredFields(defaults);
		}
		return c;
	}

	private static void AddVariableStorageFloat(EntityWorld world, int entityId, string name, float value)
	{
		NoitaEntity e = world.GetForQuery(entityId);
		if (e == null || world.Factory == null)
			return;
		NoitaComponent c = CreateVariableStorage(world.Factory);
		c.Set("name", name);
		c.Set("value_float", value);
		c = world.AddAuthoredComponent(e, c);
		world.OnComponentAddedLive(c);
	}

	private static void AddVariableStorageInt(EntityWorld world, int entityId, string name, int value)
	{
		NoitaEntity e = world.GetForQuery(entityId);
		if (e == null || world.Factory == null)
			return;
		NoitaComponent c = CreateVariableStorage(world.Factory);
		c.Set("name", name);
		c.Set("value_int", value);
		c = world.AddAuthoredComponent(e, c);
		world.OnComponentAddedLive(c);
	}

	private static object ReadField2(EntityWorld world, NoitaComponent component, string field)
	{
		NoitaComponent c = world.GetComponentForQuery(component.Id, field);
		return c == null ? null : world.ScriptClockField(c, field, DamageCallbackHealth.Read(c, field), write: false);
	}

	private static bool TryReadLegacyNumber(EntityWorld world, NoitaComponent component, string field, out double value)
	{
		object raw = ReadField2(world, component, field);
		if (raw == null) {
			value = 0;
			return false;
		}
		switch (raw) {
			case float f:
				value = f;
				return true;
			case double d:
				value = d;
				return true;
			case int i:
				value = i;
				return true;
			case long l:
				value = l;
				return true;
			case uint u:
				value = u;
				return true;
			case bool b:
				value = b ? 1.0 : 0.0;
				return true;
			default:
				return double.TryParse(NoitaApi.ToStringValue(raw), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
		}
	}

	private static void SetFieldLegacyNumber(EntityWorld world, NoitaComponent component, string field, double value)
	{
		if (world.GetComponentForQuery(component.Id) is not { } target)
			return;
		object current = target.Get(field);
		object converted = current switch {
			bool => value != 0.0 ? BoxedTrue : BoxedFalse,
			int => (int)value,
			uint => (uint)value,
			float => (float)value,
			double => value,
			_ => NoitaApi.Coerce(value.ToString(CultureInfo.InvariantCulture), current),
		};
		target.Set(field, world.ScriptClockField(target, field, converted, write: true));
		DamageCallbackHealth.Written(target, field);
	}

	private static void SetField2String(EntityWorld world, NoitaComponent component, string field, string value)
	{
		if (world.GetComponentForQuery(component.Id) is not { } target)
			return;
		object current = target.Get(field);
		object converted = current switch {
			string or null => value,
			bool => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double bd) ? (bd != 0.0 ? BoxedTrue : BoxedFalse) : BoxedFalse,
			int => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double id) ? (int)id : BoxedZeroInt,
			uint => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double ud) ? (uint)ud : 0u,
			float => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double fd) ? (float)fd : BoxedZeroFloat,
			double => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double dd) ? dd : 0.0,
			Vec2 => default(Vec2),
			_ => value,
		};
		target.Set(field, world.ScriptClockField(target, field, converted, write: true));
		DamageCallbackHealth.Written(target, field);
	}

	private static void SetField2Bool(EntityWorld world, NoitaComponent component, string field, bool value)
	{
		if (world.GetComponentForQuery(component.Id) is not { } target)
			return;
		object current = target.Get(field);
		object boxed = value ? BoxedTrue : BoxedFalse;
		object converted = current switch {
			bool => boxed,
			int => value ? 1 : BoxedZeroInt,
			uint => value ? 1u : 0u,
			float => value ? 1f : BoxedZeroFloat,
			double => value ? 1.0 : 0.0,
			string => value ? "true" : "false",
			Vec2 => new Vec2(value ? 1f : 0f, 0f),
			_ => boxed,
		};
		target.Set(field, world.ScriptClockField(target, field, converted, write: true));
		DamageCallbackHealth.Written(target, field);
	}

	private static void SetObjectField2String(EntityWorld world, NoitaComponent component, string group, string field, string value)
	{
		if (world.GetComponentForQuery(component.Id) is not { } target)
			return;
		object current = target.GetObjectField(group, field);
		object converted = current switch {
			string or null => value,
			float => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double fd) ? (float)fd : BoxedZeroFloat,
			int => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double id) ? (int)id : BoxedZeroInt,
			uint => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double ud) ? (uint)ud : 0u,
			double => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double dd) ? dd : 0.0,
			bool => BoxedFalse,
			_ => value,
		};
		target.SetObjectField(group, field, converted);
	}

	private static void SetObjectField2Bool(EntityWorld world, NoitaComponent component, string group, string field, bool value)
	{
		if (world.GetComponentForQuery(component.Id) is not { } target)
			return;
		object current = target.GetObjectField(group, field);
		object boxed = value ? BoxedTrue : BoxedFalse;
		object converted = current switch {
			bool => boxed,
			string => value ? "true" : "false",
			int => value ? 1 : BoxedZeroInt,
			uint => value ? 1u : 0u,
			float => value ? 1f : BoxedZeroFloat,
			double => value ? 1.0 : 0.0,
			_ => boxed,
		};
		target.SetObjectField(group, field, converted);
	}

	private static void SetVector2(EntityWorld world, NoitaComponent component, string field, float x, float y)
	{
		if (world.GetComponentForQuery(component.Id) is not { } target)
			return;
		Vec2 current = target.Get(field) is Vec2 existing ? existing : default;
		world.SetScriptVector(target, field, new Vec2(float.IsFinite(x) ? x : current.X, float.IsFinite(y) ? y : current.Y));
	}

	private static int ToLuaInt(object raw) => raw switch {
		int i => i,
		double d => (int)d,
		float f => (int)f,
		long l => unchecked((int)l),
		uint u => unchecked((int)u),
		bool b => b ? 1 : 0,
		string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) => (int)d,
		_ => 0,
	};

	private static double? ToNullableLuaNumber(object raw) => raw switch {
		null => null,
		float f => f,
		double d => d,
		int i => i,
		long l => l,
		uint u => u,
		bool b => b ? 1.0 : 0.0,
		string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) => d,
		_ => 0.0,
	};
}
