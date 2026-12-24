using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// A polymorphed character (the server setting <see cref="NoitaWorldConfig.PlayerPolymorph"/>, on as in Noita):
/// where the world is run, a polymorph effect on the character makes its shape, a creature of the polymorph's
/// target (<see cref="Polymorph.TargetOf"/>; a sheep is always the flying or the bat one for a player) that follows
/// the character, is drawn for it and takes no blows (<see cref="NoitaCreature.PuppetOf"/>). The character says
/// `$log_polymorph`. The run counts the character's polymorphs (Noita's session stats): POLYMORPH_RANDOM in
/// `player_polymorph_random_count`, the others but cessation in `player_polymorph_count`; the 70th chaotic one says
/// `$logdesc_gods_are_angry`, the 85th `$logdesc_gods_are_very_angry`, and each after that has 5 in 101 to last for
/// good. When the effect ends, or the character dies, the shape goes. Everything else is <see
/// cref="PlayerShape"/>'s, read from the shape itself, so a multiplayer client follows its server's creature.
/// PROTECTION_POLYMORPH keeps the character itself (not from cessation).
/// </summary>
public sealed class PlayerPolymorph : ModSystem
{
	private sealed record Morph(int Shape, uint RevertAt, NoitaCreature Creature, bool NativeTransition);

	private static readonly Dictionary<int, Morph> Active = new();

	/// <summary>Characters polymorphed so far (tests read it).</summary>
	public static int Started;

	/// <summary>Noita's run statistics of the character's polymorphs.</summary>
	public const string RandomCount = "player_polymorph_random_count", PlainCount = "player_polymorph_count";

	/// <summary>The chaotic polymorphs at which the gods are angry and very angry (after that some last for good).</summary>
	public const int GodsAngry = 70, GodsVeryAngry = 85;

	/// <summary>The NPC slot of the player's shape, −1 for none.</summary>
	public static int ShapeOf(Player p) => Active.TryGetValue(p.whoAmI, out Morph m) ? m.Shape : -1;

	/// <summary>The character's shape stays until the character dies.</summary>
	public static bool ForGood(Player p) => Active.TryGetValue(p.whoAmI, out Morph m) && m.RevertAt == uint.MaxValue;

	/// <summary>The NPC is the shape of the player's running polymorph.</summary>
	public static bool IsShapeOf(NPC npc, Player p) => Active.TryGetValue(p.whoAmI, out Morph m) && m.Shape == npc.whoAmI;

	internal static PolymorphStainKind StainCause(Player player) => Active.TryGetValue(player.whoAmI, out Morph morph) &&
		morph.Creature.NPC.active && morph.Creature.NPC.ModNPC == morph.Creature && morph.Creature.PuppetFramesLeft != 0
		? morph.Creature.PuppetStain : default;

	internal static void MarkStainCause(Player player, PolymorphStainKind kind)
	{
		if (kind != PolymorphStainKind.None && Active.TryGetValue(player.whoAmI, out Morph morph))
			morph.Creature.SetPuppetStain(kind);
	}

	internal static bool ApplyMaterial(Player player, PolymorphStainKind kind)
	{
		string status = kind.Status();
		if (NoitaRuntime.Statuses?[status]?.EffectEntity is not { Length: > 0 } file ||
			NoitaRuntime.Factory?.Xml.Load(file) is not { } definition) return false;
		ComponentDef effect = definition.Components.FirstOrDefault(component => component.Type == "GameEffectComponent");
		if (effect == null || !Apply(player, effect.Attr("effect", status), (int)NoitaComponent.ToFloat(effect.Attr("frames")), effect.Attr("polymorph_target")))
			return false;
		MarkStainCause(player, kind);
		return true;
	}

