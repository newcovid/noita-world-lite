using System;
using System.Collections.Generic;
using System.IO;
using System.Linq.Expressions;
using System.Reflection;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// Soft-reflection compatibility bridge for the optional third-party <c>DPSExtreme</c> mod.
/// <c>NoitaWorldLite</c> resolves spell, beam, area, explosion, status, rigid-body, and companion hits through
/// authoritative <see cref="NPC.StrikeNPC(NPC.HitInfo, bool, bool)"/> and <c>PhysicsCreature</c> health pools rather
/// than vanilla <c>OnHitByItem</c>/<c>OnHitByProjectile</c> hooks, so without this bridge <c>DPSExtreme</c> misses
/// player-dealt Noita damage in SinglePlayer and Multiplayer.
/// </summary>
internal sealed class DpsExtremeBridge : ModSystem
{
	internal const int MaxWireBatches = 64;
	private const int SupportedDpsExtremePlayers = 240;
	private const int ProjectileAbilityBase = 20000;
	private const int ItemAbilityBase = 30000;
	private const int ItemAbilityMaxOffset = 8999;
	private const int BuffAbilityBase = 41000;
	private const int BuffAbilityMaxOffset = 999;
	private const int OtherAbilityId = 42000;

	internal readonly record struct HitBatch(int NpcType, int AbilityId, int Damage, int HitCount, int CritCount, int MaxHit);

	private struct PendingAccumulator
	{
		public int NpcType;
		public int AbilityId;
		public long Damage;
		public int HitCount;
		public int CritCount;
		public int MaxHit;
	}

	private static Mod _dpsMod;
	private static Func<object, object> _getTracker;
	private static Func<object> _getServerConfig;
	private static Func<object, bool> _getIgnoreCritters;
	private static Action<object> _triggerGenericCombat;
	private static Func<object, object> _getActiveCombat;
	private static Func<object, object> _getTotalCombat;
	private static Func<object, object> _getCombatStats;
	private static Func<object, int, int, object> _getDamageDoneStat;
	private static Func<object, int, int, int, object> _getEnemyDamageTakenStat;
	private static Func<object, int, int, object> _getMinionDamageDoneStat;
	private static Action<object, int, int, int, int> _accumulateDamageStat;
	private static Action<object, int, int> _setMinionMeta;
	private static Action _markUiUpdateNeeded;

	private static readonly Dictionary<int, int> ConsolidatedNpcTypes = new();
	private static readonly Dictionary<string, int> PerkItemTypes = new(StringComparer.Ordinal);
	private static readonly List<PendingAccumulator>[] PendingServerBatches = CreateServerBuckets();

	internal static bool Available { get; private set; }

	private static List<PendingAccumulator>[] CreateServerBuckets()
	{
		var buckets = new List<PendingAccumulator>[Main.maxPlayers];
		for (int i = 0; i < buckets.Length; i++)
			buckets[i] = new List<PendingAccumulator>(4);
		return buckets;
	}

