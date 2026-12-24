using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>
/// Noita's items and story in multiplayer (MP S4). Noita's entities and scripts live on the server, Terraria's inventory
/// and character on each client. A client points at an item the server says lies within its reach and asks for it; the
/// server checks the reach and that it is still there, and runs the pickup as in single player for that player. What the
/// scripts give the character (orbs, persistent flags, hearts, lines for the chat, the Sampo taken at an altar) goes back
/// to that client as a receipt, which it keeps with its character; items arrive as items dropped at the player. On
/// joining, the client tells the server its character's orbs and flags, so the scripts read that player's. A receipt
/// that did not reach the client (its connection already lost) is given again when the character joins next
/// (<see cref="OwedLore"/>).
/// </summary>
public sealed class NetworkStory : ModSystem
{
	/// <summary>How much farther than <see cref="Pickups.Reach"/> the server lets a pickup be (lag).</summary>
	public const float Slack = 3 * 16;

	/// <summary>A player's receipt waiting to be sent: whose character it is for, and how much of it is recorded as given.</summary>
	private sealed class Pending
	{
		public readonly string Name;
		public readonly LoreReceipt R = new();
		public int Orbs, Flags, Life, Taken;

		public Pending(string name, uint sequence)
		{
			Name = name;
			R.Sequence = sequence;
		}
	}

	private static uint _sequence;

	private static readonly Dictionary<int, Pending> Receipts = new();
	private static readonly Dictionary<int, PickupHint> Hints = new();
	private static readonly Dictionary<int, (HashSet<int> Orbs, HashSet<string> Flags)> Uploads = new();
	private static readonly HashSet<int> Hinted = new();
	private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, uint> LastThrow = new();
	private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, uint> LastTabletThrow = new();
	private static readonly OwedLore Owed = new();
	/// <summary>Players whose character's lore arrived since they joined: until then the server's copy is not theirs yet.</summary>
	private static readonly HashSet<int> LoreKnown = new();
	/// <summary>The hearts' life of each player as last sent to the clients, its version, and the version each peer has.</summary>
	private static readonly Dictionary<int, int> HeartsSent = new();
	private static readonly Dictionary<int, uint> HeartsSeen = new();
	private static uint _heartsVersion;
	/// <summary>Own-character effects, every actor's movement, and observer glyphs, scoped to the receiving connection.</summary>
	private static readonly Dictionary<(NetworkPeer Peer, int Actor), CharacterEffectsSent> EffectsSent = new();
	private static bool _loreSent;
	public static long PickupsDone, PickupsRefused, ReceiptsSent, ReceiptsApplied, Thrown, LoreUploads, ReceiptsGivenAgain;

	public static IReadOnlyCollection<PickupHint> Near => Hints.Values;

	public static void Clear()
	{
		Receipts.Clear();
		Hints.Clear();
		Uploads.Clear();
		Hinted.Clear();
		LastThrow.Clear();
		LastTabletThrow.Clear();
		Owed.Clear();
		LoreKnown.Clear();
		HeartsSent.Clear();
		HeartsSeen.Clear();
		_heartsVersion = 0;
		EffectsSent.Clear();
		_loreSent = false;
	}

	// ---- receipts (server) --------------------------------------------------------------------------------------------

	/// <summary>Server: what this tick's scripts gave the player, sent at the end of the tick (null elsewhere).</summary>
	public static LoreReceipt Receipt(Player p)
	{
		if (Main.netMode != NetmodeID.Server || p == null || p.whoAmI < 0 || p.whoAmI >= Main.maxPlayers || !p.active)
			return null;
		if (!Receipts.TryGetValue(p.whoAmI, out Pending r))
			Receipts[p.whoAmI] = r = new Pending(p.name, ++_sequence);
		return r.R;
	}

	/// <summary>
	/// A line for a player's chat: on its own screen, or, on a server, in its receipt. Localized: one of the mod's texts,
	/// its arguments that are the mod's text keys translated where the line is shown (the client's language).
	/// </summary>
	public static void Line(Player p, string text, Color color, bool localized = false, params string[] args)
	{
		if (Receipt(p) is { } r) {
			r.Lines.Add(new(text, color.PackedValue, localized, args));
			return;
		}
		if (!Main.dedServ && (p == null || p.whoAmI == Main.myPlayer))
			Show(text, color, localized, args);
	}

