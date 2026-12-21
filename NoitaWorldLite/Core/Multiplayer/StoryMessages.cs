using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Wand;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>A Noita item lying near a player that picking up means something for (MP S4): the server's entity, where it lies, its file and name.</summary>
public readonly record struct PickupHint(int Id, float X, float Y, string File, string Name, bool AutoPickup);

/// <summary>Server → client: the Noita items within a player's reach, so the client can point at one and ask for it.</summary>
public sealed class PickupHints
{
	public const int Max = 64;
	private const int MaxFileText = 256, MaxNameText = 128;
	private const float MaxCoord = 1e7f;
	public readonly List<PickupHint> Items = new();

	public void Write(BinaryWriter w)
	{
		w.Write((byte)Items.Count);
		foreach (PickupHint h in Items) {
			w.Write(h.Id); w.Write(h.X); w.Write(h.Y); Protocol.Text(w, h.File, MaxFileText); Protocol.Text(w, h.Name, MaxNameText); w.Write(h.AutoPickup);
		}
	}

	public static PickupHints Read(BinaryReader r)
	{
		var hints = new PickupHints();
		int n = r.ReadByte();
		if (n > Max) throw new InvalidDataException("pickup hints");
		for (int i = 0; i < n; i++) {
			int id = r.ReadInt32();
			float x = Protocol.Finite(r, MaxCoord), y = Protocol.Finite(r, MaxCoord);
			string file = Protocol.Text(r, MaxFileText), name = Protocol.Text(r, MaxNameText);
			if (!DataPath(file)) throw new InvalidDataException("pickup file");
			hints.Items.Add(new(id, x, y, file, name, r.ReadBoolean()));
		}
		return hints;
	}

