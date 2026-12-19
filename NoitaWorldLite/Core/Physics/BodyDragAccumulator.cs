using System.Numerics;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Dynamics.Bodies;

namespace NoitaWorld.Core.Physics;

/// <summary>
/// Accumulates per-pixel linear drag and torque exerted by replaced liquid/soft cells on a rigid body during
/// a single grid-stamp pass, then applies the combined force and torque to Box2D at most once per body.
/// Preserves Box2D's additive <see cref="Body.ApplyForce"/> semantics while avoiding up to thousands of
/// redundant per-pixel Box2D calls and preventing zero-force drag from forcibly waking sleeping/stationary bodies.
/// </summary>
public struct BodyDragAccumulator
{
	private double _fx;
	private double _fy;
	private double _torque;
	private bool _any;

	public readonly bool HasForce => _any;
	public readonly double SumFx => _fx;
	public readonly double SumFy => _fy;
	public readonly double SumTorque => _torque;

	/// <summary>
	/// Adds one replaced cell's drag acceleration (<paramref name="fx"/>, <paramref name="fy"/> in Noita Box2D units)
	/// applied at world meter point (<paramref name="pointXMeters"/>, <paramref name="pointYMeters"/>) relative to
	/// the body's world centre of mass (<paramref name="centerXMeters"/>, <paramref name="centerYMeters"/>).
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void AddPixel(float fx, float fy, double pointXMeters, double pointYMeters, double centerXMeters, double centerYMeters)
	{
		if (fx == 0f && fy == 0f)
			return;
		_fx += fx;
		_fy += fy;
		_torque += (pointXMeters - centerXMeters) * fy - (pointYMeters - centerYMeters) * fx;
		_any = true;
	}

	/// <summary>
	/// Applies the accumulated linear force and torque to <paramref name="body"/> once. Does nothing (and does NOT
	/// wake the body) if the net drag is zero.
	/// </summary>
	public readonly void Flush(Body body)
	{
		if (!_any || body == null)
			return;
		double scale = body.GetMass() * (double)(BodyCellRule.PxPerUnit / PhysicsWorld.PxPerMeter);
		float forceX = (float)(_fx * scale);
		float forceY = (float)(_fy * scale);
		float torque = (float)(_torque * scale);
		if (forceX == 0f && forceY == 0f && torque == 0f)
			return;
		if (forceX != 0f || forceY != 0f)
			body.ApplyForceToCenter(new Vector2(forceX, forceY), wake: true);
		if (torque != 0f)
			body.ApplyTorque(torque, wake: true);
	}
}
