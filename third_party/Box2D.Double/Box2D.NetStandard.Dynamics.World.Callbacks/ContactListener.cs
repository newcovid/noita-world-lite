using Box2D.NetStandard.Collision;
using Box2D.NetStandard.Dynamics.Contacts;

namespace Box2D.NetStandard.Dynamics.World.Callbacks;

public abstract class ContactListener
{
	protected ContactListener() { }

	/// <summary>Allows reuse of manifold storage. Read the previous manifold within the PreSolve callback.</summary>
	protected ContactListener(bool transientManifold) => TransientManifold = transientManifold;

	internal bool TransientManifold { get; }

	public virtual bool WantsPostSolve => true;

	public abstract void BeginContact(in Contact contact);

	public abstract void EndContact(in Contact contact);

	public abstract void PreSolve(in Contact contact, in Manifold oldManifold);

	public abstract void PostSolve(in Contact contact, in ContactImpulse impulse);
}
