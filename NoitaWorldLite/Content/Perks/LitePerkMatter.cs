using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Perks;

public sealed partial class LitePerkMatter : ModPlayer
{
	private const string NativePerks = "data/entities/misc/perks/";
	private const string Freeze = "FREEZE_FIELD", IgniteGas = "FIRE_GAS", Dissolve = "DISSOLVE_POWDERS";
	private const string Electrify = "ELECTRICITY", GrowFungi = "MOLD", SporeDisease = "FUNGAL_DISEASE";
	private const string GrowRats = "VOMIT_RATS";
	private const int MaxPowderCells = 32, MaxPowderMinions = 8, MaxPendingPowders = 2048;
	private const int PowderLife = 180;
	private static readonly int[] ExtinguishPlayerBuffs = [BuffID.OnFire, BuffID.OnFire3];
	private NoitaEntity _fungalAura;
	private readonly List<(NpcProxy Proxy, string Id)> _minions = new();

	private bool Has(string id) => Player.GetModPlayer<LitePerkPlayer>().Has(id);
	internal static bool HasFireWard(Player player)
	{
		var perks = player.GetModPlayer<LitePerkMatter>();
		return perks.Has(Freeze) || perks.Has("BLEED_OIL");
	}
	internal static bool HasToxicWard(Player player) => player.GetModPlayer<LitePerkMatter>().Has("BLEED_GAS");
	internal static bool HasElectricWard(Player player) => player.GetModPlayer<LitePerkMatter>().Has(Electrify);
	internal static bool HasSlimeWard(Player player) => player.GetModPlayer<LitePerkMatter>().Has("BLEED_SLIME");
	internal static float ExtraTaken(Player player, string damageType)
	{
		var perks = player.GetModPlayer<LitePerkMatter>();
		return damageType switch {
			"projectile" when perks.Has("BLEED_SLIME") => 0.75f,
			"explosion" when perks.Has("EXPLODING_CORPSES") => 0,
			"explosion" when perks.Has("REVENGE_EXPLOSION") => 0.75f,
			_ => 1,
		};
	}

	public override void SaveData(TagCompound tag)
	{
		SaveCooldowns(tag);
	}

	public override void LoadData(TagCompound tag)
	{
		LoadCooldowns(tag);
	}

	public override void PostUpdate()
	{
		if (!Authority.IsOwner || TWorld.Instance is not { } tw || MatterSystem.World is not { } cells)
			return;
		TrimMinions(disconnected: false);
		if (Player.dead || PlayerCessation.IsAbsent(Player)) {
			RemoveAura();
			return;
		}
		bool freeze = Has(Freeze), fire = Has(IgniteGas), dissolve = Has(Dissolve), electric = Has(Electrify),
			mold = Has(GrowFungi), fungal = Has(SporeDisease);
		if (!(freeze || fire || dissolve || electric || mold || fungal)) {
			RemoveAura();
			return;
		}
		PlayerProxy owner = tw.PlayerEntity(Player);
		using var source = TerrainProtection.Enter(owner);
		var native = Fields.GetValue(cells.Rules, _ => new NativeFields());
		Vector2 center = InheritTransformBehaviour.NativePlayerPosition(owner) * NoitaScale.Px;
		ulong phase = Main.GameUpdateCount + (uint)Player.whoAmI;
		if (freeze) {
			Convert(cells, center, native.Freeze, FieldOperation.Freeze);
			Extinguish(tw, cells, center, native.Extinguish.F("radius", 30));
		}
		if (fire)
			Convert(cells, center, native.Fire, FieldOperation.Gas);
		if (dissolve)
			DissolveAt(cells, center, native.Powder);
		if (electric && phase % (uint)Math.Max(1, native.Electric.I("emission_interval_frames", 32)) == 0) {
			var (x, y) = Matter.Cell(center);
			int spawned = 0;
			cells.Electricity.Emit(x, y, native.Electric.I("radius", 24), (i, j) => {
				if (spawned >= 12 || !CanReact(cells, i, j))
					return;
				Electric.SpawnPerkWalker(i, j, owner, (sx, sy) => CanReact(cells, sx, sy));
				spawned++;
			});
		}
		if (mold)
			Convert(cells, center, native.Mold, FieldOperation.Fungus, owner);
		UpdateFungalAura(tw, owner, center, fungal, phase);
	}

