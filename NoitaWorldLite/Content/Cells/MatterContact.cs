using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Xna.Framework;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Cells;

/// <summary>
/// What touching matter does to players and NPCs, taken from Noita's own data where it has it:
/// - stains: each material's &lt;Stains&gt; status effects (water → Wet, oil → Oiled, slime → Slimed...) through the same
///   Noita → Terraria buff mapping spells use;
/// - damage: the player's DamageModelComponent materials_that_damage / materials_how_much_damage (acid, poison,
///   cursed rock...), per frame of contact, in Noita units × 25 × the world's tier multiplier;
/// - fire: flames and burning matter set creatures on fire, water puts them out;
/// - ordinary players and Noita creatures use their own DamageModel for lava. Player equipment protects both liquid owners.
/// </summary>
public sealed class MatterContact : ModSystem
{
	private static readonly int[] BurningPlayerBuffs = [BuffID.OnFire, BuffID.OnFire3];
	private static float[] _damage = Array.Empty<float>();
	private static float[] _radioactiveWardDamage = Array.Empty<float>();
	private static ushort _lava, _water;
	private static ColdProfile _cold;
	private static readonly Dictionary<int, (object owner, float total)> PlayerAcc = new(), NpcAcc = new();
	private static readonly HashSet<ushort> Touched = new();
	/// <summary>The material that hurt each player most in their last touch (its death message names it).</summary>
	private static readonly Dictionary<int, ushort> PlayerWorst = new();
	private static ushort _worst;

	public override void Load()
	{
		IL_NPC.Collision_LavaCollision += RouteNpcLavaDamage;
		IL_Player.Update += RoutePlayerLavaDamage;
	}

	public override void Unload()
	{
		IL_NPC.Collision_LavaCollision -= RouteNpcLavaDamage;
		IL_Player.Update -= RoutePlayerLavaDamage;
	}

	private static bool HasNativeLavaModel(NPC npc) => npc.ModNPC is NoitaCreature or PhysicsCreature;

	private static bool UsesPlayerLavaScan(Player p) =>
		_lava != 0 && _cold.Material != 0 && !Main.remixWorld && !p.shimmering && p.gravDir == 1 && !p.mount.Active &&
		PlayerPolymorph.ShapeOf(p) < 0 && p.GetModPlayer<PlayerShape>().OriginalLifeActive &&
		!p.GetModPlayer<MatterContactPlayer>().ColdUsesHitbox &&
		(Main.netMode == NetmodeID.MultiplayerClient ? NetworkSession.Ready : TWorld.Instance != null && MatterSystem.World != null);

	private static void RoutePlayerLavaDamage(ILContext il)
	{
		var cursor = new ILCursor(il);
		cursor.GotoNext(MoveType.After, i => i.MatchCall(typeof(Collision), nameof(Collision.LavaCollision)));
		cursor.GotoNext(MoveType.After, i => i.MatchLdfld<Player>(nameof(Player.lavaImmune)));
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.EmitDelegate<Func<bool, Player, bool>>(PlayerLavaGuard);
	}

	private static bool PlayerLavaGuard(bool immune, Player player)
	{
		if (immune || !UsesPlayerLavaScan(player)) return immune;
		if (player.lavaTime <= 0) return true;
		// The local host spends its own charm time. Player.Update skips this decrement on a dedicated server.
		var contact = player.GetModPlayer<MatterContactPlayer>();
		if (contact.LavaGraceTick != Main.GameUpdateCount) {
			contact.LavaGraceTick = Main.GameUpdateCount;
			if (Main.netMode == NetmodeID.Server && player.hurtCooldowns[4] <= 0) player.lavaTime--;
		}
		return false;
	}

	private static void RouteNpcLavaDamage(ILContext il)
	{
		// The host has already set lavaWet here. Its damage guard also covers the OnFire buff and strike packet.
		var cursor = new ILCursor(il);
		cursor.GotoNext(MoveType.After, i => i.MatchLdfld<NPC>(nameof(NPC.lavaImmune)));
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.EmitDelegate<Func<bool, NPC, bool>>((immune, npc) => immune || HasNativeLavaModel(npc) || TWorld.IsTargetProxy(npc));
	}

