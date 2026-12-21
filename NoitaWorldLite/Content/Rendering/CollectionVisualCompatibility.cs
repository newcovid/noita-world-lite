using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.UI;

namespace NoitaWorld.Content.Rendering;

public sealed class CollectionVisualCompatibility : ModSystem
{
	private const BindingFlags Methods = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
	private static HpDebuffLayout _hpDebuffLayout;
	private ILHook _lootBlend, _debuffDraw, _debuffSelection, _blackTileOptimization, _solidTileChanges;

	public override bool IsLoadingEnabled(Mod mod) => !Main.dedServ;

	public override void PostSetupContent()
	{
		if (ModLoader.TryGetMod("HighFPSSupport", out var fps)) {
			_blackTileOptimization = Hook(fps, "HighFPSSupport.Optimizations.BlackTileOptimization", "OnDrawBlack", PatchBlackTileOptimization);
			if (fps.Version == new Version(0, 6, 6, 5))
				_solidTileChanges = Hook(fps, "HighFPSSupport.Optimizations.SolidTileOptimization+MotionMap", "Update", PatchSolidTileChanges);
		}
		if (ModLoader.TryGetMod("LootBeams", out var loot) && loot.Version == new Version(1, 9, 4, 5))
			_lootBlend = Hook(loot, "LootBeams.LootBeamItem", "StartAdditive", PatchLootBlend);
		if (ModLoader.TryGetMod("HPAware", out var hp) && hp.Version == new Version(1, 0, 6, 1)) {
			_debuffDraw = Hook(hp, "HPAware.UI.DebuffUI", "Draw", PatchDebuffPresence);
			_debuffSelection = Hook(hp, "HPAware.HPSystemPlayer", "PostUpdateBuffs", PatchDebuffSelection);
			try {
				_hpDebuffLayout = new(hp);
			}
			catch (Exception error) {
				Mod.Logger.Warn("Could not read the HP Awareness overhead debuff layout.", error);
			}
		}
	}

	public override void Unload()
	{
		_solidTileChanges?.Dispose();
		_debuffSelection?.Dispose();
		_debuffDraw?.Dispose();
		_lootBlend?.Dispose();
		_blackTileOptimization?.Dispose();
		_hpDebuffLayout = null;
	}

	private static void PatchSolidTileChanges(ILContext context)
	{
		// The cache compares one 64-bit stamp per tile. Both native air (zero) and solid
		// foregrounds use only the low 32 bits in 0.6.6.5. Include Lite's drawn foreground
		// before the stamp is saved and compared, including when the host tile is already air.
		var state = context.Instrs.Single(op => op.OpCode == OpCodes.Call && op.Operand is MethodReference method &&
			method.Name == "GetStateFromWorld" && method.DeclaringType?.FullName == "HighFPSSupport.Optimizations.SolidTileOptimization/MotionMap");
		if (state.Next.OpCode != OpCodes.Dup || !state.Previous.MatchLdloc(out int y) || !state.Previous.Previous.MatchLdloc(out int x))
			throw new InvalidOperationException("Unexpected High FPS Support solid tile state comparison.");
		var cursor = new ILCursor(context);
		cursor.Goto(state.Next, MoveType.AfterLabel);
		cursor.Emit(OpCodes.Ldloc, context.Body.Variables[x]);
		cursor.Emit(OpCodes.Ldloc, context.Body.Variables[y]);
		cursor.EmitDelegate<Func<ulong, int, int, ulong>>(SolidTileState);
	}

	private static ulong SolidTileState(ulong native, int x, int y)
	{
		if (TerrainPrediction.Count != 0 && TerrainPrediction.TryMask(x, y, out _))
			return native | (ulong)(0x80000000u | TerrainPrediction.ReadVersion) << 32;
		if (GroundBites.Count != 0 && GroundBites.TryGetBite(x, y, out ulong remaining))
			return native | (remaining + 1) << 32;
		return native;
	}

	private static void PatchBlackTileOptimization(ILContext context)
	{
		var config = context.Instrs.Single(op => op.OpCode == OpCodes.Call &&
			op.Operand is Mono.Cecil.MethodReference getter && getter.DeclaringType?.FullName == "HighFPSSupport.Config" &&
			getter.Name == "get_BlackTileOptimization" && getter.ReturnType.MetadataType == Mono.Cecil.MetadataType.Boolean);
		var cursor = new ILCursor(context);
		cursor.Goto(config, MoveType.After);
		// The replacement draws rectangular strips instead of calling the stock per-tile coverage predicate.
		cursor.EmitDelegate<Func<bool, bool>>(enabled => {
			bool optimized = enabled && (!NativeTerrainBacking.UsesPixelCoverage || RuntimeTestHooks.PreserveOptimizedBlackTiles);
			RuntimeTestHooks.ObserveBlackTileRoute?.Invoke(optimized);
			return optimized;
		});
	}

	private ILHook Hook(Mod other, string type, string name, ILContext.Manipulator patch)
	{
		try {
			var method = other.Code.GetType(type)?.GetMethod(name, Methods) ?? throw new MissingMethodException(type, name);
			return new ILHook(method, patch);
		}
		catch (Exception error) {
			Mod.Logger.Warn($"Could not attach visual compatibility at {other.Name}/{name}.", error);
			return null;
		}
	}