	private static void Show(string text, Color color, bool localized, string[] args) =>
		Main.NewText(localized ? Language.GetTextValue(text, (args ?? Array.Empty<string>())
			.Select(a => a.StartsWith("Mods.NoitaWorldLite.", StringComparison.Ordinal) ? Language.GetTextValue(a) : a).ToArray<object>()) : NoitaRuntime.T(text), color);

	/// <summary>A line for everyone in this world (Noita's GamePrint from a script with no player to it, an ending).</summary>
	public static void LineForAll(string text, Color color, bool localized = false, params string[] args)
	{
		if (Main.netMode != NetmodeID.Server) {
			Line(null, text, color, localized, args);
			return;
		}
		foreach (Player p in Main.player)
			if (p.active)
				Line(p, text, color, localized, args);
	}

	private static void Flush(NetworkPeer peer)
	{
		if (!Receipts.Remove(peer.Guard.Sender, out Pending r))
			return;
		Record(peer.Guard.Sender, r);
		if (r.R.Empty)
			return;
		NetworkSession.Send(peer, PacketKind.Lore, r.R.Write);
		ReceiptsSent++;
	}

	/// <summary>
	/// What a receipt gave since it was last recorded, as owed to its character until its client acknowledges it: a
	/// receipt can wait unsent while the connection is lost (the session sends a peer nothing while it acknowledges
	/// nothing) and then be dropped with the player, or be sent into the lost connection.
	/// </summary>
	private static void Record(int id, Pending pending)
	{
		LoreReceipt r = pending.R, part = new() { HeartLife = (ushort)(r.HeartLife - pending.Life) };
		part.Orbs.AddRange(r.Orbs.Skip(pending.Orbs));
		part.Flags.AddRange(r.Flags.Skip(pending.Flags));
		part.Taken.AddRange(r.Taken.Skip(pending.Taken));
		(pending.Orbs, pending.Flags, pending.Life, pending.Taken) = (r.Orbs.Count, r.Flags.Count, r.HeartLife, r.Taken.Count);
		Player p = Main.player[id];
		Owed.Gave(pending.Name, r.Sequence, part, p.GetModPlayer<NoitaHeartsPlayer>().Life, type => Held(p, type));
	}

	private static int Held(Player p, int type) => p.inventory.Where(i => !i.IsAir && i.type == type).Sum(i => i.stack);

	/// <summary>Client: the server's receipt, kept with the character.</summary>
	public static void ReceiveLore(BinaryReader reader)
	{
		LoreReceipt r = LoreReceipt.Read(reader);
		Protocol.End(reader);
		Player p = Main.LocalPlayer;
		LorePlayer lore = NoitaLore.Of(p);
		lore.Orbs.UnionWith(r.Orbs);
		lore.Flags.UnionWith(r.Flags);
		if (r.HeartLife > 0 || r.HealFull)
			NoitaHearts.Apply(p, r.HeartLife, r.HealFull);
		foreach (LoreReceipt.Line l in r.Lines)
			Show(l.Text, new Color { PackedValue = l.Color }, l.Localized, l.Args);
		foreach (int type in r.Taken)
			for (int k = 0; k < p.inventory.Length; k++)
				if (p.inventory[k].type == type && p.inventory[k].stack > 0) {
					Ledger.Retire("taken by the server", type);
					if (--p.inventory[k].stack <= 0)
						p.inventory[k].TurnToAir();
					break;
				}
		ReceiptsApplied++;
		NetworkSession.Send(NetworkSession.Client, PacketKind.LoreAck, w => w.Write(r.Sequence));
	}

	/// <summary>Server: the client applied its receipts up to this one; they are no longer owed.</summary>
	public static void ReceiveLoreAck(NetworkPeer peer, BinaryReader reader)
	{
		uint sequence = reader.ReadUInt32();
		Protocol.End(reader);
		Owed.Acknowledged(Main.player[peer.Guard.Sender].name, sequence);
	}