	/// <summary>A polymorph effect on a character for <paramref name="frames"/> (−1: for good); false when it does not take.</summary>
	public static bool Apply(Player p, string effect, int frames, string target)
	{
		if (!NoitaWorldConfig.PlayerPolymorph || Main.netMode == NetmodeID.MultiplayerClient || !p.active || p.dead || TWorld.Instance is not { } world)
			return false;
		if (effect != "POLYMORPH_CESSATION" && p.GetModPlayer<NoitaEffectsPlayer>().Has("PROTECTION_POLYMORPH"))
			return false;
		uint until = frames < 0 ? uint.MaxValue : Main.GameUpdateCount + (uint)Math.Max(1, frames);
		if (Active.TryGetValue(p.whoAmI, out Morph m) && Main.npc[m.Shape] is { active: true, ModNPC: NoitaCreature }) {
			Active[p.whoAmI] = m with { RevertAt = Math.Max(m.RevertAt, until) };
			m.Creature.SetPuppetTime(Active[p.whoAmI].RevertAt);
			return true;
		}
		string file = Polymorph.TargetOf(world, effect, target, null, player: true);
		bool nativeTransition = PolymorphStain.FromStatus(effect) != PolymorphStainKind.None;
		if (!Start(p, file, until, nativeTransition))
			return false;
		Started++;
		NoitaEntity shape = Active[p.whoAmI].Creature.Proxy;
		ProtectIncoming(world, shape);
		if (nativeTransition) PolymorphTransition.Enter(p, shape, effect);
		else Burst(p);
		Multiplayer.NetworkStory.Line(p, NoitaRuntime.T("$log_polymorph"), Color.White);
		if (effect == "POLYMORPH_RANDOM") {
			Assigned(p, Active[p.whoAmI].Creature, World.SubworldRun.Count(RandomCount));
		}
		else if (effect != "POLYMORPH_CESSATION")
			World.SubworldRun.Count(PlainCount);
		return true;
	}

	// The native passes attach the same ten-update effect to the incoming player entity.
	internal static void ProtectIncoming(TWorld world, NoitaEntity actor)
	{
		world.SpawnRestored("data/entities/misc/effect_protection_all.xml", actor.X, actor.Y, holder => {
			actor.AddChild(holder);
			if (holder.First("GameEffectComponent") is { } protection) {
				protection.Set("frames", 10);
				protection.Set("is_globally_applied", false);
			}
		});
	}

	private static bool Start(Player p, string file, uint until, bool nativeTransition)
	{
		if (TWorld.Instance is not { } w) return false;
		Vector2 at = p.Bottom / NoitaScale.Px - new Vector2(0, 2);
		if (Creatures.Spawn(w, file, at.X, at.Y, charmed: true) is not NpcProxy { Npc: { ModNPC: NoitaCreature shape } npc })
			return false;
		shape.BecomePuppet(p);
		shape.SetPuppetTime(until);
		Active[p.whoAmI] = new Morph(npc.whoAmI, until, shape, nativeTransition);
		p.GetModPlayer<PlayerShape>().Begin(shape);
		return true;
	}

	private static void Assigned(Player p, NoitaCreature shape, long ordinal)
	{
		if (!p.active || p.dead || Main.player[p.whoAmI] != p || !Active.TryGetValue(p.whoAmI, out Morph m) ||
			m.Creature != shape || !shape.NPC.active || shape.NPC.ModNPC != shape ||
			(m.RevertAt != uint.MaxValue && Main.GameUpdateCount >= m.RevertAt)) return;
		if (ordinal == GodsAngry)
			Multiplayer.NetworkNotices.Publish(p, "$logdesc_gods_are_angry");
		if (ordinal == GodsVeryAngry)
			Multiplayer.NetworkNotices.Publish(p, "$logdesc_gods_are_very_angry");
		if (ordinal > GodsVeryAngry && Main.rand.Next(101) < 5) {
			Active[p.whoAmI] = m with { RevertAt = uint.MaxValue };
			shape.SetPuppetTime(uint.MaxValue);
		}
	}

