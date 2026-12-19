using System;
using System.Collections.Generic;
using System.Numerics;

namespace NoitaWorld.Core.Physics;

/// <summary>
/// Resumable four-neighbour search from native. The caller supplies the path grid and task-specific pass/accept
/// rules. Walking, jumping and job scheduling are separate.
/// </summary>
public sealed class FlyingPathSearch : IPathSearch
{
	public readonly record struct Point(int X, int Y)
	{
		public static Point FromPixel(int x, int y) => new(x & ~3, y & ~3);
		public int Manhattan(Point other) => Math.Abs(X - other.X) + Math.Abs(Y - other.Y);
	}
	private struct Node
	{
		public Point Point;
		public int Parent;
		public float Cost;
		public Vector2 Jump;
		public bool Open, Closed;
	}
	private readonly record struct Entry(int NodeIndex, int Depth, float Priority);
	private Node[] _nodePool;
	private int _nodeCount;
	private Dictionary<Point, int> _nodes;
	private readonly Point _start;
	private readonly List<Entry> _heap = new();
	private readonly Func<Point, Point, bool> _pass;
	private readonly Func<Point, bool> _accept;
	private readonly Func<Point, float> _cost;
	private readonly Func<Point, bool> _expand;
	private readonly Func<Point, float> _edgeCost;
	private readonly Func<Point, Point, bool> _traverse;
	private readonly Point? _goal;
	private readonly int _depth;
	private readonly PathJumpPlanner _jumps;
	public bool Finished { get; private set; }
	/// <summary>The native pass charges only expanded, nonterminal nodes; depth-pruned and goal nodes are free.</summary>
	public int NativeIterations { get; private set; }
	public IReadOnlyList<Point> Path { get; private set; } = Array.Empty<Point>();
	public IReadOnlyList<Vector2> JumpVelocities { get; private set; } = Array.Empty<Vector2>();

	public FlyingPathSearch(Point start, Point? goal, int depth, Func<Point, Point, bool> pass,
		Func<Point, bool> accept, Func<Point, float> cost, Func<Point, bool> expand = null, Func<Point, float> edgeCost = null,
		Func<Point, Point, bool> traverse = null, PathJumpPlanner jumps = null)
	{
		_start = start;
		_jumps = jumps;
		_traverse = traverse;
		_pass = pass; _accept = accept; _cost = cost; _expand = expand; _edgeCost = edgeCost; _goal = goal; _depth = depth;
		_nodePool = new Node[64];
		_nodes = new Dictionary<Point, int>(64);
		int rootIdx = GetIndex(start);
		float rootCost = cost(start) + 10;
		_nodePool[rootIdx].Cost = rootCost;
		_nodePool[rootIdx].Open = true;
		Push(new(rootIdx, 0, rootCost + Heuristic(start)));
	}
	/// <summary>The native pass only clears the first mode's visited flags when can_walk is enabled. A
	/// dive/surface-only ground pass retains them when it falls back to flight or jumping.</summary>
	internal void ContinueFrom(FlyingPathSearch previous)
	{
		_nodePool = previous._nodePool;
		_nodeCount = previous._nodeCount;
		_nodes = previous._nodes;
		_heap.Clear();
		int rootIdx = GetIndex(_start);
		float rootCost = _cost(_start) + 10;
		ref Node root = ref _nodePool[rootIdx];
		root.Parent = -1;
		root.Cost = rootCost;
		root.Open = true;
		Push(new(rootIdx, 0, rootCost + Heuristic(_start)));
	}
	public void BeginWorkerBatch() => _jumps?.BeginWorkerBatch();
	public bool AdvanceWorker(int sharedIterations) { AdvanceCore(1); return true; }

