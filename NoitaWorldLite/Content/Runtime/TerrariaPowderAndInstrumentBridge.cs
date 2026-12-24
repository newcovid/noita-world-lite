using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// Bridges Terraria world-conversion hooks (Clentaminator / powders / tile conversion),
/// Purification Powder &amp; Pure Spray stain/sludge cleansing, and client-only visual cues
/// for Terraria musical instruments (without triggering Kantele/Ocarina secret portals).
/// </summary>
public sealed class TerrariaPowderAndInstrumentBridge : ModSystem
{
	[ThreadStatic] private static int _convertDepth;
	private static NoitaMaterials _cachedMaterialRules;
	private static StatusList _cachedStatuses;
	private static StainRules _cachedStainRules;

	internal static long ConvertRefreshes { get; private set; }
	internal static long CleansedEntities { get; private set; }
	internal static long NeutralizedRadioactiveCells { get; private set; }
	internal static long InstrumentCuesEmitted { get; private set; }

	public override void Load()
	{
		On_WorldGen.Convert_int_int_int_int_bool_bool += OnConvert;
		On_WorldGen.ConvertTile_int_int_int += OnConvertTile;
	}

	public override void Unload()
	{
		On_WorldGen.Convert_int_int_int_int_bool_bool -= OnConvert;
		On_WorldGen.ConvertTile_int_int_int -= OnConvertTile;
		ResetDiagnostics();
		_cachedMaterialRules = null;
		_cachedStatuses = null;
		_cachedStainRules = null;
	}

	public override void OnWorldUnload() => ResetDiagnostics();

	private static void ResetDiagnostics()
	{
		ConvertRefreshes = 0;
		CleansedEntities = 0;
		NeutralizedRadioactiveCells = 0;
		InstrumentCuesEmitted = 0;
	}

	private static void OnConvert(On_WorldGen.orig_Convert_int_int_int_int_bool_bool orig,
		int i, int j, int conversionType, int size, bool tiles, bool walls)
	{
		_convertDepth++;
		try {
			orig(i, j, conversionType, size, tiles, walls);
		}
		finally {
			_convertDepth--;
		}
		if (tiles && !WorldGen.generatingWorld && Authority.Write() && MatterSystem.World != null) {
			var box = WeatherAndPowderPolicy.ClampTileBox(i - size, j - size, i + size, j + size, Main.maxTilesX, Main.maxTilesY);
			if (box.Valid) {
				MatterSystem.TilesChanged(box.X0, box.Y0, box.X1, box.Y1);
				WorldReplication.TileChanged(box.X0, box.Y0, box.Width, box.Height);
				ConvertRefreshes++;
			}
		}
	}

	private static void OnConvertTile(On_WorldGen.orig_ConvertTile_int_int_int orig, int i, int j, int newType)
	{
		orig(i, j, newType);
		if (_convertDepth == 0 && !WorldGen.generatingWorld && Authority.Write() && MatterSystem.World != null) {
			var box = WeatherAndPowderPolicy.ClampTileBox(i, j, i, j, Main.maxTilesX, Main.maxTilesY);
			if (box.Valid) {
				MatterSystem.TilesChanged(box.X0, box.Y0, box.X1, box.Y1);
				WorldReplication.TileChanged(box.X0, box.Y0, 1, 1);
				ConvertRefreshes++;
			}
		}
	}

	internal static StainRules TryGetStainRules()
	{
		NoitaMaterials materials = MatterSystem.Rules;
		StatusList statuses = NoitaRuntime.Statuses;
		if (materials == null || statuses == null)
			return null;
		if (!ReferenceEquals(_cachedMaterialRules, materials) || !ReferenceEquals(_cachedStatuses, statuses) || _cachedStainRules == null) {
			_cachedMaterialRules = materials;
			_cachedStatuses = statuses;
			_cachedStainRules = new StainRules(materials, statuses);
		}
		return _cachedStainRules;
	}

	internal static void RecordCleansedEntity() => CleansedEntities++;
	internal static void RecordNeutralizedCell() => NeutralizedRadioactiveCells++;
	internal static void RecordInstrumentCue() => InstrumentCuesEmitted++;

	internal static readonly int[] PurifiedPlayerBuffs = [BuffID.Poisoned, BuffID.Confused];

	internal static bool ClearPlayerBuff(Player player, int buffId)
	{
		Span<int> single = stackalloc int[1];
		single[0] = buffId;
		return ClearPlayerBuffs(player, single);
	}