	// ---- the character's lore (client → server) ------------------------------------------------------------------------

	private static void SendLore()
	{
		LorePlayer lore = NoitaLore.Of(Main.LocalPlayer);
		List<LoreState> pages = LoreState.Pages(lore.Orbs, lore.Flags);
		pages[0].HeartLife = Main.LocalPlayer.GetModPlayer<NoitaHeartsPlayer>().Life;
		foreach (LoreState page in pages)
			NetworkSession.Send(NetworkSession.Client, PacketKind.LoreState, page.Write);
		NetworkStains.Upload();
		_loreSent = true;
	}

	/// <summary>Server: a page of a joining character's orbs and flags; the last page puts back its essences.</summary>
	public static void ReceiveLoreState(NetworkPeer peer, BinaryReader reader)
	{
		LoreState s = LoreState.Read(reader);
		Protocol.End(reader);
		int id = peer.Guard.Sender;
		if (s.First)
			Main.player[id].GetModPlayer<NoitaHeartsPlayer>().Life = s.HeartLife;
		if (s.First || !Uploads.ContainsKey(id))
			Uploads[id] = (new HashSet<int>(), new HashSet<string>(StringComparer.Ordinal));
		var (orbs, flags) = Uploads[id];
		if (orbs.Count + flags.Count + s.Orbs.Count + s.Flags.Count > 16 * LoreState.PerPage)
			throw new InvalidDataException("lore size");
		orbs.UnionWith(s.Orbs);
		flags.UnionWith(s.Flags);
		if (!s.Last)
			return;
		Uploads.Remove(id);
		Player p = Main.player[id];
		LorePlayer lore = NoitaLore.Of(p);
		// the character as its client keeps it
		lore.Orbs.Clear();
		lore.Flags.Clear();
		lore.Orbs.UnionWith(orbs);
		lore.Flags.UnionWith(flags);
		LoreUploads++;
		LoreKnown.Add(id);
		var hearts = p.GetModPlayer<NoitaHeartsPlayer>();
		if (Owed.Joined(p.name, lore.Orbs, lore.Flags, hearts.Life, type => Held(p, type)) is { } lost) {
			// the server gave the character this after its connection was lost: on the server's copy, and to its client again
			lore.Orbs.UnionWith(lost.Orbs);
			lore.Flags.UnionWith(lost.Flags);
			hearts.Life += lost.HeartLife;
			foreach (int type in lost.Taken)
				foreach (Item item in p.inventory)
					if (!item.IsAir && item.type == type) {
						if (--item.stack <= 0)
							item.TurnToAir();
						break;
					}
			if (Receipt(p) is { } r) {
				r.Orbs.AddRange(lost.Orbs);
				r.Flags.AddRange(lost.Flags);
				r.HeartLife = (ushort)Math.Min(r.HeartLife + lost.HeartLife, ushort.MaxValue);
				r.Taken.AddRange(lost.Taken);
			}
			ReceiptsGivenAgain++;
			NoitaWorldMod.Instance.Logger.Info($"Lore: {p.name} joined without what the server gave it after its connection was lost " +
				$"({lost.Orbs.Count} orbs, {lost.Flags.Count} flags, {lost.HeartLife} life, {lost.Taken.Count} items taken); given again");
		}
	}

	// ---- pickups ------------------------------------------------------------------------------------------------------

	/// <summary>Server: the items within this peer's reach (and a little more), for its pointer.</summary>
	private static void SendHints(NetworkPeer peer)
	{
		if (TWorld.Instance is not { } world)
			return;
		Player p = Main.player[peer.Guard.Sender];
		var hints = new PickupHints();
		float range = Pickups.Reach + 8 * 16;
		foreach (NoitaEntity e in world.Live) {
			if (!e.Alive || e.Parent != null || Vector2.DistanceSquared(NoitaScale.ToWorld(e), p.Center) > range * range || Pickups.PickupItem(e) is not { } item)
				continue;
			if (!PickupHints.DataPath(e.FilePath ?? ""))
				continue;
			Vector2 at = NoitaScale.ToWorld(e);
			string name = item.S("item_name") is { Length: > 0 } n ? n : e.First("UIInfoComponent", includeDisabled: true)?.S("name") ?? e.Name ?? "";
			hints.Items.Add(new(e.Id, at.X, at.Y, e.FilePath, name.Length > 128 ? name[..128] : name, item.B("auto_pickup")));
			if (hints.Items.Count >= PickupHints.Max)
				break;
		}
		// nothing near: one empty list clears what the client was shown, then nothing more until something is near again
		if (hints.Items.Count == 0 && !Hinted.Remove(peer.Guard.Sender))
			return;
		if (hints.Items.Count > 0)
			Hinted.Add(peer.Guard.Sender);
		NetworkSession.Send(peer, PacketKind.PickupHints, hints.Write);
	}