	public override void PostSetupContent()
	{
		Reset();
		if (!ModLoader.TryGetMod("DPSExtreme", out Mod dpsMod) || dpsMod?.Code is not { } asm)
			return;

		try {
			const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
			const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

			Type modType = asm.GetType("DPSExtreme.DPSExtreme", throwOnError: false);
			Type serverConfigType = asm.GetType("DPSExtreme.Config.DPSExtremeServerConfig", throwOnError: false);
			Type trackerType = asm.GetType("DPSExtreme.Combat.DPSExtremeCombatTracker", throwOnError: false);
			Type combatType = asm.GetType("DPSExtreme.Combat.DPSExtremeCombat", throwOnError: false);
			Type combatKindEnum = combatType?.GetNestedType("CombatType", BindingFlags.Public | BindingFlags.NonPublic);
			Type combatStatsType = asm.GetType("DPSExtreme.Combat.Stats.CombatStats", throwOnError: false);
			Type statValueType = asm.GetType("DPSExtreme.Combat.Stats.StatValue", throwOnError: false);
			Type damageStatType = asm.GetType("DPSExtreme.Combat.Stats.DamageStatValue", throwOnError: false);
			Type minionStatType = asm.GetType("DPSExtreme.Combat.Stats.MinionDamageStatValue", throwOnError: false);
			Type uiType = asm.GetType("DPSExtreme.DPSExtremeUI", throwOnError: false);

			FieldInfo trackerField = modType?.GetField("combatTracker", AnyInstance);
			FieldInfo activeCombatField = trackerType?.GetField("myActiveCombat", AnyInstance);
			FieldInfo totalCombatField = trackerType?.GetField("myTotalCombat", AnyInstance);
			FieldInfo combatStatsField = combatType?.GetField("myStats", AnyInstance);
			FieldInfo damageDoneField = combatStatsType?.GetField("myDamageDone", AnyInstance);
			FieldInfo enemyDamageTakenField = combatStatsType?.GetField("myEnemyDamageTaken", AnyInstance);
			FieldInfo minionDamageDoneField = combatStatsType?.GetField("myMinionDamageDone", AnyInstance);
			FieldInfo valueField = statValueType?.GetField("myValue", AnyInstance);
			FieldInfo hitCountField = damageStatType?.GetField("myHitCount", AnyInstance);
			FieldInfo critCountField = damageStatType?.GetField("myCritCount", AnyInstance);
			FieldInfo maxHitField = damageStatType?.GetField("myMaxHit", AnyInstance);
			FieldInfo minionTypeField = minionStatType?.GetField("myMinionType", AnyInstance);
			FieldInfo minionOwnerField = minionStatType?.GetField("myMinionOwner", AnyInstance);

			if (modType == null || !modType.IsInstanceOfType(dpsMod) ||
				trackerField == null || activeCombatField == null || totalCombatField == null ||
				combatKindEnum is not { IsEnum: true } || combatStatsField == null ||
				damageDoneField == null || enemyDamageTakenField == null || minionDamageDoneField == null ||
				valueField == null || hitCountField == null || critCountField == null || maxHitField == null ||
				minionTypeField == null || minionOwnerField == null)
				return;

			MethodInfo triggerMethod = trackerType.GetMethod("TriggerCombat", AnyInstance, binder: null, [combatKindEnum, typeof(int)], modifiers: null);
			if (triggerMethod == null)
				return;

			object genericEnumValue = Enum.IsDefined(combatKindEnum, "Generic")
				? Enum.Parse(combatKindEnum, "Generic", ignoreCase: false)
				: Enum.ToObject(combatKindEnum, 1);

			_getTracker = CompileFieldGetter(modType, trackerField);
			_getActiveCombat = CompileFieldGetter(trackerType, activeCombatField);
			_getTotalCombat = CompileFieldGetter(trackerType, totalCombatField);
			_getCombatStats = CompileFieldGetter(combatType, combatStatsField);

			var trackerParam = Expression.Parameter(typeof(object), "tracker");
			_triggerGenericCombat = Expression.Lambda<Action<object>>(
				Expression.Call(
					Expression.Convert(trackerParam, trackerType),
					triggerMethod,
					Expression.Constant(genericEnumValue, combatKindEnum),
					Expression.Constant(-1)),
				trackerParam).Compile();

			_getDamageDoneStat = CompileListDictLookup(combatStatsType, damageDoneField, AnyInstance);
			_getMinionDamageDoneStat = CompileListDictLookup(combatStatsType, minionDamageDoneField, AnyInstance);
			_getEnemyDamageTakenStat = CompileDictListDictLookup(combatStatsType, enemyDamageTakenField, AnyInstance);
			if (_getDamageDoneStat == null || _getMinionDamageDoneStat == null || _getEnemyDamageTakenStat == null) {
				Reset();
				return;
			}

			_accumulateDamageStat = CompileAccumulateDamage(damageStatType, valueField, hitCountField, critCountField, maxHitField);
			_setMinionMeta = CompileSetMinionMeta(minionStatType, minionTypeField, minionOwnerField);

			FieldInfo cfgInstanceField = serverConfigType?.GetField("Instance", AnyStatic);
			FieldInfo ignoreCrittersField = serverConfigType?.GetField("IgnoreCritters", AnyInstance);
			if (cfgInstanceField != null && ignoreCrittersField != null) {
				_getServerConfig = Expression.Lambda<Func<object>>(
					Expression.Convert(Expression.Field(null, cfgInstanceField), typeof(object))).Compile();
				var cfgParam = Expression.Parameter(typeof(object), "cfg");
				_getIgnoreCritters = Expression.Lambda<Func<object, bool>>(
					Expression.Field(Expression.Convert(cfgParam, serverConfigType), ignoreCrittersField),
					cfgParam).Compile();
			}

			FieldInfo uiInstanceField = uiType?.GetField("instance", AnyStatic);
			FieldInfo uiUpdateField = uiType?.GetField("updateNeeded", AnyInstance);
			if (uiInstanceField != null && uiUpdateField != null && uiUpdateField.FieldType == typeof(bool)) {
				var uiVar = Expression.Variable(uiType, "ui");
				_markUiUpdateNeeded = Expression.Lambda<Action>(
					Expression.Block(
						[uiVar],
						Expression.Assign(uiVar, Expression.Field(null, uiInstanceField)),
						Expression.IfThen(
							Expression.ReferenceNotEqual(uiVar, Expression.Constant(null, uiType)),
							Expression.Assign(Expression.Field(uiVar, uiUpdateField), Expression.Constant(true))))).Compile();
			}

			_dpsMod = dpsMod;
			Available = true;
		}
		catch (Exception ex) {
			Mod?.Logger.Warn($"DPSExtreme compatibility bridge disabled due to unexpected layout: {ex.Message}");
			Reset();
		}
	}

