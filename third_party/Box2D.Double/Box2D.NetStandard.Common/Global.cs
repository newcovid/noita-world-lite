using Box2D.NetStandard.Collision;

namespace Box2D.NetStandard.Common;

public class Global
{
	public static void Swap<T>(ref T a, ref T b)
	{
		T val = a;
		a = b;
		b = val;
	}

	public static void GetPointStates(out PointState[] state1, out PointState[] state2, in Manifold manifold1, in Manifold manifold2)
	{
		state1 = new PointState[2];
		state2 = new PointState[2];
		for (int i = 0; i < 2; i++)
		{
			state1[i] = PointState.Null;
			state2[i] = PointState.Null;
		}
		for (int j = 0; j < manifold1.pointCount; j++)
		{
			ContactID id = manifold1.points[j].id;
			state1[j] = PointState.Remove;
			for (int k = 0; k < manifold2.pointCount; k++)
			{
				if (manifold2.points[k].id.key == id.key)
				{
					state1[j] = PointState.Persist;
					break;
				}
			}
		}
		for (int l = 0; l < manifold2.pointCount; l++)
		{
			ContactID id2 = manifold2.points[l].id;
			state2[l] = PointState.Add;
			for (int m = 0; m < manifold1.pointCount; m++)
			{
				if (manifold1.points[m].id.key == id2.key)
				{
					state2[l] = PointState.Persist;
					break;
				}
			}
		}
	}
}
