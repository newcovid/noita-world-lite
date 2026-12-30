using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Perks;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lite;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime;

/// <summary>Native gold remains an image body. Only the world owner can consume its face value or loose dust.</summary>
public sealed class NativeGold : ModSystem
{
	private const string Root = "data/entities/items/pickup/", Blast = "data/entities/misc/perks/gold_explosion.xml";
	private const string DropMoney = "data/scripts/items/drop_money";
	private sealed class State
	{
		internal Guid Source;
		internal int Factor = 1;
		internal bool Trick, Persistent, Explosive, Exploded, Consumed;
	}
	private sealed class GoldDeath(State state) : NoitaComponent("LiteGoldSettlement")
	{
		public override void OnEntityDeath() => Detonate(Entity, state);
	}
	private static readonly Dictionary<NoitaEntity, State> Live = new();
	private static readonly List<TagCompound> Stored = new();
	private static State _restoring;
	internal static long NuggetsTaken, DustTaken, CopperRedeemed, Explosions;

	internal static bool IsGoldFile(string file) => file != null && file.StartsWith(Root, StringComparison.Ordinal) &&
		(file.AsSpan(Root.Length).StartsWith("goldnugget", StringComparison.Ordinal) || file.AsSpan(Root.Length).StartsWith("bloodmoney", StringComparison.Ordinal)) &&
		file.EndsWith(".xml", StringComparison.Ordinal);
	internal static bool IsNugget(NoitaEntity entity) => entity != null && IsGoldFile(entity.FilePath) && entity.HasTag("gold_nugget");

	private static Player Killer(NoitaEntity source) => source?.Root is NpcProxy { Npc.life: <= 0 } npc ? PerkKillAttribution.Owner(npc.Npc) : null;
	private static bool IsTrick(NoitaEntity source) => source?.Root is NpcProxy npc && PerkKillAttribution.IsTrick(npc.Npc);

	internal static string ResolveDeathScript(NoitaEntity entity, string file)
	{
		if (file == DropMoney + ".lua" && IsTrick(entity) && Killer(entity) is { } owner)
			return owner.GetModPlayer<LitePerkPlayer>().Has("EXTRA_MONEY_TRICK_KILL") ? DropMoney + "4x.lua" : DropMoney + "2x.lua";
		return file;
	}

	internal static string ResolveFile(string file, NoitaEntity source)
	{
		if (_restoring == null && IsGoldFile(file) && file.StartsWith(Root + "goldnugget", StringComparison.Ordinal) &&
			IsTrick(source) && Killer(source) is { } owner &&
			owner.GetModPlayer<LitePerkPlayer>().Has("TRICK_BLOOD_MONEY"))
			return file.Replace("goldnugget", "bloodmoney", StringComparison.Ordinal);
		return file;
	}

	internal static void Created(NoitaEntity entity, NoitaEntity source)
	{
		if (!IsNugget(entity)) return;
		State state = _restoring ?? new();
		if (_restoring == null && Killer(source) is { } owner) {
			var perks = owner.GetModPlayer<LitePerkPlayer>();
			state.Trick = IsTrick(source);
			state.Factor = !state.Trick && perks.Has("EXTRA_MONEY") ? 2 : 1;
			state.Persistent = perks.Has("GOLD_IS_FOREVER");
			state.Explosive = perks.Has("EXPLODING_GOLD");
			state.Source = NetworkPerkActions.CharacterId(owner);
		}
		Live[entity] = state;
		entity.World.AddComponent(entity, new GoldDeath(state));
		if (state.Persistent)
			foreach (var life in entity.Components.Where(c => c.TypeName == "LifetimeComponent").ToArray()) entity.World.RemoveComponent(life);
	}

	internal static void PublishBirth(NoitaEntity entity)
	{
		if (!entity.Alive || !Live.ContainsKey(entity) || entity.First<PhysicsBodyBehaviour>() is not { } physics) return;
		// The death script's EntityLoad places the nugget before a retiring projectile executes its explosion.
		TWorld.SafeCall(physics, physics.EnsureBody1Built);
		if (physics.Body is { } body && physics.Mask is { } mask && physics.ImageShape is { } shape)
			BodyCells.PublishImageBirth(body, shape, mask, physics.ImagePivot, Matter.Id(shape.S("material")));
	}

