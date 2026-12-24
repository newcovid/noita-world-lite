using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lua;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime;

internal readonly record struct FungalShiftCost(long Frame, bool UsedPreparedRules, double EvaluationMs,
	double MaterialTableMs, double EffectsMs, double BackgroundCompileMs);

/// <summary>The current world's ordered native shifts and its bounded loose-cell refresh.</summary>
internal static class FungalShiftRuntime
{
	private const int Cooldown = 18000, MaxShifts = 20, ScanCells = 8192, RefreshCells = 1024;
	private const long NoShift = -1000000;
	internal const uint PreparationLead = 360;
	private readonly record struct PreparationKey(long Frame, long Last, int Iteration, uint Seed, ushort Held,
		bool Gold, FungalMaterialProfiles Profiles);
	private sealed record Preparation(PreparationKey Key, FungalShiftPlan Plan, Task<(NoitaMaterials Rules, double Ms)> Compile);
	private static FungalShiftScript _script;
	private static Preparation _preparation;
	private static FungalMaterialProfiles _profiles;
	private static FungalShiftIcon _icon;
	private static FungalShiftBanner _banner;
	private static Guid _bannerOwner;
	private static readonly HashSet<Guid> Recipients = new();
	private static readonly List<(long Frame, FungalProfileJournal Journal)> LiveCutovers = new();
	private static readonly List<CellChunk> Pending = new();
	private static int _chunk, _cell;
	private static long _nextScan;
	internal static int Iteration { get; private set; }
	internal static long LastFrame { get; private set; } = NoShift;
	internal static FungalShiftCost LastCost { get; private set; }
	internal static FungalProfileJournal Journal { get; private set; }
	internal static NoitaEntity AttachedEye { get; private set; }
	internal static FungalShiftIcon IconFor(Player player) => Main.netMode == NetmodeID.MultiplayerClient
		? player == Main.LocalPlayer ? NetworkSession.Client?.FungalIcon ?? default : default
		: IconFor(NetworkPerkActions.CharacterId(player));
	internal static FungalShiftIcon IconFor(Guid character) => Recipients.Contains(character) ? _icon : default;
	internal static FungalShiftBanner BannerFor(Player player) => Main.netMode == NetmodeID.MultiplayerClient
		? player == Main.LocalPlayer ? NetworkSession.Client?.FungalCue?.Banner ?? default : default
		: _bannerOwner == NetworkPerkActions.CharacterId(player) ? _banner : default;
	internal static long BannerAge => Main.netMode != NetmodeID.MultiplayerClient ? Main.GameUpdateCount - LastFrame :
		ClientMatter.World is { } shown && NetworkSession.Client?.FungalCue is { } cue ? cue.VisibleAge(shown.Frame) : -1;
	internal static long BannerFrame => Main.netMode != NetmodeID.MultiplayerClient ? LastFrame :
		NetworkSession.Client?.FungalCue?.Frame ?? NoShift;
	internal static (long Frame, FungalProfileJournal Journal) NextCutover(byte revision) =>
		LiveCutovers.Find(cutover => cutover.Journal.Stamp.Revision > revision);

	internal static void Reset()
	{
		_script = null;
		_preparation = null;
		_profiles = null;
		Journal = null;
		AttachedEye = null;
		Iteration = 0;
		LastFrame = NoShift;
		LastCost = default;
		_icon = default;
		_banner = default;
		_bannerOwner = Guid.Empty;
		Recipients.Clear();
		LiveCutovers.Clear();
		ResetScan();
	}

	private static void ResetScan()
	{
		Pending.Clear();
		_chunk = _cell = 0;
		_nextScan = 0;
	}

	private static bool Allowed => NoitaWorldConfig.TerrainOnTiles != MatterTileMode.Off &&
		NoitaWorldConfig.MatterOnTiles != MatterTileMode.Off;

	private static bool Eligible(long frame) => Authority.Write() && Allowed &&
		Iteration < MaxShifts && frame >= LastFrame + Cooldown;

