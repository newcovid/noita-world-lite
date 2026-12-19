using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Cells;
using Terraria;
using Terraria.ID;
using Terraria.ObjectData;

namespace NoitaWorld.Content.Runtime;

/// <summary>One terrain policy for component callbacks, child effects and delayed explosions.</summary>
public static class TerrainProtection
{
	private const string EnemyTag = "lite_enemy_terrain_source";
	private const string EnvironmentTag = "lite_environment_terrain_source";
	[ThreadStatic] private static NoitaEntity _source;
	[ThreadStatic] private static bool _environment;
	[ThreadStatic] private static NoitaEntity _cacheSource, _cacheShooter;
	[ThreadStatic] private static EntityWorld _cacheWorld;
	[ThreadStatic] private static uint _cacheTagVersion;
	[ThreadStatic] private static byte _cacheEnemyMask;
	[ThreadStatic] private static bool _cacheEnvTag;
	public static NoitaEntity Source => _source ?? TWorld.Instance?.UpdatedEntity;
	internal static bool FromEnvironment => _environment;

	public readonly struct Scope : IDisposable
	{
		private readonly NoitaEntity _before;
		private readonly CellOrigin.Scope _matter;
		private readonly bool _priorEnvironment;
		internal Scope(NoitaEntity source, bool environment)
		{
			_before = _source;
			_priorEnvironment = _environment;
			NoitaEntity effective = source ?? _source;
			_source = effective;
			bool envTag, fromEnemy;
			if (effective == null) {
				envTag = false;
				fromEnemy = false;
			}
			else if (effective.Parent == null &&
				effective is not NpcProxy &&
				effective.World is { } world &&
				ReferenceEquals(effective, _cacheSource) &&
				ReferenceEquals(world, _cacheWorld) &&
				world.TagVersion == _cacheTagVersion &&
				ReferenceEquals((effective.FastProjectileComponent as ProjectileBehaviour)?.Shooter, _cacheShooter)) {
				envTag = _cacheEnvTag;
				fromEnemy = _cacheEnemyMask != 0;
			}
			else {
				envTag = HasEnvironmentTag(effective);
				fromEnemy = FromEnemy(effective);
				if (effective.Parent == null && effective is not NpcProxy && effective.World is { } w) {
					_cacheSource = effective;
					_cacheWorld = w;
					_cacheTagVersion = w.TagVersion;
					_cacheShooter = (effective.FastProjectileComponent as ProjectileBehaviour)?.Shooter;
					_cacheEnvTag = envTag;
					_cacheEnemyMask = fromEnemy ? CellChunk.EnemyMatter : (byte)0;
				}
			}
			_environment |= environment || envTag;
			_matter = CellOrigin.Enter((byte)(CellOrigin.Flags | (fromEnemy ? CellChunk.EnemyMatter : 0)));
		}
		public void Dispose() { _source = _before; _environment = _priorEnvironment; _matter.Dispose(); }
	}
	public static Scope Enter(NoitaEntity source) => new(source, false);
	internal static Scope Enter(NoitaEntity source, bool environment) => new(source, environment);
	internal static byte OriginOf(NoitaEntity source) => (byte)(CellOrigin.Flags | (FromEnemy(source) ? CellChunk.EnemyMatter : 0));
	internal static bool HasEnvironmentTag(NoitaEntity source)
	{
		if (source == null) return false;
		if (source.Parent == null)
			return source.HasTag(EnvironmentTag) || NaturalPropState.IsWorldOwned(source);
		NoitaEntity root = source.Root;
		return source.HasTag(EnvironmentTag) || root.HasTag(EnvironmentTag) || NaturalPropState.IsWorldOwned(root);
	}

	internal static void MarkEnvironment(NoitaEntity entity) => entity.Tags.Add(EnvironmentTag);

	public static bool FromEnemy(NoitaEntity source)
	{
		if (source == null || source is PlayerProxy) return false;
		if (source.Parent == null) {
			if (MarksEnemy(source)) return true;
			var fastShooter = (source.FastProjectileComponent as ProjectileBehaviour)?.Shooter
				?? (source.FastProjectileComponent == null ? source.First<ProjectileBehaviour>(true)?.Shooter : null);
			if (fastShooter == null || fastShooter is PlayerProxy) return false;
			if (fastShooter.Parent == null && fastShooter.FastProjectileComponent == null && fastShooter.First<ProjectileBehaviour>(true) == null)
				return MarksEnemy(fastShooter);
			return FromEnemyBfs(source, fastShooter);
		}
		if (source.Root is NpcProxy { Npc.ModNPC: global::NoitaWorld.Content.Creatures.NoitaCreature { PuppetOf: >= 0 } }) return false;
		if (MarksEnemy(source)) return true;
		var shooter = (source.FastProjectileComponent as ProjectileBehaviour ?? source.First<ProjectileBehaviour>(true))?.Shooter;
		return FromEnemyBfs(source, shooter);
	}

