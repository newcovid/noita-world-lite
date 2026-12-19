using System.Runtime.CompilerServices;

namespace Box2D.NetStandard.Dynamics.Joints;

public interface IMotorisedJoint
{
	double MotorSpeedPrecise
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get;
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		set;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	void SetMotorSpeed(double speed);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	double GetMotorSpeed();
}
