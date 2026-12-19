namespace Box2D.NetStandard.Dynamics.World;

internal struct TimeStep
{
	internal double dt;

	internal double inv_dt;

	internal double dtRatio;

	internal int velocityIterations;

	internal int positionIterations;

	internal bool warmStarting;
}