	/// <summary>Consumes a validated character record without a new polymorph, roll, stat or message.</summary>
	internal static bool Resume(Player p, PolymorphRecord saved)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient || !p.active || p.dead || !NoitaWorldConfig.PlayerPolymorph ||
			!saved.Valid || !Polymorph.PlayerTarget(saved.File) || Active.ContainsKey(p.whoAmI)) return false;
		if (!Start(p, saved.File, saved.ForGood ? uint.MaxValue : Main.GameUpdateCount + (uint)saved.FramesLeft,
			saved.File != Polymorph.Nibbana)) return false;
		NoitaCreature creature = Active[p.whoAmI].Creature;
		if (saved.StainCause != PolymorphStainKind.None) creature.SetPuppetStain(saved.StainCause);
		p.statLife = Math.Min(saved.ShapeLife, creature.NPC.lifeMax);
		return true;
	}

	public override void PostUpdateNPCs()
	{
		if (Active.Count == 0)
			return;
		foreach (var (who, m) in Active.ToArray()) {
			Player p = Main.player[who];
			bool alive = p.active && !p.dead;
			if (alive && Main.npc[m.Shape].active && Main.npc[m.Shape].ModNPC == m.Creature &&
				(m.RevertAt == uint.MaxValue || Main.GameUpdateCount < m.RevertAt))
				continue;
			Active.Remove(who);
			NPC shape = Main.npc[m.Shape];
			p.GetModPlayer<PlayerShape>().Finish(m.Creature);
			if (alive && m.NativeTransition) PolymorphTransition.Exit(p, m.Creature.Proxy);
			if (shape.active && shape.ModNPC is NoitaCreature c && c.PuppetOf == who) {
				Cells.Stains.ForgetShape(shape);
				TWorld.Instance?.Retire(shape);
				shape.active = false;
				if (Main.netMode == NetmodeID.Server)
					NetMessage.SendData(MessageID.SyncNPC, -1, -1, null, shape.whoAmI);
			}
			if (alive && TWorld.Instance is { } world)
				ProtectIncoming(world, world.PlayerEntity(p));
			if (alive && !m.NativeTransition)
				Burst(p);
		}
	}

	/// <summary>The character's shape goes on the next update, even one for good (tests).</summary>
	public static void End(Player p)
	{
		if (Active.TryGetValue(p.whoAmI, out Morph m)) {
			Active[p.whoAmI] = m with { RevertAt = 0 };
			m.Creature.SetPuppetTime(0);
		}
	}

	public override void OnWorldUnload()
	{
		if (Main.netMode != NetmodeID.Server)
			Main.LocalPlayer.GetModPlayer<PlayerShape>().LeaveWorld();
		Active.Clear();
	}

	private static void Burst(Player p)
	{
		for (int i = 0; i < 20; i++)
			Dust.NewDust(p.position, p.width, p.height, DustID.MagicMirror, 0, 0, 100, default, 1.3f);
	}
}

/// <summary>
/// The character while its shape (<see cref="PlayerPolymorph"/>) is there, on every machine: its own body is not drawn;
/// its life is the creature's, and what it had comes back when the shape goes (Noita puts the saved player back as it
/// was); it cannot use items; a walking shape has no wings or rocket boots and rides no mount.
/// </summary>
public sealed class PlayerShape : ModPlayer
{
	private int _savedLife = -1;
	private int _savedMaxLife = -1;
	private bool _fill;
	private PolymorphRecord _pending;
	private PolymorphRecord _last;
	private bool _entering;
	private PolymorphEntry _entry;
	private PolymorphResume _resume;

	public override void Initialize()
	{
		_entry = new();
		_resume = new();
	}

	/// <summary>The creature that is the character's shape, or null.</summary>
	public NoitaCreature Shape { get; private set; }
	internal bool OriginalLifeActive => Shape == null && _savedLife < 0 && _pending == null;

	private NoitaCreature Find()
	{
		foreach (NPC n in Main.ActiveNPCs)
			if (n.ModNPC is NoitaCreature c && c.PuppetOf == Player.whoAmI)
				return c;
		return null;
	}

	/// <summary>The character's own machine (single player, or its client) keeps its life.</summary>
	private bool Owns => Player.whoAmI == Main.myPlayer && Main.netMode != NetmodeID.Server;

