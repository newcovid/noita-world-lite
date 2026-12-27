using System;
using System.IO;
using System.Runtime.CompilerServices;
using NoitaWorld.Content.Perks;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

/// <summary>The input to a host character's combat rules at an authoritative actor sample.
/// Native damage multipliers remain on its actual DamageModel and effects attached in the cast world remain live.</summary>
internal sealed class CastCombatProfile
{
	[Flags]
	internal enum Traits : uint
	{
		Player = 1, Npc = 2, Dead = 4, Absent = 8, God = 16, Hostile = 32, Friendly = 64, Critter = 128, Town = 256, KillGuide = 512,
		Charmed = 1024, Invulnerable = 2048, Immortal = 4096, Immune = 8192, ProtectedBody = 16384, SelfDamage = 32768,
		Adjusted = 65536, RatPeace = 131072, NativeNpc = 262144, BodyNpc = 524288, NativeMortal = 1048576, ForeignNpc = 2097152, Ichor = 4194304, Betsy = 8388608, SuperArmor = 16777216, RadiationWard = 33554432, FireStain = 67108864, OilStain = 134217728, HasBanner = 268435456,
		WorldOwnedProp = 1u << 29, HostPoisonImmune = 1u << 30, HostFireImmune = 1u << 31
	}
	internal readonly record struct Modifier(float Additive, float Multiplicative, float Flat, float Base)
	{
		internal static Modifier Of(StatModifier value) => new(value.Additive, value.Multiplicative, value.Flat, value.Base);
		internal float Apply(float damage) => ((damage + Base) * Additive * Multiplicative) + Flat;
		internal void Write(BinaryWriter w) { w.Write(Additive); w.Write(Multiplicative); w.Write(Flat); w.Write(Base); }
		internal static Modifier Read(BinaryReader r) => new(F(r), F(r), F(r), F(r));
	}
	private readonly record struct Data(Traits Flags, int Team, int Owner, int Tier, int Ward, int Effects, int Status, float Defense,
		float Effectiveness, float Endurance, float Taken, float Units, float SourceStrength, float BannerOffense, float BannerDefense,
		float MagicPenetration, float SummonPenetration, Modifier Magic, Modifier Summon);
	private static readonly Modifier Identity = new(1, 1, 0, 0);
	private static readonly CastCombatProfile Plain = new(new(0, 0, -1, 0, 0, 0, 0, 0, .5f, 0, 1, 25, 1, 1, 1, 0, 0, Identity, Identity), null);
	private sealed class Cache { internal long Frame = -1; internal CastCombatProfile Profile; }
	private static readonly ConditionalWeakTable<NoitaEntity, Cache> Captures = new();
	private readonly Data _data;
	private readonly float[] _rates;
	private readonly int[] _stains;
	private CastCombatProfile(Data data, float[] rates, int[] stains = null) { _data = data; _rates = rates; _stains = stains; }
	internal bool Has(Traits flag) => (_data.Flags & flag) != 0;
	internal int Team => _data.Team;
	internal int OwnerSlot => _data.Owner;
	internal float Units => _data.Units;
	internal float Endurance => _data.Endurance;
	internal float Defense => _data.Defense;
	internal float Effectiveness => _data.Effectiveness;
	internal float Incoming => _data.Taken;
	internal float SourceStrength => _data.SourceStrength;
	internal float BannerOffense => _data.BannerOffense;
	internal float BannerDefense => _data.BannerDefense;
	internal float MagicPenetration => _data.MagicPenetration;
	internal float SummonPenetration => _data.SummonPenetration;
	internal float ArmorPenetration(bool summon) => summon ? _data.SummonPenetration : _data.MagicPenetration;
	private static readonly string[] NativeStates = ["ON_FIRE", "POISON", "RADIOACTIVE"];
	private static readonly string[] HostStates = ["WET", "BLOODY", "JARATE", "ALLERGY_RADIOACTIVE", "STUN_PROTECTION_FREEZE"];
	internal bool NativeActive(string effect) => Bit(_data.Status, Array.IndexOf(NativeStates, effect));
	internal bool HasEnvironment(string effect) => Array.IndexOf(HostStates, effect) is >= 0 and var i && Bit(_data.Status, NativeStates.Length + i);
	internal bool MeetsStainCondition(string effect)
	{
		if (_stains == null || NoitaRuntime.Statuses is not { } statuses) return false;
		foreach (int index in _stains)
			if (statuses.ByIndex(index)?.Id == effect) return true;
		return false;
	}
	internal float ClassDamage(float value, bool summon) => (summon ? _data.Summon : _data.Magic).Apply(value);
	internal float DefenseShare => Has(Traits.Adjusted) ? PlayerHarm.DefenseShare(_data.Defense, _data.Effectiveness, _data.Tier)
		: PlayerHarm.DefenseLeft(_data.Defense, _data.Effectiveness, _data.Tier);
	internal bool Wards(string type) => Bit(_data.Ward, Array.IndexOf(DamageModelRules.Types, type));
	internal bool HostEffect(string name) => Bit(_data.Effects, Array.IndexOf(DamageModelRules.Effects, name));
	internal float Rate(string type) => _rates != null && Array.IndexOf(DamageModelRules.Types, type) is >= 0 and var i ? _rates[i] : 1;
	private static bool Bit(int mask, int index) => index >= 0 && (mask & (1 << index)) != 0;
	internal bool CanReceive(CastCombatProfile owner, bool self, bool summon, bool rat, bool healing, bool direct, string type)
	{
		if (Has(Traits.Dead | Traits.Absent)) return false;
		if (!healing && summon && (Has(Traits.Player) || Has(Traits.Friendly))) return false;
		if (Has(Traits.Player))
		{
			if ((!healing || direct) && (Has(Traits.God) || self && !Has(Traits.SelfDamage) ||
				!self && owner != null && !Rivals(owner, this) || rat && Has(Traits.RatPeace))) return false;
			return healing || !Wards(type) && (direct || !Has(Traits.Immune));
		}
		if (!Has(Traits.Npc)) return true;
		if ((direct || !healing) && Has(Traits.Invulnerable | Traits.Immortal | Traits.ProtectedBody)) return false;
		if (direct || healing) return true;
		if (Has(Traits.Town)) return owner?.Has(Traits.KillGuide) == true;
		return !Has(Traits.Friendly) || Has(Traits.Critter) || owner == null && Has(Traits.Charmed);
	}
	internal static bool Rivals(CastCombatProfile attacker, CastCombatProfile target) =>
		attacker.Has(Traits.Hostile) && target.Has(Traits.Hostile) && (attacker.Team == 0 || attacker.Team != target.Team);