	public override void PostSetupContent() => Build();
	public override void OnWorldLoad()
	{
		if (MatterSystem.Rules is { } rules && _damage.Length != rules.Table.Count) Build();
	}
	public override void OnWorldUnload()
	{
		PlayerAcc.Clear();
		PlayerWorst.Clear();
		NpcAcc.Clear();
		Touched.Clear();
		foreach (Player player in Main.ActivePlayers)
			player.GetModPlayer<MatterContactPlayer>().ResetCold();
	}

	private static void Build()
	{
		if (MatterSystem.Rules is not { } rules || NoitaRuntime.Factory == null)
			return;
		_damage = new float[rules.Table.Count];
		_radioactiveWardDamage = new float[rules.Table.Count];
		_lava = rules.Id("lava");
		_water = rules.Id("water");
		_cold = default;
		try {
			EntityDef def = NoitaRuntime.Factory.Xml.Load("data/entities/player_base.xml");
			foreach (ComponentDef c in def?.Components ?? new List<ComponentDef>()) {
				if (c.Type != "DamageModelComponent")
					continue;
				string[] mats = c.Attr("materials_that_damage", "").Split(',', StringSplitOptions.TrimEntries);
				string[] amounts = c.Attr("materials_how_much_damage", "").Split(',', StringSplitOptions.TrimEntries);
				for (int k = 0; k < mats.Length && k < amounts.Length; k++)
					if (rules.Id(mats[k]) is var m and > 0)
						_damage[m] = NoitaComponent.ToFloat(amounts[k], 0);
			}
			Array.Copy(_damage, _radioactiveWardDamage, _damage.Length);
			foreach (string material in EnemyPerkRules.RadioactiveMaterials)
				if (rules.Id(material) is var id and > 0) _radioactiveWardDamage[id] = 0;
			ushort cold = rules.Id("blood_cold_vapour");
			if (cold > 0 && !TryLoadColdProfile(cold))
				Diagnose("cold vapour: unsupported player material damage configuration");
		}
		catch (Exception e) {
			NoitaWorldMod.Instance?.Logger.Warn("MatterContact: no material damage table: " + e.Message);
		}
	}

	private readonly record struct ColdProfile(ushort Material, int Minimum, float Rate, float FeetBelowOrigin);

	private static bool TryLoadColdProfile(ushort material)
	{
		EntityDef player = NoitaRuntime.Factory.Xml.Load("data/entities/player.xml");
		var damage = player?.Components.FirstOrDefault(c => c.Type == "DamageModelComponent");
		var character = player?.Components.FirstOrDefault(c => c.Type == "CharacterDataComponent");
		if (damage == null || character == null || !NoitaComponent.ToBool(damage.Attr("materials_damage")))
			return false;
		string proportional = damage.Attr("materials_damage_proportional_to_maxhp", "0");
		if (proportional != "0" && (!bool.TryParse(proportional, out bool flag) || flag))
			return false;
		// CV-01 confirms the installed DamageModel defaults when these attributes are omitted.
		if (!int.TryParse(damage.Attr("material_damage_min_cell_count", "4"), NumberStyles.Integer,
			CultureInfo.InvariantCulture, out int minimum) || minimum <= 0)
			return false;
		string[] materials = damage.Attr("materials_that_damage", "").Split(',', StringSplitOptions.TrimEntries);
		string[] rates = damage.Attr("materials_how_much_damage", "").Split(',', StringSplitOptions.TrimEntries);
		int index = Array.IndexOf(materials, "blood_cold_vapour");
		float rate = index >= 0 && index < rates.Length ? NoitaComponent.ToFloat(rates[index], float.NaN) : float.NaN;
		float feet = NoitaComponent.ToFloat(character.Attr("collision_aabb_max_y"), float.NaN);
		if (!(rate > 0) || !float.IsFinite(rate) || !float.IsFinite(feet))
			return false;
		_cold = new(material, minimum, rate, feet);
		return true;
	}

