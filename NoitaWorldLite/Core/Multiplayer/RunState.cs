using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace NoitaWorld.Core.Multiplayer;

public enum RunOpKind : byte
{
	/// <summary>An orb of knowledge taken this run: A world, B base id.</summary>
	Orb = 1,
	FlagAdd,
	FlagRemove,
	/// <summary>Noita's GlobalsSetValue.</summary>
	Global,
	/// <summary>Enemies killed since the last request (a sub-world's request).</summary>
	Kills,
	/// <summary>Enemies killed this run (the coordinator's total).</summary>
	KillsTotal,
	Kolmi,
	/// <summary>The New Game+ round (the coordinator's).</summary>
	Round,
	/// <summary>This run's orbs are gone (a new round).</summary>
	OrbsClear,
	/// <summary>Everything a world holds of the run goes (the start of a reset, so a save's leftovers do not stay).</summary>
	Reset,
	/// <summary>A global the coordinator no longer has.</summary>
	GlobalRemove,
	/// <summary>Kolmi not beaten (any more) in this run.</summary>
	KolmiReset,
	/// <summary>A run statistic delta: Key, N. A positive A requests this single increment's ordinal.</summary>
	Stat,
	/// <summary>A run statistic total: Key, N. A positive A replies to that world's ordinal ticket; broadcasts use zero.</summary>
	StatTotal,
}

/// <summary>One change to the run's state.</summary>
public readonly record struct RunOp(RunOpKind Kind, int A = 0, int B = 0, long N = 0, string Key = null, string Value = null)
{
	public const int MaxKey = 256, MaxValue = 2048;

	/// <summary>What a sub-world may ask the coordinator for; the round and totals are the coordinator's alone.</summary>
	public bool Requestable => Kind is RunOpKind.Orb or RunOpKind.FlagAdd or RunOpKind.FlagRemove or RunOpKind.Global or RunOpKind.Kills or RunOpKind.Kolmi or RunOpKind.Stat;

	/// <summary>A flag (no value) or global that a run message can carry; Noita's scripts set any length.</summary>
	public static bool Fits(string key, string value = null) =>
		key != null && Protocol.Utf8.GetByteCount(key) <= MaxKey && (value == null || Protocol.Utf8.GetByteCount(value) <= MaxValue);

	/// <summary>The op's bytes in a run message.</summary>
	public int Size
	{
		get {
			using var ms = new MemoryStream();
			using (var w = new BinaryWriter(ms, Protocol.Utf8, leaveOpen: true))
				Write(w);
			return (int)ms.Length;
		}
	}

	public void Write(BinaryWriter w)
	{
		w.Write((byte)Kind);
		switch (Kind) {
			case RunOpKind.Orb: w.Write(A); w.Write(B); break;
			case RunOpKind.Round: w.Write(A); break;
			case RunOpKind.FlagAdd: case RunOpKind.FlagRemove: case RunOpKind.GlobalRemove: Protocol.Text(w, Key, MaxKey); break;
			case RunOpKind.Global: Protocol.Text(w, Key, MaxKey); Protocol.Text(w, Value, MaxValue); break;
			case RunOpKind.Kills: case RunOpKind.KillsTotal: w.Write(N); break;
			case RunOpKind.Stat: case RunOpKind.StatTotal: Protocol.Text(w, Key, MaxKey); w.Write(N); w.Write(A); break;
			case RunOpKind.Kolmi: case RunOpKind.OrbsClear: case RunOpKind.Reset: case RunOpKind.KolmiReset: break;
			default: throw new InvalidDataException("run op");
		}
	}

	public static RunOp Read(BinaryReader r)
	{
		var kind = (RunOpKind)r.ReadByte();
		switch (kind) {
			case RunOpKind.Orb: return new(kind, r.ReadInt32(), r.ReadInt32());
			case RunOpKind.Round:
				int round = r.ReadInt32();
				if (round < 0) throw new InvalidDataException("run round");
				return new(kind, round);
			case RunOpKind.FlagAdd: case RunOpKind.FlagRemove: case RunOpKind.GlobalRemove: return new(kind, Key: Protocol.Text(r, MaxKey));
			case RunOpKind.Global: return new(kind, Key: Protocol.Text(r, MaxKey), Value: Protocol.Text(r, MaxValue));
			case RunOpKind.Kills: case RunOpKind.KillsTotal:
				long n = r.ReadInt64();
				if (n < 0 || n > 1L << 48) throw new InvalidDataException("run kills");
				return new(kind, N: n);
			case RunOpKind.Stat: case RunOpKind.StatTotal:
				string stat = Protocol.Text(r, MaxKey);
				long count = r.ReadInt64();
				if (count < 0 || count > 1L << 48) throw new InvalidDataException("run stat");
				int ticket = r.ReadInt32();
				if (ticket < 0 || (kind == RunOpKind.Stat && ticket > 0 && count != 1))
					throw new InvalidDataException("run ordinal request");
				return new(kind, A: ticket, Key: stat, N: count);
			case RunOpKind.Kolmi: case RunOpKind.OrbsClear: case RunOpKind.Reset: case RunOpKind.KolmiReset: return new(kind);
			default: throw new InvalidDataException("run op");
		}
	}
}

