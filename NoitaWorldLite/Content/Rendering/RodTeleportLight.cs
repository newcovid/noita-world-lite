using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using Terraria;
using Terraria.Enums;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Rendering;

/// <summary>Keeps the host's Rod of Discord particles and substitutes one fading light at the destination.</summary>
public sealed class RodTeleportLight : ModSystem
{
	private const uint FadeUpdates = 48;
	private const int MaxPulses = 32;
	private static readonly Vector3 Purple = new(.65f, .065f, .52f);
	private readonly List<(Vector2 Position, uint Started)> _pulses = new(MaxPulses);
	private readonly bool[] _rodDust = new bool[Main.maxDust];
	private bool _capture, _ready;

	private bool Enabled => _ready && ModContent.GetInstance<NoitaWorldClientConfig>().SmoothTeleportLight;

	public override bool IsLoadingEnabled(Mod mod) => !Main.dedServ;

	public override void Load()
	{
		IL_Dust.UpdateDust += PatchDust;
		On_Dust.NewDust += TrackDust;
		On_Main.TeleportEffect += TeleportEffect;
		On_Player.UpdateTeleportVisuals += TeleportTrail;
	}

	public override void Unload()
	{
		On_Player.UpdateTeleportVisuals -= TeleportTrail;
		On_Main.TeleportEffect -= TeleportEffect;
		On_Dust.NewDust -= TrackDust;
		IL_Dust.UpdateDust -= PatchDust;
		Clear();
	}

	internal void Clear()
	{
		_pulses.Clear();
		Array.Clear(_rodDust);
	}

	public override void OnWorldUnload() => Clear();

	private void TeleportEffect(On_Main.orig_TeleportEffect orig, Rectangle area, int style, int extraInfo, float dustCountMult,
		TeleportationSide side, Vector2 otherPosition)
	{
		bool previous = _capture;
		_capture = style == TeleportationStyleID.RodOfDiscord && !Main.gameMenu && Enabled;
		try {
			orig(area, style, extraInfo, dustCountMult, side, otherPosition);
			if (_capture && side == TeleportationSide.Exit) {
				if (_pulses.Count == MaxPulses) _pulses.RemoveAt(0);
				_pulses.Add((area.Center.ToVector2(), Main.GameUpdateCount));
			}
		}
		finally { _capture = previous; }
	}

	private void TeleportTrail(On_Player.orig_UpdateTeleportVisuals orig, Player player)
	{
		if (player.teleportTime <= 0f || player.teleportStyle != TeleportationStyleID.RodOfDiscord || Main.gameMenu || !Enabled) {
			orig(player);
			return;
		}
		bool previous = _capture;
		_capture = true;
		try { orig(player); }
		finally { _capture = previous; }
	}

	private int TrackDust(On_Dust.orig_NewDust orig, Vector2 position, int width, int height, int type,
		float speedX, float speedY, int alpha, Color color, float scale)
	{
		int slot = orig(position, width, height, type, speedX, speedY, alpha, color, scale);
		if ((uint)slot < (uint)_rodDust.Length)
			_rodDust[slot] = _capture && type == DustID.TeleportationPotion;
		return slot;
	}

	private void PatchDust(ILContext il)
	{
		_ready = false;
		int local = -1;
		var search = new ILCursor(il);
		if (!search.TryGotoNext(MoveType.After, op => op.MatchLdloc(out local),
			op => op.MatchLdfld<Dust>(nameof(Dust.type)), op => op.MatchLdcI4(DustID.TeleportationPotion)) ||
			search.Next.Operand is not ILLabel end ||
			!search.TryGotoNext(MoveType.Before, op => op.MatchCall<Lighting>(nameof(Lighting.AddLight)) &&
				op.Operand is MethodReference method && method.Parameters.Count == 5)) {
			Mod.Logger.Warn("Smooth teleport light could not identify the host teleport dust light.");
			return;
		}
		var light = new ILCursor(search);
		if (!search.TryGotoNext(MoveType.After, op => op.MatchCall<Dust>(nameof(Dust.NewDust))) ||
			il.Body.Instructions.IndexOf(end.Target) < search.Index) {
			Mod.Logger.Warn("Smooth teleport light could not identify the host teleport dust offspring.");
			return;
		}

		// The host's type 164 light is unconditional. Suppress only that call for marked roots and offspring.
		var dust = il.Body.Variables[local];
		search.Emit(OpCodes.Ldloc, dust);
		search.EmitDelegate<Func<int, Dust, int>>(InheritDust);
		light.Remove();
		light.Emit(OpCodes.Ldloc, dust);
		light.EmitDelegate<Action<int, int, float, float, float, Dust>>(EmitDustLight);
		_ready = true;
	}

	private int InheritDust(int slot, Dust parent)
	{
		if ((uint)slot < (uint)_rodDust.Length && _rodDust[parent.dustIndex])
			_rodDust[slot] = true;
		return slot;
	}

	private void EmitDustLight(int x, int y, float r, float g, float b, Dust dust)
	{
		if (!_rodDust[dust.dustIndex])
			Lighting.AddLight(x, y, r, g, b);
	}

	public override void PostUpdateEverything()
	{
		for (int i = _pulses.Count - 1; i >= 0; i--) {
			var (position, start) = _pulses[i];
			uint age = unchecked(Main.GameUpdateCount - start);
			if (age >= FadeUpdates) {
				_pulses.RemoveAt(i);
				continue;
			}
			float progress = age / (float)FadeUpdates;
			float brightness = 1f - MathHelper.SmoothStep(0f, 1f, progress);
			Lighting.AddLight(position, Purple * brightness);
		}
	}
}
