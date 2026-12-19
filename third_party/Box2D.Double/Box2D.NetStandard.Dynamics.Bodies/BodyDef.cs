using Box2D.NetStandard.Numerics;

namespace Box2D.NetStandard.Dynamics.Bodies;

public class BodyDef
{
	public bool allowSleep;

	public double angle;

	public double angularDamping;

	public double angularVelocity;

	public bool awake;

	public bool bullet;

	public bool enabled;

	public bool fixedRotation;

	public double gravityScale;

	public double linearDamping;

	public Vector2d linearVelocity;

	public Vector2d position;

	public BodyType type;

	public object userData;

	public BodyDef()
	{
		userData = null;
		position = Vector2d.Zero;
		angle = 0f;
		linearVelocity = Vector2d.Zero;
		angularVelocity = 0f;
		linearDamping = 0f;
		angularDamping = 0f;
		allowSleep = true;
		awake = true;
		fixedRotation = false;
		bullet = false;
		type = BodyType.Static;
		enabled = true;
		gravityScale = 1f;
	}
}
