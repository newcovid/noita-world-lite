using NoitaWorld.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.Xna.Framework;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Keep Terraria's normal step, slope, platform and movement algorithms. Each tile they inspect is a
/// handle into global arrays, so substitute individual foreground reads only inside the local player's movement.</summary>
internal sealed class PredictedPlayerCollision : ModSystem
{
	private const BindingFlags All = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
	private static readonly HashSet<string> Routines = [
		"WalkDownSlope", "TileCollision", "SlopeCollision", "StepDown", "StepUp", "StepConveyorBelt",
		"SolidCollision", "WetCollision", "LavaCollision", "WaterCollision", "DrownCollision", "StickyTiles",
		"FindCollisionTile", "IsClearSpotTest"
	];
	private static readonly HashSet<string> PlayerRoutines = [
		"SlopeDownMovement", "StickyMovement", "DryCollision", "SlopingCollision", "WaterCollision",
		"ShimmerCollision", "HoneyCollision", "TryBouncingBlocks", "UpdateTouchingTiles"
	];
	private static readonly Dictionary<string, string> Getters = new() {
		["active"] = nameof(Has), ["inActive"] = nameof(Actuated), ["nactive"] = nameof(Active),
		["halfBrick"] = nameof(Half), ["slope"] = nameof(Slope), ["topSlope"] = nameof(TopSlope),
		["bottomSlope"] = nameof(BottomSlope), ["leftSlope"] = nameof(LeftSlope), ["rightSlope"] = nameof(RightSlope),
		["get_type"] = nameof(Type), ["get_TileType"] = nameof(Type), ["get_frameY"] = nameof(FrameY), ["get_frameX"] = nameof(FrameX), ["blockType"] = nameof(Block),
		["get_liquid"] = nameof(LiquidAmount), ["lava"] = nameof(Lava), ["honey"] = nameof(Honey), ["shimmer"] = nameof(Shimmer)
	};
	private readonly List<ILHook> _hooks = new();
	[ThreadStatic] private static Player _owner;
	[ThreadStatic] private static int _depth;
	private static int _lastIndex = -1;
	private static bool _lastChanged;
	private static PredictedTerrainTile _lastTile;
	private static int _liquidIndex = -1;
	private static bool _privateLiquid;
	private static byte _kind, _amount;

	internal static bool ReadingOwner => _owner != null && _depth > 0;
	internal readonly struct ContactScope : IDisposable
	{
		public ContactScope() => Enter();
		public void Dispose() => Leave();
	}
	internal static ContactScope Contact() => new();

	public override void PreUpdatePlayers()
	{
		// Other worlds keep the original collision IL in their hot paths.
		if (Main.netMode != NetmodeID.MultiplayerClient || !NetworkSession.Ready || _hooks.Count != 0) return;
		var methods = typeof(Collision).GetMethods(All).Where(m => Routines.Contains(m.Name))
			.Concat(typeof(Player).GetMethods(All).Where(m => PlayerRoutines.Contains(m.Name)));
		foreach (var method in methods) _hooks.Add(new ILHook(method, PatchReads));
		_hooks.AddRange(RuleHooks());
		_hooks.Add(new ILHook(typeof(Player).GetMethod(nameof(Player.Update), All, null, [typeof(int)], null), ScopeMovement));
		On_Player.Update += PlayerUpdate;
	}
	private static IEnumerable<MethodInfo> HostRules() => typeof(WorldGen).GetMethods(All)
		.Where(method => method.Name is "CanKillTile" or "CanCutTile" or "CheckBoulderChest" or "IsLockedDoor")
		.Append(typeof(TileLoader).GetMethod(nameof(TileLoader.CanExplode), All));
	private static List<ILHook> RuleHooks() => HostRules().Select(method => new ILHook(method, PatchReads)).ToList();
	public override void OnWorldUnload() => RemoveHooks();
	public override void Unload() => RemoveHooks();
	private void RemoveHooks()
	{
		if (_hooks.Count != 0) On_Player.Update -= PlayerUpdate;
		foreach (var hook in _hooks) hook.Dispose();
		_hooks.Clear();
		_owner = null; _depth = 0; _lastIndex = -1;
	}

	private static void PlayerUpdate(On_Player.orig_Update orig, Player player, int i)
	{
		if (player.whoAmI != Main.myPlayer || player.dead || player.ghost ||
			(TerrainPrediction.Count == 0 && TerrainPrediction.PlayerMatterAt == null &&
			TerrainPrediction.PlayerBodiesAt == null)) {
			orig(player, i);
			return;
		}
		_owner = player;
		try { orig(player, i); }
		finally { _owner = null; _depth = 0; _lastIndex = -1; }
	}

	private static void ScopeMovement(ILContext il)
	{
		var cursor = new ILCursor(il);
		var enter = il.Method.Module.ImportReference(typeof(PredictedPlayerCollision).GetMethod(nameof(Enter), All));
		var leave = il.Method.Module.ImportReference(typeof(PredictedPlayerCollision).GetMethod(nameof(Leave), All));
		foreach (var op in il.Body.Instructions.ToArray()) {
			if (op.Operand is not MethodReference call ||
				!(call.DeclaringType?.FullName == typeof(Collision).FullName && Routines.Contains(call.Name) ||
				call.DeclaringType?.FullName == typeof(Player).FullName && PlayerRoutines.Contains(call.Name))) continue;
			cursor.Goto(op, MoveType.AfterLabel);
			cursor.Emit(OpCodes.Call, enter);
			cursor.Goto(op, MoveType.After);
			cursor.Emit(OpCodes.Call, leave);
		}
	}
	private static void Enter() { if (_owner != null) { _depth++; _lastIndex = _liquidIndex = -1; } }
	private static void Leave() { if (_owner != null) _depth--; }

