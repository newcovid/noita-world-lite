using System;
using System.Collections.Generic;
using NoitaWorld.Core.Lite;

namespace NoitaWorld.Content;

/// <summary>Content boundaries shared by runtime spawning and the Lite module entry.</summary>
public static class LiteRuntimePolicy
{
	private static readonly HashSet<string> Reported = new(StringComparer.OrdinalIgnoreCase);
	public static bool AllowsEntity(string file)
	{
		file = LiteRuntimePolicyRules.NormalizeEntityPath(file);
		bool allowed = LiteRuntimePolicyRules.AllowsEntity(file);
		if (!allowed) {
			lock (Reported) if (Reported.Add(file)) NoitaWorldMod.Instance?.Logger.Warn($"Lite runtime entity unavailable: {file}; this entity belongs to Noita world progression.");
		}
		return allowed;
	}
	public static void Clear() { lock (Reported) Reported.Clear(); }
}