	internal void Begin(NoitaCreature shape)
	{
		Shape = shape;
		if (Main.netMode == NetmodeID.Server)
			Player.GetModPlayer<MatterContactPlayer>().UseColdHitboxForLife();
		if (!Owns) return;
		if (_savedLife < 0) _savedLife = _pending?.OriginalLife ?? Player.statLife;
		if (_savedMaxLife < 0) _savedMaxLife = Player.statLifeMax2;
		_fill = true;
	if (Main.netMode == NetmodeID.SinglePlayer) ProjectShapeLife();
		if (Player.mount.Active) Player.mount.Dismount(Player);
	}

	internal void Finish(NoitaCreature shape)
	{
		if (Shape != shape) return;
		Shape = null;
		if (Owns && _savedLife >= 0 && !Player.dead && _pending == null) RestoreLife();
	}

	private PolymorphRecord Capture()
	{
		if (Player.dead) return null;
		NoitaCreature shape = Find();
		if (shape == null) return _pending;
		int frames = shape.PuppetFramesLeft;
		if (frames == 0) return null;
		return new(_savedLife > 0 ? _savedLife : Player.statLife, shape.File, frames < 0,
			frames < 0 ? 0 : Math.Min(frames, PolymorphRecord.MaxFrames), Math.Max(1, Player.statLife), shape.PuppetStain);
	}

	public override void SaveData(TagCompound tag)
	{
		if (!Owns) return;
		PolymorphRecord saved = Capture();
		if (saved != null) tag["polymorph"] = saved.Save();
		// Also keep the original life when the last shape has just disappeared, before PreUpdate restores it.
		if (!Player.dead && _savedLife > 0) tag["polymorphLife"] = _savedLife;
	}

	public override void LoadData(TagCompound tag)
	{
		Reset();
		_savedLife = tag.ContainsKey("polymorphLife") ? Math.Clamp(tag.GetInt("polymorphLife"), 1, PolymorphRecord.MaxLife) : -1;
		if (tag.ContainsKey("polymorph")) {
			try {
				_pending = PolymorphRecord.Load(tag.GetByteArray("polymorph"));
				_savedLife = _pending.OriginalLife;
			}
			catch (Exception ex) when (ex is System.IO.InvalidDataException or System.IO.EndOfStreamException or System.IO.IOException or ArgumentException) {
				_pending = null;
				NoitaWorldMod.Instance?.Logger.Warn("PlayerPolymorph: discarded unreadable saved polymorph record.", ex);
			}
		}
	}

	internal void LeaveWorld()
	{
		if (!Owns) return;
		// Some unload paths have already cleared the NPC array. The last frame's record bridges that teardown,
		// but a shape whose clock has actually expired must never be revived by that fallback.
		_pending = Player.dead ? null : Capture() ?? (Shape?.PuppetFramesLeft != 0 ? _last : null);
		Shape = null;
		_fill = false;
		_savedMaxLife = -1;
	}

	internal PolymorphRecord Pending => _pending;

	internal PolymorphResumeResult ReceiveResume(PolymorphRecord saved)
	{
		if (!_entry.TryConsume()) return _resume.Refuse();
		_resume.Begin(saved);
		return StepResume(advance: false);
	}

	private PolymorphResumeResult StepResume(bool advance = true) => _resume.Step(
		Player.active && !Player.dead && NoitaWorldConfig.PlayerPolymorph && PlayerPolymorph.ShapeOf(Player) < 0 &&
		_resume.Pending != null && Polymorph.PlayerTarget(_resume.Pending.File),
		saved => PlayerPolymorph.Resume(Player, saved), advance);

	internal void ResumeResult(PolymorphResumeResult result)
	{
		// Done may precede NPC sync: keep the record until that form is observed. Refusal is terminal, including _last.
		if (result == PolymorphResumeResult.Refused) RestoreLife();
	}

	internal void CloseResumeEntry()
	{
		_entry.Close();
		if (_resume.Result != PolymorphResumeResult.Waiting) return;
		_resume.Refuse();
		if (Main.netMode == NetmodeID.Server) Multiplayer.NetworkPolymorph.Finish(Player, PolymorphResumeResult.Refused);
	}

