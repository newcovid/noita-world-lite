using System.Text.Json;

namespace NoitaWorld.Core.Entities;

/// <summary>One arena's encounter, separate from the run's defeat flag and orb collection.</summary>
public sealed class BossEncounterState
{
	public float X { get; set; }
	public float Y { get; set; }
	public float NestX { get; set; }
	public float NestY { get; set; }
	public bool Active { get; set; }
	public bool Defeated { get; set; }
	public bool Aggro { get; set; }
	public int Orbs { get; set; }
	public double Hp { get; set; }
	public double MaxHp { get; set; }
	public bool Pacifist { get; set; }
	public byte[] Save() => JsonSerializer.SerializeToUtf8Bytes(this);
	public static BossEncounterState Load(byte[] bytes) => JsonSerializer.Deserialize<BossEncounterState>(bytes);
}