	public static void ReceiveHints(BinaryReader reader)
	{
		PickupHints h = PickupHints.Read(reader);
		Protocol.End(reader);
		Hints.Clear();
		foreach (PickupHint item in h.Items)
			Hints[item.Id] = item;
	}

	/// <summary>Client: the item under the pointer, as Pickups.Scan finds one in single player (null: none).</summary>
	public static PickupHint? Hover(Player p, Vector2 pointer)
	{
		PickupHint? best = null;
		float d = Pickups.Pointer;
		foreach (PickupHint h in Hints.Values) {
			var at = new Vector2(h.X, h.Y);
			if (Vector2.DistanceSquared(at, p.Center) > Pickups.Reach * Pickups.Reach)
				continue;
			float k = Vector2.Distance(at, pointer);
			if (k < d) {
				d = k;
				best = h;
			}
		}
		return best;
	}

	public static void RequestPickup(int id)
	{
		if (!NetworkSession.Ready)
			return;
		Hints.Remove(id);
		NetworkSession.Send(NetworkSession.Client, PacketKind.Pickup, w => w.Write(id));
	}

	/// <summary>Server: a client asks for an item. It must still be there, be something to pick up and lie within the player's reach.</summary>
	public static void ReceivePickup(NetworkPeer peer, BinaryReader reader)
	{
		int id = reader.ReadInt32();
		Protocol.End(reader);
		if (!Program.IsMainThread && TWorld.Instance?.Get(id)?.FilePath is PerkArtifact.StoneFile or NaturalCavePotions.Bottle)
			NetworkSession.QueuePeerAction(peer, () => ReceivePickup(peer, id));
		else ReceivePickup(peer, id);
	}

	private static void ReceivePickup(NetworkPeer peer, int id)
	{
		Player p = Main.player[peer.Guard.Sender];
		if (TWorld.Instance is not { } world || !p.active || p.dead || !LoreReady(p) || !WorldReplication.InteractionReady(peer) || world.Get(id) is not { } e ||
			e.Parent != null || Pickups.PickupItem(e) == null ||
			Vector2.DistanceSquared(NoitaScale.ToWorld(e), p.Center) > (Pickups.Reach + Slack) * (Pickups.Reach + Slack)) {
			PickupsRefused++;
			return;
		}
		if (NaturalPotionHandoff.OwnsSource(e)) {
			if (!NetworkPotionDelivery.Offer(e, p)) PickupsRefused++;
			return;
		}
		Pickups.Pickup(e, p);
		PickupsDone++;
	}

	/// <summary>Server: things picked up on touch, for every player in this world.</summary>
	private static void TouchPickups()
	{
		var far = new Vector2(-1e9f, -1e9f);
		foreach (Player p in Main.player)
			if (p.active && !p.dead && LoreReady(p) && NetworkSession.Peers.TryGetValue(p.whoAmI, out var peer) && WorldReplication.InteractionReady(peer))
				Pickups.Scan(p, far);
	}

	/// <summary>
	/// Server: the player's character's lore has arrived, so what a pickup gives it adds to its own (a heart touched before
	/// would be lost under the lore arriving after it).
	/// </summary>
	private static bool LoreReady(Player p) => LoreKnown.Contains(p.whoAmI);

	// ---- the hearts' life of every player (server → clients) ----------------------------------------------------------