	private void RestoreLife()
	{
		_resume.Refuse();
		if (_savedLife > 0 && !Player.dead) {
			Player.statLife = _savedLife;
			if (_savedMaxLife > 0) Player.statLifeMax2 = _savedMaxLife;
		}
		_savedLife = -1;
		_savedMaxLife = -1;
		_pending = null;
		_last = null;
		_fill = false;
		_entering = false;
	}

	public override void PreUpdate()
	{
		if (Main.netMode == NetmodeID.Server) {
			_entry.Advance();
			if (_resume.Result == PolymorphResumeResult.Waiting) {
				PolymorphResumeResult result = StepResume();
				if (result != PolymorphResumeResult.Waiting) Multiplayer.NetworkPolymorph.Finish(Player, result);
			}
		}
		if (Owns && _entering && Main.netMode == NetmodeID.SinglePlayer && TWorld.Instance != null) {
			if (_resume.Result != PolymorphResumeResult.Waiting) _resume.Begin(_pending);
			PolymorphResumeResult result = StepResume();
			if (result == PolymorphResumeResult.Refused) RestoreLife();
			else if (result == PolymorphResumeResult.Done) _entering = false;
		}
		NoitaCreature now = Find();
		bool was = Shape != null;
		Shape = now;
		if (!was && now != null && Owns && Main.netMode == NetmodeID.MultiplayerClient)
			Player.GetModPlayer<MatterContactPlayer>().UseColdHitboxForLife();
		if (Owns && now != null && _pending != null) {
			_savedLife = _pending.OriginalLife;
			Player.statLife = Math.Min(_pending.ShapeLife, now.NPC.lifeMax);
			_pending = null;
			_entering = false;
			_fill = false;
		}
		if (Owns) _last = Capture();
		if (!Owns || was == (now != null))
			return;
		if (now != null) {
			if (_savedLife < 0) Begin(now);
		}
		else if (_savedLife >= 0 && !Player.dead && _pending == null) RestoreLife();
	}

	public override bool CanUseItem(Item item) => Shape == null;

	public override void PostUpdateEquips()
	{
		if (Shape == null || Shape.Movement == NoitaCreature.Kind.Flier)
			return;
		Player.wingTimeMax = 0;
		Player.wingTime = 0;
		Player.rocketTimeMax = 0;
		Player.rocketTime = 0;
	}

	public override void PostUpdateMiscEffects() => ProjectShapeLife();

	private void ProjectShapeLife()
	{
		if (Shape == null)
			return;
		Player.statLifeMax2 = Math.Max(1, Shape.NPC.lifeMax);
		if (_fill && Owns) {
			Player.statLife = Player.statLifeMax2;
			_fill = false;
		}
		if (Player.statLife > Player.statLifeMax2)
			Player.statLife = Player.statLifeMax2;
	}

	public override void HideDrawLayers(PlayerDrawSet drawInfo)
	{
		if (Shape == null)
			return;
		foreach (PlayerDrawLayer layer in PlayerDrawLayerLoader.Layers)
			layer.Hide();
	}

	public override void Kill(double damage, int hitDirection, bool pvp, PlayerDeathReason damageSource)
	{
		CloseResumeEntry();
		Reset();
		PlayerPolymorph.End(Player);
	}
	public override void OnRespawn() { CloseResumeEntry(); Reset(); }
	public override void UpdateDead() { CloseResumeEntry(); Reset(); }

	public override void OnEnterWorld()
	{
		Shape = null;
		_fill = false;
		_entering = true;
		if (Owns && _pending != null) Player.statLife = _pending.OriginalLife;
		if (_pending == null && Owns) RestoreLife();
	}

	private void Reset()
	{
		_resume.Refuse();
		Shape = null;
		_savedLife = -1;
		_savedMaxLife = -1;
		_fill = false;
		_pending = null;
		_last = null;
		_entering = false;
	}
}
