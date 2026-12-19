using System.Linq;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Content.Runtime;

/// <summary>Host rules for native portals and instrument notes in an ordinary world.</summary>
public static class LiteSpellAdaptations
{
	public const string PortalCharge = "data/entities/projectiles/deck/summon_portal.xml";
	public const string Portal = "data/entities/projectiles/deck/summon_portal_teleport.xml";
	public const string InstrumentPortal = "data/entities/buildings/mystery_teleport_back.xml";
	private const string PositionCheck = "data/scripts/projectiles/summon_portal_position_check.lua";
	private const string KanteleNotes = "data/entities/projectiles/deck/kantele/";
	private const string OcarinaNotes = "data/entities/projectiles/deck/ocarina/";

	public static void Apply(NoitaEntity entity) => Apply(entity, null);

	internal static void Apply(NoitaEntity entity, NoitaEntity shooter)
	{
		// The note adapter keeps the holder available during XML-load Lua, before the native mWhoShot is assigned.
		if (IsPlayer(shooter) && IsInstrument(entity) && entity.First<ProjectileBehaviour>(true) is { } note)
			note.Shooter = shooter;
		ResolveKanteleOpening(entity);
		if (entity.FilePath != PortalCharge || entity.First<PortalChargeBehaviour>(true) != null) return;
		// The original check only opens a portal near one seeded coordinate in Noita's fixed map.
		// Lite keeps the original 118-frame charge and visuals, then opens a one-use return portal.
		foreach (var script in entity.Components.OfType<LuaScriptComponent>())
			if (script.S("script_source_file") == PositionCheck) script.Enabled = false;
		entity.World.AddComponent(entity, new PortalChargeBehaviour());
	}

	internal static NoitaEntity InstrumentShooter(NoitaEntity note)
	{
		if (!IsInstrument(note)) return null;
		var shooter = note.First<ProjectileBehaviour>(includeDisabled: true)?.Shooter;
		return IsPlayer(shooter) ? shooter : null;
	}

	private static bool IsPlayer(NoitaEntity entity) => entity is PlayerProxy or CastActor { PlayerActor: true };

	private static bool IsInstrument(NoitaEntity note) => note?.FilePath is { } file &&
		(file.StartsWith(KanteleNotes, System.StringComparison.Ordinal) || file.StartsWith(OcarinaNotes, System.StringComparison.Ordinal));

	private static void ResolveKanteleOpening(NoitaEntity note)
	{
		// Both stock scores start on G. The second note distinguishes them before the Lua script advances the score.
		string next = note.FilePath switch {
			KanteleNotes + "kantele_d.xml" => "bomb",
			KanteleNotes + "kantele_dis.xml" => "alchemy",
			_ => null,
		};
		if (next == null) return;
		var shooter = InstrumentShooter(note);
		var player = note.World.WithTag("player_unit").FirstOrDefault(e => (shooter == null || e == shooter) &&
			(e.X - note.X) * (e.X - note.X) + (e.Y - note.Y) * (e.Y - note.Y) <= 24 * 24);
		if (player == null) return;
		var fields = player.ComponentsOf("VariableStorageComponent");
		if (fields.FirstOrDefault(c => c.S("name") == "kantele_song_pos")?.I("value_int") == 1 &&
			fields.FirstOrDefault(c => c.S("name") == "kantele_song") is { } song && song.S("value_string") is "bomb" or "alchemy")
			song.Set("value_string", next);
	}

	private sealed class PortalChargeBehaviour() : NoitaComponent("LitePortalCharge"), IOrdered
	{
		public int Order => 10;
		private long _started;
		public override void OnAdded() => _started = World.Frame;
		public override void Update()
		{
			if (World.Frame - _started < 118) return;
			Enabled = false;
			// Match the native exclusion radius so repeated casts cannot stack return portals.
			if (World.Entities.Any(e => e.Alive && e.HasTag("stable_portal") &&
				(e.X - Entity.X) * (e.X - Entity.X) + (e.Y - Entity.Y) * (e.Y - Entity.Y) < 180 * 180)) return;
			World.Load(Portal, Entity.X, Entity.Y);
		}
	}
}