	public override void Unload() => Reset();
	public override void OnWorldLoad() => ClearPending();
	public override void OnWorldUnload() => ClearPending();
	public override void ClearWorld() => ClearPending();

	private static void Reset()
	{
		Available = false;
		_dpsMod = null;
		_getTracker = null;
		_getServerConfig = null;
		_getIgnoreCritters = null;
		_triggerGenericCombat = null;
		_getActiveCombat = null;
		_getTotalCombat = null;
		_getCombatStats = null;
		_getDamageDoneStat = null;
		_getEnemyDamageTakenStat = null;
		_getMinionDamageDoneStat = null;
		_accumulateDamageStat = null;
		_setMinionMeta = null;
		_markUiUpdateNeeded = null;
		ConsolidatedNpcTypes.Clear();
		PerkItemTypes.Clear();
		ClearPending();
	}

	internal static void ClearPending()
	{
		for (int i = 0; i < PendingServerBatches.Length; i++)
			PendingServerBatches[i].Clear();
	}

	internal static void ClearPending(int slot)
	{
		if ((uint)slot < (uint)PendingServerBatches.Length)
			PendingServerBatches[slot].Clear();
	}

	internal static bool HasPendingServerBatches(int slot) =>
		Available && (uint)slot < (uint)PendingServerBatches.Length && PendingServerBatches[slot].Count > 0;

	private static Func<object, object> CompileFieldGetter(Type ownerType, FieldInfo field)
	{
		var obj = Expression.Parameter(typeof(object), "obj");
		return Expression.Lambda<Func<object, object>>(
			Expression.Convert(Expression.Field(Expression.Convert(obj, ownerType), field), typeof(object)),
			obj).Compile();
	}

	private static Func<object, int, int, object> CompileListDictLookup(Type combatStatsType, FieldInfo listField, BindingFlags flags)
	{
		FieldInfo valuesField = listField.FieldType.GetField("myValues", flags);
		if (valuesField == null || !valuesField.FieldType.IsArray)
			return null;
		Type dictType = valuesField.FieldType.GetElementType();
		MethodInfo dictGet = dictType?.GetMethod("get_Item", flags, binder: null, [typeof(int)], modifiers: null);
		if (dictType == null || dictGet == null)
			return null;

		var statsParam = Expression.Parameter(typeof(object), "stats");
		var slotParam = Expression.Parameter(typeof(int), "slot");
		var abilityParam = Expression.Parameter(typeof(int), "ability");
		var arrVar = Expression.Variable(valuesField.FieldType, "arr");
		var dictVar = Expression.Variable(dictType, "dict");
		var nullObj = Expression.Constant(null, typeof(object));

		var body = Expression.Block(
			[arrVar, dictVar],
			Expression.Assign(arrVar, Expression.Field(Expression.Field(Expression.Convert(statsParam, combatStatsType), listField), valuesField)),
			Expression.Condition(
				Expression.OrElse(
					Expression.ReferenceEqual(arrVar, Expression.Constant(null, valuesField.FieldType)),
					Expression.OrElse(
						Expression.LessThan(slotParam, Expression.Constant(0)),
						Expression.GreaterThanOrEqual(slotParam, Expression.ArrayLength(arrVar)))),
				nullObj,
				Expression.Block(
					Expression.Assign(dictVar, Expression.ArrayIndex(arrVar, slotParam)),
					Expression.Condition(
						Expression.ReferenceEqual(dictVar, Expression.Constant(null, dictType)),
						nullObj,
						Expression.Convert(Expression.Call(dictVar, dictGet, abilityParam), typeof(object))))));

		return Expression.Lambda<Func<object, int, int, object>>(body, statsParam, slotParam, abilityParam).Compile();
	}

