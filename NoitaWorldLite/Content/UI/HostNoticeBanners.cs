using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.Xna.Framework;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.Chat;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;

namespace NoitaWorld.Content.UI;

/// <summary>Copy accepted vanilla announcements to the banner queue while leaving chat submission in place.</summary>
public sealed class HostNoticeBanners : ModSystem
{
	private const string Awoken = "Announcement.HasAwoken";
	private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
	private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
	private static readonly int[] BossMisc = [48, 107], EventMisc = [8, 20, 31, 34, 106];
	private static readonly HashSet<string> RegisteredEvents = new(StringComparer.Ordinal);
	private readonly List<ILHook> _singlePlayer = new();
	private readonly HashSet<string> _serverKeys = new(StringComparer.Ordinal);
	private readonly FieldInfo _text = typeof(NetworkText).GetField("_text", Private);
	private readonly FieldInfo _mode = typeof(NetworkText).GetField("_mode", Private);
	private object _keyMode;

	public override bool IsLoadingEnabled(Mod mod) => !Main.dedServ;

	public override void Load()
	{
		_serverKeys.Add(Awoken);
		foreach (int id in BossMisc.Concat(EventMisc)) _serverKeys.Add("LegacyMisc." + id);
		_keyMode = _mode?.GetValue(NetworkText.FromKey(Awoken));
		On_ChatHelper.DisplayMessage += ReceiveChat;
		On_WorldGen.BroadcastText_NetworkText_Color += ReceiveWorldText;

		Watch(typeof(NPC), nameof(NPC.SpawnBoss), [typeof(int), typeof(int), typeof(int), typeof(int)], 3, bosses: true);
		Watch(typeof(NPC), nameof(NPC.SpawnOnPlayer), [typeof(int), typeof(int)], 3, bosses: true);
		Watch(typeof(NPC), nameof(NPC.SpawnWOF), [typeof(Vector2)], 1, bosses: true);
		Watch(typeof(NPC), nameof(NPC.SpawnSkeletron), [typeof(int)], 1, bosses: true);
		Watch(typeof(NPC), nameof(NPC.NewNPC), [typeof(IEntitySource), typeof(int), typeof(int), typeof(int), typeof(int),
			typeof(float), typeof(float), typeof(float), typeof(float), typeof(int)], 1, bosses: true);
		Watch(typeof(Player), "ItemCheck_UseEventItems", [typeof(Item)], 5, bosses: false);
		Watch(typeof(Main), nameof(Main.UpdateTime_StartNight), [typeof(bool).MakeByRefType()], 1, bosses: false);
		Watch(typeof(Main), nameof(Main.UpdateTime_StartDay), [typeof(bool).MakeByRefType()], 2, bosses: false);
	}

	public override void Unload()
	{
		On_ChatHelper.DisplayMessage -= ReceiveChat;
		On_WorldGen.BroadcastText_NetworkText_Color -= ReceiveWorldText;
		foreach (var hook in _singlePlayer) hook.Dispose();
		_singlePlayer.Clear();
	}

	private void ReceiveChat(On_ChatHelper.orig_DisplayMessage original, NetworkText text, Color color, byte author)
	{
		original(text, color, author);
		if (author != byte.MaxValue || Main.gameMenu || MessageKey(text) is not { } key ||
			!_serverKeys.Contains(key) && !RegisteredEvents.Contains(key))
			return;
		if (Main.netMode == NetmodeID.SinglePlayer) Show(text.ToString(), key);
		else if (NetworkSession.Client is { } peer)
			NetworkSession.QueueClientAction(peer, () => Show(text.ToString(), key));
	}

	private void ReceiveWorldText(On_WorldGen.orig_BroadcastText_NetworkText_Color original, NetworkText text, Color color)
	{
		original(text, color);
		if (Main.netMode == NetmodeID.SinglePlayer && MessageKey(text) is { } key && RegisteredEvents.Contains(key))
			Show(text.ToString(), key);
	}