	private static PreparationKey Key(TWorld world, PlayerProxy owner, NoitaMaterials baseline, long frame)
	{
		uint seed = world.Random.WorldSeed != 0 ? world.Random.Seed : unchecked((uint)(Main.ActiveWorldFileData?.Seed ?? 0));
		return new(frame, LastFrame, Iteration, seed, HeldMaterial(baseline, owner), world.EverythingToGold, _profiles);
	}

	private static FungalShiftPlan Evaluate(NoitaMaterials baseline, PreparationKey key)
	{
		_script ??= new(NoitaRuntime.Vfs, baseline);
		var plan = _script.Evaluate(key.Profiles ?? new(baseline.Table.Count), key.Seed, key.Frame, key.Iteration, key.Last, key.Held, key.Gold);
		return plan == null || plan.Profiles.AliasCount > FungalProfileJournal.MaxPairs ||
			plan.Materials.Any(pair => baseline.Table.Rigid[plan.Profiles.Effective(pair.Source)]) ? null : plan;
	}

	internal static void Prepare(TWorld world, PlayerProxy owner, long frame)
	{
		if (!Eligible(frame) || MatterSystem.BaseRules is not { } baseline) return;
		PreparationKey key = Key(world, owner, baseline, frame);
		if (_preparation?.Key == key || _preparation?.Compile is { IsCompleted: false }) return;
		var plan = Evaluate(baseline, key);
		if (plan == null) {
			_preparation = new(key, null, null);
			return;
		}
		if (!Main.dedServ) {
			UI.FungalShiftBannerLayer.Preload(plan.Banner);
			FungalSurfaceParticles.Prepare();
			if (!string.IsNullOrEmpty(plan.Icon.Texture)) _ = NoitaRuntime.Texture2x(plan.Icon.Texture);
		}
		// Only compile from detached definitions. The Lua host and world remain on the owner thread.
		_preparation = new(key, plan, Task.Run(() => {
			long start = Stopwatch.GetTimestamp();
			return (baseline.WithFungalProfiles(plan.Profiles), Stopwatch.GetElapsedTime(start).TotalMilliseconds);
		}));
	}

	internal static bool TryShift(TWorld world, PlayerProxy owner)
	{
		if (!Eligible(world.FrameCounter) || MatterSystem.World is not { } cells || MatterSystem.BaseRules is not { } baseline)
			return false;
		Guid character = NetworkPerkActions.CharacterId(owner.Player);
		if (Main.netMode == NetmodeID.Server && character == Guid.Empty) return false;
		long start = Stopwatch.GetTimestamp();
		PreparationKey key = Key(world, owner, baseline, world.FrameCounter);
		FungalShiftPlan plan = Evaluate(baseline, key);
		if (plan == null) return false;
		long evaluated = Stopwatch.GetTimestamp();
		var preparation = _preparation;
		_preparation = null;
		bool prepared = preparation?.Key == key && preparation.Compile is { IsCompletedSuccessfully: true } &&
			plan.Materials.SequenceEqual(preparation.Plan.Materials);
		var rules = prepared ? preparation.Compile.Result.Rules : baseline.WithFungalProfiles(plan.Profiles);
		cells.InstallFungalCellProfiles(rules);
		foreach (FungalMusicCommand command in plan.Music) {
			if (command.FadeSpeed is { } speed)
				world.FadeOutAndDequeueMusic(speed);
			else
				world.TriggerMusicEvent(command.Path, command.CanBeFaded);
		}
		long installed = Stopwatch.GetTimestamp();
		_profiles = plan.Profiles;
		Journal = FungalProfileJournal.From(_profiles);
		Iteration = plan.Iteration;
		LastFrame = plan.LastFrame;
		_icon = plan.Icon;
		_banner = plan.Banner;
		_bannerOwner = character;
		Recipients.Add(_bannerOwner);
		if (Main.netMode == NetmodeID.Server) {
			LiveCutovers.Add((cells.Frame, Journal));
			NetworkFungalProfiles.RecordCue(owner.Player, new(Journal.Stamp.Revision, cells.Frame, character, _banner));
		}
		ResetScan();
		foreach (FungalBurst burst in plan.Bursts) {
			ushort source = baseline.Id(burst.Material);
			world.EmitParticles(cells.Rules.FungalSlotOf(source), owner.X + burst.X, owner.Y + burst.Y, burst.Count,
				burst.Vx, burst.Vy, burst.Visual, burst.DrawLong, burst.RandomVelocity, fungalBurst: true);
		}
		if (!string.IsNullOrEmpty(plan.EyeFile)) {
			float x = MathF.Round(owner.X + plan.EyeOffset.X), y = MathF.Round(owner.Y + plan.EyeOffset.Y);
			bool stockEye = plan.EyeFile == TripEyes.EntityFile;
			var eye = world.SpawnRestored(plan.EyeFile, x, y, entity => {
				owner.AddChild(entity);
				// The stock load position is rounded for the first draw; inheritance starts on the next update.
				if (stockEye && entity.First<InheritTransformBehaviour>() is { } inherit)
					inherit.FollowFromFrame = world.Frame + 1;
			});
			if (stockEye && Main.netMode == NetmodeID.Server && eye?.Parent == owner)
				AttachedEye = eye;
		}
		LastCost = new(world.FrameCounter, prepared, Stopwatch.GetElapsedTime(start, evaluated).TotalMilliseconds,
			Stopwatch.GetElapsedTime(evaluated, installed).TotalMilliseconds, Stopwatch.GetElapsedTime(installed).TotalMilliseconds,
			prepared ? preparation.Compile.Result.Ms : 0);
		RuntimeDiagnostics.Observer?.Event("fungal_shift_timing", LastCost);
		return plan.ClearsTrip;
	}