	private static Func<object, int, int, int, object> CompileDictListDictLookup(Type combatStatsType, FieldInfo outerDictField, BindingFlags flags)
	{
		MethodInfo outerGet = outerDictField.FieldType.GetMethod("get_Item", flags, binder: null, [typeof(int)], modifiers: null);
		if (outerGet == null)
			return null;
		Type listType = outerGet.ReturnType;
		FieldInfo valuesField = listType.GetField("myValues", flags);
		if (valuesField == null || !valuesField.FieldType.IsArray)
			return null;
		Type innerDictType = valuesField.FieldType.GetElementType();
		MethodInfo innerGet = innerDictType?.GetMethod("get_Item", flags, binder: null, [typeof(int)], modifiers: null);
		if (innerDictType == null || innerGet == null)
			return null;

		var statsParam = Expression.Parameter(typeof(object), "stats");
		var npcTypeParam = Expression.Parameter(typeof(int), "npcType");
		var slotParam = Expression.Parameter(typeof(int), "slot");
		var abilityParam = Expression.Parameter(typeof(int), "ability");
		var listVar = Expression.Variable(listType, "list");
		var arrVar = Expression.Variable(valuesField.FieldType, "arr");
		var dictVar = Expression.Variable(innerDictType, "dict");
		var nullObj = Expression.Constant(null, typeof(object));

		var body = Expression.Block(
			[listVar, arrVar, dictVar],
			Expression.Assign(listVar, Expression.Call(Expression.Field(Expression.Convert(statsParam, combatStatsType), outerDictField), outerGet, npcTypeParam)),
			Expression.Condition(
				Expression.ReferenceEqual(listVar, Expression.Constant(null, listType)),
				nullObj,
				Expression.Block(
					Expression.Assign(arrVar, Expression.Field(listVar, valuesField)),
					Expression.Condition(
						Expression.OrElse(
							Expression.ReferenceEqual(arrVar, Expression.Constant(null, valuesField.FieldType)),
							Expression.OrElse(
								Expression.LessThan(slotParam, Expression.Constant(0)),
								Expression.GreaterThanOrEqual(slotParam, Expression.ArrayLength(arrVar)))),
						nullObj,
						Expression.Block(
							Expression.Assign(dictVar, Expression.ArrayIndex(arrVar, slotParam)),
							Expression.Condition(
								Expression.ReferenceEqual(dictVar, Expression.Constant(null, innerDictType)),
								nullObj,
								Expression.Convert(Expression.Call(dictVar, innerGet, abilityParam), typeof(object))))))));

		return Expression.Lambda<Func<object, int, int, int, object>>(body, statsParam, npcTypeParam, slotParam, abilityParam).Compile();
	}

