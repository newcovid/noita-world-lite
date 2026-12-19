using System;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lua;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using HostVector = Microsoft.Xna.Framework.Vector2;
using Point = NoitaWorld.Core.Physics.FlyingPathSearch.Point;
using Vector2 = System.Numerics.Vector2;

namespace NoitaWorld.Content.Runtime;

/// <summary>Ordinary installed fish consume their previous inputs before choosing again at their committed pose.</summary>
internal sealed class AdvancedFishBehaviour() : NoitaComponent("LiteAdvancedFishController"), IOrdered
{
	private const string Small = "data/entities/animals/fish.xml", Large = "data/entities/animals/fish_large.xml";
	private long _preparedFrame = long.MinValue;
	private Vector2 _start;
	private CharacterAiVelocity.WaterEntrySample _waterEntry;
	private float? _previousWaterMovement;
	public int Order => 49;
	internal bool OwnsHostMotion => Enabled && _previousWaterMovement.HasValue && _preparedFrame == World.Frame &&
		Entity.First("AdvancedFishAIComponent") != null;

	internal static bool IsInstalled(string file) => file is Small or Large;

	internal static bool IsMainSprite(SpriteBehaviour sprite) =>
		sprite.Entity is CreatureProxy { Npc.ModNPC: NoitaCreature { PuppetOf: < 0 } } fish &&
		sprite.Tags.Contains("character") && (fish.FilePath, sprite.S("image_file")) is
			(Small, "data/enemies_gfx/fish_01.xml") or (Large, "data/enemies_gfx/fish_02.xml");

	internal static void ConfigureHost(NPC npc)
	{
		npc.noGravity = true;
		// CharacterPlatforming already applies the liquid drag. Terraria still samples contact and commits the NPC step.
		npc.waterMovementSpeed = 1f;
	}

	internal void BeginHostMotion(NPC npc)
	{
		_previousWaterMovement ??= npc.waterMovementSpeed;
		ConfigureHost(npc);
	}

	internal void ReleaseHostMotion(NPC npc)
	{
		if (_previousWaterMovement is not { } previous) return;
		npc.waterMovementSpeed = previous;
		npc.noGravity = npc.wet;
		_previousWaterMovement = null;
	}

	private static bool Liquid(CellWorld cells, int x, int y)
	{
		ushort material = cells.MaterialAt(x, y);
		return material != 0 && cells.Rules.LiquidCell[material] && !cells.Rules.Sand[material] &&
			!BodyCells.TryCell(x, y, out _, out _);
	}

	internal bool PrepareHostMotion(CreatureProxy proxy)
	{
		if (!Enabled || Entity != proxy || proxy.First("AdvancedFishAIComponent") == null ||
			proxy.First("CharacterPlatformingComponent") is not { } platform ||
			proxy.First("CharacterDataComponent") is not { } data || data.I("platforming_type") != 0 ||
			proxy.First("CharacterCollisionComponent") == null || proxy.First("ControlsComponent", true) is not { } controls)
			return false;
		if (_preparedFrame == World.Frame) return true;
		BeginHostMotion(proxy.Npc);
		EffectControls.Prepare(proxy);
		_start = new(proxy.X, proxy.Y);
		bool swimming = MatterSystem.World is { Rules: not null } cells &&
			Liquid(cells, (int)_start.X, (int)_start.Y + data.I("buoyancy_check_offset_y"));
		using var movement = EnemyPerkEffects.Movement(proxy);
		CharacterAiVelocity.Advance(platform, controls, data, World.Frame, _start.Y, out _waterEntry, swimming, dt: NoitaScale.EntityDelta);
		PlayEntrySplash(_waterEntry, platform);
		var next = CharacterBoxMotion.Advance(data, _start, (Box2D.NetStandard.Dynamics.Bodies.Body)null,
			PhysicsAIBehaviour.CharacterTriggerCell, NoitaScale.EntityDelta);
		proxy.Npc.position += NoitaScale.ToWorld(next.X - _start.X, next.Y - _start.Y) - proxy.Npc.velocity;
		_preparedFrame = World.Frame;
		return true;
	}