	internal double NpcImpact(float points, bool crit, bool native, bool hasOwner,
		CastCombatProfile attacker = null, bool summon = false, float channelPenetration = 0f,
		SpellDefenseMode defenseRule = SpellDefenseMode.BalancedTerraria)
	{
		// GetIncomingStrikeModifiers constructs this state, applies the two armour debuffs, then calls host hooks.
		// Invoke the calculational HitModifiers API independently of the authoritative hook and RNG.
		var mods = new NPC.HitModifiers {
			SuperArmor = Has(Traits.SuperArmor),
			DamageType = summon ? DamageClass.Summon : DamageClass.Magic,
		};
		mods.FinalDamage *= _data.Taken;
		if (hasOwner) mods.TargetDamageMultiplier *= _data.BannerOffense;
		if (_data.Defense >= 0) mods.Defense.Base += _data.Defense; else mods.FlatBonusDamage += -_data.Defense;
		if (Has(Traits.Ichor)) mods.Defense.Flat -= 15;
		if (Has(Traits.Betsy)) mods.Defense.Flat -= 40;
		mods.DefenseEffectiveness *= _data.Effectiveness / 0.5f;
		if (!native) {
			if (hasOwner && attacker != null) {
				float flatPen = attacker.ArmorPenetration(summon);
				if (flatPen != 0f) mods.ArmorPenetration += flatPen;
			}
			float clampedChannelPen = Math.Clamp(channelPenetration, 0f, 1f);
			if (clampedChannelPen > 0f) mods.ScalingArmorPenetration += clampedChannelPen;
			if (defenseRule == SpellDefenseMode.BalancedTerraria)
				Damage.ApplySmoothDefense(points, ref mods);
		}
		var hit = mods.ToHitInfo(points, crit, 0, damageVariation: false);
		return native ? Damage.ImpactPoints(points, mods, hit) : hit.Damage;
	}
	internal static void Invalidate(NoitaEntity actor)
	{
		if (Captures.TryGetValue(actor, out var entry)) entry.Frame = -1;
	}
	internal static CastCombatProfile Of(NoitaEntity actor)
	{
		if (actor is CastActor sampled) return sampled.Combat ?? Plain;
		if (actor?.World is not TWorld live) return Plain;
		var entry = Captures.GetOrCreateValue(actor);
		if (entry.Frame == live.Frame && entry.Profile != null) return entry.Profile;
		entry.Frame = live.Frame;
		Span<float> rates = stackalloc float[DamageModelRules.Types.Length]; rates.Fill(1);
		var flags = NoitaWorldConfig.SelfDamage ? Traits.SelfDamage : 0;
		if (NoitaWorldConfig.BalanceAdjustment) flags |= Traits.Adjusted;
		float defense = 0, effectiveness = .5f, endurance = 0, taken = 1;
		int ward = 0, effects = 0, statusMask = 0, team = 0;
		float bannerOffense = 1, bannerDefense = 1, magicPen = 0, summonPen = 0;
		for (int i = 0; i < NativeStates.Length; i++) if (NativeStatuses.Has(actor, NativeStates[i])) statusMask |= 1 << i;
		var layers = Cells.Stains.FireLayers(actor);
		if (layers.Protects) flags |= Traits.FireStain;
		if (layers.Oiled) flags |= Traits.OilStain;
		var magic = Identity; var summon = Identity;
		if (actor is PlayerProxy player)
		{
			var p = player.Player; flags |= Traits.Player;
			if (!p.active || p.dead || p.ghost) flags |= Traits.Dead;
			if (PlayerCessation.IsAbsent(p)) flags |= Traits.Absent;
			if (p.creativeGodMode) flags |= Traits.God;
			if (p.hostile) flags |= Traits.Hostile;
			if (p.killGuide) flags |= Traits.KillGuide;
			if (p.immune) flags |= Traits.Immune;
			if (LitePerkCompanions.HasRatPeace(p)) flags |= Traits.RatPeace;
			var perks = p.GetModPlayer<LitePerkPlayer>(); var status = p.GetModPlayer<NoitaEffectsPlayer>();
			for (int i = 0; i < rates.Length; i++)
			{
				string type = DamageModelRules.Types[i]; rates[i] = perks.DamageTaken(type, true) * Difficulty.PlayerDamageMultiplier(type);
				if (perks.BlocksDamage(type)) ward |= 1 << i;
			}
			if (perks.RadioactiveMaterialWard) flags |= Traits.RadiationWard;
			for (int i = 0; i < HostStates.Length; i++)
				if (status.HasPublished(HostStates[i]) || i == 0 && p.HasBuff(Terraria.ID.BuffID.Wet)) statusMask |= 1 << (NativeStates.Length + i);
			for (int i = 0; i < DamageModelRules.Effects.Length; i++) if (status.HasPublished(DamageModelRules.Effects[i])) effects |= 1 << i;
			team = p.team; defense = p.statDefense; effectiveness = p.DefenseEffectiveness.Value; endurance = p.endurance;
			magicPen = p.GetTotalArmorPenetration(DamageClass.Magic); summonPen = p.GetTotalArmorPenetration(DamageClass.Summon);
			magic = Modifier.Of(p.GetTotalDamage(DamageClass.Magic)); summon = Modifier.Of(p.GetTotalDamage(DamageClass.Summon));
		}
		else if (actor is NpcProxy npc)
		{
			var n = npc.Npc; flags |= Traits.Npc;
			if (!n.active || n.life <= 0) flags |= Traits.Dead;
			if (n.dontTakeDamage) flags |= Traits.Invulnerable;
			if (n.immortal) flags |= Traits.Immortal;
			if (n.ichor) flags |= Traits.Ichor;
			if (n.betsysCurse) flags |= Traits.Betsy;
			if (n.SuperArmor) flags |= Traits.SuperArmor;
			if (n.friendly) flags |= Traits.Friendly;
			if (n.CountsAsACritter) flags |= Traits.Critter;
			if (n.townNPC) flags |= Traits.Town;
			if (n.ModNPC is global::NoitaWorld.Content.Creatures.NoitaCreature creature)
			{
				flags |= Traits.NativeNpc; if (creature.Charmed) flags |= Traits.Charmed;
			}
			else if (n.ModNPC is global::NoitaWorld.Content.Creatures.PhysicsCreature body)
			{
				flags |= Traits.NativeNpc | Traits.BodyNpc; if (body.Protected) flags |= Traits.ProtectedBody;
			}
			else if (n.ModNPC != null) flags |= Traits.ForeignNpc;
			if ((flags & Traits.NativeNpc) == 0) {
				if (n.buffImmune[Terraria.ID.BuffID.Poisoned]) flags |= Traits.HostPoisonImmune;
				if (n.buffImmune[Terraria.ID.BuffID.OnFire] && n.buffImmune[Terraria.ID.BuffID.OnFire3]) flags |= Traits.HostFireImmune;
			}
			(bannerOffense, bannerDefense) = Damage.BannerFactors(n);
			if (n.ModNPC?.Banner > 0) flags |= Traits.HasBanner;
			var status = n.GetGlobalNPC<NoitaEffectsNPC>();
			for (int i = 0; i < HostStates.Length; i++)
				if (status.Has(null, HostStates[i]) || i == 0 && n.HasBuff(Terraria.ID.BuffID.Wet)) statusMask |= 1 << (NativeStates.Length + i);
			for (int i = 0; i < DamageModelRules.Effects.Length; i++) if (status.Has(null, DamageModelRules.Effects[i])) effects |= 1 << i;
			float takenByPerks = EnemyPerkEffects.TakenMultiplier(actor, "projectile");
			if (takenByPerks != 1) for (int i = 0; i < rates.Length; i++) if (DamageModelRules.Types[i] != "healing") rates[i] = takenByPerks;
			defense = n.defense; taken = n.takenDamageMultiplier;
			effectiveness = n.GetIncomingStrikeModifiers(DamageClass.Magic, 1).DefenseEffectiveness.Value;
		}
		else if (actor.First<MortalBehaviour>() is { } mortal)
		{
			flags |= Traits.NativeMortal;
			if (mortal.Dead) flags |= Traits.Dead;
			if (NaturalPropState.IsWorldOwned(actor)) flags |= Traits.WorldOwnedProp;
		}
		var data = new Data(flags, team, Damage.OwnerOf(actor)?.whoAmI ?? -1, Progression.Tier(), ward, effects, statusMask, defense, effectiveness, endurance, taken,
			(float)NativeDamage.Units(actor), Damage.StrengthOfHost(actor.Host), bannerOffense, bannerDefense, magicPen, summonPen, magic, summon);
		var coverage = Cells.Stains.ConditionCoverage(actor);
		Span<int> stains = coverage.Length <= 128 ? stackalloc int[coverage.Length] : new int[coverage.Length];
		int count = 0;
		for (int i = 0; i < coverage.Length; i++)
			if (coverage[i] >= SpriteStains.On) stains[count++] = i;
		var activeStains = stains[..count];
		var previous = entry.Profile;
		bool sameStains = activeStains.SequenceEqual(previous?._stains);
		if (previous != null && previous._data == data && RatesEqual(previous, rates) && sameStains) return previous;
		bool nonUnity = false; foreach (float rate in rates) if (rate != 1) { nonUnity = true; break; }
		return entry.Profile = new(data, nonUnity ? rates.ToArray() : null,
			sameStains ? previous?._stains : activeStains.IsEmpty ? null : activeStains.ToArray());
	}
	private static bool RatesEqual(CastCombatProfile profile, ReadOnlySpan<float> next)
	{
		if (profile._rates != null) return next.SequenceEqual(profile._rates);
		foreach (float rate in next) if (rate != 1) return false;
		return true;
	}
	private static float F(BinaryReader r) => r.ReadSingle() is var v && float.IsFinite(v) ? v : throw new InvalidDataException("combat sample factor");
	internal void Write(BinaryWriter w)
	{
		var d = _data; w.Write((uint)d.Flags); w.Write((byte)d.Team); w.Write((short)d.Owner); w.Write((byte)d.Tier);
		w.Write((ushort)d.Ward); w.Write((ushort)d.Effects); w.Write((byte)d.Status); w.Write(d.Defense); w.Write(d.Effectiveness); w.Write(d.Endurance); w.Write(d.Taken);
		w.Write(d.Units); w.Write(d.SourceStrength); w.Write(d.BannerOffense); w.Write(d.BannerDefense);
		w.Write(d.MagicPenetration); w.Write(d.SummonPenetration); d.Magic.Write(w); d.Summon.Write(w);
		w.Write((byte)((_rates == null ? 0 : 1) | (_stains == null ? 0 : 2)));
		if (_rates != null) foreach (float v in _rates) w.Write(v);
		if (_stains != null) {
			w.Write7BitEncodedInt(_stains.Length);
			foreach (int index in _stains) w.Write7BitEncodedInt(index);
		}
	}
	internal static CastCombatProfile Read(BinaryReader r)
	{
		var d = new Data((Traits)r.ReadUInt32(), r.ReadByte(), r.ReadInt16(), r.ReadByte(), r.ReadUInt16(), r.ReadUInt16(), r.ReadByte(),
			F(r), F(r), F(r), F(r), F(r), F(r), F(r), F(r), F(r), F(r), Modifier.Read(r), Modifier.Read(r));
		if (d.Owner < -1 || d.Owner >= 255 || d.Tier > 8 || d.Units <= 0) throw new InvalidDataException("combat actor identity");
		byte flags = r.ReadByte();
		if ((flags & ~3) != 0) throw new InvalidDataException("combat sample flags");
		float[] rates = null;
		if ((flags & 1) != 0) { rates = new float[DamageModelRules.Types.Length]; for (int i = 0; i < rates.Length; i++) rates[i] = F(r); }
		int[] stains = null;
		if ((flags & 2) != 0) {
			int limit = NoitaRuntime.Statuses?.All.Count ?? 0;
			int count = r.Read7BitEncodedInt();
			if (count <= 0 || count > limit || count > r.BaseStream.Length - r.BaseStream.Position)
				throw new InvalidDataException("combat sample stain count");
			stains = new int[count];
			int previous = -1;
			for (int i = 0; i < count; i++) {
				int index = r.Read7BitEncodedInt();
				if (index <= previous || index >= limit) throw new InvalidDataException("combat sample stain index");
				previous = stains[i] = index;
			}
		}
		return new(d, rates, stains);
	}
}


internal enum CastDamageRoute { Strike, PreparedStrike, Direct }