	internal static void UpdateHosted()
	{
		if (MatterSystem.World is not { } world)
			return;
		if (_damage.Length != MatterSystem.Rules.Table.Count)
			Build();
		foreach (Player p in Main.ActivePlayers) {
			if (p.dead)
				continue;
			ushort consumed = _cold.Material != 0 && UpdateCold(world, p) ? _cold.Material : (ushort)0;
			float[] damage = p.GetModPlayer<LitePerkPlayer>().RadioactiveMaterialWard ? _radioactiveWardDamage : _damage;
			bool native = _cold.Material != 0 && UpdatePlayerDamage(world, p, consumed);
			if (native && consumed != 0) damage = Array.Empty<float>();
			if (p.dead || !Touch(world, p.Hitbox, damage, !native, out bool hot, out bool lava, out bool water, out float dmg, consumed))
				continue;
			if (dmg > 0)
				PlayerWorst[p.whoAmI] = _worst;
			Apply(p, null, hot, lava, water, dmg);
		}
		foreach (NPC n in Main.ActiveNPCs) {
			if (TWorld.IsTargetProxy(n) || n.ModNPC is Creatures.NoitaCreature { PuppetOf: >= 0 })
				continue; // a polymorphed character's shape: the character itself touches the matter; target proxies defer to their entity
			NoitaComponent data = n.ModNPC switch { Creatures.NoitaCreature c => c.DamageData, Creatures.PhysicsCreature c => c.DamageData, _ => null };
			if (n.life <= 0) continue;
			if (data?.Entity is { } actor) UpdateNativeDamage(data, actor.X, actor.Y);
			var table = data == null ? _damage : Array.Empty<float>();
			if (!Touch(world, n.Hitbox, table, data == null, out bool hot, out bool lava, out bool water, out float dmg)) continue;
			Apply(null, n, hot, lava, water, dmg);
		}
		Settle();
	}

	private static bool UpdatePlayerDamage(CellWorld world, Player player, ushort coldMaterial)
	{
		if (!Authority.IsOwner || player.dead || player.ghost || player.creativeGodMode || PlayerCessation.IsAbsent(player) ||
			NetworkDamage.IsDamageBlockedByHost(player) ||
			Main.netMode == NetmodeID.Server && !NetworkSession.Peers.ContainsKey(player.whoAmI)) return true;
		var host = TWorld.Instance;
		if (host == null) return false;
		var model = host.PlayerEntity(player).First("DamageModelComponent", includeDisabled: true);
		if (model == null) return false;
		var life = player.GetModPlayer<MatterContactPlayer>();
		life.DamageModel = model;
		Vector2 feet = NoitaScale.FromWorld(player.Bottom);
		bool nativeLava = coldMaterial != 0 && UsesPlayerLavaScan(player);
		var protection = default(MaterialDamageScan.ContactProtection);
		if (!nativeLava || player.lavaImmune || player.lavaTime > 0 || life.LavaGraceTick == Main.GameUpdateCount ||
			player.lavaRose && player.ashWoodBonus)
			protection = new(_lava, 0, null);
		else if (player.lavaRose || player.ashWoodBonus)
			protection = new(_lava, player.lavaRose ? 35f / 80 : .5f, IgniteReducedLava);
		MaterialDamageScan.Update(model, world, feet.X, feet.Y - _cold.FeetBelowOrigin, 0, DeliverNative, coldMaterial, IgniteNative,
			processMaterials: coldMaterial != 0, protection: protection);
		return true;
	}

