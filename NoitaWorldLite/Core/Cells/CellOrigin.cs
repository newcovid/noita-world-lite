using System;

namespace NoitaWorld.Core.Cells;

/// <summary>Host provenance, inherited by reactions and real flying cells, independent of game APIs.</summary>
public static class CellOrigin
{
	[ThreadStatic] private static byte _flags;
	public static byte Flags => _flags;
	public readonly struct Scope : IDisposable
	{
		private readonly byte _before;
		internal Scope(byte flags) { _before = _flags; _flags = (byte)(flags & CellChunk.EnemyMatter); }
		public void Dispose() => _flags = _before;
	}
	public static Scope Enter(byte flags) => new(flags);
}
