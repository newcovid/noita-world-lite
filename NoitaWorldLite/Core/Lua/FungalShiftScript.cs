using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MoonSharp.Interpreter;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;

namespace NoitaWorld.Core.Lua;

internal readonly record struct FungalBurst(string Material, float X, float Y, int Count, float Vx, float Vy,
	bool Visual, bool DrawLong, bool RandomVelocity);
internal readonly record struct FungalShiftBanner(string Title, string Description, string MaterialLabel, string Texture, string Log = null);
internal readonly record struct FungalShiftIcon(string Name, string Description, string Texture);
internal readonly record struct FungalMusicCommand(string Path, bool CanBeFaded, float? FadeSpeed);
internal sealed record FungalShiftPlan(IReadOnlyList<FungalMaterialPair> Materials, IReadOnlyList<FungalBurst> Bursts,
	FungalMaterialProfiles Profiles, int Iteration, long LastFrame, bool ClearsTrip, string EyeFile, Vec2 EyeOffset,
	FungalShiftBanner Banner, FungalShiftIcon Icon, IReadOnlyList<FungalMusicCommand> Music);

/// <summary>Evaluates the installed shift in a detached world. The caller can validate the plan before applying any change.</summary>
internal sealed class FungalShiftScript
{
	private const string File = "data/scripts/magic/fungal_shift.lua";
	private const string Iteration = "fungal_shift_iteration", LastFrame = "fungal_shift_last_frame";
	private const string IconEntity = "fungal_shift_ui_icon";
	private readonly LuaHost _lua;
	private readonly EntityFactory _factory;
	private readonly NoitaMaterials _materials;
	private Evaluation _evaluation;

	internal FungalShiftScript(NoitaVfs vfs, NoitaMaterials materials)
	{
		_materials = materials;
		_factory = new(new ComponentSchema(), new EntityXml(vfs));
		_lua = new(vfs);
		_lua.Script.Options.DebugPrint = _ => { };
		NoitaApi.Register(_lua, () => _evaluation);
		_lua.Register("CellFactory_GetType", (_, a) => {
			ushort id = _materials.Id(NoitaApi.Str(a, 0));
			return DynValue.NewNumber(id < _materials.NativeCount ? id : 0);
		});
		_lua.Register("CellFactory_GetName", (_, a) => DynValue.NewString(_materials.Table.Name((int)NoitaApi.Num(a[0]))));
		_lua.Register("CellFactory_GetUIName", (_, a) => {
			ushort source = MaterialId(a[0]);
			return DynValue.NewString(_materials.Defs[_evaluation.Profiles.Effective(source)]?.S("ui_name") ?? "");
		});
		_lua.Register("CellFactory_HasTag", (_, a) => DynValue.NewBoolean(
			_materials.HasTag(_evaluation.Profiles.Effective(MaterialId(a[0])), NoitaApi.Str(a, 1))));
		_lua.Register("ConvertMaterialEverywhere", (_, a) => {
			_evaluation.Add(new(MaterialId(a[0]), MaterialId(a[1])));
			return DynValue.Nil;
		});
		_lua.Register("EntityRemoveIngestionStatusEffect", (_, a) => {
			_evaluation.ClearsTrip = (int)NoitaApi.Num(a[0]) == _evaluation.Player.Id && NoitaApi.Str(a, 1) == IngestionDose.Trip;
			return DynValue.Nil;
		});
		_lua.Register("GameTextGetTranslatedOrNot", (_, a) => {
			_evaluation.MaterialLabel = NoitaApi.Str(a, 0);
			return DynValue.NewString(_evaluation.MaterialLabel);
		});
		_lua.Register("GamePrintImportant", (_, a) => {
			_evaluation.Banner = new(NoitaApi.Str(a, 0), NoitaApi.Str(a, 1), _evaluation.MaterialLabel, NoitaApi.Str(a, 2));
			return DynValue.Nil;
		});
		_lua.DoFile(File);
		_lua.Register("get_held_item_material", (_, _) => DynValue.NewNumber(_evaluation.HeldMaterial));
		_lua.Phase = LuaPhase.Gameplay;
	}