	private static bool FromEnemyBfs(NoitaEntity source, NoitaEntity shooter)
	{
		// This read-only graph walk also runs for every component callback. Reuse its
		// storage on the calling thread and release all entity references on return.
		var seen = _enemySeen ??= new();
		var pending = _enemyPending ??= new();
		try {
			seen.Add(source);
			if (source.Parent != null) pending.Push(source.Parent);
			if (shooter != null) pending.Push(shooter);
			while (pending.Count > 0 && seen.Count < 64) {
				NoitaEntity entity = pending.Pop();
				if (!seen.Add(entity)) continue;
				if (MarksEnemy(entity)) return true;
				if (entity.Parent != null) pending.Push(entity.Parent);
				var owner = (entity.FastProjectileComponent as ProjectileBehaviour ?? entity.First<ProjectileBehaviour>(true))?.Shooter;
				if (owner != null) pending.Push(owner);
			}
			return false;
		}
		finally {
			seen.Clear();
			pending.Clear();
		}
	}

	[ThreadStatic] private static HashSet<NoitaEntity> _enemySeen;
	[ThreadStatic] private static Stack<NoitaEntity> _enemyPending;
	internal static bool IsNoitaEnemy(NoitaEntity entity) =>
		entity is NpcProxy { Npc.ModNPC: NoitaCreature { PuppetOf: < 0 } } ||
		entity is NpcProxy { Npc.ModNPC: PhysicsCreature } and not PhysicsCreatureProxy { PlayerPebble: true };

	private static bool MarksEnemy(NoitaEntity entity) => entity.HasTag(EnemyTag) || IsNoitaEnemy(entity);

	public static void Inherit(NoitaEntity child, NoitaEntity source)
	{
		if (child != null && (FromEnemy(child) || FromEnemy(source) || (CellOrigin.Flags & CellChunk.EnemyMatter) != 0)) child.Tags.Add(EnemyTag);
		if (child != null && (_environment || HasEnvironmentTag(source))) child.Tags.Add(EnvironmentTag);
	}
	public static bool AllowsSource(NoitaEntity source = null) => NoitaWorldConfig.EnemyTerrainDestruction || ((CellOrigin.Flags & CellChunk.EnemyMatter) == 0 && !FromEnemy(source ?? Source));

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static bool IsHouseWall(ushort wall) => wall != WallID.None && wall < Main.wallHouse.Length && Main.wallHouse[wall];

	private readonly struct HostBuildingWallGrid(int width, int height) : IBuildingWallGrid
	{
		public int Width => width;
		public int Height => height;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public bool HasBuildingWall(int x, int y) => IsHouseWall(Main.tile[x, y].WallType);
	}

	/// <summary>True when tile (x, y) itself sits directly in front of a qualifying player housing wall.</summary>
	public static bool HasBuildingWall(int x, int y) =>
		WorldGen.InWorld(x, y) && (uint)x < Main.tile.Width && (uint)y < Main.tile.Height && IsHouseWall(Main.tile[x, y].WallType);

	/// <summary>
	/// True when tile (x, y) is protected by "Except buildings": either directly in front of a qualifying
	/// player housing wall or in its 1-tile 8-neighbor outer border (Chebyshev distance &lt;= 1, including corners).
	/// </summary>
	public static bool IsBuilding(int x, int y)
	{
		if (!WorldGen.InWorld(x, y))
			return false;
		var grid = new HostBuildingWallGrid(Math.Min(Main.maxTilesX, (int)Main.tile.Width), Math.Min(Main.maxTilesY, (int)Main.tile.Height));
		return BuildingProtection.IsProtectedTile(in grid, x, y);
	}