	private static Action<object, int, int, int, int> CompileAccumulateDamage(
		Type damageStatType, FieldInfo valueField, FieldInfo hitCountField, FieldInfo critCountField, FieldInfo maxHitField)
	{
		var statParam = Expression.Parameter(typeof(object), "stat");
		var damageParam = Expression.Parameter(typeof(int), "damage");
		var hitsParam = Expression.Parameter(typeof(int), "hits");
		var critsParam = Expression.Parameter(typeof(int), "crits");
		var maxHitParam = Expression.Parameter(typeof(int), "maxHit");
		var typed = Expression.Variable(damageStatType, "typed");
		var nextVal = Expression.Variable(typeof(long), "nextVal");
		var nextHits = Expression.Variable(typeof(long), "nextHits");
		var nextCrits = Expression.Variable(typeof(long), "nextCrits");

		var minLong = typeof(Math).GetMethod(nameof(Math.Min), [typeof(long), typeof(long)])!;
		var maxInt = typeof(Math).GetMethod(nameof(Math.Max), [typeof(int), typeof(int)])!;
		var capLong = Expression.Constant((long)int.MaxValue);

		var body = Expression.Block(
			[typed, nextVal, nextHits, nextCrits],
			Expression.Assign(typed, Expression.Convert(statParam, damageStatType)),
			Expression.Assign(
				nextVal,
				Expression.Call(
					minLong,
					capLong,
					Expression.Add(
						Expression.Convert(Expression.Field(typed, valueField), typeof(long)),
						Expression.Convert(damageParam, typeof(long))))),
			Expression.Assign(Expression.Field(typed, valueField), Expression.Convert(nextVal, typeof(int))),
			Expression.Assign(
				nextHits,
				Expression.Call(
					minLong,
					capLong,
					Expression.Add(
						Expression.Convert(Expression.Field(typed, hitCountField), typeof(long)),
						Expression.Convert(hitsParam, typeof(long))))),
			Expression.Assign(Expression.Field(typed, hitCountField), Expression.Convert(nextHits, typeof(int))),
			Expression.Assign(
				nextCrits,
				Expression.Call(
					minLong,
					capLong,
					Expression.Add(
						Expression.Convert(Expression.Field(typed, critCountField), typeof(long)),
						Expression.Convert(critsParam, typeof(long))))),
			Expression.Assign(Expression.Field(typed, critCountField), Expression.Convert(nextCrits, typeof(int))),
			Expression.Assign(Expression.Field(typed, maxHitField), Expression.Call(maxInt, Expression.Field(typed, maxHitField), maxHitParam)));

		return Expression.Lambda<Action<object, int, int, int, int>>(
			body, statParam, damageParam, hitsParam, critsParam, maxHitParam).Compile();
	}

	private static Action<object, int, int> CompileSetMinionMeta(Type minionStatType, FieldInfo minionTypeField, FieldInfo minionOwnerField)
	{
		var statParam = Expression.Parameter(typeof(object), "stat");
		var projTypeParam = Expression.Parameter(typeof(int), "projType");
		var ownerParam = Expression.Parameter(typeof(int), "owner");
		var typed = Expression.Variable(minionStatType, "typed");

		var body = Expression.Block(
			[typed],
			Expression.Assign(typed, Expression.Convert(statParam, minionStatType)),
			Expression.Assign(Expression.Field(typed, minionTypeField), projTypeParam),
			Expression.Assign(Expression.Field(typed, minionOwnerField), ownerParam));

		return Expression.Lambda<Action<object, int, int>>(body, statParam, projTypeParam, ownerParam).Compile();
	}

	internal static NPC ResolveRealNpc(NPC npc) =>
		npc != null && npc.realLife >= 0 && npc.realLife < Main.maxNPCs && Main.npc[npc.realLife] != null
			? Main.npc[npc.realLife]
			: npc;

	internal static int ClampDealtDamage(NPC realNpc, int preHitLife, int dealt)
	{
		if (dealt <= 0 || realNpc == null)
			return 0;
		if (realNpc.immortal)
			return dealt;
		return preHitLife > 0 ? Math.Min(dealt, preHitLife) : 0;
	}

	private static bool IgnoreCritters
	{
		get {
			if (_getServerConfig == null || _getIgnoreCritters == null)
				return true;
			object cfg = _getServerConfig();
			return cfg != null && _getIgnoreCritters(cfg);
		}
	}

	private static bool EligibleTarget(NPC npc, NPC realNpc) =>
		npc != null && realNpc != null &&
		!npc.friendly && !realNpc.friendly &&
		!npc.HideStrikeDamage && !realNpc.HideStrikeDamage &&
		!(IgnoreCritters && (npc.CountsAsACritter || realNpc.CountsAsACritter));

	private static int ConsolidateNpcType(int rawType)
	{
		if (ConsolidatedNpcTypes.TryGetValue(rawType, out int cached))
			return cached;
		int consolidated = NPCID.FromLegacyName(Lang.GetNPCNameValue(rawType));
		int resolved = consolidated > 0 ? consolidated : rawType;
		ConsolidatedNpcTypes[rawType] = resolved;
		return resolved;
	}

