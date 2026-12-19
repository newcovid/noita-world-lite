namespace Box2D.NetStandard.Dynamics.Fixtures;

public class Filter
{
	public ushort categoryBits = 1;

	public short groupIndex;

	public ushort maskBits = ushort.MaxValue;
}