	private static ushort HeldMaterial(NoitaMaterials baseline, PlayerProxy owner)
	{
		if (owner.Player.HeldItem.ModItem is not NoitaThing thing || !thing.Info.Carries ||
			NoitaRuntime.Factory.Xml.Load(thing.Info.File)?.Tags is not { } tags ||
			!tags.Contains("potion") && !tags.Contains("powder_stash")) return 0;
		ushort result = 0;
		float largest = 0;
		foreach (var (name, amount) in thing.Contents) {
			ushort material = baseline.Id(name);
			if (material == 0 || material >= baseline.NativeCount || baseline.Table.Rigid[material] ||
				!float.IsFinite(amount) || amount <= 0 || amount < largest || (amount == largest && material >= result)) continue;
			result = material;
			largest = amount;
		}
		return result;
	}

	internal static void Refresh(CellWorld world)
	{
		if (_profiles == null || !Allowed) return;
		if (_chunk >= Pending.Count) {
			if (Main.GameUpdateCount < _nextScan) return;
			Pending.Clear();
			_chunk = _cell = 0;
			var cameras = MatterSystem.Cameras();
			if (cameras.Count == 0) return;
			Pending.AddRange(world.Chunks.Where(c => c.Population > 0 && MatterSystem.InRange(c.CX, c.CY))
				.OrderBy(c => cameras.Min(at => Math.Abs(c.CX - (at.X >> CellChunk.Bits)) + Math.Abs(c.CY - (at.Y >> CellChunk.Bits)))));
			_nextScan = Main.GameUpdateCount + 30L;
		}
		int work = ScanCells, changes = RefreshCells;
		var rules = world.Rules;
		while (_chunk < Pending.Count && work > 0 && changes > 0) {
			CellChunk chunk = Pending[_chunk];
			if (world.GetChunk(chunk.CX, chunk.CY) == chunk && MatterSystem.InRange(chunk.CX, chunk.CY)) {
				while (_cell < CellChunk.Area && work-- > 0 && changes > 0) {
					int i = _cell++;
					ushort material = chunk.Mat[i];
					if (material == 0) continue;
					ushort source = rules.SourceOf(material);
					if (rules.FungalSlotOf(source) == material || rules.LiquidKind[source] != 0 || rules.TileBound[source] ||
						(!NoitaWorldConfig.EnemyTerrainDestruction && (chunk.Flags[i] & CellChunk.EnemyMatter) != 0)) continue;
					int x = (chunk.CX << CellChunk.Bits) + (i & CellChunk.Mask), y = (chunk.CY << CellChunk.Bits) + (i >> CellChunk.Bits);
					int tx = x >> WorldScale.TileBits, ty = y >> WorldScale.TileBits;
					if (TerrainProtection.CanDamageTile(tx, ty) && MatterSystem.ChemistryAllowed(tx, ty) && world.TryRefreshFungalCell(x, y)) changes--;
				}
				if (_cell < CellChunk.Area) break;
			}
			_chunk++;
			_cell = 0;
		}
	}