	private static int EncodeItemAbility(int itemType) =>
		itemType > 0 && itemType <= ItemAbilityMaxOffset && ContentSamples.ItemsByType != null && ContentSamples.ItemsByType.ContainsKey(itemType)
			? ItemAbilityBase + itemType
			: OtherAbilityId;

	private static int EncodeBuffAbility(int buffType) =>
		buffType > 0 && buffType <= BuffAbilityMaxOffset
			? BuffAbilityBase + buffType
			: OtherAbilityId;

	private static int PerkAbility(string perkId)
	{
		if (!PerkItemTypes.TryGetValue(perkId, out int itemType)) {
			string modName = NoitaWorldMod.Instance?.Name ?? "NoitaWorldLite";
			itemType = ModContent.TryFind(modName, "Perk_" + perkId, out ModItem item) ? item.Type : 0;
			PerkItemTypes[perkId] = itemType;
		}
		return itemType > 0 ? EncodeItemAbility(itemType) : DefaultWandAbilityId();
	}

	internal static int DefaultWandAbilityId() => EncodeItemAbility(ModContent.ItemType<Items.NoitaWand>());

	internal static int ResolveAbilityId(NoitaEntity source, string damageType = null, string cause = null, Damage.Blow? blow = null)
	{
		if (!Available)
			return OtherAbilityId;

		if (damageType == "kick")
			return ProjectileAbilityBase;

		NoitaEntity root = source?.Root;
		if (root != null) {
			if (root.HasTag("lite_lukki_minion"))
				return PerkAbility("LUKKI_MINION");
			if (root.HasTag("plague_rat"))
				return PerkAbility("PLAGUE_RATS");
			if (root.HasTag("perk_fungus_tiny"))
				return PerkAbility("CORDYCEPS");
			if (root.HasTag("death_ghost"))
				return PerkAbility("DEATH_GHOST");
			if (root.FilePath == "data/entities/misc/homunculus.xml")
				return PerkAbility("HOMUNCULUS");
			if (root.HasTag("lite_thrown_tablet") || root.HasTag("lite_thrown_thing"))
				return EncodeItemAbility(ModContent.ItemType<Items.NoitaThing>());
		}

		for (NoitaEntity e = source; e != null; e = e.Parent) {
			if (e.FilePath == "data/entities/misc/perks/personal_laser_beam.xml")
				return PerkAbility("PERSONAL_LASER");
			if (e.FilePath is "data/entities/misc/perks/contact_damage.xml" or "data/entities/misc/perks/contact_damage_enemy.xml")
				return PerkAbility("CONTACT_DAMAGE");
		}

		if (Perks.LitePerkCompanions.IsSummonDamage(source))
			return PerkAbility("ANGRY_GHOST");

		if (cause == "$damage_fire") {
			int buff = EncodeBuffAbility(ModContent.BuffType<NativeFireStatusBuff>());
			return buff != OtherAbilityId ? buff : EncodeBuffAbility(BuffID.OnFire);
		}
		if (cause == "$damage_poison") {
			int buff = EncodeBuffAbility(ModContent.BuffType<NativeStatusBuff>());
			return buff != OtherAbilityId ? buff : EncodeBuffAbility(BuffID.Poisoned);
		}
		if (cause == "$damage_radioactive")
			return EncodeBuffAbility(ModContent.BuffType<NativeRadiationStatusBuff>());

		if (blow?.RigidBodyImpact == true)
			return EncodeItemAbility(ModContent.ItemType<Items.NoitaThing>());

		return DefaultWandAbilityId();
	}

	internal static void RecordHit(Player owner, NPC npc, NPC realNpc, int clampedDamage, bool crit, int abilityId)
	{
		if (!Available || owner is not { active: true } || clampedDamage <= 0)
			return;
		int slot = owner.whoAmI;
		if ((uint)slot >= Main.maxPlayers || (uint)slot >= SupportedDpsExtremePlayers)
			return;
		realNpc ??= ResolveRealNpc(npc);
		if (!EligibleTarget(npc ?? realNpc, realNpc))
			return;
		if (abilityId <= 0)
			abilityId = DefaultWandAbilityId();

		int npcType = ConsolidateNpcType(realNpc.type);
		if (Main.netMode == NetmodeID.SinglePlayer) {
			ApplyLocalBatch(slot, new HitBatch(npcType, abilityId, clampedDamage, 1, crit ? 1 : 0, clampedDamage));
			return;
		}
		if (Main.netMode == NetmodeID.Server) {
			TriggerCombatSafely();
			QueueServerHit(slot, npcType, abilityId, clampedDamage, crit);
		}
	}

