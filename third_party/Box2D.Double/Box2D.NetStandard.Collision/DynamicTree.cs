using System;
using System.Collections.Generic;
using System.Diagnostics;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Common;

namespace Box2D.NetStandard.Collision;

internal interface IDynamicTreeQueryCallback
{
	bool QueryCallback(int proxyId);
}

internal sealed class DynamicTree
{
	private struct Node
	{
		public AABB Aabb;

		public int Parent;

		public int Child1;

		public int Child2;

		public object UserData;

		public int Height;

		public bool Moved;

		public bool HasDynamic;

		public bool IsLeaf
		{
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			get
			{
				return Child2 == -1;
			}
		}

		public bool IsFree
		{
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			get
			{
				return Height == -1;
			}
		}

		public override string ToString()
		{
			return "Parent: " + ((Parent == -1) ? "None" : Parent.ToString()) + ", " + ((!IsLeaf) ? (IsFree ? "Free" : $"Branch at height {Height}, children: {Child1} and {Child2}") : ((Height == 0) ? $"Leaf: {UserData}" : $"Leaf (invalid height of {Height}): {UserData}"));
		}
	}

	private const int ProxyFree = -1;

	private Node[] _nodes;

	private int _root;

	private int _freeNodes;

	private int _nodeCount;

	private const double AABBExtendSize = 1f / 32f;

	private const double AABBMultiplier = 2f;

	public int Capacity => _nodes.Length;