	private string MessageKey(NetworkText text) =>
		_keyMode != null && Equals(_mode.GetValue(text), _keyMode) ? _text?.GetValue(text) as string : null;

	internal static bool ModTextKey(string key) => key != null && key.StartsWith("Mods.", StringComparison.Ordinal) &&
		ImportantNotice.TryCreate(key, "", "", out _) && Language.Exists(key);

	internal static bool RegisterEvent(string key)
	{
		if (!ModTextKey(key)) return false;
		RegisteredEvents.Add(key);
		return true;
	}

	internal static void ClearRegisteredEvents() => RegisteredEvents.Clear();

	internal static void ShowModNotice(string key, bool boss)
	{
		if (!ModTextKey(key)) return;
		string title = Language.GetTextValue(key);
		Show(boss ? Language.GetTextValue(Awoken, title) : title, boss ? Awoken : key);
	}

	private void Watch(Type owner, string name, Type[] signature, int expected, bool bosses)
	{
		const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
		try {
			var method = owner.GetMethod(name, Static | Instance, null, signature, null);
			_singlePlayer.Add(new ILHook(method, il => CaptureChat(il, expected, bosses)));
		}
		catch (Exception error) {
			Mod.Logger.Debug($"Could not observe vanilla notices in {owner.Name}.{name}.", error);
		}
	}

	private static void CaptureChat(ILContext il, int expected, bool bosses)
	{
		var matches = new List<(Instruction Value, string Key)>();
		foreach (Instruction instruction in il.Body.Instructions) {
			if (!instruction.MatchCall<Main>(nameof(Main.NewText)) || instruction.Operand is not MethodReference call ||
				call.Parameters.Count != 4 || call.Parameters[0].ParameterType.MetadataType != MetadataType.String ||
				call.Parameters.Skip(1).Any(p => p.ParameterType.MetadataType != MetadataType.Byte))
				continue;
			Instruction value = instruction.Previous?.Previous?.Previous?.Previous;
			if (value == null || !instruction.Previous.MatchLdcI4(out _) || !instruction.Previous.Previous.MatchLdcI4(out _) ||
				!instruction.Previous.Previous.Previous.MatchLdcI4(out _))
				continue;
			string key = NoticeKey(value, bosses);
			if (key != null) matches.Add((value, key));
		}
		if (matches.Count != expected) throw new InvalidOperationException($"Expected {expected} vanilla notice sites, found {matches.Count}.");
		var cursor = new ILCursor(il);
		foreach (var (value, key) in matches) {
			cursor.Goto(value, MoveType.After);
			cursor.Emit(OpCodes.Dup);
			cursor.EmitDelegate<Action<string>>(title => Show(title, key));
		}
	}

	private static string NoticeKey(Instruction value, bool bosses)
	{
		if (value.MatchCallvirt<LocalizedText>("get_Value") && value.Previous is { OpCode.Code: Code.Ldelem_Ref } load &&
			load.Previous.MatchLdcI4(out int id) && load.Previous.Previous.MatchLdsfld<Lang>(nameof(Lang.misc)) &&
			Array.IndexOf(bosses ? BossMisc : EventMisc, id) >= 0)
			return "LegacyMisc." + id;
		if (!bosses || !value.MatchCall(typeof(Language), nameof(Language.GetTextValue))) return null;
		Instruction previous = value.Previous;
		for (int n = 0; previous != null && n < 12; n++, previous = previous.Previous)
			if (previous.MatchLdstr(Awoken)) return Awoken;
		return null;
	}

	private static void Show(string title, string key)
	{
		if (Main.gameMenu || !Main.LocalPlayer.active || !ModContent.GetInstance<NoitaWorldClientConfig>().TerrariaEventBanner ||
			!ImportantNotice.TryCreate(title, "", "", out var notice))
			return;
		Main.LocalPlayer.GetModPlayer<BiomeEntryPlayer>().EnqueueImportant(notice, host: true);
		RuntimeDiagnostics.Observer?.Event("terraria_notice_accepted", new { key, title, tick = Main.GameUpdateCount });
	}
}
