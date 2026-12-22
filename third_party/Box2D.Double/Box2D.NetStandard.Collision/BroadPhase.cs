using System;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;

namespace Box2D.NetStandard.Collision;

internal class BroadPhase
{
	private struct PairQueryCallback : IDynamicTreeQueryCallback
	{
		internal BroadPhase Owner;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public bool QueryCallback(int proxyId) => Owner.QueryCallback(proxyId);
	}

	private readonly DynamicTree m_tree;

	private int[] m_moveBuffer;

	private bool[] m_inMoveBuffer;

	private int m_moveCapacity;

	private int m_moveCount;

	private Pair[] m_pairBuffer;

	private int m_pairCapacity;

	private int m_pairCount;

	private int m_proxyCount;

	private int m_queryProxyId;

	public BroadPhase()
	{
		m_proxyCount = 0;
		m_pairCapacity = 16;
		m_pairCount = 0;
		m_pairBuffer = new Pair[m_pairCapacity];
		m_moveCapacity = 16;
		m_moveCount = 0;
		m_moveBuffer = new int[m_moveCapacity];
		m_inMoveBuffer = new bool[64];
		m_tree = new DynamicTree();
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal object GetUserData(int proxyId)
	{
		return m_tree.GetUserData(proxyId);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool TestOverlap(int proxyIdA, int proxyIdB)
	{
		return Collision.TestOverlap(m_tree.GetFatAABB(proxyIdA), m_tree.GetFatAABB(proxyIdB));
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public AABB GetFatAABB(int proxyId)
	{
		return m_tree.GetFatAABB(proxyId);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public int GetProxyCount()
	{
		return m_proxyCount;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public int GetTreeHeight()
	{
		return m_tree.Height;
	}

	public void UpdatePairs(Action<object, object> AddPair)
	{
		m_pairCount = 0;
		PairQueryCallback callback = new PairQueryCallback { Owner = this };
		for (int i = 0; i < m_moveCount; i++)
		{
			m_queryProxyId = m_moveBuffer[i];
			if (m_queryProxyId != -1)
			{
				AABB aabb = m_tree.GetFatAABB(m_queryProxyId);
				m_tree.Query(ref callback, in aabb, dynamicOnly: !m_tree.IsDynamic(m_queryProxyId));
			}
		}
		for (int j = 0; j < m_pairCount; j++)
		{
			Pair pair = m_pairBuffer[j];
			object userData = m_tree.GetUserData(pair.proxyIdA);
			object userData2 = m_tree.GetUserData(pair.proxyIdB);
			AddPair(userData, userData2);
		}
		for (int k = 0; k < m_moveCount; k++)
		{
			int num = m_moveBuffer[k];
			if (num != -1)
			{
				m_tree.ClearMoved(num);
				if ((uint)num < (uint)m_inMoveBuffer.Length)
				{
					m_inMoveBuffer[num] = false;
				}
			}
		}
		m_moveCount = 0;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void Query<TCallback>(ref TCallback queryCallback, in AABB aabb, bool dynamicOnly = false) where TCallback : struct, IDynamicTreeQueryCallback
	{
		m_tree.Query(ref queryCallback, in aabb, dynamicOnly);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void Query(Func<int, bool> queryCallback, in AABB aabb)
	{
		m_tree.Query(queryCallback, in aabb);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void RayCast(Func<RayCastInput, int, double> RayCastCallback, in RayCastInput input)
	{
		m_tree.RayCast(RayCastCallback, in input);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void ShiftOrigin(in Vector2d newOrigin)
	{
		m_tree.ShiftOrigin(in newOrigin);
	}

	public int CreateProxy(in AABB aabb, object userData) => CreateProxy(in aabb, userData, isDynamic: true);

	public int CreateProxy(in AABB aabb, object userData, bool isDynamic)
	{
		int num = m_tree.CreateProxy(in aabb, userData, isDynamic);
		m_proxyCount++;
		BufferMove(num);
		return num;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void SetDynamic(int proxyId, bool isDynamic)
	{
		m_tree.SetDynamic(proxyId, isDynamic);
	}

	public void DestroyProxy(int proxyId)
	{
		UnBufferMove(proxyId);
		m_proxyCount--;
		m_tree.DestroyProxy(proxyId);
	}

	public void MoveProxy(int proxyId, in AABB aabb, in Vector2d displacement)
	{
		if (m_tree.MoveProxy(proxyId, in aabb, displacement))
		{
			BufferMove(proxyId);
		}
	}

	internal void TouchProxy(int proxyId)
	{
		BufferMove(proxyId);
	}

	private void BufferMove(int proxyId)
	{
		if ((uint)proxyId < (uint)m_inMoveBuffer.Length)
		{
			if (m_inMoveBuffer[proxyId])
			{
				return;
			}
		}
		else
		{
			Array.Resize(ref m_inMoveBuffer, System.Math.Max(proxyId + 1, m_inMoveBuffer.Length * 2));
		}
		m_inMoveBuffer[proxyId] = true;
		if (m_moveCount == m_moveCapacity)
		{
			int[] moveBuffer = m_moveBuffer;
			m_moveCapacity *= 2;
			m_moveBuffer = new int[m_moveCapacity];
			Array.Copy(moveBuffer, m_moveBuffer, m_moveCount);
		}
		m_moveBuffer[m_moveCount] = proxyId;
		m_moveCount++;
	}

	private void UnBufferMove(int proxyId)
	{
		if ((uint)proxyId < (uint)m_inMoveBuffer.Length)
		{
			if (!m_inMoveBuffer[proxyId])
			{
				return;
			}
			m_inMoveBuffer[proxyId] = false;
		}
		for (int i = 0; i < m_moveCount; i++)
		{
			if (m_moveBuffer[i] == proxyId)
			{
				m_moveBuffer[i] = -1;
			}
		}
	}

	private bool QueryCallback(int proxyId)
	{
		if (proxyId == m_queryProxyId)
		{
			return true;
		}
		if (m_tree.WasMoved(proxyId) && proxyId > m_queryProxyId)
		{
			return true;
		}
		if (m_pairCount == m_pairCapacity)
		{
			Pair[] pairBuffer = m_pairBuffer;
			m_pairCapacity += m_pairCapacity >> 1;
			m_pairBuffer = new Pair[m_pairCapacity];
			Array.Copy(pairBuffer, m_pairBuffer, m_pairCount);
		}
		m_pairBuffer[m_pairCount].proxyIdA = System.Math.Min(proxyId, m_queryProxyId);
		m_pairBuffer[m_pairCount].proxyIdB = System.Math.Max(proxyId, m_queryProxyId);
		m_pairCount++;
		return true;
	}
}