	private static void QueueServerHit(int slot, int npcType, int abilityId, int damage, bool crit)
	{
		var list = PendingServerBatches[slot];
		for (int i = 0; i < list.Count; i++) {
			if (list[i].NpcType == npcType && list[i].AbilityId == abilityId) {
				var acc = list[i];
				acc.Damage += damage;
				if (acc.HitCount < int.MaxValue) acc.HitCount += 1;
				if (crit && acc.CritCount < int.MaxValue) acc.CritCount += 1;
				if (damage > acc.MaxHit) acc.MaxHit = damage;
				list[i] = acc;
				return;
			}
		}
		if (list.Count < MaxWireBatches) {
			list.Add(new PendingAccumulator {
				NpcType = npcType,
				AbilityId = abilityId,
				Damage = damage,
				HitCount = 1,
				CritCount = crit ? 1 : 0,
				MaxHit = damage,
			});
			return;
		}
		// Fold overflow beyond 64 distinct (npcType, abilityId) pairs in one tick into the final bucket so zero damage is lost.
		var tail = list[^1];
		tail.Damage += damage;
		if (tail.HitCount < int.MaxValue) tail.HitCount += 1;
		if (crit && tail.CritCount < int.MaxValue) tail.CritCount += 1;
		if (damage > tail.MaxHit) tail.MaxHit = damage;
		list[^1] = tail;
	}

	internal static void WriteAndMirrorServerBatches(int slot, BinaryWriter writer)
	{
		if (!HasPendingServerBatches(slot)) {
			writer.Write7BitEncodedInt(0);
			return;
		}
		var list = PendingServerBatches[slot];
		writer.Write7BitEncodedInt(list.Count);
		for (int i = 0; i < list.Count; i++) {
			var entry = list[i];
			int clamped = (int)Math.Min(int.MaxValue, entry.Damage);
			writer.Write7BitEncodedInt(entry.NpcType);
			writer.Write7BitEncodedInt(entry.AbilityId);
			writer.Write7BitEncodedInt(clamped);
			writer.Write7BitEncodedInt(entry.HitCount);
			writer.Write7BitEncodedInt(entry.CritCount);
			writer.Write7BitEncodedInt(entry.MaxHit);
			MirrorServerDamageDoneOnly(slot, entry.AbilityId, clamped, entry.HitCount, entry.CritCount, entry.MaxHit);
		}
		list.Clear();
	}

	internal static HitBatch[] ReadWireBatches(BinaryReader reader)
	{
		int count = reader.Read7BitEncodedInt();
		if (count < 0 || count > MaxWireBatches)
			throw new InvalidDataException("dps extreme batch count");
		if (count == 0)
			return Array.Empty<HitBatch>();
		var batches = new HitBatch[count];
		for (int i = 0; i < count; i++) {
			int npcType = reader.Read7BitEncodedInt();
			int abilityId = reader.Read7BitEncodedInt();
			int damage = reader.Read7BitEncodedInt();
			int hits = reader.Read7BitEncodedInt();
			int crits = reader.Read7BitEncodedInt();
			int maxHit = reader.Read7BitEncodedInt();
			if (npcType < 0 || abilityId <= 0 || damage <= 0 || hits <= 0 || hits > damage ||
				crits < 0 || crits > hits || maxHit <= 0 || maxHit > damage)
				throw new InvalidDataException("dps extreme batch entry");
			batches[i] = new HitBatch(npcType, abilityId, damage, hits, crits, maxHit);
		}
		return batches;
	}

	internal static void ApplyClientBatches(int slot, HitBatch[] batches)
	{
		if (!Available || batches is not { Length: > 0 } || (uint)slot >= Main.maxPlayers || (uint)slot >= SupportedDpsExtremePlayers)
			return;
		for (int i = 0; i < batches.Length; i++)
			ApplyLocalBatch(slot, batches[i]);
		try {
			_markUiUpdateNeeded?.Invoke();
		}
		catch {
			// Best-effort UI dirty flag.
		}
	}