	/// <summary>Server: a new version when some player's hearts' life changed or a player left.</summary>
	private static void WatchHearts()
	{
		bool changed = false;
		foreach (int id in HeartsSent.Keys.Where(id => !Main.player[id].active).ToArray()) {
			HeartsSent.Remove(id);
			changed = true;
		}
		foreach (Player p in Main.player)
			if (p.active && LoreReady(p) && (!HeartsSent.TryGetValue(p.whoAmI, out int life) || life != p.GetModPlayer<NoitaHeartsPlayer>().Life)) {
				HeartsSent[p.whoAmI] = p.GetModPlayer<NoitaHeartsPlayer>().Life;
				changed = true;
			}
		if (changed)
			_heartsVersion++;
	}

	private static void SendHearts(NetworkPeer peer)
	{
		if (HeartsSeen.TryGetValue(peer.Guard.Sender, out uint seen) && seen == _heartsVersion)
			return;
		HeartsSeen[peer.Guard.Sender] = _heartsVersion;
		var lives = new HeartLives();
		foreach (var (id, life) in HeartsSent.OrderBy(h => h.Key))
			lives.Players.Add(((byte)id, life));
		NetworkSession.Send(peer, PacketKind.HeartLives, lives.Write);
	}

	// ---- the Noita effects on a character and its script's max life (server → its client) ------------------------------

	/// <summary>Owner effects and all players' motion; movement transitions publish immediately, levitation refreshes every six ticks.</summary>
	private static void SendEffects(NetworkPeer peer)
	{
		Span<DirectStatusHud> directRows = stackalloc DirectStatusHud[DirectStatusHud.MaxRows];
		foreach (Player player in Main.ActivePlayers) {
			int id = player.whoAmI;
			bool own = id == peer.Guard.Sender;
			var effects = own ? player.GetModPlayer<NoitaEffectsPlayer>() : null;
			ReadOnlySpan<DirectStatusHud> direct = own ? directRows[..effects.CopyDirectStatuses(directRows)] : default;
			var cacheKey = (peer, id);
			CessationState absence = player.GetModPlayer<PlayerCessation>().State(own);
			LevitationControl levitation = LevitationBehaviour.HostControl(TWorld.Instance?.PlayerEntityIfAny(player));
			int controls = player.dead ? 0 : EffectControls.Remaining(TWorld.Instance?.PlayerEntityIfAny(player));
			ReadOnlySpan<HeadStainGlyph> headStains = own ? default : Stains.HeadGlyphSnapshot(player);
			ReadOnlySpan<HeadEffectGlyph> headEffects = Stains.HeadEffects(player);
			VomitPoseCue vomit = player.GetModPlayer<WitchPlayer>().LiveVomit;
			if (vomit.Active) vomit = NetworkSession.Peers.TryGetValue(id, out NetworkPeer actor)
				? actor.MinaAppearance.ScopeVomitCue(peer, vomit) : default;
			bool known = EffectsSent.TryGetValue(cacheKey, out var sent);
			bool active = own || absence.Active || levitation.Active || controls != 0 || !headStains.IsEmpty || !headEffects.IsEmpty || vomit.Active;
			if (!active && !known) continue;
			var diet = own ? player.GetModPlayer<LitePerkDiet>() : null;
			if (known && sent.VomitPose == vomit && !sent.Sample(absence, levitation, Main.GameUpdateCount, id, controls, headStains, headEffects)) {
				if (!own) continue;
				// A short-lived ingestion effect can finish between two regular ten-frame samples.
				if (!sent.SampleBlindness(effects.Blindness, Main.GameUpdateCount) &&
					!sent.SampleDirectStatuses(direct, Main.GameUpdateCount) &&
					!sent.SampleIngestion(diet.IngestionHudSamples, Main.GameUpdateCount)) continue;
			}
			CharacterEffects state = own ? effects.State(direct) : new();
			state.Actor = (byte)id; state.SentAt = Environment.TickCount64; state.Cessation = absence; state.Levitation = levitation; state.ControlFrames = controls;
			state.VomitPose = vomit;
			if (own && MaterialIngestionHud.HasPolymorph(state.MaterialIngestion))
				state.PolymorphSatiety = diet.SamplePolymorphSatiety(state.SentAt);
			if (known && !sent.Send(state, Main.GameUpdateCount, headStains, headEffects)) continue;
			if (!headStains.IsEmpty) state.HeadStains = headStains.ToArray();
			if (!headEffects.IsEmpty) state.HeadEffects = headEffects.ToArray();
			EffectsSent[cacheKey] = new(state, Main.GameUpdateCount);
			NetworkSession.Send(peer, PacketKind.CharacterEffects, state.Write);
			if (state.PolymorphSatiety is { } satiety) diet.SentPolymorphSatiety(peer, satiety);
			if (!active) EffectsSent.Remove(cacheKey);
		}
	}