	private static bool UpdateCold(CellWorld world, Player player)
	{
		if (!Authority.IsOwner)
			return true;
		var state = player.GetModPlayer<MatterContactPlayer>();
		if (Main.netMode == NetmodeID.Server && !NetworkSession.Peers.ContainsKey(player.whoAmI)) {
			state.Cold?.DiscardPending();
			return true;
		}
		if (state.ColdUsesHitbox)
			return false;
		if (player.ghost || player.creativeGodMode || PlayerCessation.IsAbsent(player) || NetworkDamage.IsDamageBlockedByHost(player)) {
			state.Cold?.DiscardPending();
			return true;
		}
		bool originalLife = PlayerPolymorph.ShapeOf(player) < 0 && player.GetModPlayer<PlayerShape>().OriginalLifeActive;
		bool ordinary = originalLife && player.gravDir == 1 && !player.mount.Active;
		var cold = state.Cold;
		if (!ordinary)
			cold?.PauseScan();
		if (!originalLife || TWorld.Instance is not { } host)
			return false;
		int frame = unchecked((int)host.Frame);
		if (ordinary) {
			cold = state.Cold ??= new();
			Vector2 feet = NoitaScale.FromWorld(player.Bottom);
			cold.Scan(world, feet.X, feet.Y - _cold.FeetBelowOrigin, frame, _cold.Material, _cold.Minimum, _cold.Rate);
		}
		if (cold != null) {
			int entityId = host.PlayerEntity(player).Id;
			float scale = Balance.NoitaDamageUnit * Progression.Harm * player.GetModPlayer<NoitaEffectsPlayer>().Taken("material");
			int whole = cold.Settle(frame, entityId, scale, out var flash);
			if (whole > 0) {
				player.GetModPlayer<WitchPlayer>().RevealSprite();
				int life = player.statLife;
				var reason = whole >= life ? DeathMessages.For(player, "material", material: MatterSystem.Rules.Table.Name(_cold.Material))
					: NetworkDamage.Reason(player);
				if (NetworkDamage.ApplyOverTime(player, whole, reason, flash))
					Damage.DealtToPlayers += Math.Min(life, whole);
			}
		}
		return ordinary;
	}

	private static readonly HashSet<string> Seen = new();

	/// <summary>Logs each kind of contact effect once per session (what touched what, for tests and bug reports).</summary>
	private static void Diagnose(string what)
	{
		if (Seen.Count < 200 && Seen.Add(what))
			NoitaWorldMod.Instance?.Logger.Info("MatterContact: " + what);
	}

	internal static void UpdateNativeDamage(NoitaComponent damage, float x, float y)
	{
		if (!Authority.Write() || MatterSystem.World is not { } world || !damage.Entity.Alive || damage.Entity.Dying) return;
		MaterialDamageScan.Update(damage, world, x, y, 0, DeliverNative, ignite: IgniteNative);
	}

	private static void IgniteNative(NoitaComponent damage) => IgniteMaterial(damage, 1);
	private static void IgniteReducedLava(NoitaComponent damage) => IgniteMaterial(damage, 2);

	private static void IgniteMaterial(NoitaComponent damage, int durationDivisor)
	{
		int frames = Math.Max(damage.I("mFireFramesLeft"), Stains.IgnitionFrames(damage.Entity) / durationDivisor);
		if (frames > 0)
			NativeStatuses.Apply(damage.Entity, "ON_FIRE", frames, fireFrames: frames, materialIgnition: true);
		else damage.Set("mFireDurationFrames", 0);
	}

	private static void DeliverNative(NoitaComponent damage, ushort material, float amount)
	{
		var actor = damage.Entity;
		var rules = MatterSystem.Rules;
		string name = rules.Table.Name(rules.EffectiveOf(material));
		if (actor is PlayerProxy player) {
			if (amount > 0 && player.Player.GetModPlayer<LitePerkPlayer>().RadioactiveMaterialWard &&
				Array.IndexOf(EnemyPerkRules.RadioactiveMaterials, name) >= 0) return;
			amount *= Progression.Harm;
		}
		string message = NoitaRuntime.T("$damage_frommaterial").Replace("$0", NoitaRuntime.MaterialName(name), StringComparison.Ordinal);
		if (amount > 0) {
			if (damage.B("materials_damage_proportional_to_maxhp")) amount *= (float)NativeDamage.MaxHp(actor);
			NativeDamage.Apply(actor, amount, "material", cause: message, material: name);
		}
		else
			NativeDamage.Apply(actor, -amount, "healing", cause: message, healing: true, material: name);
	}