	private sealed class NativeFields
	{
		public readonly NoitaComponent Freeze = Native("freeze_field.xml", "MagicConvertMaterialComponent", c => c.Attrs.ContainsKey("from_material_array"));
		public readonly NoitaComponent Extinguish = Native("freeze_field.xml", "MagicConvertMaterialComponent", c => c.Attr("extinguish_fire") == "1");
		public readonly NoitaComponent Fire = Native("fire_gas.xml", "MagicConvertMaterialComponent");
		public readonly NoitaComponent Powder = Native("dissolve_powders.xml", "CellEaterComponent");
		public readonly NoitaComponent Electric = Native("electricity.xml", "ElectricitySourceComponent");
		public readonly NoitaComponent Mold = Native("slime_fungus.xml", "MagicConvertMaterialComponent");
		public readonly NoitaComponent Vomit = Native("vomit_rats.xml", "MagicConvertMaterialComponent", c => c.Attr("from_material") == "vomit");
	}
	private static readonly ConditionalWeakTable<NoitaMaterials, NativeFields> Fields = new();
	private sealed record ConversionMap(NoitaMaterials Rules, ushort[] Values);
	private static readonly ConditionalWeakTable<NoitaComponent, ConversionMap> Conversions = new();
	private static readonly ConditionalWeakTable<NoitaComponent, HashSet<ushort>> EatenPowders = new();

	private static NoitaComponent Native(string file, string type, Func<ComponentDef, bool> matches = null)
	{
		ComponentDef def = NoitaRuntime.Factory.Xml.Load(NativePerks + file)?.Components
			.FirstOrDefault(c => c.Type == type && (matches == null || matches(c)));
		if (def != null)
			return NoitaRuntime.Factory.CreateComponent(def, dataOnly: true);
		NoitaWorldMod.Instance?.Logger.Warn($"Lite perk has no original {type} in {file}.");
		return new(type);
	}

	private enum FieldOperation { Freeze, Gas, Fungus }

	private static void Convert(CellWorld cells, Vector2 center, NoitaComponent native, FieldOperation op, PlayerProxy owner = null)
	{
		var (cx, cy) = Matter.Cell(center);
		int radius = native.I("radius");
		if (radius <= 0)
			return;
		if (Conversions.TryGetValue(native, out var old) && old.Rules != cells.Rules) Conversions.Remove(native);
		ushort[] map = Conversions.GetValue(native, c => new(cells.Rules, MaterialConversion.Map(c, cells.Rules))).Values;
		int changes = 0;
		int max = op == FieldOperation.Fungus ? MaxPowderCells : int.MaxValue;
		for (int y = cy - radius; y <= cy + radius && changes < max; y++)
			for (int x = cx - radius; x <= cx + radius && changes < max; x++) {
				if (!Within(x - cx, y - cy, radius))
					continue;
				ushort material = cells.Get(x, y), to = map[material];
				if (to == material || !CanReact(cells, x, y))
					continue;
				if (op == FieldOperation.Fungus) {
					if (PlacePowder(cells, x, y, to, owner, FungusPowder))
						changes++;
				}
				else if (cells.ConvertFieldCell(x, y, to))
					changes++;
			}
		Matter.CellsTouched += changes;
		if (op != FieldOperation.Freeze)
			return;
		// Host tiles in the same connected patch share the exact unit budget. Freeze it from the bottom up.
		int tileRadius = (radius + WorldScale.TileMask) >> WorldScale.TileBits;
		int tx = cx >> WorldScale.TileBits, ty = cy >> WorldScale.TileBits;
		int half = WorldScale.NoitaPixelsPerTile / 2;
		Matter.CellsTouched += cells.ConvertHostLiquidRegion(HostLiquids(), map);

		IEnumerable<(int X, int Y)> HostLiquids()
		{
			if (!TerrainProtection.AllowsSource())
				yield break;
			for (int y = ty - tileRadius; y <= ty + tileRadius; y++)
				for (int x = tx - tileRadius; x <= tx + tileRadius; x++) {
					if (!Within((x << WorldScale.TileBits) + half - cx, (y << WorldScale.TileBits) + half - cy, radius) ||
						!MatterSystem.ChemistryAllowed(x, y))
						continue;
					yield return (x, y);
				}
		}
	}

