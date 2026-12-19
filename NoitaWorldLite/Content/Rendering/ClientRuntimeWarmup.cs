using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Dynamics.Bodies;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lua;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.Audio;
using Terraria.GameContent.Achievements;
using Terraria.GameContent.Events;
using Terraria.GameContent.ItemDropRules;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Rendering;

/// <summary>Compile measured gameplay and drawing paths during client loading.</summary>
public sealed class ClientRuntimeWarmup : ModSystem
{
	public override bool IsLoadingEnabled(Mod mod) => !Main.dedServ;

	public override void PostSetupContent()
	{
		CosmeticReplica.PrepareMuzzleTextures();
		Prepare(typeof(NPC), "AI_003_Fighters", Type.EmptyTypes);
		Prepare(typeof(NPC), "VanillaHitEffect", typeof(int), typeof(double), typeof(bool));
		Prepare(typeof(WorldGen), "CheckTileBreakability", typeof(int), typeof(int));
		Prepare(typeof(WorldGen), "KillTile_PlaySounds", typeof(int), typeof(int), typeof(bool), typeof(Tile));
		Prepare(typeof(WorldGen), "KillTile_MakeTileDust", typeof(int), typeof(int), typeof(Tile));
		Prepare(typeof(WorldGen), "KillTile_DropBait", typeof(int), typeof(int), typeof(Tile));
		Type integerRef = typeof(int).MakeByRefType();
		Prepare(typeof(WorldGen), "KillTile_GetItemDrops", typeof(int), typeof(int), typeof(Tile),
			integerRef, integerRef, integerRef, integerRef, typeof(bool));
		Prepare(typeof(Projectile), "VanillaAI", Type.EmptyTypes);
		Prepare(typeof(Projectile), "Damage", Type.EmptyTypes);
		Prepare(typeof(Projectile), "Kill", Type.EmptyTypes);
		PrepareCast();
		PrepareNpcDrawing();
		PrepareNpcDeath();
	}

	private void PrepareCast()
	{
		// These common methods compiled on the first held input and projectile update.
		// Prepare their code during loading so the first cast still runs once in the live world.
		Prepare(typeof(OwnerCastRuntime), "TryCast", typeof(Player), typeof(NoitaWand), typeof(Vector2),
			typeof(CastInputKey), typeof(long), typeof(long));
		Prepare(typeof(SpellWorld), nameof(SpellWorld.BeginScriptTime), typeof(CastInputKey), typeof(long));
		Prepare(typeof(CastBranchGraph), "Address", typeof(CastEventKey));
		Prepare(typeof(CastBranchGraph), "Add", typeof(CastEventKey), typeof(CastEventKey), typeof(bool), typeof(bool));
		Prepare(typeof(EntityFactory), nameof(EntityFactory.ResolveVariant), typeof(EntityWorld), typeof(string));
		Prepare(typeof(EntityFactory), nameof(EntityFactory.Instantiate), typeof(EntityWorld), typeof(EntityDef), typeof(float),
			typeof(float), typeof(Func<NoitaEntity>), typeof(bool));
		Prepare(typeof(SpellWorld), nameof(SpellWorld.PrepareAuthoredEntity), typeof(NoitaEntity));
		Prepare(typeof(ShotSpawner), nameof(ShotSpawner.SpawnShot), typeof(Shot), typeof(NoitaEntity), typeof(float), typeof(float),
			typeof(float), typeof(float), typeof(int), typeof(float), typeof(NoitaEntity), typeof(Action<NoitaEntity>),
			typeof(OwnerCastMotion?), typeof(Vector2?));
		Prepare(typeof(ProjectileBehaviour), nameof(ProjectileBehaviour.Launch), typeof(Vector2), typeof(Vector2), typeof(NoitaEntity),
			typeof(int), typeof(bool), typeof(Vector2?), typeof(OwnerCastMotion?));
		Prepare(typeof(ProjectileBehaviour), "Move", Type.EmptyTypes);
		Prepare(typeof(CastPresentation), nameof(CastPresentation.Claim), typeof(CastStamp), typeof(bool), typeof(bool), typeof(bool));
		Prepare(typeof(NativeAudioSystem), nameof(NativeAudioSystem.TryPlayComponent), typeof(NoitaComponent), typeof(string), typeof(string),
			typeof(SoundStyle?), typeof(float?), typeof(Instruments.Note?), typeof(NativeSoundFallback), typeof(bool));
		Prepare(typeof(OwnerCastReconciliation), nameof(OwnerCastReconciliation.ObserveRead), typeof(int), typeof(int),
			typeof(ushort), typeof(bool));
		Prepare(typeof(OwnerBodies), nameof(OwnerBodies.ReadSweep), typeof(Vector2), typeof(Vector2), typeof(Func<OwnerBodies.Mirror, bool>));
		Prepare(typeof(OwnerSpellWorld), "OnKilled", typeof(NoitaEntity));
	}