	private static bool Touch(CellWorld w, Rectangle box, float[] table, bool hostIgnition, out bool hot, out bool lava, out bool water, out float dmg, ushort consumed = 0)
	{
		hot = lava = water = false;
		dmg = 0;
		_worst = 0;
		int x0 = box.Left / WorldScale.WorldPixelsPerNoitaPixel, x1 = (box.Right - 1) / WorldScale.WorldPixelsPerNoitaPixel, y0 = box.Top / WorldScale.WorldPixelsPerNoitaPixel, y1 = (box.Bottom - 1) / WorldScale.WorldPixelsPerNoitaPixel;
		// cheap reject: no populated chunk under the box
		bool any = false;
		for (int cy = y0 >> CellChunk.Bits; cy <= y1 >> CellChunk.Bits && !any; cy++)
			for (int cx = x0 >> CellChunk.Bits; cx <= x1 >> CellChunk.Bits && !any; cx++)
				any = w.GetChunk(cx, cy) is { Population: > 0 };
		if (!any)
			return false;
		NoitaMaterials r = MatterSystem.Rules;
		Touched.Clear();
		int fireWeight = 0;
		for (int y = y0; y <= y1; y++) {
			bool edgeRow = y == y0 || y == y1;
			for (int x = x0; x <= x1; x += edgeRow || x == x0 || x + 1 >= x1 ? 1 : 2) {
				ushort m = w.Get(x, y);
				if (m == 0)
					continue;
				ushort effective = r.EffectiveOf(m);
				Touched.Add(effective);
				// Respect &: sparks already sampled by a burning body (chunk.Rest != 0) carry zero IgnitionWeight and must
				// never re-ignite their own burning host in a perpetual loop.
				if (hostIgnition && !hot) {
					int slots = w.IgnitionWeight(x, y, effective, null, out int heat);
					fireWeight += slots;
					if (slots != 0 && fireWeight > 4 && heat > 0 && NoitaRandom.Range(ref w.DamageModelRandom, 0, 100) < heat) {
						hot = true;
						Diagnose("ignited by " + r.Table.Name(m) + (w.IsBurning(x, y) ? " (burning)" : ""));
					}
				}
			}
		}
		if (Touched.Count == 0)
			return false;
		foreach (ushort m in Touched) {
			if (m == _lava)
				lava = true;
			else if (m == _water)
				water = true;
			else if (m != consumed && m < table.Length) {
				dmg += table[m];
				if (table[m] > 0 && (_worst == 0 || table[m] > table[_worst]))
					_worst = m;
			}
		}
		return true;
	}

	private static void Apply(Player p, NPC n, bool hot, bool lava, bool water, float dmg)
	{
		TWorld tw = TWorld.Instance;
		NoitaEntity proxy = tw == null ? null : p != null ? tw.PlayerEntity(p) : tw.NpcEntity(n);
		if (water) {
			// both burns: matter that burns sets OnFire3 (ON_FIRE), Terraria's own fire OnFire
			if (p != null) {
				TerrariaPowderAndInstrumentBridge.ClearPlayerBuffs(p, BurningPlayerBuffs);
			}
			else {
				foreach (int burn in new[] { BuffID.OnFire, BuffID.OnFire3 })
					if (n.FindBuffIndex(burn) is var a and >= 0)
						n.DelBuff(a);
			}
		}
		else if (hot && proxy != null && (n == null || HasNativeLavaModel(n) || !(n.buffImmune[BuffID.OnFire] && n.buffImmune[BuffID.OnFire3]))) {
			NativeStatuses.Apply(proxy, "ON_FIRE", 180, materialIgnition: true);
		}
		if (lava && p == null && !n.lavaWet && !HasNativeLavaModel(n))
			TerrariaLava(null, n);
		if (dmg == 0)
			return;
		// accumulate Noita damage per frame; dealt twice a second (Settle)
		int key = p?.whoAmI ?? n.whoAmI;
		var acc = p != null ? PlayerAcc : NpcAcc;
		object owner = p != null ? p.GetModPlayer<MatterContactPlayer>().Life : n.GetGlobalNPC<MatterContactNpc>().Life;
		var previous = acc.GetValueOrDefault(key);
		acc[key] = (owner, (ReferenceEquals(previous.owner, owner) ? previous.total : 0) + dmg);
	}

	/// <summary>
	/// Twice a second the Noita damage gathered since is dealt, to those still in the matter and to those who left it
	/// since (a short touch between two settlements kept its damage until the next touch); gone ones' is dropped.
	/// </summary>
	private static void Settle()
	{
		if (Main.GameUpdateCount % 30 != 0)
			return;
		foreach (var (key, entry) in PlayerAcc.ToArray()) {
			PlayerAcc.Remove(key);
			Player p = Main.player[key];
			if (entry.total != 0 && p.active && !p.dead && ReferenceEquals(entry.owner, p.GetModPlayer<MatterContactPlayer>().Life))
				Deal(p, null, entry.total, PlayerWorst.GetValueOrDefault(key));
		}
		foreach (var (key, entry) in NpcAcc.ToArray()) {
			NpcAcc.Remove(key);
			NPC n = Main.npc[key];
			if (entry.total != 0 && n.active && n.life > 0 && !TWorld.IsTargetProxy(n) && ReferenceEquals(entry.owner, n.GetGlobalNPC<MatterContactNpc>().Life))
				Deal(null, n, entry.total);
		}
	}