	private static void Extinguish(TWorld tw, CellWorld cells, Vector2 center, float radius)
	{
		var (cx, cy) = Matter.Cell(center);
		int r = (int)MathF.Ceiling(radius);
		for (int y = cy - r; y <= cy + r; y++)
			for (int x = cx - r; x <= cx + r; x++)
				if (Within(x - cx, y - cy, r) && cells.Get(x, y) != 0 && CanReact(cells, x, y))
					cells.Extinguish(x, y);

		float worldRadius = radius * NoitaScale.Px;
		foreach (Player p in Main.ActivePlayers)
			if (!p.dead && Explosion.Overlaps(p.Hitbox, center, worldRadius) &&
				(p.onFire || NativeStatuses.Has(tw.PlayerEntity(p), "ON_FIRE"))) {
				NativeStatuses.PutOut(tw.PlayerEntity(p));
				TerrariaPowderAndInstrumentBridge.ClearPlayerBuffs(p, ExtinguishPlayerBuffs);
			}
		foreach (NPC npc in Main.ActiveNPCs)
			if (!TWorld.IsTargetProxy(npc) && Explosion.Overlaps(npc.Hitbox, center, worldRadius) &&
				(npc.onFire || NativeStatuses.Has(tw.NpcEntity(npc), "ON_FIRE"))) {
				NativeStatuses.PutOut(tw.NpcEntity(npc));
				if (npc.FindBuffIndex(BuffID.OnFire) is var b and >= 0)
					npc.DelBuff(b);
			}
	}

	private static void DissolveAt(CellWorld cells, Vector2 center, NoitaComponent native)
	{
		if (!TerrainProtection.AllowsSource())
			return;
		int r = native.I("radius");
		if (r <= 0)
			return;
		float chance = native.I("eat_probability", 50) * 0.01f;
		var (cx, cy) = Matter.Cell(center);
		HashSet<ushort> powders = EatenPowders.GetValue(native, c => c.S("materials")
			.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
			.Select(cells.Rules.Id).Where(m => m != 0).ToHashSet());
		for (int y = cy - r; y <= cy + r; y++)
			for (int x = cx - r; x <= cx + r; x++) {
				if (!Within(x - cx, y - cy, r))
					continue;
				ushort m = cells.Get(x, y);
				if (m == 0 || !powders.Contains(m) ||
					!TerrainProtection.CanDamageTile(x >> WorldScale.TileBits, y >> WorldScale.TileBits) ||
					!CanChangeSource(cells, x, y))
					continue;
				if (Main.rand.NextFloat() < chance && cells.Set(x, y, 0))
					Matter.CellsTouched++;
			}
		int tx = cx >> WorldScale.TileBits, ty = cy >> WorldScale.TileBits;
		int tr = (r + WorldScale.TileMask) >> WorldScale.TileBits;
		for (int y = ty - tr; y <= ty + tr; y++)
			for (int x = tx - tr; x <= tx + tr; x++) {
				if (!TerrainProtection.CanDamageTile(x, y) || !Explosion.TileTouched(x, y, center, r * NoitaScale.Px))
					continue;
				Tile tile = Main.tile[x, y];
				if (tile.HasTile && powders.Contains(MatterSystem.MaterialOfTile(x, y, tile)) && Main.rand.NextFloat() < chance)
					CellEaterBehaviour.EatTile(x, y, CellEaterBehaviour.BaseMaxDurability);
			}
	}

	private static bool Within(int x, int y, int radius) => x * x + y * y <= radius * radius;
	private static bool CanReact(CellWorld cells, int x, int y) =>
		MatterSystem.ChemistryAllowed(x >> WorldScale.TileBits, y >> WorldScale.TileBits) && CanChangeSource(cells, x, y);

	private static bool CanChangeSource(CellWorld cells, int x, int y) =>
		TerrainProtection.AllowsSource() && (NoitaWorldConfig.EnemyTerrainDestruction ||
			(cells.FlagsAt(x, y) & CellChunk.EnemyMatter) == 0);