	/// <summary>Read after the loading Lua has finished; goldnugget_x changes this field after EntityLoad returns.</summary>
	internal static long Face(NoitaEntity entity) => Math.Max(0, Convert.ToInt64(entity.Components.FirstOrDefault(c =>
		c.TypeName == "VariableStorageComponent" && c.S("name") == "gold_value")?.Get("value_int") ?? 10, CultureInfo.InvariantCulture));
	private static float Health(NoitaEntity entity) => entity.Components.FirstOrDefault(c =>
		c.TypeName == "VariableStorageComponent" && c.S("name") == "hp_value")?.F("value_float") ?? 0;
	private static bool Eligible(Player player) => player is { active: true, dead: false, ghost: false } &&
		(Main.netMode != NetmodeID.Server || NetworkSession.Peers.TryGetValue(player.whoAmI, out var peer) && WorldReplication.InteractionReady(peer));

	internal static bool TryPickup(NoitaEntity entity, Player player)
	{
		if (!Authority.Write() || NativeGoldSaving.Active || !IsNugget(entity) || !entity.Alive || !Live.TryGetValue(entity, out var state) || state.Consumed ||
			!Eligible(player) || !Touching(entity, player)) return false;
		if (entity.First<PhysicsBodyBehaviour>()?.Body is { } body && !BodyDamage.Shapes(entity, body).Any(s => BodyDamage.Count(s.mask) > 0)) return false;
		int factor = Math.Max(state.Factor, !state.Trick && player.GetModPlayer<LitePerkPlayer>().Has("EXTRA_MONEY") ? 2 : 1);
		long face = Face(entity), copper = checked(GoldEconomy.Copper(face) * factor);
		if (!Ledger.CanPayCoins(copper)) return false;
		state.Consumed = true;
		float hp = Health(entity);
		Vector2 position = new(entity.X, entity.Y);
		// Deliver before death callbacks can explode or spawn another item into the available host slots.
		// Consumed already blocks reentrant redemption while Terraria accepts the actual payment.
		Ledger.PayCoins("native gold pickup", player, copper);
		entity.World.Kill(entity);
		CopperRedeemed += copper; NuggetsTaken++; Content.World.WorldLoot.Coins++;
		if (hp > 0) Damage.HitPlayer(player, Math.Max(1, (int)MathF.Round(hp * 0.5f * Balance.NoitaDamageUnit)), player, Vector2.Zero, healing: true);
		string effect = face > 500 ? "gold_pickup_huge" : face > 40 ? "gold_pickup_large" : "gold_pickup";
		TWorld.Instance?.Spawn("data/entities/particles/" + effect + ".xml", position.X, position.Y);
		return true;
	}

	private static bool Touching(NoitaEntity entity, Player player)
	{
		var hitbox = entity.First("HitboxComponent");
		float x0 = hitbox?.F("aabb_min_x", -3) ?? -3, x1 = hitbox?.F("aabb_max_x", 3) ?? 3;
		float y0 = hitbox?.F("aabb_min_y", -5) ?? -5, y1 = hitbox?.F("aabb_max_y") ?? 0;
		return player.Hitbox.Intersects(new Rectangle((int)((entity.X + x0) * NoitaScale.Px), (int)((entity.Y + y0) * NoitaScale.Px),
			Math.Max(1, (int)((x1 - x0) * NoitaScale.Px)), Math.Max(1, (int)((y1 - y0) * NoitaScale.Px))));
	}

	public override void PostUpdateWorld()
	{
		if (!Authority.Write() || TWorld.Instance is not { } world) return;
		if (NativeGoldSaving.Active) {
			NativeGoldDustAudio.Advance(world);
			return;
		}
		RestoreNear(world);
		foreach (var pair in Live.ToArray()) {
			var entity = pair.Key; var state = pair.Value;
			if (!entity.Alive) { Live.Remove(entity); continue; }
			// An empty, destroyed face-value body cannot be collected as an invisible gold item.
			if (entity.First<PhysicsBodyBehaviour>()?.Body is { } body && !BodyDamage.Shapes(entity, body).Any(s => BodyDamage.Count(s.mask) > 0)) {
				world.Kill(entity); continue;
			}
			foreach (Player player in Main.ActivePlayers) {
				if (!Eligible(player)) continue;
				if (TryPickup(entity, player)) break;
				// The installed perk attaches attract_items.lua with execute_every_n_frame=2.
				if (world.Frame % 2 == 0 && player.GetModPlayer<LitePerkPlayer>().Has("ATTRACT_ITEMS")) {
					Vector2 delta = InheritTransformBehaviour.NativePlayerPosition(player) - new Vector2(entity.X, entity.Y);
					if (Math.Abs(delta.X) + Math.Abs(delta.Y) < 90 && delta.LengthSquared() is > 0 and < 72 * 72) {
						delta = Vector2.Normalize(delta) * 9;
						world.ApplyForce(entity, delta.X, delta.Y);
					}
				}
			}
			if (entity.Alive && state.Explosive && !state.Exploded && Main.npc.Any(npc => npc.active && !npc.friendly && npc.lifeMax > 5 && !TWorld.IsTargetProxy(npc) &&
				Vector2.DistanceSquared(npc.Center, new Vector2(entity.X, entity.Y) * NoitaScale.Px) < 6 * 6 * NoitaScale.Px * NoitaScale.Px)) {
				Detonate(entity, state);
				if (entity.Alive) world.Kill(entity);
			}
		}
		CollectDust(world);
		NativeGoldDustAudio.Advance(world);
	}