	private void PrepareNpcDrawing()
	{
		// Compile the path used when the first NPC becomes visible.
		Prepare(typeof(Main), "DrawNPCs", typeof(bool));
		Prepare(typeof(Main), "DrawNPC", typeof(int), typeof(bool));
		Prepare(typeof(Main), "DrawNPCDirect", typeof(SpriteBatch), typeof(NPC), typeof(bool), typeof(Vector2));
		Prepare(typeof(Main), "DrawNPCDirect_Inner", typeof(SpriteBatch), typeof(NPC), typeof(bool), typeof(Vector2),
			typeof(Color).MakeByRefType());
	}

	private void PrepareNpcDeath()
	{
		// v236 observed these methods compile on the first ordinary death. Preparing their code here
		// leaves NPC death, drop rules and Lua callbacks to the actual hit.
		foreach (string method in new[] { "checkDead", "NPCLoot", "CheckProgressFrostMoon", "CheckProgressPumpkinMoon",
			"CountKillForBannersAndDropThem", "AnyInteractions" })
			Prepare(typeof(NPC), method, Type.EmptyTypes);
		foreach (string method in new[] { "DoDeathEvents", "DoDeathEvents_SummonDungeonSpirit", "DoDeathEvents_AdvanceSlimeRain",
			"NPCLoot_DropItems", "NPCLoot_DropHeals", "NPCLoot_DropCommonLifeAndMana" })
			Prepare(typeof(NPC), method, typeof(Player));
		Prepare(typeof(NPC), "PlayerInteraction", typeof(int));
		Prepare(typeof(NPC), "ApplyInteraction", typeof(int));
		Prepare(typeof(NPC), "GetNPCInvasionGroup", typeof(int));
		Prepare(typeof(NPC), "HitEffect", typeof(NPC.HitInfo));
		foreach (string method in new[] { "CheckDead", "PreKill", "SpecialOnKill", "OnKill" })
			Prepare(typeof(NPCLoader), method, typeof(NPC));
		Prepare(typeof(NPCLoader), "HitEffect", typeof(NPC), typeof(NPC.HitInfo).MakeByRefType());
		Prepare(typeof(Player), "ApplyBannerOffenseBuff", typeof(NPC), typeof(NPC.HitModifiers).MakeByRefType());
		Prepare(typeof(DD2Event), "CheckProgress", typeof(int));
		Prepare(typeof(AchievementsHelper), "NotifyNPCKilled", typeof(NPC));
		Prepare(typeof(CombatText), "NewText", typeof(Rectangle), typeof(Color), typeof(int), typeof(bool), typeof(bool));
		Prepare(typeof(CombatText), "NewText", typeof(Rectangle), typeof(Color), typeof(string), typeof(bool), typeof(bool));
		Prepare(typeof(ItemDropResolver), "TryDropping", typeof(DropAttemptInfo));
		Prepare(typeof(ItemDropResolver), "ResolveRule", typeof(IItemDropRule), typeof(DropAttemptInfo));
		Prepare(typeof(ItemDropResolver), "ResolveRuleChains", typeof(IItemDropRule), typeof(DropAttemptInfo), typeof(ItemDropAttemptResult));
		foreach (string getter in new[] { "get_PixelMaterials", "get_NormalMapped", "get_CarriesCharacters", "get_BaseColour", "get_CharacterVisibility" })
			Prepare(typeof(PhysicsImageShapeBehaviour), getter, Type.EmptyTypes);
		Prepare(typeof(FallingGround), "get_CarriesCharacters", Type.EmptyTypes);
		Prepare(typeof(PhysicsBodyBehaviour), "get_ShapeId", Type.EmptyTypes);
		Prepare(typeof(PhysicsBodyBehaviour), "get_OwnedBody", Type.EmptyTypes);
		Prepare(typeof(PhysicsImageShapeBehaviour), "get_BridgeMaterial", Type.EmptyTypes);
		Prepare(typeof(PhysicsImageShapeBehaviour), "get_BridgeMaterialName", Type.EmptyTypes);
		Prepare(typeof(RuntimeImage), "get_BodyTexture", Type.EmptyTypes);
		Prepare(typeof(RuntimeImage), "get_NormalDisplay", Type.EmptyTypes);
		Prepare(typeof(NormalImageDisplay), "get_WorldPosition", Type.EmptyTypes);
		Prepare(typeof(NativeDifficultyRuntime), "get_BloodRange", Type.EmptyTypes);
		Prepare(typeof(LuaScriptComponent), "get_File", Type.EmptyTypes);

		PrepareDictionary<NoitaEntity, DamageFraction>(new NoitaEntity());
		PrepareDictionary<Guid, Guid>(Guid.Empty);
		PrepareDictionary<int, uint>(0);
		PrepareDictionary<string, (float, int)>(string.Empty);
		PrepareList<ClipperLib.IntPoint>();
		PrepareList<CellParticles.P>();
		PrepareCorpseDependencies();
		PrepareBodyPhysics();
	}