	internal const string FungalAuraFile = NativePerks + "fungal_disease.xml";

	private void UpdateFungalAura(TWorld tw, PlayerProxy owner, Vector2 center, bool equipped, ulong phase)
	{
		if (!equipped) {
			RemoveAura();
			return;
		}
		if (phase % 2 != 0)
			return;
		bool threat = false;
		foreach (NPC npc in Main.ActiveNPCs)
			if (Eligible(npc)) {
				NoitaEntity target = tw.NpcEntity(npc);
				if (target == null || Vector2.DistanceSquared(NoitaScale.ToWorld(target), center) > (64 * NoitaScale.Px) * (64 * NoitaScale.Px))
					continue;
				threat = true;
				break;
			}
		var (x, y) = Matter.Cell(center);
		bool active = threat && MatterSystem.ChemistryAllowed(x >> WorldScale.TileBits, y >> WorldScale.TileBits);
		if (_fungalAura is not { Alive: true }) {
			if (!active || tw.Factory.Create(tw, FungalAuraFile, center.X / NoitaScale.Px, center.Y / NoitaScale.Px) is not { } aura)
				return;
			// The host replaces the hostile query. The installed spore Lua and both emitters keep their own clocks.
			foreach (NoitaComponent c in aura.Components)
				if (c.TypeName == "LuaComponent" && !c.Tags.Contains("fungal_disease"))
					c.Enabled = false;
			owner.AddChild(aura);
			_fungalAura = aura;
			tw.Activate(aura);
		}
		foreach (NoitaComponent c in _fungalAura.Components)
			if (c.Tags.Contains("fungal_disease"))
				c.Enabled = active;
	}

	private void RemoveAura()
	{
		if (_fungalAura is { Alive: true } aura)
			aura.World.Kill(aura);
		_fungalAura = null;
	}

	public override void PlayerDisconnect()
	{
		RemoveAura();
		TrimMinions(disconnected: true);
	}

	private void TrimMinions(bool disconnected)
	{
		for (int i = _minions.Count - 1; i >= 0; i--) {
			var (proxy, id) = _minions[i];
			if (proxy.Alive && proxy.Npc.active) {
				if (!disconnected && !Player.dead && Has(id))
					continue;
				proxy.World.Unload(proxy);
				proxy.Npc.active = false;
				if (Main.netMode == NetmodeID.Server)
					NetMessage.SendData(MessageID.SyncNPC, number: proxy.Npc.whoAmI);
			}
			_minions.RemoveAt(i);
		}
	}

	private static bool Eligible(NPC npc) => npc.active && ValidTarget(npc);

	private const string FungusPowder = "data/entities/misc/fungus_powder.xml";
	private const string RatPowder = "data/entities/misc/rat_powder.xml";
	private const string PowderTag = "lite_perk_powder_minion";
	private readonly record struct PowderKey(uint Origin, uint Born, string File);
	private sealed class PowderSources
	{
		public readonly Dictionary<PowderKey, (PlayerProxy Owner, long Until)> Pending = new();
		public long LastCleanup;
	}
	private static readonly ConditionalWeakTable<CellWorld, PowderSources> Powders = new();

	private static bool PlacePowder(CellWorld cells, int x, int y, ushort material, PlayerProxy owner, string file)
	{
		if (material == 0)
			return false;
		var sources = Powders.GetValue(cells, _ => new PowderSources());
		if (cells.Frame - sources.LastCleanup >= PowderLife) {
			sources.LastCleanup = cells.Frame;
			foreach (var pair in sources.Pending.Where(p => p.Value.Until < cells.Frame).ToArray())
				sources.Pending.Remove(pair.Key);
		}
		if (sources.Pending.Count >= MaxPendingPowders || !cells.Set(x, y, material) || cells.MarkPerkPowder(x, y) is not { } birth)
			return false;
		sources.Pending[new(birth.Origin, birth.Born, file)] = (owner, cells.Frame + PowderLife);
		return true;
	}