	/// <summary>Client: the server's state of this character's Noita effects.</summary>
	public static void ReceiveCharacterEffects(NetworkPeer peer, BinaryReader reader)
	{
		CharacterEffects state = CharacterEffects.Read(reader);
		Protocol.End(reader);
		Player player = Main.player[state.Actor];
		bool own = state.Actor == Main.myPlayer;
		if (own)
			player.GetModPlayer<NoitaEffectsPlayer>().FromServer(state);
		object life = own || state.VomitPose.Active ? player.GetModPlayer<MatterContactPlayer>().Life : null;
		long received = Environment.TickCount64;
		// TCP callbacks can run off-thread. Keep both changes and clears ordered on the draw thread.
		void ApplyHeadGlyphs()
		{
			if (NetworkSession.Client != peer || !player.active || !ReferenceEquals(Main.player[state.Actor], player)) return;
			StainPlayer stains = player.GetModPlayer<StainPlayer>();
			if (!own) stains.ReceiveHeadGlyphs(state.HeadStains, WorldReplication.EstimatedAge(state.SentAt));
			else {
				double ownerAge = Math.Max(Environment.TickCount64 - received, WorldReplication.EstimatedAge(state.SentAt));
				player.GetModPlayer<LitePerkDiet>().ReceiveIngestionHud(peer, life, state, ownerAge);
				player.GetModPlayer<NoitaEffectsPlayer>().ReceiveOwnerStatusHud(peer, life, state, ownerAge);
			}
			stains.ReceiveHeadEffects(state.HeadEffects);
			if (state.VomitPose is { Active: true } pose && ReferenceEquals(life, player.GetModPlayer<MatterContactPlayer>().Life) &&
				peer.MinaAppearance.Visual(player) is { Worn: true } appearance && appearance.Actor == pose.Actor && appearance.Life == pose.Life) {
				double poseAge = Math.Max(Environment.TickCount64 - received + state.SentAt - pose.At, WorldReplication.EstimatedAge(pose.At));
				player.GetModPlayer<WitchPlayer>().ReceiveVomit(pose, poseAge);
			}
		}
		if (Program.IsMainThread) ApplyHeadGlyphs();
		else Main.QueueMainThreadAction(ApplyHeadGlyphs);
		double age = WorldReplication.EstimatedAge(state.SentAt);
		player.GetModPlayer<PlayerCessation>().FromServer(state.Cessation, age);
		player.GetModPlayer<LevitationPlayer>().FromServer(state.Levitation, age);
		player.GetModPlayer<ControlSuppressionPlayer>().FromServer(state.ControlFrames, age);
	}

	/// <summary>Client: the other players' hearts' life (its own is the character's, saved with it).</summary>
	public static void ReceiveHeartLives(BinaryReader reader)
	{
		HeartLives lives = HeartLives.Read(reader);
		Protocol.End(reader);
		foreach (var (who, life) in lives.Players)
			if (who != Main.myPlayer)
				Main.player[who].GetModPlayer<NoitaHeartsPlayer>().Life = life;
	}

	// ---- throwing a thing ---------------------------------------------------------------------------------------------

	/// <summary>Client: the thing in that inventory slot thrown towards the pointer; the server makes the entity from its own copy of the slot.</summary>
	public static void RequestThrow(Player p, Vector2 aim)
	{
		if (!NetworkSession.Ready)
			return;
		if (p.HeldItem.ModItem is NoitaThing { IsContainer: true } bottle) {
			NetworkPotionThrow.Begin(p, bottle, aim);
			return;
		}
		if (p.HeldItem.ModItem is NoitaThing { IsTablet: true } tablet) {
			NetworkTabletThrow.Request(p, (byte)p.selectedItem, tablet.Type, aim);
			return;
		}
		NetworkSession.Send(NetworkSession.Client, PacketKind.Throw, w => { w.Write((byte)p.selectedItem); w.Write(aim.X); w.Write(aim.Y); });
	}

