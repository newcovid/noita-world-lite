using Box2D.NetStandard.Dynamics.Bodies;

namespace Box2D.NetStandard.Dynamics.Contacts;

public class ContactEdge
{
	public Contact contact;

	public ContactEdge next;

	public Body other;

	public ContactEdge prev;
}