	private static void Deal(Player p, NPC n, float total, ushort worst = 0)
	{
		// creatures take Noita's own numbers, players at their durability
		float terraria = total * Balance.NoitaDamageUnit * (p != null ? Progression.Harm : 1f);
		// a player's game effects on material damage (PROTECTION_ALL zeroes it, WEAKNESS ×10); it has no damage multiplier
		if (p != null)
			Damage.HitPlayer(p, terraria < 0 ? terraria : terraria * p.GetModPlayer<NoitaEffectsPlayer>().Taken("material"), null, Vector2.Zero, healing: terraria < 0,
				death: () => DeathMessages.For(p, "material", material: worst > 0 ? MatterSystem.Rules.Table.Name(worst) : null),
				flashKind: DamageFlashKind.Material);
		else if (n.ModNPC is Creatures.PhysicsCreature physics)
			physics.Hit(terraria, null, Vector2.Zero, crit: false, healing: terraria < 0, knockback: 0, type: "material");
		else
			Damage.HitNpc(n, terraria, null, Vector2.Zero, crit: false, healing: terraria < 0, knockback: 0, damageType: "material");
	}

	/// <summary>Noita lava hurts like Terraria lava: immunity and the Lava Charm's time count.</summary>
	private static void TerrariaLava(Player p, NPC n)
	{
		if (p != null) {
			if (p.lavaImmune)
				return;
			if (p.lavaTime > 0) {
				p.lavaTime--;
				return;
			}
			// the burn first, so a client's outcome carries it (Terraria adds it whether the hit lands or not)
			p.AddBuff(BuffID.OnFire, 420);
			NetworkDamage.Apply(p, PlayerDeathReason.ByOther(2), 80, 0, false, 4.5f);
			return;
		}
		if (n.lavaImmune || n.dontTakeDamage || n.immune[255] > 0)
			return;
		if (n.ModNPC is Creatures.PhysicsCreature physics)
			physics.Hit(50, null, Vector2.Zero, crit: false, healing: false, knockback: 0, type: "fire");
		else n.SimpleStrikeNPC(50, 0);
		n.immune[255] = 30;
		n.AddBuff(BuffID.OnFire, 420);
	}
}

/// <summary>A new token even when Terraria reuses the same NPC instance and type.</summary>
public sealed class MatterContactNpc : GlobalNPC
{
	public override bool InstancePerEntity => true;
	public override bool AppliesToEntity(NPC entity, bool lateInstantiation) => !TWorld.IsTargetProxy(entity);
	internal object Life = new();
	public override void SetDefaults(NPC npc) => Life = new object();
	public override void OnSpawn(NPC npc, IEntitySource source) => Life = new object();
}

/// <summary>Contact debt belongs to one connected player's life.</summary>
public sealed class MatterContactPlayer : ModPlayer
{
	internal ulong? LavaGraceTick;
	internal object Life = new();
	internal ColdVapourContact Cold;
	internal NoitaComponent DamageModel;
	internal bool ColdUsesHitbox { get; private set; }
	internal void UseColdHitboxForLife()
	{
		ResetCold();
		ColdUsesHitbox = true;
	}
	internal void ResetCold()
	{
		Cold = null;
		MaterialDamageScan.Forget(DamageModel);
		DamageModel = null;
		ColdUsesHitbox = false;
	}
	private void ResetLife()
	{
		LavaGraceTick = null;
		Life = new object();
		ResetCold();
	}
	public override void Initialize() => ResetLife();
	public override void OnEnterWorld() => ResetLife();
	public override void PlayerDisconnect() => ResetLife();
	public override void UpdateDead() => ResetLife();
	public override void OnRespawn() => ResetLife();
}