	public static void ReceiveThrow(NetworkPeer peer, BinaryReader reader)
	{
		int slot = reader.ReadByte();
		var aim = new Vector2(Protocol.Finite(reader), Protocol.Finite(reader));
		Protocol.End(reader);
		Player p = Main.player[peer.Guard.Sender];
		ThrowFromSlot(peer, p, slot, aim);
	}

	internal static bool ThrowReady(Player p, NoitaThing item) =>
		!LastThrow.TryGetValue(p.whoAmI, out uint last) || Main.GameUpdateCount - last >= (uint)item.Item.useTime / 2;

	internal static bool TabletCooldownReady(Player p, uint now) =>
		!LastTabletThrow.TryGetValue(p.whoAmI, out uint last) || Core.Lite.TabletThrowRules.CooldownReady(now, last);

	internal static void NoteTabletThrownOnServer(Player p, uint now) => LastTabletThrow[p.whoAmI] = now;
	internal static void NoteThrowAttempt(Player p) => LastThrow[p.whoAmI] = (uint)Main.GameUpdateCount;
	internal static void NoteThrown() => System.Threading.Interlocked.Increment(ref Thrown);
	internal static void NoteThrowRefused() => System.Threading.Interlocked.Increment(ref PickupsRefused);

	private static void ThrowFromSlot(NetworkPeer peer, Player p, int slot, Vector2 aim)
	{
		if (slot >= 58 || !p.active || p.dead || p.shimmering || !WorldReplication.InteractionReady(peer) ||
			p.inventory[slot].ModItem is not NoitaThing { IsContainer: false, IsTablet: false } thing || !ThrowReady(p, thing)) {
			NoteThrowRefused();
			return;
		}
		NoteThrowAttempt(p);
		if (Pickups.Throw(p, thing, aim) == null) return;
		NoteThrown();
	}

	// ---- the session --------------------------------------------------------------------------------------------------

	/// <summary>Server, per peer each tick: hints every 10 ticks, the tick's receipt.</summary>
	public static void Update(NetworkPeer peer)
	{
		if (!peer.Guard.Ready)
			return;
		if (Main.GameUpdateCount % 10 == (uint)peer.Guard.Sender % 10)
			SendHints(peer);
		Flush(peer);
		SendHearts(peer);
		SendEffects(peer);
	}

	public override void PostUpdateEverything()
	{
		if (Main.netMode == NetmodeID.Server) {
			if (Main.GameUpdateCount % 3 == 0)
				TouchPickups();
			foreach (var (id, pending) in Receipts)
				Record(id, pending);
			if (Main.GameUpdateCount % 10 == 0)
				WatchHearts();
			// a player who left takes nothing pending with it to whoever joins in that slot next (what it was given is owed)
			foreach (var key in EffectsSent.Keys.Where(k => !Main.player[k.Actor].active ||
				!NetworkSession.Peers.TryGetValue(k.Peer.Guard.Sender, out var current) || current != k.Peer).ToArray()) EffectsSent.Remove(key);
			foreach (int id in Receipts.Keys.Concat(Uploads.Keys).Concat(LoreKnown).Concat(HeartsSeen.Keys).Concat(LastThrow.Keys).Concat(LastTabletThrow.Keys).Where(id => !Main.player[id].active).Distinct().ToArray()) {
				LoreKnown.Remove(id);
				HeartsSeen.Remove(id);
				Receipts.Remove(id);
				Uploads.Remove(id);
				LastThrow.TryRemove(id, out _);
				LastTabletThrow.TryRemove(id, out _);
			}
			return;
		}
		if (Main.netMode == NetmodeID.MultiplayerClient && NetworkSession.Ready && !_loreSent && !Main.gameMenu && Main.LocalPlayer.active)
			SendLore();
	}

	public override void OnWorldUnload() => Clear();
}