	private static void TriggerCombatSafely()
	{
		try {
			if (_dpsMod != null && _getTracker?.Invoke(_dpsMod) is { } tracker)
				_triggerGenericCombat?.Invoke(tracker);
		}
		catch {
			// Never disrupt authoritative combat if an external DPS tracker changes internal behavior.
		}
	}

	private static bool TryResolveMinionProjectileType(int abilityId, out int projectileType)
	{
		projectileType = -1;
		int itemType = abilityId - ItemAbilityBase;
		if (itemType <= 0 || itemType > ItemAbilityMaxOffset || ContentSamples.ItemsByType == null || ContentSamples.ProjectilesByType == null)
			return false;
		if (!ContentSamples.ItemsByType.TryGetValue(itemType, out Item item) || item == null || item.shoot <= ProjectileID.None)
			return false;
		if (!ContentSamples.ProjectilesByType.TryGetValue(item.shoot, out Projectile proj) || proj is not { minion: true })
			return false;
		projectileType = item.shoot;
		return true;
	}

	private static void ApplyLocalBatch(int slot, HitBatch batch)
	{
		try {
			if (_dpsMod == null || _getTracker?.Invoke(_dpsMod) is not { } tracker)
				return;
			_triggerGenericCombat?.Invoke(tracker);
			object activeCombat = _getActiveCombat(tracker);
			if (activeCombat == null)
				return;
			object totalCombat = _getTotalCombat(tracker);
			bool isMinion = TryResolveMinionProjectileType(batch.AbilityId, out int minionProjType);

			WriteStatsContainer(_getCombatStats(activeCombat), slot, batch, includeEnemyTaken: true, isMinion, minionProjType);
			if (totalCombat != null)
				WriteStatsContainer(_getCombatStats(totalCombat), slot, batch, includeEnemyTaken: true, isMinion, minionProjType);
		}
		catch {
			// Keep gameplay unaffected on third-party tracker errors.
		}
	}

	private static void MirrorServerDamageDoneOnly(int slot, int abilityId, int damage, int hits, int crits, int maxHit)
	{
		try {
			if (_dpsMod == null || _getTracker?.Invoke(_dpsMod) is not { } tracker)
				return;
			object activeCombat = _getActiveCombat(tracker);
			if (activeCombat == null)
				return;
			bool isMinion = TryResolveMinionProjectileType(abilityId, out int minionProjType);
			var batch = new HitBatch(0, abilityId, damage, hits, crits, maxHit);
			// Mirror only myDamageDone and myMinionDamageDone on the server so instant-kill Boss chat summaries stay accurate.
			// Client HandleServerSync restores LocalPlayer's dictionaries unconditionally and ShareCurrentDPSReq overwrites server
			// dictionaries by replacement, whereas myEnemyDamageTaken only restores keys already present locally.
			WriteStatsContainer(_getCombatStats(activeCombat), slot, batch, includeEnemyTaken: false, isMinion, minionProjType);
		}
		catch {
			// Best-effort server mirror.
		}
	}

	private static void WriteStatsContainer(object combatStats, int slot, HitBatch batch, bool includeEnemyTaken, bool isMinion, int minionProjType)
	{
		if (combatStats == null)
			return;
		if (includeEnemyTaken && _getEnemyDamageTakenStat(combatStats, batch.NpcType, slot, batch.AbilityId) is { } enemyStat)
			_accumulateDamageStat(enemyStat, batch.Damage, batch.HitCount, batch.CritCount, batch.MaxHit);
		if (_getDamageDoneStat(combatStats, slot, batch.AbilityId) is { } doneStat)
			_accumulateDamageStat(doneStat, batch.Damage, batch.HitCount, batch.CritCount, batch.MaxHit);
		if (isMinion && _getMinionDamageDoneStat(combatStats, slot, batch.AbilityId) is { } minionStat) {
			_accumulateDamageStat(minionStat, batch.Damage, batch.HitCount, batch.CritCount, batch.MaxHit);
			_setMinionMeta(minionStat, minionProjType, slot);
		}
	}
}