	private static void CollectDust(TWorld runtime)
	{
		if (MatterSystem.World is not { } world || MatterSystem.Rules is not { } rules) return;
		foreach (Player player in Main.ActivePlayers) {
			if (!Eligible(player)) continue;
			int x0 = (int)MathF.Floor(player.position.X / NoitaScale.Px), y0 = (int)MathF.Floor(player.position.Y / NoitaScale.Px);
			int x1 = (int)MathF.Ceiling(player.Right.X / NoitaScale.Px), y1 = (int)MathF.Ceiling(player.Bottom.Y / NoitaScale.Px);
			var found = new List<(int X, int Y)>();
			for (int y = y0; y <= y1; y++) for (int x = x0; x <= x1; x++) {
				if (!WorldGen.InWorld(x / Core.WorldScale.NoitaPixelsPerTile, y / Core.WorldScale.NoitaPixelsPerTile)) continue;
				ushort material = world.Get(x, y);
				if (material != 0 && GoldEconomy.IsDust(rules.Table.Name(rules.EffectiveOf(material))) && !BodyCells.TryCell(x, y, out _, out _) &&
					!Main.tile[x / Core.WorldScale.NoitaPixelsPerTile, y / Core.WorldScale.NoitaPixelsPerTile].HasTile) found.Add((x, y));
			}
			if (found.Count == 0) continue;
			// Native MaterialSucker credits one gold per cell; EXTRA_MONEY belongs to gold_pickup.lua's nugget path.
			if (!Ledger.CanPayCoins(GoldEconomy.DustCopper(found.Count))) continue;
			int taken = 0;
			foreach (var cell in found) if (world.Set(cell.X, cell.Y, 0)) taken++;
			long copper = GoldEconomy.DustCopper(taken);
			Ledger.PayCoins("native gold dust", player, copper);
			DustTaken += taken; CopperRedeemed += copper; Matter.CellsTouched += taken;
			NativeGoldDustAudio.Credit(runtime, player, taken);
		}
	}

	private static void Detonate(NoitaEntity entity, State state)
	{
		if (!state.Explosive || state.Exploded || TWorld.Instance is not { } world || NoitaRuntime.Factory.Xml.Load(Blast)?.Components
			.FirstOrDefault(c => c.Type == "ProjectileComponent") is not { } definition) return;
		state.Exploded = true; Explosions++;
		var config = NoitaRuntime.Factory.CreateComponent(definition, dataOnly: true);
		var (radius, damage) = GoldEconomy.Explosion(Face(entity));
		config.SetObjectField("config_explosion", "explosion_radius", radius);
		config.SetObjectField("config_explosion", "damage", damage);
		config.SetObjectField("config_explosion", "sparks_count_min", Math.Max(5, (int)MathF.Floor(radius * .75f)));
		config.SetObjectField("config_explosion", "sparks_count_max", Math.Max(10, (int)MathF.Floor(radius * 1.25f)));
		Player owner = Main.player.FirstOrDefault(p => p.active && NetworkPerkActions.CharacterId(p) == state.Source);
		using var suppression = PerkKillAttribution.Suppress();
		Explosion.Do(world, entity.X, entity.Y, config, "config_explosion", owner == null ? entity : world.PlayerEntity(owner), 1, dontDamageShooter: true);
	}