	/// <summary>Advance at most this many popped nodes; the frontier survives between calls.</summary>
	public int Advance(int budget, Action<Point> expanded = null)
	{
		BeginWorkerBatch(); return AdvanceCore(budget, expanded);
	}
	private int AdvanceCore(int budget, Action<Point> expanded = null)
	{
		int used = 0;
		while (!Finished && _heap.Count > 0 && used < budget) {
			Entry entry = Pop();
			int nodeIdx = entry.NodeIndex;
			Point p = _nodePool[nodeIdx].Point;
			used++;
			if (_goal == p) { Complete(nodeIdx); break; }
			_nodePool[nodeIdx].Open = false;
			if (entry.Depth > _depth) continue;
			_nodePool[nodeIdx].Closed = true;
			expanded?.Invoke(p);
			int parentIdx = _nodePool[nodeIdx].Parent;
			Point? parentPt = parentIdx >= 0 ? _nodePool[parentIdx].Point : null;
			if (_jumps != null) foreach (var jump in _jumps.From(p, parentPt, entry.Depth))
				if (Visit(jump.Landing, jump.Samples * 10000f, jump.Velocity)) break;
			if (Finished) break;
			if (Visit(new(p.X - 4, p.Y)) || Visit(new(p.X, p.Y + 4)) ||
				Visit(new(p.X, p.Y - 4)) || Visit(new(p.X + 4, p.Y))) break;
			NativeIterations++;

			bool Visit(Point point, float jumpCost = 0, Vector2 jumpVelocity = default) {
				int nextIdx = GetIndex(point);
				if (_nodePool[nextIdx].Closed) return false;
				if (!_pass(p, point)) { _nodePool[nextIdx].Closed = true; return false; }
				// The native pass returns a no-goal terminal before writing the jump flag and velocity.
				if (_goal == null && _accept(point)) { _nodePool[nextIdx].Parent = nodeIdx; Complete(nextIdx); return true; }
				// The native pass checks a no-goal terminal before rejecting a solid traversal node.
				if (_expand != null && !_expand(point)) return false;
				if (_traverse != null && !_traverse(p, point)) return false;
				float cost = _nodePool[nodeIdx].Cost + _cost(point) + (_edgeCost?.Invoke(point) ?? 0) + 10 + jumpCost;
				ref Node next = ref _nodePool[nextIdx];
				if (!next.Open) {
					next.Parent = nodeIdx; next.Cost = cost; next.Open = true; next.Jump = jumpVelocity;
					Push(new(nextIdx, entry.Depth + 1, cost + Heuristic(point)));
				}
				else if (cost < next.Cost) {
					// Native updates the node and parent, but retains the priority copied into its heap entry.
					next.Parent = nodeIdx; next.Cost = cost; next.Jump = jumpVelocity;
				}
				return false;
			}
		}
		if (_heap.Count == 0) Finished = true;
		return used;
	}

	private float Heuristic(Point point) => _goal is { } goal ? point.Manhattan(goal) * 10 : 1;
	private int GetIndex(Point point)
	{
		if (!_nodes.TryGetValue(point, out int idx)) {
			idx = _nodeCount++;
			if (idx == _nodePool.Length)
				Array.Resize(ref _nodePool, _nodePool.Length * 2);
			_nodePool[idx] = new Node { Point = point, Parent = -1 };
			_nodes.Add(point, idx);
		}
		return idx;
	}
	private void Complete(int nodeIdx)
	{
		var path = new List<Point>();
		var jumps = new List<Vector2>();
		for (int cur = nodeIdx; cur >= 0; cur = _nodePool[cur].Parent) {
			path.Add(_nodePool[cur].Point);
			jumps.Add(_nodePool[cur].Jump);
		}
		path.Reverse(); jumps.Reverse(); Path = path; JumpVelocities = jumps; Finished = true;
	}

	// Native binary heap: equal priorities stay put on insertion, but the right child wins ties on removal.
	// PriorityQueue's quaternary heap differs.
	private void Push(Entry entry) { _heap.Add(entry); Up(_heap.Count - 1, entry); }
	private void Up(int index, Entry entry)
	{
		while (index > 0) {
			int parent = (index - 1) / 2;
			if (_heap[parent].Priority <= entry.Priority) break;
			_heap[index] = _heap[parent]; index = parent;
		}
		_heap[index] = entry;
	}
	private Entry Pop()
	{
		Entry result = _heap[0], last = _heap[^1];
		_heap.RemoveAt(_heap.Count - 1);
		if (_heap.Count == 0) return result;
		int index = 0, right = 2;
		while (right < _heap.Count) {
			int child = _heap[right].Priority > _heap[right - 1].Priority ? right - 1 : right;
			_heap[index] = _heap[child]; index = child; right = index * 2 + 2;
		}
		if (right == _heap.Count) { _heap[index] = _heap[right - 1]; index = right - 1; }
		Up(index, last);
		return result;
	}

	/// <summary>Native Noita's static node cost; clearance is the grid's stored byte below the node.</summary>
	public static float NodeCost(float flyingCost, byte belowClearance, bool solid, bool solidBelow,
		bool dangerBelow, bool solidAbove, bool solidLeft, bool solidRight)
	{
		float distance = 6 - belowClearance;
		float cost = solid ? 5000 : solidBelow ? 1000 : distance * flyingCost * distance;
		if (dangerBelow) cost += 50000;
		if (solidAbove) cost += 1000;
		if (solidLeft) cost += 1000;
		if (solidRight) cost += 1000;
		return cost;
	}

	/// <summary>
	/// Native Noita's seven-by-seven solid-node mask, verified by an isolated4px obstacle. Offsets are in path nodes.
	/// A missing chunk is solid to this calculation.
	/// </summary>
	public static byte Clearance(Func<int, int, bool> solid)
	{
		byte clearance = 5;
		for (int y = -3; y <= 3; y++) for (int x = -3; x <= 3; x++) {
			int a = Math.Abs(x), b = Math.Abs(y);
			if (a == 3 && b == 3 || !solid(x, y)) continue;
			int far = Math.Max(a, b), near = Math.Min(a, b);
			byte value = far <= 1 ? (byte)0 : far == 2 ? (byte)(near == 2 ? 2 : 1) : (byte)(near == 2 ? 3 : 2);
			if (value < clearance) clearance = value;
		}
		return clearance;
	}
}