	internal static TagCompound Capture(long frame)
	{
		if (_profiles == null) return null;
		var baseline = MatterSystem.BaseRules.Table;
		var pairs = new List<string>(_profiles.AliasCount * 2);
		for (int i = 0; i < _profiles.AliasCount; i++) {
			var alias = _profiles.Alias(i);
			pairs.Add(baseline.Name(alias.Source));
			pairs.Add(baseline.Name(_profiles.SourceOf(alias.CopiedSlot)));
		}
		return new() {
			["pairs"] = pairs, ["iteration"] = Iteration, ["remaining"] = (int)Math.Clamp(LastFrame + Cooldown - frame, 0, Cooldown),
			["icon"] = _icon.Texture ?? "", ["name"] = _icon.Name ?? "", ["description"] = _icon.Description ?? "",
			["recipients"] = Recipients.Select(id => id.ToString("N")).ToList(),
		};
	}

	internal static void Restore(CellWorld world, TagCompound saved, long frame)
	{
		try {
			var names = saved.GetList<string>("pairs");
			var recipients = saved.GetList<string>("recipients");
			int iteration = saved.GetInt("iteration"), remaining = saved.GetInt("remaining");
			if (names.Count < 2 || names.Count > FungalProfileJournal.MaxPairs * 2 || (names.Count & 1) != 0 || iteration < 1 || iteration > MaxShifts ||
				iteration > names.Count / 2 || remaining < 0 || remaining > Cooldown || recipients.Count > iteration) {
				Reset();
				NoitaWorldMod.Instance?.Logger.Warn("FungalShift: discarded invalid saved fungal shift header.");
				return;
			}
			var baseline = MatterSystem.BaseRules;
			if (baseline == null) {
				Reset();
				return;
			}
			var validPairs = new List<FungalMaterialPair>(names.Count / 2);
			int discarded = 0;
			for (int i = 0; i < names.Count / 2; i++) {
				ushort src = baseline.Id(names[i * 2]), dst = baseline.Id(names[i * 2 + 1]);
				if (src == 0 || dst == 0 || src >= baseline.NativeCount || dst >= baseline.NativeCount || src == dst) {
					discarded++;
					continue;
				}
				validPairs.Add(new(src, dst));
			}
			if (validPairs.Count == 0) {
				Reset();
				NoitaWorldMod.Instance?.Logger.Warn($"FungalShift: discarded all {discarded} unknown/invalid saved fungal shift pairs.");
				return;
			}
			var profiles = new FungalMaterialProfiles(baseline.Table.Count);
			profiles.Apply(validPairs);
			world.InstallFungalCellProfiles(baseline.WithFungalProfiles(profiles));
			_profiles = profiles;
			Journal = FungalProfileJournal.From(profiles);
			Iteration = Math.Min(iteration, validPairs.Count);
			LastFrame = frame + remaining - Cooldown;
			_icon = new(saved.GetString("name"), saved.GetString("description"), saved.GetString("icon"));
			Recipients.Clear();
			foreach (string recipient in recipients)
				if (Guid.TryParse(recipient, out Guid id) && id != Guid.Empty) Recipients.Add(id);
			ResetScan();
			if (discarded > 0)
				NoitaWorldMod.Instance?.Logger.Warn($"FungalShift: skipped {discarded} unknown/invalid saved fungal shift pairs.");
		}
		catch (Exception ex) when (ex is ArgumentException or InvalidDataException or InvalidOperationException or IOException or FormatException) {
			Reset();
			NoitaWorldMod.Instance?.Logger.Warn("FungalShift: discarded unreadable saved fungal shift state.", ex);
		}
	}
}