	private void PlayEntrySplash(CharacterAiVelocity.WaterEntrySample entry, NoitaComponent platform)
	{
		if (!entry.Splashes || !NativeAudioSystem.CanPublish || NoitaRuntime.Vfs is not { } vfs) return;
		const string key = "AUDIO_CHARACTER_LIQUID_SPLASH_INTENSITY_";
		float minimum = NoitaComponent.ToFloat(NoitaApi.MagicNumber(vfs, key + "MIN"), 0);
		float maximum = NoitaComponent.ToFloat(NoitaApi.MagicNumber(vfs, key + "MAX"), .63f);
		float speedDivisor = NoitaComponent.ToFloat(NoitaApi.MagicNumber(vfs, key + "SPEED_DIV"), 250);
		float intensity = entry.Intensity(minimum, maximum, speedDivisor, platform.F("audio_liquid_splash_intensity", 1));
		const string bank = "data/audio/Desktop/materials.bank", cue = "materials/liquid_splash_player";
		if (Main.netMode == NetmodeID.Server)
			NativeSoundReplica.TryQueueEvent(bank, cue, _start.X, _start.Y, intensity: intensity, authoritativeOnly: true);
		else if (Main.netMode == NetmodeID.SinglePlayer)
			NativeAudioSystem.TryPlayAtIntensity(bank, cue, _start.X, _start.Y, intensity, fallback: null);
	}

	public override void Update()
	{
		if (_preparedFrame != World.Frame || World is not TWorld world || Entity is not CreatureProxy proxy ||
			proxy.First("AdvancedFishAIComponent") is not { } fish || proxy.First("DamageModelComponent") is not { } damage ||
			proxy.First("ControlsComponent", true) is not { } controls)
			return;
		var entry = _waterEntry;
		_waterEntry = default;
		if (Authority.IsOwner)
			LiquidContact.SplashCharacterEntry(MatterSystem.World, _start.X, _start.Y, entry, ref world.EngineRandomState);

		var at = new Vector2(proxy.X, proxy.Y);
		var displacement = at - _start;
		var oldTarget = fish.V("mTargetPos");
		var goal = new Vector2(oldTarget.X, oldTarget.Y);
		Vector2 direction = goal - at;
		float distance = direction.Length();
		int frame = unchecked((int)world.Frame);
		if (!EffectControls.Prepare(proxy)) {
			CheckMovementWindow(fish, at, frame);
			if (distance < 8f || !CanReach(world.FlightGrid, at, goal) || !fish.B("mHasTargetDirection"))
				ChooseTarget(world, fish, at);
			bool steer = FishSteering.Steers(distance, damage.I("mLiquidCount"));
			controls.Set("mButtonDownLeft", steer && direction.X < 0);
			controls.Set("mButtonDownRight", steer && direction.X >= 0);
			controls.Set("mButtonDownUp", steer && direction.Y < 0);
			controls.Set("mButtonDownDown", steer && direction.Y >= 0);
			if (steer && MathF.Abs(displacement.X) >= .3f) proxy.ScaleY = MathF.CopySign(1, displacement.X);
		}
		proxy.ScaleX = 1;
		proxy.Rotation = FishSteering.Turn(proxy.Rotation, displacement, NoitaScale.EntityDelta);
		proxy.Npc.direction = proxy.Npc.spriteDirection = proxy.ScaleY < 0 ? -1 : 1;
		foreach (NoitaComponent component in proxy.Components)
			if (component is SpriteBehaviour { Enabled: true } sprite && IsMainSprite(sprite)) {
				string animation = MathF.Abs(displacement.X) >= .3f ? "walk" : "stand";
				if (sprite.Def?.Get(animation) != null && sprite.S("rect_animation") != animation)
					sprite.Set("rect_animation", animation);
				break;
			}
		if (MatterSystem.World is { Rules: not null } cells && DamageModelCellScan.Due(damage)) {
			int liquidCount = 0;
			for (int y = (int)(at.Y - 12); y <= (int)(at.Y + 4); y++)
				for (int x = (int)(at.X - 2); x <= (int)(at.X + 2); x++)
					if (Liquid(cells, x, y)) liquidCount++;
			damage.Set("mLiquidCount", liquidCount);
		}
	}