	private static void PatchLootBlend(ILContext context)
	{
		var cursor = new ILCursor(context);
		if (!cursor.TryGotoNext(MoveType.After, op => op.MatchLdsfld<BlendState>(nameof(BlendState.Additive))))
			throw new InvalidOperationException("Expected the Loot Beams additive batch to use FNA's default blend.");
		// These beams emit light. Their black texels must leave the scene coverage alone, including in HDR.
		cursor.Emit(OpCodes.Pop);
		cursor.EmitDelegate<Func<BlendState>>(() => SpriteRenderer.ParticleAdditiveBlend);
	}

	internal static Vector2 PlaceNoitaHeadRow(Player player, Vector2 first, float height)
	{
		if (player != Main.LocalPlayer || Main.hideUI || _hpDebuffLayout?.Top(player) is not float popupTop)
			return first;
		// The world batch can flip gravity. The HP Awareness interface uses the zoom-only matrix.
		var view = Main.GameViewMatrix;
		Matrix world = view.TransformationMatrix;
		float firstY = Vector2.Transform(first - Main.screenPosition, world).Y;
		float bottom = firstY + Math.Max(0f, height * world.M22);
		float popupScreenTop = Vector2.Transform(new Vector2(0f, popupTop), view.ZoomMatrix).Y;
		float overlap = bottom + 6f * Math.Abs(world.M22) - popupScreenTop;
		if (overlap > 0f)
			first.Y -= (float)Math.Ceiling(overlap / Math.Abs(world.M22)) * Math.Sign(world.M22);
		return first;
	}

	private static void PatchDebuffSelection(ILContext context)
	{
		var cursor = new ILCursor(context);
		if (!cursor.TryGotoNext(MoveType.Before, op => op.MatchLdsfld<Main>(nameof(Main.debuff)),
			op => op.MatchLdloc(out _), op => op.OpCode == OpCodes.Ldelem_U1))
			throw new InvalidOperationException("Expected the HP Awareness selection to read the debuff flag.");
		var buffType = context.Instrs[cursor.Index + 1];
		buffType.MatchLdloc(out int typeIndex);
		PatchDebuffPresence(context);
		cursor.Index += 3;
		cursor.Emit(OpCodes.Ldloc, context.Body.Variables[typeIndex]);
		cursor.EmitDelegate<Func<bool, int, bool>>((debuff, type) => debuff && ShowAbovePlayer(Main.LocalPlayer, type));
	}

	private static void PatchDebuffPresence(ILContext context)
	{
		var present = context.Instrs.Single(op => op.MatchCallvirt<Player>(nameof(Player.HasBuff)));
		var cursor = new ILCursor(context);
		cursor.Goto(present, MoveType.Before);
		cursor.MoveAfterLabels();
		cursor.Remove();
		cursor.EmitDelegate<Func<Player, int, bool>>((player, type) => player.HasBuff(type) && ShowAbovePlayer(player, type));
	}

	private static bool ShowAbovePlayer(Player player, int type) =>
		type != BuffID.Wet || !StainIndicatorLayer.ReplacesContactWet(player);

	// The popup is installed as a game-scale interface layer by HP Awareness 1.0.6.1.
	private sealed class HpDebuffLayout
	{
		private readonly UserInterface _popup;
		private readonly int _playerIndex;
		private readonly FieldInfo _config, _layout, _scale, _opacity, _showTimer, _recent, _debuffs;

		internal HpDebuffLayout(Mod hp)
		{
			var system = hp.Find<ModSystem>("HPAwareSystem");
			var template = hp.Find<ModPlayer>("HPSystemPlayer");
			_popup = (UserInterface)Field(system.GetType(), "DebuffInterface").GetValue(system);
			_playerIndex = template.Index;
			_recent = Field(template.GetType(), "DebuffToShow");
			_debuffs = Field(template.GetType(), "DebuffsToShow");
			_config = Field(hp.Code.GetType("HPAware.UI.DebuffUI", throwOnError: true), "M");
			_layout = Field(_config.FieldType, "BuffLayout");
			_scale = Field(_config.FieldType, "BuffScale");
			_opacity = Field(_config.FieldType, "BuffOpacity");
			_showTimer = Field(_config.FieldType, "EnableBuffTimer");
		}

		private static FieldInfo Field(Type type, string name) =>
			type.GetField(name, Methods) ?? throw new MissingFieldException(type.FullName, name);

		internal float? Top(Player player)
		{
			if (_popup?.CurrentState is not { } state || _config.GetValue(state) is not { } config ||
				(byte)_opacity.GetValue(config) == 0)
				return null;
			var hpPlayer = player.ModPlayers[_playerIndex];
			string layout = (string)_layout.GetValue(config);
			int count = ((List<int>)_debuffs.GetValue(hpPlayer)).Count;
			if (layout == "Most recent only") {
				int recent = (int)_recent.GetValue(hpPlayer);
				count = recent > 0 && player.HasBuff(recent) && ShowAbovePlayer(player, recent) ? 1 : 0;
			}
			if (count == 0) return null;
			float top = player.position.Y - Main.screenPosition.Y;
			if (player.gravDir < 0)
				top = Main.screenHeight - top - 40f;
			float scale = (float)_scale.GetValue(config);
			float rows = layout == "Vertical" ? 30f * (count - 1) : 0f;
			float timer = layout is "Vertical" or "Most recent only" || !(bool)_showTimer.GetValue(config)
				? 0f : count > 1 ? 29f : 14f;
			return top - (40f + rows + timer) * scale;
		}
	}
}