	public int Height
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			if (_root != -1)
			{
				return _nodes[_root].Height;
			}
			return 0;
		}
	}

	public int NodeCount => _nodeCount;

	public int MaxBalance
	{
		[MethodImpl(MethodImplOptions.NoInlining)]
		get
		{
			int num = 0;
			for (int i = 0; i < Capacity; i++)
			{
				ref Node reference = ref _nodes[i];
				if (reference.Height > 1)
				{
					ref Node reference2 = ref _nodes[reference.Child1];
					int val = System.Math.Abs(_nodes[reference.Child2].Height - reference2.Height);
					num = System.Math.Max(num, val);
				}
			}
			return num;
		}
	}

	public double AreaRatio
	{
		[MethodImpl(MethodImplOptions.NoInlining)]
		get
		{
			if (_root == -1)
			{
				return 0f;
			}
			double perimeter = _nodes[_root].Aabb.GetPerimeter();
			double num = 0f;
			for (int i = 0; i < Capacity; i++)
			{
				ref Node reference = ref _nodes[i];
				if (reference.Height >= 0)
				{
					num += reference.Aabb.GetPerimeter();
				}
			}
			return num / perimeter;
		}
	}

	private IEnumerable<(int, Node)> DebugAllocatedNodesEnumerable
	{
		get
		{
			for (int i = 0; i < _nodes.Length; i++)
			{
				Node item = _nodes[i];
				if (!item.IsFree)
				{
					yield return (i, item);
				}
			}
		}
	}

	[DebuggerBrowsable(DebuggerBrowsableState.RootHidden)]
	private (int, Node)[] DebugAllocatedNodes
	{
		get
		{
			(int, Node)[] array = new(int, Node)[NodeCount];
			int num = 0;
			foreach (var item in DebugAllocatedNodesEnumerable)
			{
				array[num++] = item;
			}
			return array;
		}
	}

	private static int GrowthFunc(int x)
	{
		return x * 2;
	}

	public DynamicTree()
	{
		_root = -1;
		_nodes = new Node[256];
		ref Node reference = ref _nodes[0];
		int num = Capacity - 1;
		int num2 = 0;
		while (num2 < num)
		{
			reference.Parent = num2 + 1;
			reference.Height = -1;
			num2++;
			reference = ref _nodes[num2];
		}
		ref Node reference2 = ref _nodes[^1];
		reference2.Parent = -1;
		reference2.Height = -1;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private ref Node AllocateNode(out int proxy)
	{
		if (_freeNodes == -1)
		{
			Expand();
		}
		int freeNodes = _freeNodes;
		ref Node reference = ref _nodes[freeNodes];
		_freeNodes = reference.Parent;
		reference.Parent = -1;
		reference.Child1 = -1;
		reference.Child2 = -1;
		reference.Height = 0;
		reference.HasDynamic = false;
		_nodeCount++;
		proxy = freeNodes;
		return ref reference;
		void Expand()
		{
			int num = GrowthFunc(Capacity);
			if (num <= Capacity)
			{
				throw new InvalidOperationException("Growth function returned invalid new capacity, must be greater than current capacity.");
			}
			Node[] nodes = _nodes;
			_nodes = new Node[num];
			Array.Copy(nodes, _nodes, _nodeCount);
			int num2 = _nodes.Length - 1;
			ref Node reference2 = ref _nodes[_nodeCount];
			int num3 = _nodeCount;
			while (num3 < num2)
			{
				reference2.Parent = num3 + 1;
				reference2.Height = -1;
				num3++;
				reference2 = ref _nodes[num3];
			}
			ref Node reference3 = ref _nodes[num2];
			reference3.Parent = -1;
			reference3.Height = -1;
			_freeNodes = _nodeCount;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void FreeNode(int proxy)
	{
		ref Node reference = ref _nodes[proxy];
		reference.Parent = _freeNodes;
		reference.Height = -1;
		reference.HasDynamic = false;
		reference.UserData = null;
		_freeNodes = proxy;
		_nodeCount--;
	}

	public int CreateProxy(in AABB aabb, object userData) => CreateProxy(in aabb, userData, isDynamic: true);

	public int CreateProxy(in AABB aabb, object userData, bool isDynamic)
	{
		int proxy;
		ref Node reference = ref AllocateNode(out proxy);
		reference.Aabb = aabb.Enlarged(1f / 32f);
		reference.Height = 0;
		reference.Moved = true;
		reference.HasDynamic = isDynamic;
		reference.UserData = userData;
		InsertLeaf(proxy);
		return proxy;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool IsDynamic(int proxy)
	{
		return _nodes[proxy].HasDynamic;
	}

	public void SetDynamic(int proxy, bool isDynamic)
	{
		ref Node leaf = ref _nodes[proxy];
		if (leaf.HasDynamic == isDynamic)
		{
			return;
		}
		leaf.HasDynamic = isDynamic;
		int p = leaf.Parent;
		while (p != -1)
		{
			ref Node node = ref _nodes[p];
			bool hasDynamic = _nodes[node.Child1].HasDynamic || _nodes[node.Child2].HasDynamic;
			if (node.HasDynamic == hasDynamic)
			{
				break;
			}
			node.HasDynamic = hasDynamic;
			p = node.Parent;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void DestroyProxy(int proxy)
	{
		RemoveLeaf(proxy);
		FreeNode(proxy);
	}

	public bool MoveProxy(int proxy, in AABB aabb, Vector2d displacement)
	{
		ref Node reference = ref _nodes[proxy];
		Vector2d vector = new Vector2d(1f / 32f, 1f / 32f);
		AABB aABB = aabb.Enlarged(1f / 32f);
		Vector2d vector2 = displacement * 2f;
		double num = aABB.lowerBound.X;
		double num2 = aABB.lowerBound.Y;
		double num3 = aABB.upperBound.X;
		double num4 = aABB.upperBound.Y;
		if (vector2.X < 0f)
		{
			num += vector2.X;
		}
		else
		{
			num3 += vector2.X;
		}
		if (vector2.Y < 0f)
		{
			num2 += vector2.Y;
		}
		else
		{
			num4 += vector2.Y;
		}
		aABB = new AABB(new Vector2d(num, num2), new Vector2d(num3, num4));
		ref AABB aabb2 = ref reference.Aabb;
		if (aabb2.Contains(in aabb))
		{
			Vector2d vector3 = new Vector2d(4f, 4f) * vector;
			if (new AABB(aABB.lowerBound - vector3, aABB.upperBound + vector3).Contains(in aabb2))
			{
				return false;
			}
		}
		RemoveLeaf(proxy);
		reference.Aabb = aABB;
		InsertLeaf(proxy);
		reference.Moved = true;
		return true;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public object GetUserData(int proxy)
	{
		return _nodes[proxy].UserData;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool WasMoved(int proxy)
	{
		return _nodes[proxy].Moved;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void ClearMoved(int proxy)
	{
		_nodes[proxy].Moved = false;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public AABB GetFatAABB(int proxy)
	{
		return _nodes[proxy].Aabb;
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private void RemoveLeaf(int leaf)
	{
		if (leaf == _root)
		{
			_root = -1;
			return;
		}
		int parent = _nodes[leaf].Parent;
		ref Node reference = ref _nodes[parent];
		int parent2 = reference.Parent;
		int num = ((reference.Child1 == leaf) ? reference.Child2 : reference.Child1);
		ref Node reference2 = ref _nodes[num];
		if (parent2 != -1)
		{
			ref Node reference3 = ref _nodes[parent2];
			if (reference3.Child1 == parent)
			{
				reference3.Child1 = num;
			}
			else
			{
				reference3.Child2 = num;
			}
			reference2.Parent = parent2;
			FreeNode(parent);
			Balance(parent2);
		}
		else
		{
			_root = num;
			reference2.Parent = -1;
			FreeNode(parent);
		}
	}

	private void InsertLeaf(int leaf)
	{
		if (_root == -1)
		{
			_root = leaf;
			_nodes[_root].Parent = -1;
			return;
		}
		ref AABB aabb = ref _nodes[leaf].Aabb;
		int num = _root;
		while (true)
		{
			ref Node reference = ref _nodes[num];
			if (reference.IsLeaf)
			{
				break;
			}
			int child = reference.Child1;
			int child2 = reference.Child2;
			ref Node node = ref _nodes[child];
			ref Node node2 = ref _nodes[child2];
			ref AABB aabb2 = ref reference.Aabb;
			double perimeter = aabb2.GetPerimeter();
			AABB aABB = default(AABB);
			double perimeter2 = AABB.Combine(in aabb2, in aabb).GetPerimeter();
			double num2 = 2f * perimeter2;
			double num3 = 2f * (perimeter2 - perimeter);
			double num4 = EstimateCost(in aabb, in node) + num3;
			double num5 = EstimateCost(in aabb, in node2) + num3;
			if (num2 < num4 && num2 < num5)
			{
				break;
			}
			num = ((num4 < num5) ? child : child2);
		}
		int num6 = num;
		int proxy;
		ref Node reference2 = ref AllocateNode(out proxy);
		ref Node reference3 = ref _nodes[num6];
		int num7 = (reference2.Parent = reference3.Parent);
		reference2.Aabb = AABB.Combine(in aabb, in reference3.Aabb);
		reference2.Height = 1 + reference3.Height;
		ref Node reference4 = ref _nodes[leaf];
		reference2.HasDynamic = reference3.HasDynamic || reference4.HasDynamic;
		if (num7 != -1)
		{
			ref Node reference5 = ref _nodes[num7];
			if (reference5.Child1 == num6)
			{
				reference5.Child1 = proxy;
			}
			else
			{
				reference5.Child2 = proxy;
			}
			reference2.Child1 = num6;
			reference2.Child2 = leaf;
			reference3.Parent = proxy;
			reference4.Parent = proxy;
		}
		else
		{
			reference2.Child1 = num6;
			reference2.Child2 = leaf;
			reference3.Parent = proxy;
			reference4.Parent = proxy;
			_root = proxy;
		}
		Balance(reference4.Parent);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static double EstimateCost(in AABB baseAabb, in Node node)
	{
		double num = AABB.Combine(in baseAabb, in node.Aabb).GetPerimeter();
		if (!node.IsLeaf)
		{
			num -= node.Aabb.GetPerimeter();
		}
		return num;
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private void Balance(int index)
	{
		while (index != -1)
		{
			index = BalanceStep(index);
			ref Node reference = ref _nodes[index];
			int child = reference.Child1;
			int child2 = reference.Child2;
			ref Node reference2 = ref _nodes[child];
			ref Node reference3 = ref _nodes[child2];
			reference.Height = System.Math.Max(reference2.Height, reference3.Height) + 1;
			reference.Aabb = AABB.Combine(in reference2.Aabb, in reference3.Aabb);
			reference.HasDynamic = reference2.HasDynamic || reference3.HasDynamic;
			index = reference.Parent;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private int BalanceStep(int iA)
	{
		ref Node reference = ref _nodes[iA];
		if (reference.IsLeaf || reference.Height < 2)
		{
			return iA;
		}
		int child = reference.Child1;
		int child2 = reference.Child2;
		ref Node reference2 = ref _nodes[child];
		ref Node reference3 = ref _nodes[child2];
		int num = reference3.Height - reference2.Height;
		if (num > 1)
		{
			int child3 = reference3.Child1;
			int child4 = reference3.Child2;
			ref Node reference4 = ref _nodes[child3];
			ref Node reference5 = ref _nodes[child4];
			reference3.Child1 = iA;
			reference3.Parent = reference.Parent;
			reference.Parent = child2;
			if (reference3.Parent == -1)
			{
				_root = child2;
			}
			else
			{
				ref Node reference6 = ref _nodes[reference3.Parent];
				if (reference6.Child1 == iA)
				{
					reference6.Child1 = child2;
				}
				else
				{
					reference6.Child2 = child2;
				}
			}
			if (reference4.Height > reference5.Height)
			{
				reference3.Child2 = child3;
				reference.Child2 = child4;
				reference5.Parent = iA;
				reference.Aabb = AABB.Combine(in reference2.Aabb, in reference5.Aabb);
				reference3.Aabb = AABB.Combine(in reference.Aabb, in reference4.Aabb);
				reference.Height = System.Math.Max(reference2.Height, reference5.Height) + 1;
				reference3.Height = System.Math.Max(reference.Height, reference4.Height) + 1;
				reference.HasDynamic = reference2.HasDynamic || reference5.HasDynamic;
				reference3.HasDynamic = reference.HasDynamic || reference4.HasDynamic;
			}
			else
			{
				reference3.Child2 = child4;
				reference.Child2 = child3;
				reference4.Parent = iA;
				reference.Aabb = AABB.Combine(in reference2.Aabb, in reference4.Aabb);
				reference3.Aabb = AABB.Combine(in reference.Aabb, in reference5.Aabb);
				reference.Height = System.Math.Max(reference2.Height, reference4.Height) + 1;
				reference3.Height = System.Math.Max(reference.Height, reference5.Height) + 1;
				reference.HasDynamic = reference2.HasDynamic || reference4.HasDynamic;
				reference3.HasDynamic = reference.HasDynamic || reference5.HasDynamic;
			}
			return child2;
		}
		if (num < -1)
		{
			int child5 = reference2.Child1;
			int child6 = reference2.Child2;
			ref Node reference7 = ref _nodes[child5];
			ref Node reference8 = ref _nodes[child6];
			reference2.Child1 = iA;
			reference2.Parent = reference.Parent;
			reference.Parent = child;
			if (reference2.Parent == -1)
			{
				_root = child;
			}
			else
			{
				ref Node reference9 = ref _nodes[reference2.Parent];
				if (reference9.Child1 == iA)
				{
					reference9.Child1 = child;
				}
				else
				{
					reference9.Child2 = child;
				}
			}
			if (reference7.Height > reference8.Height)
			{
				reference2.Child2 = child5;
				reference.Child1 = child6;
				reference8.Parent = iA;
				reference.Aabb = AABB.Combine(in reference3.Aabb, in reference8.Aabb);
				reference2.Aabb = AABB.Combine(in reference.Aabb, in reference7.Aabb);
				reference.Height = System.Math.Max(reference3.Height, reference8.Height) + 1;
				reference2.Height = System.Math.Max(reference.Height, reference7.Height) + 1;
				reference.HasDynamic = reference3.HasDynamic || reference8.HasDynamic;
				reference2.HasDynamic = reference.HasDynamic || reference7.HasDynamic;
			}
			else
			{
				reference2.Child2 = child6;
				reference.Child1 = child5;
				reference7.Parent = iA;
				reference.Aabb = AABB.Combine(in reference3.Aabb, in reference7.Aabb);
				reference2.Aabb = AABB.Combine(in reference.Aabb, in reference8.Aabb);
				reference.Height = System.Math.Max(reference3.Height, reference7.Height) + 1;
				reference2.Height = System.Math.Max(reference.Height, reference8.Height) + 1;
				reference.HasDynamic = reference3.HasDynamic || reference7.HasDynamic;
				reference2.HasDynamic = reference.HasDynamic || reference8.HasDynamic;
			}
			return child;
		}
		return iA;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private int ComputeHeight()
	{
		return ComputeHeight(_root);
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private int ComputeHeight(int proxy)
	{
		ref Node reference = ref _nodes[proxy];
		if (reference.IsLeaf)
		{
			return 0;
		}
		return System.Math.Max(ComputeHeight(reference.Child1), ComputeHeight(reference.Child2)) + 1;
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	public void RebuildBottomUp(int free = 0)
	{
		int[] array = new int[NodeCount + free];
		int num = 0;
		for (int i = 0; i < Capacity; i++)
		{
			ref Node reference = ref _nodes[i];
			if (reference.Height >= 0)
			{
				int num2 = i;
				if (reference.IsLeaf)
				{
					reference.Parent = -1;
					array[num++] = num2;
				}
				else
				{
					FreeNode(num2);
				}
			}
		}
		while (num > 1)
		{
			double num3 = double.MaxValue;
			int num4 = -1;
			int num5 = -1;
			for (int j = 0; j < num; j++)
			{
				ref AABB aabb = ref _nodes[array[j]].Aabb;
				for (int k = j + 1; k < num; k++)
				{
					double perimeter = AABB.Combine(in aabb, in _nodes[array[k]].Aabb).GetPerimeter();
					if (!(perimeter >= num3))
					{
						num4 = j;
						num5 = k;
						num3 = perimeter;
					}
				}
			}
			int num6 = array[num4];
			int num7 = array[num5];
			int proxy;
			ref Node reference2 = ref AllocateNode(out proxy);
			ref Node reference3 = ref _nodes[num6];
			ref Node reference4 = ref _nodes[num7];
			reference2.Child1 = num6;
			reference2.Child2 = num7;
			reference2.Height = System.Math.Max(reference3.Height, reference4.Height) + 1;
			reference2.Aabb = AABB.Combine(in reference3.Aabb, in reference4.Aabb);
			reference2.HasDynamic = reference3.HasDynamic || reference4.HasDynamic;
			reference2.Parent = -1;
			reference3.Parent = proxy;
			reference4.Parent = proxy;
			array[num5] = array[num - 1];
			array[num4] = proxy;
			num--;
		}
		_root = array[0];
	}

	public void ShiftOrigin(in Vector2d newOrigin)
	{
		for (int i = 0; i < _nodes.Length; i++)
		{
			ref Node reference = ref _nodes[i];
			Vector2d lowerBound = reference.Aabb.lowerBound;
			reference.Aabb = new AABB(upperBound: reference.Aabb.upperBound - newOrigin, lowerBound: lowerBound - newOrigin);
		}
	}

	internal void Query<TCallback>(ref TCallback queryCallback, in AABB aabb, bool dynamicOnly = false) where TCallback : struct, IDynamicTreeQueryCallback
	{
		if (_root == -1 || (dynamicOnly && !_nodes[_root].HasDynamic))
		{
			return;
		}
		Span<int> stackSpace = stackalloc int[256];
		GrowableStack<int> growableStack = new GrowableStack<int>(stackSpace);
		try
		{
			growableStack.Push(in _root);
			while (growableStack._count != 0)
			{
				int num = growableStack.Pop();
				if (num == -1)
				{
					continue;
				}
				ref Node node = ref _nodes[num];
				if ((dynamicOnly && !node.HasDynamic) || !node.Aabb.Intersects(in aabb))
				{
					continue;
				}
				if (node.IsLeaf)
				{
					if (!queryCallback.QueryCallback(num))
					{
						break;
					}
				}
				else
				{
					growableStack.Push(in node.Child1);
					growableStack.Push(in node.Child2);
				}
			}
		}
		finally
		{
			growableStack.Dispose();
		}
	}

	public void Query(Func<int, bool> queryCallback, in AABB aabb)
	{
		Span<int> stackSpace = stackalloc int[256];
		GrowableStack<int> growableStack = new GrowableStack<int>(stackSpace);
		try
		{
			growableStack.Push(in _root);
			while (growableStack._count != 0)
			{
				int num = growableStack.Pop();
				if (num == -1)
				{
					continue;
				}
				Node node = _nodes[num];
				if (!node.Aabb.Intersects(in aabb))
				{
					continue;
				}
				if (node.IsLeaf)
				{
					if (!queryCallback(num))
					{
						break;
					}
				}
				else
				{
					growableStack.Push(in node.Child1);
					growableStack.Push(in node.Child2);
				}
			}
		}
		finally
		{
			growableStack.Dispose();
		}
	}

	public void RayCast(Func<RayCastInput, int, double> RayCastCallback, in RayCastInput input)
	{
		Vector2d p = input.p1;
		Vector2d p2 = input.p2;
		Vector2d value = p2 - p;
		value = Vector2d.Normalize(value);
		Vector2d vector = Vectex.Cross(1f, value);
		Vector2d value2 = Vector2d.Abs(vector);
		double maxFraction = input.maxFraction;
		Vector2d value3 = p + maxFraction * (p2 - p);
		AABB other = default(AABB);
		other.lowerBound = Vector2d.Min(p, value3);
		other.upperBound = Vector2d.Max(p, value3);
		Span<int> stackSpace = stackalloc int[256];
		GrowableStack<int> growableStack = new GrowableStack<int>(stackSpace);
		try
		{
			growableStack.Push(in _root);
			while (growableStack._count != 0)
			{
				int num = growableStack.Pop();
				if (num == -1)
				{
					continue;
				}
				Node node = _nodes[num];
				if (!node.Aabb.Intersects(in other))
				{
					continue;
				}
				Vector2d center = node.Aabb.GetCenter();
				Vector2d extents = node.Aabb.GetExtents();
				if (System.Math.Abs(Vector2d.Dot(vector, p - center)) - Vector2d.Dot(value2, extents) > 0f)
				{
					continue;
				}
				if (node.IsLeaf)
				{
					RayCastInput arg = input;
					double num2 = RayCastCallback(arg, num);
					if (num2 == 0f)
					{
						break;
					}
					if (num2 > 0f)
					{
						maxFraction = num2;
						Vector2d value4 = p + (p2 - p) * maxFraction;
						other = new AABB(Vector2d.Min(p, value4), Vector2d.Max(p, value4));
					}
				}
				else
				{
					growableStack.Push(in node.Child1);
					growableStack.Push(in node.Child2);
				}
			}
		}
		finally
		{
			growableStack.Dispose();
		}
	}

	[Conditional("DEBUG")]
	private void Validate()
	{
		int num = 0;
		int num2 = _freeNodes;
		while (num2 != -1)
		{
			num2 = _nodes[num2].Parent;
			num++;
		}
	}

	[Conditional("DEBUG")]
	private void Validate(int proxy)
	{
		if (proxy != -1)
		{
			ref Node reference = ref _nodes[proxy];
			_ = _root;
			int child = reference.Child1;
			int child2 = reference.Child2;
			if (!reference.IsLeaf)
			{
				ref Node reference2 = ref _nodes[child];
				ref Node reference3 = ref _nodes[child2];
				int height = reference2.Height;
				int height2 = reference3.Height;
				System.Math.Max(height, height2);
			}
		}
	}

	[Conditional("DEBUG_DYNAMIC_TREE")]
	private void ValidateHeight(int proxy)
	{
		if (proxy != -1)
		{
			ref Node reference = ref _nodes[proxy];
			if (!reference.IsLeaf)
			{
				int child = reference.Child1;
				int child2 = reference.Child2;
				ref Node reference2 = ref _nodes[child];
				ref Node reference3 = ref _nodes[child2];
				int height = reference2.Height;
				int height2 = reference3.Height;
				System.Math.Max(height, height2);
			}
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	[Conditional("DEBUG")]
	[DebuggerNonUserCode]
	[DebuggerHidden]
	[DebuggerStepThrough]
	public static void Assert(bool assertion, [CallerMemberName] string? member = null, [CallerFilePath] string? file = null, [CallerLineNumber] int line = 0)
	{
		if (assertion)
		{
			return;
		}
		string message = $"Assertion failure in {member} ({file}:{line})";
		Debugger.Break();
		throw new InvalidOperationException(message);
	}
}