/// <summary>
/// The run's state that every world of a multiplayer run shares (MP S5): this run's orbs and story pages, Noita's run flags
/// and globals, the enemies killed and the run's other statistics (Noita's session stats), Kolmi beaten and the New Game+ round. The main server's coordinator writes it; the
/// sub-worlds hold copies and ask it for their changes.
/// </summary>
public sealed class RunState
{
	public const int MaxOps = 256;

	public HashSet<(int World, int Id)> Orbs { get; } = new();
	public HashSet<string> Flags { get; } = new(StringComparer.Ordinal);
	public Dictionary<string, string> Globals { get; } = new(StringComparer.Ordinal);
	public long Kills { get; set; }
	/// <summary>Run statistics by Noita's stat name (`player_polymorph_random_count`, ...); they only count up.</summary>
	public Dictionary<string, long> Stats { get; } = new(StringComparer.Ordinal);
	public bool Kolmi { get; set; }
	public int Round { get; set; }

	public RunState Clone()
	{
		var c = new RunState { Kills = Kills, Kolmi = Kolmi, Round = Round };
		c.Orbs.UnionWith(Orbs);
		c.Flags.UnionWith(Flags);
		foreach (var (k, v) in Globals)
			c.Globals[k] = v;
		foreach (var (k, v) in Stats)
			c.Stats[k] = v;
		return c;
	}

	public void Apply(RunOp op)
	{
		switch (op.Kind) {
			case RunOpKind.Orb: Orbs.Add((op.A, op.B)); break;
			case RunOpKind.OrbsClear: Orbs.Clear(); break;
			case RunOpKind.FlagAdd: Flags.Add(op.Key); break;
			case RunOpKind.FlagRemove: Flags.Remove(op.Key); break;
			case RunOpKind.Global: Globals[op.Key] = op.Value; break;
			case RunOpKind.Kills: Kills += op.N; break;
			case RunOpKind.KillsTotal: Kills = op.N; break;
			case RunOpKind.Stat: Stats[op.Key] = Stats.GetValueOrDefault(op.Key) + op.N; break;
			case RunOpKind.StatTotal: Stats[op.Key] = op.N; break;
			case RunOpKind.Kolmi: Kolmi = true; break;
			case RunOpKind.KolmiReset: Kolmi = false; break;
			case RunOpKind.Round: Round = op.A; break;
			case RunOpKind.GlobalRemove: Globals.Remove(op.Key); break;
			case RunOpKind.Reset:
				Orbs.Clear(); Flags.Clear(); Globals.Clear(); Stats.Clear();
				Kills = 0; Kolmi = false; Round = 0;
				break;
		}
	}