	internal static bool ClearPlayerBuffs(Player player, ReadOnlySpan<int> buffIds)
	{
		if (player == null || !player.active || buffIds.IsEmpty)
			return false;
		Span<ushort> batch = stackalloc ushort[ClearPlayerBuffsWire.MaxCount];
		int batchCount = 0;
		bool clearedAny = false;
		NetworkPeer peer = Main.netMode == NetmodeID.Server &&
			NetworkSession.Peers.TryGetValue(player.whoAmI, out NetworkPeer candidate) &&
			candidate is { Guard.Ready: true }
			? candidate
			: null;
		for (int i = 0; i < buffIds.Length; i++) {
			int buffId = buffIds[i];
			if (buffId <= 0 || buffId > ushort.MaxValue)
				continue;
			bool removedThis = false;
			int slot;
			while ((slot = player.FindBuffIndex(buffId)) >= 0) {
				player.DelBuff(slot);
				removedThis = true;
			}
			if (!removedThis)
				continue;
			clearedAny = true;
			if (peer == null)
				continue;
			batch[batchCount++] = (ushort)buffId;
			if (batchCount == batch.Length) {
				ushort[] chunk = batch.ToArray();
				NetworkSession.Send(peer, PacketKind.ClearPlayerBuffs, w => ClearPlayerBuffsWire.Write(w, chunk));
				batchCount = 0;
			}
		}
		if (peer != null && batchCount > 0) {
			ushort[] tail = batch[..batchCount].ToArray();
			NetworkSession.Send(peer, PacketKind.ClearPlayerBuffs, w => ClearPlayerBuffsWire.Write(w, tail));
		}
		return clearedAny;
	}

	internal static void ReceiveClearPlayerBuffs(BinaryReader reader)
	{
		ushort[] buffIds = ClearPlayerBuffsWire.Read(reader);
		if (Main.netMode != NetmodeID.MultiplayerClient || Main.gameMenu || Main.LocalPlayer is not { active: true } player)
			return;
		for (int i = 0; i < buffIds.Length; i++) {
			int buffId = buffIds[i];
			if (buffId > 0 && buffId < BuffLoader.BuffCount)
				player.ClearBuff(buffId);
		}
	}

	internal static bool IsTerrariaInstrument(int itemType) => itemType is
		ItemID.Bell or
		ItemID.Harp or
		ItemID.MagicalHarp or
		ItemID.IvyGuitar or
		ItemID.CarbonGuitar or
		ItemID.SparkleGuitar or
		ItemID.TheAxe;
}

internal sealed class PurificationBridgeProjectile : GlobalProjectile
{
	private long _lastPulseTick = -1;
	private int _neutralizedCells;

	public override bool InstancePerEntity => true;

	public override bool AppliesToEntity(Projectile entity, bool lateInstantiation) =>
		entity.type is ProjectileID.PurificationPowder or ProjectileID.PureSpray;

	public override void SetDefaults(Projectile entity)
	{
		_lastPulseTick = -1;
		_neutralizedCells = 0;
	}

	public override void OnSpawn(Projectile projectile, IEntitySource source)
	{
		_lastPulseTick = -1;
		_neutralizedCells = 0;
	}

	public override void AI(Projectile projectile)
	{
		if (!Authority.Write())
			return;
		long tick = (long)Main.GameUpdateCount;
		if (!WeatherAndPowderPolicy.CanPurifyCooldown(tick, _lastPulseTick))
			return;
		_lastPulseTick = tick;

		bool isPureSpray = projectile.type == ProjectileID.PureSpray;
		Rectangle sprayBox = projectile.Hitbox;
		int inflate = isPureSpray ? 20 : 12;
		sprayBox.Inflate(inflate, inflate);

		CleansePlayers(sprayBox);
		CleanseNpcs(sprayBox);

		int cap = isPureSpray
			? WeatherAndPowderPolicy.PureSprayNeutralizeCap
			: WeatherAndPowderPolicy.PurificationPowderNeutralizeCap;
		int radiusCells = isPureSpray
			? WeatherAndPowderPolicy.PureSprayRadiusCells
			: WeatherAndPowderPolicy.PurificationPowderRadiusCells;
		if (WeatherAndPowderPolicy.CanPurifyPulse(tick, -1, _neutralizedCells, cap))
			NeutralizeRadioactivePocket(projectile.Center, radiusCells, cap);
	}

