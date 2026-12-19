using Box2D.NetStandard.Dynamics.Fixtures;

namespace Box2D.NetStandard.Dynamics.World.Callbacks;

public class ContactFilter
{
	public virtual bool ShouldCollide(Fixture fixtureA, Fixture fixtureB)
	{
		Filter filter = fixtureA.m_filter;
		Filter filter2 = fixtureB.m_filter;
		if (filter.groupIndex == filter2.groupIndex && filter.groupIndex != 0)
		{
			return filter.groupIndex > 0;
		}
		if ((filter.maskBits & filter2.categoryBits) != 0)
		{
			return (filter.categoryBits & filter2.maskBits) != 0;
		}
		return false;
	}

	public bool RayCollide(object userData, Fixture fixture)
	{
		if (userData == null)
		{
			return true;
		}
		return ShouldCollide((Fixture)userData, fixture);
	}
}