	public override void ClearWorld()
	{
		NativeGoldDustAudio.Clear();
		Live.Clear(); Stored.Clear(); _restoring = null;
		NuggetsTaken = DustTaken = CopperRedeemed = Explosions = 0;
	}
	private static TagCompound Capture(NoitaEntity entity, State state)
	{
		if (!IsGoldFile(entity.FilePath) || !float.IsFinite(entity.X) || !float.IsFinite(entity.Y))
			return null;
		Guid id = entity.PersistentId != Guid.Empty ? entity.PersistentId : Guid.NewGuid();
		var life = entity.First("LifetimeComponent");
		long gold = Math.Clamp(Face(entity), 0L, int.MaxValue);
		float hp = Health(entity);
		if (!float.IsFinite(hp)) hp = 0f;
		long remaining = life == null || life.I("lifetime", -1) < 0
			? -1L
			: Math.Clamp((long)life.D("kill_frame") - entity.World.Frame, 0L, int.MaxValue);
		int factor = state.Factor == 2 ? 2 : 1;
		return new TagCompound {
			["file"] = entity.FilePath, ["id"] = id.ToString("N"), ["x"] = entity.X, ["y"] = entity.Y,
			["gold"] = gold, ["hp"] = hp, ["owner"] = state.Source.ToString("N"), ["factor"] = factor,
			["trick"] = state.Trick, ["persistent"] = state.Persistent, ["explosive"] = state.Explosive, ["exploded"] = state.Exploded,
			["remaining"] = remaining,
			["body"] = BodyKeep.Capture(entity, complete: true) ?? new TagCompound(),
		};
	}
	public override void SaveWorldData(TagCompound tag)
	{
		if (NativeGoldSaving.CopySnapshot<NativeGold>(tag)) return;
		NativeGoldSaving.Capture(() => {
			tag["gold"] = Stored.Concat(Live.Where(pair => pair.Key.Alive && !pair.Value.Consumed)
				.Select(pair => Capture(pair.Key, pair.Value))
				.Where(captured => captured != null)).ToList();
		});
	}
	public override void LoadWorldData(TagCompound tag)
	{
		Live.Clear(); Stored.Clear();
		int discarded = 0;
		foreach (var saved in tag.GetList<TagCompound>("gold")) {
			try {
				if (saved == null || !IsGoldFile(saved.GetString("file")) || saved.GetLong("gold") is < 0 or > int.MaxValue ||
					!float.IsFinite(saved.GetFloat("x")) || !float.IsFinite(saved.GetFloat("y")) || !float.IsFinite(saved.GetFloat("hp")) ||
					saved.GetLong("remaining") is < -1 or > int.MaxValue ||
					saved.GetInt("factor") is not (1 or 2) || !Guid.TryParse(saved.GetString("owner"), out _) ||
					!Guid.TryParse(saved.GetString("id"), out Guid identity) || identity == Guid.Empty) {
					discarded++;
					continue;
				}
				Stored.Add(saved);
			}
			catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException or FormatException or ArgumentException) {
				discarded++;
			}
		}
		if (discarded > 0)
			(Mod ?? NoitaWorldMod.Instance)?.Logger.Warn($"NativeGold: discarded {discarded} invalid saved gold nugget entries.");
	}
	private static void RestoreNear(TWorld world)
	{
		for (int i = Stored.Count - 1; i >= 0; i--) {
			var saved = Stored[i];
			float x = saved.GetFloat("x"), y = saved.GetFloat("y");
			if (!Main.player.Any(p => p.active && Math.Abs(p.Center.X / NoitaScale.Px - x) < 1000 && Math.Abs(p.Center.Y / NoitaScale.Px - y) < 700)) continue;
			_restoring = new State { Source = Guid.Parse(saved.GetString("owner")), Factor = saved.GetInt("factor"),
				Trick = saved.GetBool("trick"), Persistent = saved.GetBool("persistent"), Explosive = saved.GetBool("explosive"), Exploded = saved.GetBool("exploded") };
			try {
				var entity = world.SpawnRestored(saved.GetString("file"), x, y, restored => {
					restored.PersistentId = Guid.Parse(saved.GetString("id"));
					restored.Components.First(c => c.TypeName == "VariableStorageComponent" && c.S("name") == "gold_value").Set("value_int", saved.GetLong("gold"));
					if (restored.Components.FirstOrDefault(c => c.TypeName == "VariableStorageComponent" && c.S("name") == "hp_value") is { } health) health.Set("value_float", saved.GetFloat("hp"));
					foreach (var life in restored.Components.Where(c => c.TypeName == "LifetimeComponent").ToArray()) {
						if (saved.GetLong("remaining") < 0) world.RemoveComponent(life);
						else life.Set("lifetime", (int)saved.GetLong("remaining"));
					}
					BodyKeep.Restore(restored, saved.GetCompound("body"));
				});
				if (entity != null) Stored.RemoveAt(i);
			}
			finally { _restoring = null; }
		}
	}
}
