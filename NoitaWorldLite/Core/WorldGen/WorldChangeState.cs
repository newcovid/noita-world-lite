using System.Text.Json;

namespace NoitaWorld.Core.WorldGen;

/// <summary>One-time terrain changes already applied to a saved world.</summary>
public sealed record WorldChangeState(bool HardmodeApplied = false, bool EvilBossApplied = false, int HardmodeConversions = 0)
{
	public bool NeedsHardmode(bool mainHardmode) => mainHardmode && !HardmodeApplied;
	public bool NeedsMeteor(bool evilBossDowned) => evilBossDowned && !EvilBossApplied;
	public WorldChangeState WithHardmode() => this with { HardmodeApplied = true, HardmodeConversions = HardmodeConversions + 1 };
	public byte[] Save() => JsonSerializer.SerializeToUtf8Bytes(this);
	public static WorldChangeState Load(byte[] bytes) => JsonSerializer.Deserialize<WorldChangeState>(bytes);
	public static WorldChangeState FromHeader(bool hardmode, bool evilBossDowned) => new(hardmode, evilBossDowned, hardmode ? 1 : 0);
}
