using System;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;

namespace NoitaWorld.Content.Runtime;

/// <summary>Stock UIIconComponents whose attached entity owns the right-sidebar row.</summary>
internal static class DirectStatusProjection
{
	internal const string EnemyTeleportFile = "data/entities/misc/effect_teleportation_enemy.xml";
	internal const string HungryGhostFile = "data/entities/misc/effect_damage_plus_small.xml";
	private const string WeaknessFile = "data/entities/misc/effect_spirit_weakness.xml";
	private const string BerserkFile = "data/entities/misc/effect_spirit_berserk.xml";
	private const string SlimyFile = "data/entities/misc/effect_spirit_slime.xml";
	private const string ConfusionFile = "data/entities/misc/effect_spirit_confusion.xml";

	internal static DirectStatusKind KindOf(string file) => file switch {
		EnemyTeleportFile => DirectStatusKind.EnemyTeleport,
		WeaknessFile => DirectStatusKind.Weakness,
		BerserkFile => DirectStatusKind.Berserk,
		SlimyFile => DirectStatusKind.Slimy,
		ConfusionFile => DirectStatusKind.Confusion,
		HungryGhostFile => DirectStatusKind.HungryGhost,
		_ => default,
	};

	internal static string EffectOf(DirectStatusKind kind) => kind switch {
		DirectStatusKind.EnemyTeleport => "TELEPORTATION",
		DirectStatusKind.Weakness => "WEAKNESS",
		DirectStatusKind.Berserk => "BERSERK",
		DirectStatusKind.Slimy => "SLIMY",
		DirectStatusKind.Confusion => "CONFUSION",
		DirectStatusKind.HungryGhost => "DAMAGE_PLUS_SMALL",
		_ => "",
	};

	internal static ComponentDef IconOf(DirectStatusKind kind)
	{
		string file = kind switch {
			DirectStatusKind.EnemyTeleport => EnemyTeleportFile,
			DirectStatusKind.Weakness => WeaknessFile,
			DirectStatusKind.Berserk => BerserkFile,
			DirectStatusKind.Slimy => SlimyFile,
			DirectStatusKind.Confusion => ConfusionFile,
			DirectStatusKind.HungryGhost => HungryGhostFile,
			_ => null,
		};
		if (file != null && NoitaRuntime.Factory?.Xml.Load(file) is { } definition)
			foreach (var component in definition.Components)
				if (component.Type == "UIIconComponent" && component.Attr("display_in_hud", "0") is "1" or "true")
					return component;
		return null;
	}

	internal static int Capture(NoitaEntity owner, Span<DirectStatusHud> rows)
	{
		int count = 0;
		Visit(owner, rows, ref count);
		return count;
	}

	private static void Visit(NoitaEntity entity, Span<DirectStatusHud> rows, ref int count)
	{
		if (entity is not { Alive: true, Dying: false } || count == rows.Length) return;
		DirectStatusKind kind = KindOf(entity.FilePath);
		if (kind != default && entity.First("UIIconComponent")?.B("display_in_hud") == true) {
			long lifetimeFrames = entity.First<LifetimeBehaviour>() is { } lifetime && lifetime.I("lifetime", -1) >= 0 &&
				lifetime.Get("kill_frame") is long deadline ? deadline - entity.World.Frame : long.MaxValue;
			long frames = kind == DirectStatusKind.HungryGhost ? (lifetimeFrames == long.MaxValue ? -1 : lifetimeFrames) :
				entity.First<GameEffectBehaviour>()?.I("frames", -1) ?? -1;
			long visible = Math.Min(frames + 1, lifetimeFrames);
			if (visible > 0)
				rows[count++] = new(kind, entity.Id, (ushort)Math.Min(ushort.MaxValue, frames), (ushort)Math.Min(ushort.MaxValue, visible));
		}
		foreach (NoitaEntity child in entity.Children) {
			if (count == rows.Length) break;
			Visit(child, rows, ref count);
		}
	}
}