	private static void CheckMovementWindow(NoitaComponent fish, Vector2 at, int frame)
	{
		if (frame < fish.I("mNextFrameCheckAreWeStuck", -1)) return;
		Vec2 min = fish.V("mLastFramesMovementAreaMin"), max = fish.V("mLastFramesMovementAreaMax");
		float xTravel = MathF.Max(max.X, at.X) - MathF.Min(min.X, at.X);
		float yTravel = MathF.Max(max.Y, at.Y) - MathF.Min(min.Y, at.Y);
		if (MathF.Max(xTravel, yTravel) < 2f) fish.Set("mHasTargetDirection", false);
		var position = new Vec2(at.X, at.Y);
		fish.Set("mLastFramesMovementAreaMin", position);
		fish.Set("mLastFramesMovementAreaMax", position);
		fish.Set("mNextFrameCheckAreWeStuck", unchecked(frame + 60));
	}

	private static void ChooseTarget(TWorld world, NoitaComponent fish, Vector2 at)
	{
		Vec2 previous = fish.V("mTargetVec");
		Vector2 step = FishSteering.SampleOffset(new(previous.X, previous.Y), fish.B("mHasTargetDirection"),
			fish.F("move_check_range_min", 8), fish.F("move_check_range_max", 64), ref world.EngineRandomState);
		var end = new Vector2((int)at.X + (int)step.X, (int)at.Y + (int)step.Y);
		if (!CanReach(world.FlightGrid, at, end)) {
			int failures = fish.I("mNumFailedTargetSearches") + 1;
			fish.Set("mNumFailedTargetSearches", failures);
			if (failures > 10) fish.Set("mHasTargetDirection", false);
			return;
		}
		fish.Set("mTargetPos", new Vec2(at.X + step.X, at.Y + step.Y));
		fish.Set("mTargetVec", new Vec2(step.X, step.Y));
		fish.Set("mHasTargetDirection", true);
		fish.Set("mNumFailedTargetSearches", 0);
	}

	private static bool CanReach(FlightPathGrid grid, Vector2 at, Vector2 goal)
	{
		Point end = Point.FromPixel((int)goal.X, (int)goal.Y);
		if (!grid.TryClearance(end, out byte clearance) || clearance < 5) return false;
		int liquid = grid.LiquidPixels(end);
		if (liquid <= 8) return false;
		Point above = Point.FromPixel((int)goal.X, (int)goal.Y - 10);
		return FishSteering.Admits(liquid, clearance,
			grid.TryClearance(above, out _) ? grid.LiquidPixels(above) : null) &&
			PathGridRay.Trace(at, goal, grid.Solid, p => grid.TryClearance(p, out _)).Clear;
	}
}

public sealed class NativeFishHostMotion : ModSystem
{
	public override void Load() => IL_NPC.Collision_WaterCollision += PreserveExitVelocity;
	public override void Unload() => IL_NPC.Collision_WaterCollision -= PreserveExitVelocity;

	private void PreserveExitVelocity(ILContext il)
	{
		var cursor = new ILCursor(il);
		Func<Instruction, bool>[] exitVelocity = [
			i => i.MatchLdflda<Entity>(nameof(Entity.velocity)), i => i.MatchLdflda<HostVector>(nameof(HostVector.X)),
			i => i.OpCode == OpCodes.Dup, i => i.OpCode == OpCodes.Ldind_R4, i => i.MatchLdcR4(.5f),
			i => i.OpCode == OpCodes.Mul, i => i.OpCode == OpCodes.Stind_R4,
			i => i.MatchLdarg(0), i => i.MatchLdcI4(0), i => i.MatchStfld<Entity>(nameof(Entity.wet))
		];
		if (!cursor.TryGotoNext(MoveType.Before, exitVelocity)) {
			Mod.Logger.Warn("Could not locate the NPC water exit velocity adjustment for native fish.");
			return;
		}
		int start = cursor.Index;
		cursor.Index++;
		if (cursor.TryGotoNext(MoveType.Before, exitVelocity)) {
			Mod.Logger.Warn("Found multiple NPC water exit velocity adjustments for native fish.");
			return;
		}
		// This factor is consumed before Terraria commits collisions and clears its actual wet state.
		cursor.Index = start;
	cursor.GotoNext(MoveType.After, i => i.MatchLdcR4(.5f));
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.EmitDelegate<Func<float, NPC, float>>(static (factor, npc) =>
			npc.active && npc.ModNPC is NoitaCreature { OwnsFishHostMotion: true } &&
			Main.netMode != NetmodeID.MultiplayerClient ? 1f : factor);
	}
}