	private static void CleansePlayers(Rectangle sprayBox)
	{
		StainRules stainRules = TerrariaPowderAndInstrumentBridge.TryGetStainRules();
		TWorld world = TWorld.Instance;

		foreach (Player player in Main.ActivePlayers) {
			if (player.dead || player.ghost || !player.Hitbox.Intersects(sprayBox))
				continue;

			bool cleansed = false;
			if (player.TryGetModPlayer(out NoitaEffectsPlayer effects)) {
				string[] effectNames = ["POISON", "BERSERK", "ALCOHOLIC", "DRUNK", "CONFUSION"];
				foreach (string name in effectNames) {
					if (WeatherAndPowderPolicy.IsPurifiableNegativeStatus(name) && effects.Has(name)) {
						effects.ForgetEffect(name);
						cleansed = true;
					}
				}
			}

			if (stainRules != null && Stains.StainedPixels(player) > 0 && player.TryGetModPlayer(out StainPlayer stainPlayer)) {
				const int px = WorldScale.WorldPixelsPerNoitaPixel;
				int w = Math.Max(1, (player.Hitbox.Width + px - 1) / px);
				int h = Math.Max(1, (player.Hitbox.Height + px - 1) / px);
				SpriteStains pixels = stainPlayer.Pixels(w, h);
				uint before = pixels.Revision;
				foreach (string status in new[] { "POISONED", "BERSERK", "ALCOHOLIC" }) {
					if (!WeatherAndPowderPolicy.IsPurifiableNegativeStatus(status))
						continue;
					int idx = stainRules.IndexOf(status);
					if (idx >= 0)
						pixels.Wipe(stainRules, idx);
				}
				if (pixels.Revision != before)
					cleansed = true;
			}

			if (world?.PlayerEntityIfAny(player) is { } proxy) {
				if (ClearTemporaryNegativeHolders(world, proxy))
					cleansed = true;
				if (NativeStatuses.Has(proxy, "POISON") &&
					!NativeStatuses.Has(proxy, "ON_FIRE") &&
					!NativeStatuses.Has(proxy, "RADIOACTIVE")) {
					NativeStatuses.Forget(proxy);
					cleansed = true;
				}
			}

			cleansed |= TerrariaPowderAndInstrumentBridge.ClearPlayerBuffs(player, TerrariaPowderAndInstrumentBridge.PurifiedPlayerBuffs);

			if (cleansed)
				TerrariaPowderAndInstrumentBridge.RecordCleansedEntity();
		}
	}

	private static void CleanseNpcs(Rectangle sprayBox)
	{
		TWorld world = TWorld.Instance;

		foreach (NPC npc in Main.ActiveNPCs) {
			if (npc.life <= 0 || !npc.Hitbox.Intersects(sprayBox))
				continue;
			bool shouldBeCountedAsBoss = (uint)npc.type < (uint)NPCID.Sets.ShouldBeCountedAsBoss.Length &&
				NPCID.Sets.ShouldBeCountedAsBoss[npc.type];
			if (!WeatherAndPowderPolicy.IsEligiblePurificationTarget(
					HostBossClassifier.IsBossOrPart(npc),
					shouldBeCountedAsBoss,
					npc.townNPC,
					npc.friendly,
					HostBossClassifier.IsCountsAsCritter(npc),
					npc.immortal,
					npc.dontTakeDamage,
					npc.realLife))
				continue;

			bool cleansed = false;
			cleansed |= ClearHostBuff(npc.FindBuffIndex, npc.DelBuff, BuffID.Poisoned);
			cleansed |= ClearHostBuff(npc.FindBuffIndex, npc.DelBuff, BuffID.Confused);

			if (npc.TryGetGlobalNPC(out NoitaEffectsNPC npcEffects)) {
				string[] effectNames = ["POISON", "BERSERK", "ALCOHOLIC", "DRUNK", "CONFUSION"];
				foreach (string name in effectNames) {
					if (WeatherAndPowderPolicy.IsPurifiableNegativeStatus(name) && npcEffects.ForgetEffect(name))
						cleansed = true;
				}
			}

			if (world?.NpcEntityIfAny(npc) is { } proxy) {
				if (ClearTemporaryNegativeHolders(world, proxy))
					cleansed = true;
				if (NativeStatuses.Has(proxy, "POISON") &&
					!NativeStatuses.Has(proxy, "ON_FIRE") &&
					!NativeStatuses.Has(proxy, "RADIOACTIVE")) {
					NativeStatuses.Forget(proxy);
					cleansed = true;
				}
			}

			if (cleansed) {
				npc.netUpdate = true;
				TerrariaPowderAndInstrumentBridge.RecordCleansedEntity();
			}
		}
	}

	private static bool ClearHostBuff(Func<int, int> findBuff, Action<int> delBuff, int buffId)
	{
		int slot = findBuff(buffId);
		if (slot < 0)
			return false;
		delBuff(slot);
		return true;
	}