	private static void PrepareCorpseDependencies()
	{
		// The first strike and corpse cross these dependencies before any result can be presented.
		RuntimeHelpers.PrepareDelegate(new Func<NPC, Func<int>, Damage.Blow?, int>(Damage.Struck));
		_ = BodyOutline.Polygons(new bool[,] { { true, true, true }, { true, true, true }, { true, true, true } });
		if (NoitaRuntime.Vfs is { } vfs) {
			// Build the shared-host baseline in isolation, before a live world runs its first death callback.
			var scripts = new EntityScripts(vfs, static () => null);
			_ = scripts.HostFor(new LuaScriptComponent(), string.Empty);
		}
	}

	private void PrepareBodyPhysics()
	{
		long start = Stopwatch.GetTimestamp();
		// The first auto-ragdoll creates image bodies and registers contacts in the same update.
		var cells = new CellWorld(new CellMaterialTable(), 64, 64);
		var physics = new PhysicsWorld(cells, gravityPx: 0);
		var mask = new bool[,] { { true, true, true }, { true, true, true }, { true, true, true } };
		var body = physics.CreateBody(mask, 1, 1, 30, 30, 0, BodyType.Dynamic);
		physics.CreateBody(mask, 1, 1, 32, 30, 0, BodyType.Dynamic);
		physics.Step();
		BodyCells.PrepareWorkingSets(body);
		PrepareDictionary<Body, Vector2>(body);
		physics.Destroy(body);
		Mod.Logger.Debug($"Prepared image body contacts and grid collections in {Stopwatch.GetElapsedTime(start).TotalMilliseconds:0.000} ms.");
	}

	private static void PrepareDictionary<TKey, TValue>(TKey key)
	{
		var values = new Dictionary<TKey, TValue>();
		values.TryAdd(key, default);
		values.TryGetValue(key, out _);
		values.EnsureCapacity(8);
	}

	private static void PrepareList<T>()
	{
		var values = new List<T>();
		values.Add(default);
		values.RemoveRange(0, 1);
	}

	private void Prepare(Type type, string name, params Type[] parameters)
	{
		try {
			var method = type.GetMethod(name, BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public |
				BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, parameters, null);
			if (method == null) {
				Mod.Logger.Warn($"Client precompilation skipped: {type.FullName}.{name} is unavailable.");
				return;
			}
			long start = Stopwatch.GetTimestamp();
			RuntimeHelpers.PrepareMethod(method.MethodHandle);
			Mod.Logger.Debug($"Precompiled {type.FullName}.{name} in {Stopwatch.GetElapsedTime(start).TotalMilliseconds:0.000} ms.");
		}
		catch (Exception error) {
			Mod.Logger.Warn($"Could not precompile {type.FullName}.{name} during client loading.", error);
		}
	}
}