	/// <summary>
	/// The changes from one state to another. A request carries the kills and statistics as differences and leaves the round alone; the
	/// coordinator's broadcast carries totals and the round, and takes away orbs, pages, globals and Kolmi that are gone.
	/// Flags and globals too long for a run message (<see cref="RunOp.Fits"/>) stay in their own world.
	/// </summary>
	public static List<RunOp> Diff(RunState from, RunState to, bool request)
	{
		var ops = new List<RunOp>();
		// orbs only go in a round; a new round clears them all
		bool cleared = !request && from.Orbs.Any(o => !to.Orbs.Contains(o));
		if (cleared)
			ops.Add(new(RunOpKind.OrbsClear));
		foreach (var (world, id) in to.Orbs.Where(o => cleared || !from.Orbs.Contains(o)).OrderBy(o => o.World).ThenBy(o => o.Id))
			ops.Add(new(RunOpKind.Orb, world, id));
		foreach (string flag in to.Flags.Except(from.Flags).Where(f => RunOp.Fits(f)).Order(StringComparer.Ordinal))
			ops.Add(new(RunOpKind.FlagAdd, Key: flag));
		foreach (string flag in from.Flags.Except(to.Flags).Where(f => RunOp.Fits(f)).Order(StringComparer.Ordinal))
			ops.Add(new(RunOpKind.FlagRemove, Key: flag));
		foreach (var (key, value) in to.Globals.OrderBy(p => p.Key, StringComparer.Ordinal))
			if ((!from.Globals.TryGetValue(key, out string old) || old != value) && RunOp.Fits(key, value))
				ops.Add(new(RunOpKind.Global, Key: key, Value: value));
		if (!request)
			foreach (string key in from.Globals.Keys.Except(to.Globals.Keys).Where(k => RunOp.Fits(k)).Order(StringComparer.Ordinal))
				ops.Add(new(RunOpKind.GlobalRemove, Key: key));
		if (request) {
			if (to.Kills > from.Kills)
				ops.Add(new(RunOpKind.Kills, N: to.Kills - from.Kills));
		}
		else if (to.Kills != from.Kills)
			ops.Add(new(RunOpKind.KillsTotal, N: to.Kills));
		foreach (string key in to.Stats.Keys.Union(from.Stats.Keys).Where(k => RunOp.Fits(k)).Order(StringComparer.Ordinal)) {
			long now = to.Stats.GetValueOrDefault(key), was = from.Stats.GetValueOrDefault(key);
			if (request ? now > was : now != was)
				ops.Add(request ? new(RunOpKind.Stat, Key: key, N: now - was) : new(RunOpKind.StatTotal, Key: key, N: now));
		}
		if (to.Kolmi && !from.Kolmi)
			ops.Add(new(RunOpKind.Kolmi));
		else if (!request && from.Kolmi && !to.Kolmi)
			ops.Add(new(RunOpKind.KolmiReset));
		if (!request && to.Round != from.Round)
			ops.Add(new(RunOpKind.Round, to.Round));
		return ops;
	}

	/// <summary>The whole state: a reset of what the receiver holds, then the changes to an empty state.</summary>
	public List<RunOp> Snapshot()
	{
		var ops = Diff(new RunState(), this, request: false);
		ops.Insert(0, new(RunOpKind.Reset));
		return ops;
	}

	/// <summary>Flags and globals of this state too long for a run message: they stay in this world.</summary>
	public IEnumerable<string> Unsendable() =>
		Flags.Where(f => !RunOp.Fits(f)).Concat(Globals.Where(p => !RunOp.Fits(p.Key, p.Value)).Select(p => p.Key));

	/// <summary>A stable digest of the state, for comparing worlds.</summary>
	public ulong Digest()
	{
		using var ms = new MemoryStream();
		using var w = new BinaryWriter(ms);
		foreach (RunOp op in Diff(new RunState(), this, request: false))
			op.Write(w);
		w.Write(Kills); w.Write(Kolmi); w.Write(Round);
		return Protocol.Hash(ms.ToArray());
	}

	public static void WriteOps(BinaryWriter w, IReadOnlyList<RunOp> ops)
	{
		if (ops.Count > MaxOps) throw new InvalidDataException("run ops");
		w.Write((ushort)ops.Count);
		foreach (RunOp op in ops)
			op.Write(w);
	}

	public static List<RunOp> ReadOps(BinaryReader r)
	{
		int n = r.ReadUInt16();
		if (n > MaxOps) throw new InvalidDataException("run ops");
		var ops = new List<RunOp>(n);
		for (int i = 0; i < n; i++)
			ops.Add(RunOp.Read(r));
		return ops;
	}