	internal static bool HandlePowder(CellWorld cells, CellEvent e)
	{
		if (e.S is not (FungusPowder or RatPowder))
			return false;
		if (!Powders.TryGetValue(cells, out var sources) ||
			!sources.Pending.Remove(new(unchecked((uint)e.A), unchecked((uint)e.B), e.S), out var pending) ||
			pending.Until < cells.Frame || pending.Owner is not { Alive: true, Player: { active: true, dead: false } } owner ||
			TWorld.Instance is not { } tw || !ReferenceEquals(tw, owner.World) ||
			NoitaRandom.ProceduralInt(e.X, e.Y, tw.Random.Seed, 1, 20) != 5 ||
			!CanReact(cells, e.X, e.Y))
			return true;
		var perk = owner.Player.GetModPlayer<LitePerkMatter>();
		string id = e.S == FungusPowder ? GrowFungi : GrowRats;
		if (!perk.Has(id) || perk._minions.Count >= MaxPowderMinions)
			return true;
		NoitaEntity made = e.S == RatPowder ? LitePerkCompanions.SpawnNativeRat(tw, owner.Player, e.X, e.Y) :
			Runtime.Creatures.Spawn(tw, NativePerks + "fungus.xml", e.X, e.Y, charmed: true);
		if (made is NpcProxy minion) {
			minion.Tags.Add(PowderTag);
			minion.Tags.Add("summon_player");
			if (minion.First("ItemChestComponent", true) is { } loot) loot.Enabled = false;
			LitePerkCompanions.BindMinion(minion, owner.Player);
			perk._minions.Add((minion, id));
		}
		return true;
	}

	internal const string IngestionVomitFile = "data/entities/particles/vomit.xml";

	internal static Vector2 IngestionVomitHand(Player player) => NoitaScale.FromWorld(
		HeldWandLayer.GripWorld(player, player.direction > 0 ? 0 : MathHelper.Pi));

	internal static void SpawnIngestionVomit(TWorld world, PlayerProxy owner)
	{
		using var source = TerrainProtection.Enter(owner);
		world.SpawnRestored(IngestionVomitFile, owner.X, owner.Y, burst => {
			owner.AddChild(burst);
			if (burst.First<ParticleEmitterBehaviour>() is { } particles) {
				particles.VomitOwner = owner;
				particles.VomitPowderBudget = MaxPowderCells;
			}
		});
	}

	internal static bool ConvertVomitOnLanding(int ownerId, int x, int y, ushort material)
	{
		if (TWorld.Instance?.Get(ownerId) is not PlayerProxy { Player: { active: true, dead: false } } owner ||
			!owner.Player.GetModPlayer<LitePerkMatter>().Has(GrowRats) || MatterSystem.World is not { } cells ||
			material != cells.Rules.Id("vomit")) return false;
		Vector2 at = InheritTransformBehaviour.NativePlayerPosition(owner);
		int radius = Fields.GetValue(cells.Rules, _ => new NativeFields()).Vomit.I("radius", 20);
		if (Vector2.DistanceSquared(at, new(x, y)) > radius * radius) return false;
		ushort powder = Matter.Id("rat_powder");
		cells.MaterialAt(x, y, out bool occupied);
		if (occupied || powder == 0 || !CanReact(cells, x, y) || !PlacePowder(cells, x, y, powder, owner, RatPowder)) return false;
		Matter.CellsTouched++;
		return true;
	}

	internal static void EmitVomit(Player player, int cellCount)
	{
		if (!Authority.Write() || player.dead || TWorld.Instance is not { } tw || MatterSystem.World == null)
			return;
		cellCount = Math.Clamp(cellCount, 0, MaxPowderCells);
		PlayerProxy owner = tw.PlayerEntity(player);
		using var source = TerrainProtection.Enter(owner);
		Vector2 start = player.Center + new Vector2(player.direction * player.width / 2f, -player.height / 4f);
		int landingOwner = player.GetModPlayer<LitePerkMatter>().Has(GrowRats) ? owner.Id : 0;
		for (int i = 0; i < cellCount; i++) {
			Vector2 at = start + Main.rand.NextVector2Circular(16, 16);
			Matter.EmitOne(at, new Vector2(player.direction * Main.rand.NextFloat(2, 5), Main.rand.NextFloat(-3, 0)),
				Matter.Id("vomit"), useMaterialAlpha: false, landingOwner: landingOwner);
		}
	}
}
