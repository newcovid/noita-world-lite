using System;
using System.Security.Cryptography;
using System.Text;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Lua;

/// <summary>The installed explosion-trail update, specialized only for the verified shared Lua chunk and its utilities.</summary>
internal static class SwirlMovement
{
	internal const string File = "data/scripts/particles/swirl_movement.lua";
	private const string Utilities = "data/scripts/lib/utilities.lua";
	private const string SourceHash = "F97030F099B8CFE8D8CA5FF58BE3D16F424986FD094D2594B254F695D13F5EF8";
	private const string UtilitiesHash = "54B5F6344CF4DAE24F570FC8C8471A4AB90B4DD295CA8D1FA65DBCDDB8005410";

	internal static bool Matches(LuaHost host, string source) =>
		Hash(source) == SourceHash && host.Vfs.TryReadText(Utilities, out string helpers) &&
		Hash(host.TransformSource(Utilities, helpers)) == UtilitiesHash;

	private static string Hash(string source) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)));

	internal static bool TryStep(EntityWorld world, NoitaEntity entity)
	{
		if (world == null || entity == null || world.Get(entity.Id) != entity) return false;
		var (left, top, width, height) = world.CameraBounds();
		double x = entity.X, y = entity.Y;
		if (!(x >= (double)left - 16 && y >= (double)top - 16 &&
			x <= (double)left + width + 16 && y <= (double)top + height + 16)) return true;
		var velocity = entity.First("VelocityComponent");
		if (velocity == null) return true;
		if (velocity.Get("mVelocity") is not Vec2 v) return false;

		double steer = NoitaRandom.ProceduralRange(entity.Id, 0, world.Random.Seed, .1f, .15f);
		double wobble = Math.Sin((x + entity.Id) * .2) * .1 + Math.Sin(y * .2) * .1;
		double angle = steer + wobble;
		if ((entity.Id & 1) == 0) angle = -angle;
		double cos = Math.Cos(angle), sin = Math.Sin(angle);
		velocity.Set("mVelocity", new Vec2((float)(cos * v.X - sin * v.Y), (float)(sin * v.X + cos * v.Y)));
		return true;
	}
}