	/// <summary>
	/// Changes in batches that each fit a link message (<see cref="ServerLink.MaxBody"/>, after the count), in order: at
	/// most half of <see cref="MaxOps"/> each, cut by their encoded bytes (a global alone can be over 2 KB).
	/// </summary>
	public static IEnumerable<List<RunOp>> Batches(List<RunOp> ops)
	{
		const int room = ServerLink.MaxBody - sizeof(ushort);
		var batch = new List<RunOp>();
		int bytes = 0;
		foreach (RunOp op in ops) {
			int size = op.Size;
			if (batch.Count > 0 && (batch.Count == MaxOps / 2 || bytes + size > room)) {
				yield return batch;
				batch = new List<RunOp>();
				bytes = 0;
			}
			batch.Add(op);
			bytes += size;
		}
		if (batch.Count > 0)
			yield return batch;
	}
}

/// <summary>
/// A sub-world's copy of the run (MP S5). Its own changes since the last look go to the coordinator; the coordinator's
/// changes come back in its order. Changes of its own not sent yet stay on top of what arrives, and are sent next.
/// </summary>
public sealed class RunMirror
{
	private RunState _shadow;
	public bool Ready => _shadow != null;
	public RunState Shadow => _shadow;

	public void Forget() => _shadow = null;

	/// <summary>This world's changes since the last call (none the first time: what it holds came from the coordinator).</summary>
	public List<RunOp> Outgoing(RunState live)
	{
		if (_shadow == null) {
			_shadow = live.Clone();
			return new List<RunOp>();
		}
		var ops = RunState.Diff(_shadow, live, request: true);
		foreach (RunOp op in ops)
			_shadow.Apply(op);
		return ops;
	}

	/// <summary>The coordinator's changes, applied to this world's live state.</summary>
	public void Incoming(RunState live, IReadOnlyList<RunOp> ops)
	{
		List<RunOp> local = _shadow == null ? new List<RunOp>() : RunState.Diff(_shadow, live, request: true);
		_shadow ??= live.Clone();
		foreach (RunOp op in ops) {
			live.Apply(op);
			_shadow.Apply(op);
		}
		bool reset = ops.Any(incoming => incoming.Kind == RunOpKind.Reset);
		foreach (RunOp op in local) {
			// Only totals/reset replaced an additive local value. An unrelated ordinal reply leaves it in live already.
			if (op.Kind == RunOpKind.Stat && !reset && !ops.Any(incoming => incoming.Kind == RunOpKind.StatTotal && incoming.Key == op.Key))
				continue;
			if (op.Kind == RunOpKind.Kills && !reset && !ops.Any(incoming => incoming.Kind == RunOpKind.KillsTotal))
				continue;
			live.Apply(op);
		}
	}
}

/// <summary>The coordinator's side: sub-worlds' requests change the live run; its own changes go to every sub-world.</summary>
public sealed class RunAuthority
{
	private RunState _shadow;

	public void Forget() => _shadow = null;

	/// <summary>Applies what a sub-world asks for; anything not a sub-world's to ask is refused.</summary>
	public static int Request(RunState live, IReadOnlyList<RunOp> ops, List<RunOp> replies = null)
	{
		int refused = 0;
		foreach (RunOp op in ops) {
			if (op.Requestable) {
				live.Apply(op);
				// A positive ticket asks for this increment's ordinal, before the next request is applied.
				if (op.Kind == RunOpKind.Stat && op.A > 0)
					replies?.Add(new(RunOpKind.StatTotal, A: op.A, Key: op.Key, N: live.Stats[op.Key]));
			}
			else
				refused++;
		}
		return refused;
	}

	/// <summary>The run's changes since the last call, for every sub-world.</summary>
	public List<RunOp> Broadcast(RunState live)
	{
		if (_shadow == null) {
			_shadow = live.Clone();
			return new List<RunOp>();
		}
		var ops = RunState.Diff(_shadow, live, request: false);
		foreach (RunOp op in ops)
			_shadow.Apply(op);
		return ops;
	}
}
