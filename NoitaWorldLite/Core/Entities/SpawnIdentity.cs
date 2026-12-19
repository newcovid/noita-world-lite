using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace NoitaWorld.Core.Entities;

/// <summary>Stable replay identity, separate from runtime entity/component indices and gameplay random streams.</summary>
public static class SpawnIdentity
{
	public static Guid Derive(Guid source, string name, float x = 0, float y = 0, int occurrence = 0)
	{
		using var stream = new MemoryStream(); using var w = new BinaryWriter(stream, Encoding.UTF8, true);
		w.Write(source.ToByteArray()); w.Write(name); w.Write(x); w.Write(y); w.Write(occurrence); w.Flush();
		return new Guid(SHA256.HashData(stream.ToArray()).AsSpan(0, 16));
	}
}