	/// <summary>A file inside Noita's data directory (what clients look up in their own install).</summary>
	public static bool DataPath(string file) => file.StartsWith("data/", StringComparison.Ordinal) && !file.Contains("..") && !file.Contains('\\') &&
		!file.Contains(':') && file.EndsWith(".xml", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Server → client: what the server's scripts gave this player's character (MP S4). Orbs and persistent flags are kept with
/// the character, which the client saves; hearts raise the client's own life; lines are shown in its chat; items the
/// server took from the inventory (the Sampo at an altar) leave the client's inventory.
/// </summary>
public sealed class LoreReceipt
{
	public const int MaxOrbs = 256, MaxFlags = 256, MaxPrints = 32, MaxArgs = 8, MaxTaken = 16;

	/// <summary>A line for the chat: Noita text (its $keys translated on the client) or one of the mod's own texts with arguments.</summary>
	public readonly record struct Line(string Text, uint Color, bool Localized, string[] Args);

	/// <summary>The server's number for this receipt, which the client acknowledges once it applied it.</summary>
	public uint Sequence;
	public readonly List<int> Orbs = new();
	public readonly List<string> Flags = new();
	/// <summary>Max life the character's hearts added (Terraria life).</summary>
	public ushort HeartLife;
	public bool HealFull;
	public readonly List<Line> Lines = new();
	/// <summary>Item types taken from the inventory, one each.</summary>
	public readonly List<int> Taken = new();

	public bool Empty => Orbs.Count == 0 && Flags.Count == 0 && HeartLife == 0 && !HealFull && Lines.Count == 0 && Taken.Count == 0;

	public void Write(BinaryWriter w)
	{
		w.Write(Sequence);
		w.Write((ushort)Math.Min(Orbs.Count, MaxOrbs));
		for (int i = 0; i < Orbs.Count && i < MaxOrbs; i++) w.Write(Orbs[i]);
		w.Write((ushort)Math.Min(Flags.Count, MaxFlags));
		for (int i = 0; i < Flags.Count && i < MaxFlags; i++) Protocol.Text(w, Flags[i], LoreState.MaxFlag);
		w.Write(HeartLife); w.Write(HealFull);
		w.Write((byte)Math.Min(Lines.Count, MaxPrints));
		for (int i = 0; i < Lines.Count && i < MaxPrints; i++) {
			Line l = Lines[i];
			Protocol.Text(w, l.Text, 512); w.Write(l.Color); w.Write(l.Localized);
			string[] args = l.Args ?? Array.Empty<string>();
			w.Write((byte)Math.Min(args.Length, MaxArgs));
			for (int k = 0; k < args.Length && k < MaxArgs; k++) Protocol.Text(w, args[k], 128);
		}
		w.Write((byte)Math.Min(Taken.Count, MaxTaken));
		for (int i = 0; i < Taken.Count && i < MaxTaken; i++) w.Write(Taken[i]);
	}

	public static LoreReceipt Read(BinaryReader r)
	{
		var l = new LoreReceipt { Sequence = r.ReadUInt32() };
		int n = r.ReadUInt16();
		if (n > MaxOrbs) throw new InvalidDataException("receipt orbs");
		for (int i = 0; i < n; i++) l.Orbs.Add(r.ReadInt32());
		n = r.ReadUInt16();
		if (n > MaxFlags) throw new InvalidDataException("receipt flags");
		for (int i = 0; i < n; i++) l.Flags.Add(Protocol.Text(r, LoreState.MaxFlag));
		l.HeartLife = r.ReadUInt16();
		l.HealFull = r.ReadBoolean();
		n = r.ReadByte();
		if (n > MaxPrints) throw new InvalidDataException("receipt lines");
		for (int i = 0; i < n; i++) {
			string text = Protocol.Text(r, 512); uint color = r.ReadUInt32(); bool localized = r.ReadBoolean();
			int a = r.ReadByte();
			if (a > MaxArgs) throw new InvalidDataException("receipt line args");
			var args = new string[a];
			for (int k = 0; k < a; k++) args[k] = Protocol.Text(r, 128);
			if (localized && !text.StartsWith(ModIdentity.LocalizationPrefix, StringComparison.Ordinal)) throw new InvalidDataException("receipt line key");
			l.Lines.Add(new(text, color, localized, args));
		}
		n = r.ReadByte();
		if (n > MaxTaken) throw new InvalidDataException("receipt taken");
		for (int i = 0; i < n; i++) l.Taken.Add(r.ReadInt32());
		return l;
	}
}

/// <summary>
/// Client → server: the character's orbs found and persistent flags, so the server's scripts read this player's (one page),
/// and on the first page the max life its hearts gave, for the blows the server deals.
/// </summary>
public sealed class LoreState
{
	public const int PerPage = 400;
	/// <summary>A persistent flag's bytes, the same both ways (the server's receipt and the character's pages).</summary>
	public const int MaxFlag = 128;
	/// <summary>A page's orbs and flags in bytes, well inside a packet's body.</summary>
	public const int PageBytes = 24 * 1024;
	/// <summary>The most max life hearts can have given a character the messages carry: no cap in play, room for Terraria's own.</summary>
	public const int MaxHeartLife = 1_000_000_000;
	public bool First, Last;
	public int HeartLife;
	public readonly List<int> Orbs = new();
	public readonly List<string> Flags = new();

	/// <summary>A persistent flag the lore messages carry.</summary>
	public static bool Fits(string flag) => !string.IsNullOrEmpty(flag) && Protocol.Utf8.GetByteCount(flag) <= MaxFlag;

	/// <summary>The pages for a character's lore (one at least): at most <see cref="PerPage"/> entries and <see cref="PageBytes"/> each.</summary>
	public static List<LoreState> Pages(IEnumerable<int> orbs, IEnumerable<string> flags)
	{
		var pages = new List<LoreState> { new() { First = true } };
		int bytes = 0;
		void Room(int size)
		{
			if (pages[^1].Orbs.Count + pages[^1].Flags.Count >= PerPage || bytes + size > PageBytes) {
				pages.Add(new());
				bytes = 0;
			}
			bytes += size;
		}
		foreach (int o in orbs) {
			Room(sizeof(int));
			pages[^1].Orbs.Add(o);
		}
		foreach (string f in flags) {
			if (!Fits(f)) continue;
			Room(sizeof(ushort) + Protocol.Utf8.GetByteCount(f));
			pages[^1].Flags.Add(f);
		}
		pages[^1].Last = true;
		return pages;
	}

	public void Write(BinaryWriter w)
	{
		w.Write((byte)((First ? 1 : 0) | (Last ? 2 : 0)));
		if (First) w.Write(HeartLife);
		w.Write((ushort)Orbs.Count);
		foreach (int o in Orbs) w.Write(o);
		w.Write((ushort)Flags.Count);
		foreach (string f in Flags) Protocol.Text(w, f, MaxFlag);
	}

	public static LoreState Read(BinaryReader r)
	{
		byte bits = r.ReadByte();
		if (bits > 3) throw new InvalidDataException("lore page");
		var s = new LoreState { First = (bits & 1) != 0, Last = (bits & 2) != 0 };
		if (s.First && (s.HeartLife = r.ReadInt32()) is < 0 or > MaxHeartLife) throw new InvalidDataException("lore heart life");
		int n = r.ReadUInt16();
		if (n > PerPage) throw new InvalidDataException("lore orbs");
		for (int i = 0; i < n; i++) s.Orbs.Add(r.ReadInt32());
		int m = r.ReadUInt16();
		if (n + m > PerPage) throw new InvalidDataException("lore flags");
		for (int i = 0; i < m; i++) s.Flags.Add(Protocol.Text(r, MaxFlag));
		return s;
	}
}

/// <summary>
/// Server → clients: the max life Noita's hearts gave each player in the world, so that every client counts it in that
/// player's max life (Terraria sends the base max life only, each machine adds what mods give).
/// </summary>
public sealed class HeartLives
{
	public readonly List<(byte Who, int Life)> Players = new();

	public void Write(BinaryWriter w)
	{
		w.Write((byte)Players.Count);
		foreach (var (who, life) in Players) {
			w.Write(who);
			w.Write(life);
		}
	}

	public static HeartLives Read(BinaryReader r)
	{
		var h = new HeartLives();
		int n = r.ReadByte();
		for (int i = 0; i < n; i++) {
			byte who = r.ReadByte();
			int life = r.ReadInt32();
			if (who >= 255 || life is < 0 or > LoreState.MaxHeartLife) throw new InvalidDataException("heart lives");
			h.Players.Add((who, life));
		}
		return h;
	}
}

/// <summary>
/// Server → actor's client: effects, damage multipliers and scripted max life; all observers also receive absence and
/// levitation control, and observers receive visible head stains. The server owns effects, scripts and captures.
/// </summary>
public sealed class CharacterEffects
{
	public const int MaxEffects = 64, MaxName = 64;
	public byte Actor;
	public long SentAt;
	public CessationState Cessation;
	public LevitationControl Levitation;
	public int ControlFrames;
	public HeadStainGlyph[] HeadStains = Array.Empty<HeadStainGlyph>();
	public HeadEffectGlyph[] HeadEffects = Array.Empty<HeadEffectGlyph>();
	public static int ControlLease(int frames, double age) => CastFeedback.Remaining(Math.Min(frames, LevitationControl.LeaseFrames), age);

	/// <summary>The Noita damage types of Terraria's blows to a character, in the order of <see cref="Taken"/>.</summary>
	public static readonly string[] BlowTypes = { "melee", "fall", "drowning", "fire", "projectile" };

	public readonly List<string> Effects = new();
	public readonly float[] Taken = { 1, 1, 1, 1, 1 };
	public int MaxLifeDelta;
	public byte? FireHud;
	internal int DrunkHudFrames;
	internal IngestionCause DrunkHudCause;
	internal IngestionHud PoisonHud, FoodPoisonHud, HeatHud, ColdHud, NightVisionHud, TripHud;
	internal uint OpticalIngestion;
	internal MaterialIngestionHud[] MaterialIngestion;
	internal PerkSatietyState? PolymorphSatiety;
	internal VomitPoseCue VomitPose;
	internal BlindnessVisualState Blindness;
	internal DirectStatusHud[] DirectStatuses;
	internal int PublishedDrunkHud => Math.Max(0, DrunkHudFrames);
	internal IngestionCause PublishedDrunkCause => DrunkHudFrames > 0 ? DrunkHudCause : default;
	internal IngestionHudSet PublishedIngestion =>
		new(PoisonHud, FoodPoisonHud, HeatHud, ColdHud, NightVisionHud, TripHud, OpticalIngestion, MaterialIngestion);
	internal VomitPoseCue PublishedVomitPose => VomitPose is { Actor: > 0, Life: > 0 } ? VomitPose : default;

	/// <summary>Non-glyph state changes; head stain targets are compared separately.</summary>
	public string Key => string.Join(",", Effects) + "|" + string.Join(",", Taken) + "|" + MaxLifeDelta + "|" + Cessation.Key + "|" + Levitation.Key + "|" + (ControlFrames > 0) + "|" + FireHud;

	public void Write(BinaryWriter w)
	{
		if (Actor == byte.MaxValue) throw new InvalidDataException("character actor");
		w.Write(Actor); w.Write(SentAt); Cessation.Write(w); Levitation.Write(w);
		if (ControlFrames < 0) throw new InvalidDataException("character input suppression");
		w.Write(ControlFrames);
		HeadStainGlyph.WriteList(w, HeadStains);
		HeadEffectGlyphs.WriteList(w, HeadEffects);
		w.Write((byte)Math.Min(Effects.Count, MaxEffects));
		for (int i = 0; i < Effects.Count && i < MaxEffects; i++) Protocol.Text(w, Effects[i], MaxName);
		WriteHud(w);
		foreach (float t in Taken) w.Write(t);
		w.Write(MaxLifeDelta);
		Blindness.Write(w);
		DirectStatusHud.Write(w, DirectStatuses);
		MaterialIngestionHud.Write(w, MaterialIngestion);
		w.Write(PolymorphSatiety.HasValue);
		if (PolymorphSatiety is { } satiety) {
			ValidatePolymorphSatiety(MaterialIngestion, satiety);
			satiety.Write(w);
		}
	}

	public static CharacterEffects Read(BinaryReader r)
	{
		var c = new CharacterEffects { Actor = r.ReadByte(), SentAt = r.ReadInt64(), Cessation = CessationState.Read(r), Levitation = LevitationControl.Read(r), ControlFrames = r.ReadInt32() };
		if (c.ControlFrames < 0) throw new InvalidDataException("character input suppression");
		if (c.Actor == byte.MaxValue) throw new InvalidDataException("character actor");
		c.HeadStains = HeadStainGlyph.ReadList(r);
		c.HeadEffects = HeadEffectGlyphs.ReadList(r);
		int n = r.ReadByte();
		if (n > MaxEffects) throw new InvalidDataException("character effects");
		for (int i = 0; i < n; i++) c.Effects.Add(Protocol.Text(r, MaxName));
		c.ReadHud(r);
		for (int i = 0; i < c.Taken.Length; i++)
			if (!float.IsFinite(c.Taken[i] = r.ReadSingle()) || c.Taken[i] is < 0 or > 1000) throw new InvalidDataException("character blow multiplier");
		if ((c.MaxLifeDelta = r.ReadInt32()) is < -LoreState.MaxHeartLife or > LoreState.MaxHeartLife) throw new InvalidDataException("character max life");
		c.Blindness = BlindnessVisualState.Read(r);
		c.DirectStatuses = DirectStatusHud.Read(r);
		c.MaterialIngestion = MaterialIngestionHud.Read(r);
		if (ReadFlag(r)) {
			PerkSatietyState satiety = PerkSatietyState.Read(r);
			ValidatePolymorphSatiety(c.MaterialIngestion, satiety);
			c.PolymorphSatiety = satiety;
		}
		return c;
	}

	private void WriteHud(BinaryWriter w)
	{
		w.Write(FireHud.HasValue);
		if (FireHud is { } fire) w.Write(fire);
		new IngestionHud(PublishedDrunkHud, PublishedDrunkCause).Write(w);
		PoisonHud.Write(w); FoodPoisonHud.Write(w); HeatHud.Write(w); ColdHud.Write(w);
		NightVisionHud.Write(w); TripHud.Write(w);
		if (OpticalIngestion > OpticalIngestionTimeline.MaxEncoding) throw new InvalidDataException("ingestion optics");
		w.Write(OpticalIngestion);
		VomitPoseCue pose = PublishedVomitPose;
		ValidateVomitPose(pose);
		w.Write(pose.At);
		if (pose.Active) { w.Write(pose.Swimming); w.Write(pose.Actor); w.Write(pose.Life); }
	}

	private void ReadHud(BinaryReader r)
	{
		FireHud = ReadFlag(r) ? r.ReadByte() : null;
		IngestionHud drunk = IngestionHud.Read(r);
		DrunkHudFrames = drunk.Frames; DrunkHudCause = drunk.Cause;
		PoisonHud = IngestionHud.Read(r); FoodPoisonHud = IngestionHud.Read(r);
		HeatHud = IngestionHud.Read(r); ColdHud = IngestionHud.Read(r);
		NightVisionHud = IngestionHud.Read(r); TripHud = IngestionHud.Read(r);
		OpticalIngestion = r.ReadUInt32();
		if (OpticalIngestion > OpticalIngestionTimeline.MaxEncoding) throw new InvalidDataException("ingestion optics");
		long at = r.ReadInt64();
		VomitPose = at == 0 ? default : new(at, ReadFlag(r), r.ReadUInt32(), r.ReadUInt32());
		ValidateVomitPose(VomitPose);
	}

	private void ValidateVomitPose(VomitPoseCue pose)
	{
		if (pose.At < 0 || pose.At > SentAt || pose.Active && (pose.Actor == 0 || pose.Life == 0))
			throw new InvalidDataException("vomit pose");
	}

	private static bool ReadFlag(BinaryReader r)
	{
		byte value = r.ReadByte();
		if (value > 1) throw new InvalidDataException("character presentation flag");
		return value != 0;
	}

	private static void ValidatePolymorphSatiety(MaterialIngestionHud[] rows, PerkSatietyState satiety)
	{
		if (satiety.Food <= 0 || satiety.Warning || !MaterialIngestionHud.HasPolymorph(rows))
			throw new InvalidDataException("polymorph satiety cue");
	}
}

internal readonly record struct VomitPoseCue(long At, bool Swimming, uint Actor = 0, uint Life = 0)
{
	internal bool Active => At > 0;
}

internal readonly record struct IngestionHud(int Frames, IngestionCause Cause)
{
	internal static IngestionHud Sample(IngestionDose dose, uint tick) =>
		new((int)Math.Min(int.MaxValue, Math.Ceiling(dose.At(tick) * 60)), dose.CauseAt(tick));

	internal IngestionDose At(uint tick, double age)
	{
		double remaining = Math.Max(0, Frames / 60.0 - age / 1000);
		return new(remaining, tick, remaining > 0 ? Cause : default);
	}

	internal bool ChangedSince(IngestionHud old, uint elapsed) => Cause != old.Cause ||
		Math.Abs(Frames - Math.Max(0L, old.Frames - (long)elapsed)) > 1;

	internal void Write(BinaryWriter writer)
	{
		IngestionCause cause = Frames == 0 ? default : Cause;
		Validate(Frames, cause);
		writer.Write(Frames); writer.Write(cause.Material); writer.Write(cause.Mixed);
	}

	internal static IngestionHud Read(BinaryReader reader)
	{
		int frames = reader.ReadInt32();
		ushort material = reader.ReadUInt16();
		byte flags = reader.ReadByte();
		if (flags > 1) throw new InvalidDataException("ingestion cause flags");
		var cause = new IngestionCause(material, flags != 0);
		Validate(frames, cause);
		return new(frames, cause);
	}

	private static void Validate(int frames, IngestionCause cause)
	{
		if (frames < 0 || frames == 0 && cause != default || cause is { Material: 0, Mixed: true })
			throw new InvalidDataException("ingestion dose");
	}
}

internal readonly record struct IngestionHudSet(IngestionHud Poison, IngestionHud Food, IngestionHud Heat = default, IngestionHud Cold = default,
	IngestionHud NightVision = default, IngestionHud Trip = default, uint Optics = 0, MaterialIngestionHud[] Materials = null)
{
	internal bool ChangedSince(IngestionHudSet previous, uint elapsed) => Poison.ChangedSince(previous.Poison, elapsed) ||
		Food.ChangedSince(previous.Food, elapsed) || Heat.ChangedSince(previous.Heat, elapsed) || Cold.ChangedSince(previous.Cold, elapsed) ||
		NightVision.ChangedSince(previous.NightVision, elapsed) || Trip.ChangedSince(previous.Trip, elapsed) || Optics != previous.Optics ||
		MaterialIngestionHud.ChangedSince(Materials, previous.Materials, elapsed);
}

/// <summary>Movement transitions are immediate; live levitation refreshes before its client lease expires.</summary>
public readonly record struct CharacterEffectsSent(string Key, string Absence, bool Levitating, uint Frame,
	bool ControlsBlocked = false, HeadStainGlyph[] HeadStains = null, HeadEffectGlyph[] HeadEffects = null, int DrunkHudFrames = 0)
{
	internal IngestionCause DrunkCause { get; init; }
	internal VomitPoseCue VomitPose { get; init; }
	private BlindnessVisualState Blindness { get; init; }
	private DirectStatusHud[] DirectStatuses { get; init; }
	private IngestionHudSet Ingestion { get; init; }
	public CharacterEffectsSent(CharacterEffects state, uint frame) : this(state.Key, state.Cessation.Key, state.Levitation.Active, frame,
		state.ControlFrames > 0, state.HeadStains, state.HeadEffects, state.PublishedDrunkHud)
	{
		DrunkCause = state.PublishedDrunkCause;
		VomitPose = state.PublishedVomitPose;
		Blindness = state.Blindness;
		DirectStatuses = state.DirectStatuses;
		Ingestion = state.PublishedIngestion;
	}
	internal bool SampleIngestion(IngestionHudSet ingestion, uint frame) =>
		ingestion.ChangedSince(Ingestion, unchecked(frame - Frame));
	internal bool SampleBlindness(BlindnessVisualState blindness, uint frame) => blindness != Blindness.After(unchecked(frame - Frame));
	internal bool SampleDirectStatuses(ReadOnlySpan<DirectStatusHud> rows, uint frame) =>
		DirectStatusHud.ChangedSince(rows, DirectStatuses, unchecked(frame - Frame));
	public bool Sample(CessationState absence, LevitationControl levitation, uint frame, int actor, int controlFrames = 0,
		ReadOnlySpan<HeadStainGlyph> headStains = default, ReadOnlySpan<HeadEffectGlyph> headEffects = default) =>
		Absence != absence.Key || Levitating != levitation.Active || ControlsBlocked != (controlFrames > 0) || !HeadStainGlyph.SameTargets(HeadStains, headStains) ||
		!HeadEffectGlyphs.Same(HeadEffects, headEffects) ||
		(levitation.Active || controlFrames > 0 ? unchecked(frame - Frame) >= LevitationControl.RefreshFrames : (frame + (uint)actor) % 10 == 0);
	public bool Send(CharacterEffects state, uint frame) => Send(state, frame, state.HeadStains, state.HeadEffects);
	internal bool Send(CharacterEffects state, uint frame, ReadOnlySpan<HeadStainGlyph> headStains, ReadOnlySpan<HeadEffectGlyph> headEffects) =>
		Key != state.Key || !HeadStainGlyph.SameTargets(HeadStains, headStains) || !HeadEffectGlyphs.Same(HeadEffects, headEffects) ||
		VomitPose != state.PublishedVomitPose ||
		SampleBlindness(state.Blindness, frame) ||
		SampleDirectStatuses(state.DirectStatuses, frame) ||
		DrunkCause != state.PublishedDrunkCause ||
		state.PublishedIngestion.ChangedSince(Ingestion, unchecked(frame - Frame)) ||
		Math.Abs(state.PublishedDrunkHud - Math.Max(0L, DrunkHudFrames - (long)unchecked(frame - Frame))) > 1 ||
		unchecked(frame - Frame) >= (state.Levitation.Active || state.ControlFrames > 0 ? LevitationControl.RefreshFrames : 60);
}

public readonly record struct CardCharge(Guid Id, int Uses);

/// <summary>Authoritative counts after a refill, bound to the cards already mounted on the client.</summary>
public sealed record WandLayout(Guid Wand, uint Revision, CardCharge[] Cards)
{
	public void Write(BinaryWriter w)
	{
		w.Write(Wand.ToByteArray()); w.Write(Revision); w.Write((ushort)Cards.Length);
		foreach (CardCharge card in Cards) {
			w.Write(card.Id.ToByteArray());
			w.Write(card.Uses);
		}
	}

	public static WandLayout Read(BinaryReader r)
	{
		Guid id = Protocol.Guid(r); uint rev = r.ReadUInt32(); int n = r.ReadUInt16();
		if (id == Guid.Empty || n is < 1 or > 256) throw new InvalidDataException("wand layout");
		var cards = new CardCharge[n];
		for (int i = 0; i < n; i++) {
			Guid card = Protocol.Guid(r);
			int uses = r.ReadInt32();
			if (uses < -1 || card == Guid.Empty && uses != -1) throw new InvalidDataException("wand layout charges");
			cards[i] = new(card, uses);
		}
		return new(id, rev, cards);
	}

	public static WandLayout Of(Guid id, uint revision, WandState state) =>
		new(id, revision, state.Slots.Select(slot => new CardCharge(slot?.CardId ?? Guid.Empty, slot?.UsesRemaining ?? -1)).ToArray());
}