	private static void PatchReads(ILContext il)
	{
		foreach (var op in il.Body.Instructions) {
			if (op.Operand is not MethodReference call || call.DeclaringType?.FullName != typeof(Tile).FullName ||
				call.Parameters.Count != 0 || !Getters.TryGetValue(call.Name, out string name)) continue;
			if (call.ReturnType.IsByReference) {
				var expected = call.Name switch { "get_type" or "get_TileType" => OpCodes.Ldind_U2, "get_liquid" => OpCodes.Ldind_U1, _ => OpCodes.Ldind_I2 };
				if (op.Next.OpCode != expected) continue;
				op.Next.OpCode = OpCodes.Nop;
			}
			op.OpCode = OpCodes.Call;
			op.Operand = il.Method.Module.ImportReference(typeof(PredictedPlayerCollision).GetMethod(name, All));
		}
	}

	private static bool Changed(ref Tile tile, out PredictedTerrainTile value)
	{
		if (_depth == 0) {
			if (TerrainPrediction.Simulating) {
				int tx = Math.DivRem(tile.GetHashCode(), Main.tile.Height, out int ty);
				return TerrainPrediction.ReadCollision(tx, ty, out value);
			}
			value = default; return false;
		}
		// Tile.GetHashCode returns TileId. Tilemap's indexer packs x * Height + y.
		int index = tile.GetHashCode();
		if (index != _lastIndex) {
			_lastIndex = index;
			int x = Math.DivRem(index, Main.tile.Height, out int y);
			_lastChanged = TerrainPrediction.TryCollisionChange(x, y, out _lastTile);
		}
		value = _lastTile;
		return _lastChanged;
	}

	private static bool Has(ref Tile t) => Changed(ref t, out var tile) ? tile.HasTile : t.HasTile;
	private static bool Active(ref Tile t) => Changed(ref t, out var tile) ? tile.Active : t.HasUnactuatedTile;
	private static bool Actuated(ref Tile t) => Changed(ref t, out var tile) ? (tile.Flags & PredictedTileFlags.Actuated) != 0 : t.IsActuated;
	private static bool Half(ref Tile t) => Changed(ref t, out var tile) ? tile.Shape == PixelMasks.Half : t.IsHalfBlock;
	private static byte Slope(ref Tile t) => Changed(ref t, out var tile) ? (byte)(tile.Shape is >= 1 and <= 4 ? tile.Shape : 0) : (byte)t.Slope;
	private static bool TopSlope(ref Tile t) => Changed(ref t, out var tile) ? tile.Shape is 1 or 2 : t.TopSlope;
	private static bool BottomSlope(ref Tile t) => Changed(ref t, out var tile) ? tile.Shape is 3 or 4 : t.BottomSlope;
	private static bool LeftSlope(ref Tile t) => Changed(ref t, out var tile) ? tile.Shape is 2 or 4 : t.LeftSlope;
	private static bool RightSlope(ref Tile t) => Changed(ref t, out var tile) ? tile.Shape is 1 or 3 : t.RightSlope;
	private static ushort Type(ref Tile t) => Changed(ref t, out var tile) ? (tile.HasTile ? tile.Type : (ushort)0) : t.TileType;
	private static short FrameY(ref Tile t) => Changed(ref t, out var tile) ? tile.FrameY : t.TileFrameY;
	private static short FrameX(ref Tile t) => Changed(ref t, out var tile) ? tile.FrameX : t.TileFrameX;
	private static int Block(ref Tile t) => Changed(ref t, out var tile)
		? (tile.Shape == PixelMasks.Half ? 1 : tile.Shape > 0 ? tile.Shape + 1 : 0) : (int)t.BlockType;

	private static bool PrivateLiquid(ref Tile tile)
	{
		if (_depth == 0 || TerrainPrediction.PlayerMatterAt == null) return false;
		int index = tile.GetHashCode();
		if (index == _liquidIndex) return _privateLiquid;
		_liquidIndex = index;
		int x = Math.DivRem(index, Main.tile.Height, out int y);
		var bridge = TerrainPrediction.PlayerMatterAt(x, y)?.Liquids;
		_privateLiquid = bridge != null;
		if (_privateLiquid) _kind = bridge.LiquidAt(x, y, out _amount);
		return _privateLiquid;
	}
	private static byte LiquidAmount(ref Tile t) => PrivateLiquid(ref t) ? _amount : t.LiquidAmount;
	private static bool Lava(ref Tile t) => PrivateLiquid(ref t) ? _kind == 2 : t.LiquidType == LiquidID.Lava;
	private static bool Honey(ref Tile t) => PrivateLiquid(ref t) ? _kind == 3 : t.LiquidType == LiquidID.Honey;
	private static bool Shimmer(ref Tile t) => PrivateLiquid(ref t) ? _kind == 4 : t.LiquidType == LiquidID.Shimmer;
}