	private ushort MaterialId(DynValue value)
	{
		double id = NoitaApi.Num(value);
		return id > 0 && id < _materials.NativeCount ? (ushort)id : (ushort)0;
	}

	internal FungalShiftPlan Evaluate(FungalMaterialProfiles profiles, uint seed, long frame, int iteration, long lastFrame,
		ushort heldMaterial = 0, bool everythingToGold = false)
	{
		if (profiles.Count != _materials.Table.Count || heldMaterial >= profiles.Count)
			throw new ArgumentException("Fungal shift inputs use a different material table");
		ushort held = heldMaterial < _materials.NativeCount ? heldMaterial : (ushort)0;
		var evaluation = new Evaluation(_factory, profiles.Copy(), seed, frame, iteration, lastFrame, held, everythingToGold);
		_evaluation = evaluation;
		try {
			_lua.Call("fungal_shift", evaluation.Player.Id, 0, 0, false);
			return evaluation.Plan();
		}
		finally { _evaluation = null; }
	}

	private sealed class Evaluation : EntityWorld
	{
		internal readonly NoitaEntity Player;
		internal readonly FungalMaterialProfiles Profiles;
		internal readonly ushort HeldMaterial;
		private readonly NoitaEntity _worldState;
		private readonly List<FungalMaterialPair> _materials = new();
		private readonly List<FungalBurst> _bursts = new();
		private readonly List<FungalMusicCommand> _music = new();
		internal bool ClearsTrip;
		internal string MaterialLabel;
		internal string Log;
		internal FungalShiftBanner Banner;

		internal Evaluation(EntityFactory factory, FungalMaterialProfiles profiles, uint seed, long frame, int iteration,
			long lastFrame, ushort heldMaterial, bool everythingToGold)
		{
			Factory = factory;
			Profiles = profiles;
			HeldMaterial = heldMaterial;
			FrameCounter = frame;
			Random.WorldSeed = seed;
			Globals[Iteration] = iteration.ToString(CultureInfo.InvariantCulture);
			Globals[LastFrame] = lastFrame.ToString(CultureInfo.InvariantCulture);
			Player = Register(new NoitaEntity());
			_worldState = Register(new NoitaEntity());
			var state = new NoitaComponent("WorldStateComponent");
			state.Set("EVERYTHING_TO_GOLD", everythingToGold);
			AddComponent(_worldState, state);
		}

		internal void Add(FungalMaterialPair pair)
		{
			Profiles.Apply([pair]);
			_materials.Add(pair);
		}

		public override NoitaEntity WorldState() => _worldState;
		public override void Print(string text, bool important = false) => Log = text;
		public override NoitaEntity Load(string file, float x, float y) => Factory.Create(this, file, x, y);
		public override void TriggerMusicEvent(string path, bool canBeFaded) => _music.Add(new(path, canBeFaded, null));
		public override void FadeOutAndDequeueMusic(float relativeSpeed) => _music.Add(new(null, false, relativeSpeed));
		public override void CreateParticles(string material, float x, float y, int count, float vx, float vy,
			bool visual, bool drawLong, bool randomVelocity) => _bursts.Add(new(material, x, y, count, vx, vy, visual, drawLong, randomVelocity));

		internal FungalShiftPlan Plan()
		{
			if (_materials.Count == 0) return null;
			var eye = Player.Children.FirstOrDefault(child => !string.IsNullOrEmpty(child.FilePath));
			var icon = Player.Children.FirstOrDefault(child => child.Name == IconEntity)?.First("UIIconComponent");
			return new(_materials.ToArray(), _bursts.ToArray(), Profiles,
				int.Parse(Globals[Iteration], CultureInfo.InvariantCulture), long.Parse(Globals[LastFrame], CultureInfo.InvariantCulture),
				ClearsTrip, eye?.FilePath, eye != null ? new(eye.X, eye.Y) : default, Banner with { Log = Log },
				icon != null ? new(icon.S("name"), icon.S("description"), icon.S("icon_sprite_file")) : default, _music.ToArray());
		}
	}
}