	private static bool ClearTemporaryNegativeHolders(TWorld world, NoitaEntity target)
	{
		if (target.Children.Count == 0)
			return false;
		bool removed = false;
		for (int i = target.Children.Count - 1; i >= 0; i--) {
			NoitaEntity child = target.Children[i];
			if (!child.Alive)
				continue;
			bool hasPurifiable = false;
			foreach (NoitaComponent comp in child.ComponentsOf("GameEffectComponent")) {
				int frames = comp.I("frames", -1);
				if (frames > 0 && WeatherAndPowderPolicy.IsPurifiableNegativeStatus(comp.S("effect"))) {
					hasPurifiable = true;
					break;
				}
			}
			if (hasPurifiable) {
				world.Kill(child);
				removed = true;
			}
		}
		return removed;
	}

	private void NeutralizeRadioactivePocket(Vector2 centerWorld, int radiusCells, int projectileCap)
	{
		if (MatterSystem.World is not { } cells || cells.Rules is not { } rules ||
			NoitaWorldConfig.MatterOnTiles == MatterTileMode.Off)
			return;
		if (!WeatherAndPowderPolicy.CanNeutralizeMaterial("radioactive_liquid"))
			return;

		ushort radioactiveId = rules.Id("radioactive_liquid");
		ushort waterId = rules.Id("water");
		if (radioactiveId == 0 || waterId == 0)
			return;

		int cx = (int)MathF.Floor(centerWorld.X / WorldScale.WorldPixelsPerNoitaPixel);
		int cy = (int)MathF.Floor(centerWorld.Y / WorldScale.WorldPixelsPerNoitaPixel);
		int rSq = radiusCells * radiusCells;
		int pulseConverted = 0;

		for (int dy = -radiusCells; dy <= radiusCells && pulseConverted < WeatherAndPowderPolicy.PurificationNeutralizeCapPerPulse && _neutralizedCells < projectileCap; dy++) {
			for (int dx = -radiusCells; dx <= radiusCells && pulseConverted < WeatherAndPowderPolicy.PurificationNeutralizeCapPerPulse && _neutralizedCells < projectileCap; dx++) {
				if (dx * dx + dy * dy > rSq)
					continue;
				int x = cx + dx, y = cy + dy;
				if (!cells.InBounds(x, y) || cells.IsExternalSolid(x, y) || cells.Get(x, y) != radioactiveId)
					continue;
				int tx = x >> WorldScale.TileBits, ty = y >> WorldScale.TileBits;
				if (!MatterSystem.ChemistryAllowed(tx, ty) || TerrainProtection.IsBuilding(tx, ty) || TerrainProtection.IsProtectedTile(tx, ty))
					continue;
				if (cells.Set(x, y, waterId, overwriteSolids: false)) {
					pulseConverted++;
					_neutralizedCells++;
					TerrariaPowderAndInstrumentBridge.RecordNeutralizedCell();
				}
			}
		}
	}
}

internal sealed class InstrumentVisualPlayer : ModPlayer
{
	private long _lastCueTick = -100;

	public override void Initialize() => _lastCueTick = -100;
	public override void OnEnterWorld() => _lastCueTick = -100;

	public override void PostUpdate()
	{
		if (Main.dedServ || Main.gameMenu || Player.whoAmI != Main.myPlayer || Player.dead || Player.ghost)
			return;
		Item held = Player.HeldItem;
		if (held == null || held.IsAir || !TerrariaPowderAndInstrumentBridge.IsTerrariaInstrument(held.type))
			return;
		if (Player.itemAnimation <= 0)
			return;
		long now = (long)Main.GameUpdateCount;
		if (!Player.ItemAnimationJustStarted && now - _lastCueTick < 10)
			return;
		_lastCueTick = now;

		Vector2 origin = Player.Top + new Vector2(Player.direction * 10f, -6f);
		Color tint = held.type switch {
			ItemID.Bell => new Color(255, 220, 120),
			ItemID.IvyGuitar => new Color(135, 240, 150),
			ItemID.CarbonGuitar => new Color(130, 195, 255),
			ItemID.SparkleGuitar => new Color(245, 165, 255),
			ItemID.TheAxe => new Color(255, 110, 130),
			_ => new Color(180, 225, 255),
		};
		Dust cue = Dust.NewDustPerfect(origin, DustID.MagicMirror, new Vector2(Player.direction * 0.45f, -1.1f),
			Alpha: 90, newColor: tint, Scale: 0.9f);
		cue.noGravity = true;
		TerrariaPowderAndInstrumentBridge.RecordInstrumentCue();
	}
}