	/// <summary>Shared by spell cuts, explosions, material conversion, chemistry and client terrain previews.</summary>
	public static bool IsProtectedTile(int x, int y)
	{
		if (!WorldGen.InWorld(x, y, 1)) return false;
		Tile tile = Main.tile[x, y];
		if (tile.HasTile && (NoitaWorldConfig.ProtectPlatforms && TileID.Sets.Platforms[tile.TileType] ||
			NoitaWorldConfig.ProtectRopes && Main.tileRope[tile.TileType] ||
			NoitaWorldConfig.ProtectTorches && TileID.Sets.Torch[tile.TileType])) return true;
		if (!NoitaWorldConfig.ProtectTorches || !tile.HasTile) return false;
		if (SupportsTorch(x, y)) return true;
		// Native tree framing and falling sand can remove a whole support column after a lower block changes.
		// Preserve the foundation of such a column too, while ordinary tools retain Terraria's own behavior.
		for (int ty = y - 1; ty > 1; ty--) {
			Tile above = Main.tile[x, ty];
			if (!above.HasTile || !(TileID.Sets.Falling[above.TileType] || Main.tileSand[above.TileType] || WorldGen.IsTreeType(above.TileType))) break;
			if (SupportsTorch(x, ty)) return true;
		}
		return false;
	}

	private static bool SupportsTorch(int x, int y)
	{
		Tile tile = Main.tile[x, y];
		// CheckTorch can remove a torch when its support is cut or reshaped. Keep the current anchor too;
		// a background wall already supplies an independent anchor. Frames follow Terraria.CheckTorch.
		bool AnchoredTorch(int tx, int ty, int frame) {
			Tile torch = Main.tile[tx, ty];
			return torch.HasTile && TileID.Sets.Torch[torch.TileType] && torch.WallType == WallID.None && torch.TileFrameX % 66 == frame;
		}
		if (AnchoredTorch(x, y - 1, 0) || AnchoredTorch(x + 1, y, 22) || AnchoredTorch(x - 1, y, 44)) return true;
		// A tree-mounted torch also checks the trunk immediately above and below its side anchor.
		if (WorldGen.IsTreeType(tile.TileType))
			return AnchoredTorch(x + 1, y - 1, 22) || AnchoredTorch(x + 1, y + 1, 22) ||
				AnchoredTorch(x - 1, y - 1, 44) || AnchoredTorch(x - 1, y + 1, 44);
		return false;
	}

	public static bool CanDamageTile(int x, int y, NoitaEntity source = null) => WorldGen.InWorld(x, y) &&
		!Multiplayer.CastOwnerGround.DelegatesCut(x, y) && AllowsTileDamageInWorld(x, y, source);

	internal static bool AllowsTileDamageInWorld(int x, int y, NoitaEntity source) =>
		!IsProtectedTile(x, y) && AllowsSource(source) && (NoitaWorldConfig.TerrainOnTiles switch {
		MatterTileMode.Off => false,
		MatterTileMode.ExceptBuildings => !IsBuilding(x, y),
		_ => true,
	}) && (!FromEnvironment && !HasEnvironmentTag(source) || !ProtectsMechanism(x, y));

	internal static bool ProtectsMechanism(int x, int y)
	{
		Tile tile = Main.tile[x, y];
		if (Circuit(tile)) return true;
		if (!tile.HasTile) return false;
		// Terraria reframes neighbours after losing a support tile. Preserve the immediate anchors as well.
		for (int dy = -1; dy <= 1; dy++)
			for (int dx = -1; dx <= 1; dx++)
				if (WorldGen.InWorld(x + dx, y + dy) && Circuit(Main.tile[x + dx, y + dy])) return true;
		return false;
	}

	internal static bool Circuit(Tile tile) => tile.RedWire || tile.BlueWire || tile.GreenWire || tile.YellowWire || tile.HasActuator ||
		tile.HasTile && tile.TileType is TileID.ShadowOrbs or TileID.Traps or TileID.GeyserTrap or TileID.Explosives or
			TileID.PressurePlates or TileID.WeightedPressurePlate or TileID.ProjectilePressurePad or TileID.Switches or
			TileID.Lever or TileID.Detonator or TileID.Timers or TileID.LogicSensor;

	internal static Rectangle Footprint(int x, int y, Tile tile)
	{
		if (Main.tileFrameImportant[tile.TileType] && TileObjectData.GetTileData(tile) is { } data) {
			var origin = TileObjectData.TopLeft(x, y);
			return new Rectangle(origin.X, origin.Y, data.Width, data.Height);
		}
		// CheckPot and CheckOrb decode these older 2×2 objects directly from their 18px frames.
		if (tile.TileType is TileID.Pots or TileID.ShadowOrbs)
			return new Rectangle(x - tile.TileFrameX / 18 % 2, y - tile.TileFrameY / 18 % 2, 2, 2);
		return new Rectangle(x, y, 1, 1);
	}

	internal static bool CanDamageFootprint(Rectangle footprint, NoitaEntity source = null)
	{
		for (int y = footprint.Top; y < footprint.Bottom; y++)
			for (int x = footprint.Left; x < footprint.Right; x++)
				if (!CanDamageTile(x, y, source))
					return false;
		return true;
	}
}
