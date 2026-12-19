// SPDX-License-Identifier: GPL-3.0-only
using System.Linq;
namespace Box2D.NetStandard.Dynamics.Bodies { public partial class Body {
 public float GetAngle()=>(float)GetAnglePrecise();
 public float GetAngularVelocity()=>(float)GetAngularVelocityPrecise();
 public float GetMass()=>(float)GetMassPrecise();
 public float GetInertia()=>(float)GetInertiaPrecise();
 public float GetLinearDamping()=>(float)GetLinearDampingPrecise();
 public float GetAngularDamping()=>(float)GetAngularDampingPrecise();
 public float GetGravityScale()=>(float)GetGravityScalePrecise(); public System.Numerics.Vector2 GetPosition()=>GetPositionPrecise();
 public System.Numerics.Vector2 GetWorldCenter()=>GetWorldCenterPrecise();
 public System.Numerics.Vector2 GetLocalCenter()=>GetLocalCenterPrecise();
 public System.Numerics.Vector2 GetLinearVelocity()=>GetLinearVelocityPrecise();
} }
namespace Box2D.NetStandard.Collision.Shapes { public partial class PolygonShape {
 public System.Numerics.Vector2[] GetVertices()=>GetVerticesPrecise().Select(v=>(System.Numerics.Vector2)v).ToArray();
 public void Set(in System.Numerics.Vector2[] points){var p=points.Select(v=>(Box2D.NetStandard.Numerics.Vector2d)v).ToArray();Set(in p);}
 public void SetAsBox(double hx,double hy,in System.Numerics.Vector2 center,double angle){Box2D.NetStandard.Numerics.Vector2d p=center;SetAsBox(hx,hy,in p,angle);}
} }

namespace Box2D.NetStandard.Dynamics.Bodies { public partial class Body {
 public System.Numerics.Vector2 GetWorldPoint(in System.Numerics.Vector2 value){Box2D.NetStandard.Numerics.Vector2d p=value;return GetWorldPointPrecise(in p);}
 public System.Numerics.Vector2 GetWorldVector(in System.Numerics.Vector2 value){Box2D.NetStandard.Numerics.Vector2d p=value;return GetWorldVectorPrecise(in p);}
 public System.Numerics.Vector2 GetLocalPoint(in System.Numerics.Vector2 value){Box2D.NetStandard.Numerics.Vector2d p=value;return GetLocalPointPrecise(in p);}
 public System.Numerics.Vector2 GetLocalVector(in System.Numerics.Vector2 value){Box2D.NetStandard.Numerics.Vector2d p=value;return GetLocalVectorPrecise(in p);}
 public System.Numerics.Vector2 GetLinearVelocityFromWorldPoint(in System.Numerics.Vector2 value){Box2D.NetStandard.Numerics.Vector2d p=value;return GetLinearVelocityFromWorldPointPrecise(in p);}
 public System.Numerics.Vector2 GetLinearVelocityFromLocalPoint(in System.Numerics.Vector2 value){Box2D.NetStandard.Numerics.Vector2d p=value;return GetLinearVelocityFromLocalPointPrecise(in p);}
} }
namespace Box2D.NetStandard.Dynamics.World { public partial class World {
 public System.Numerics.Vector2 GetGravity()=>GetGravityPrecise();
 public delegate void RayCastCallback(Box2D.NetStandard.Dynamics.Fixtures.Fixture fixture,System.Numerics.Vector2 point,System.Numerics.Vector2 normal,float fraction);
 public void RayCast(RayCastCallback callback,in System.Numerics.Vector2 a,in System.Numerics.Vector2 b){Box2D.NetStandard.Numerics.Vector2d pa=a,pb=b;RayCastPrecise((f,p,n,t)=>callback(f,p,n,(float)t),in pa,in pb);}
} }
namespace Box2D.NetStandard.Collision { public partial struct AABB {
 public System.Numerics.Vector2 LowerBound =>LowerBoundPrecise;
 public System.Numerics.Vector2 UpperBound =>UpperBoundPrecise;
} }
namespace Box2D.NetStandard.Dynamics.Fixtures { public partial class Fixture {
 public float Density {get=>(float)DensityPrecise;set=>DensityPrecise=value;}
 public float Restitution {get=>(float)RestitutionPrecise;set=>RestitutionPrecise=value;}
 public float m_friction {get=>(float)m_frictionPrecise;set=>m_frictionPrecise=value;}
} }
namespace Box2D.NetStandard.Dynamics.Joints { public abstract partial class Joint {
 public System.Numerics.Vector2 GetReactionForce(float invDt)=>GetReactionForcePrecise(invDt);
 public float GetReactionTorque(float invDt)=>(float)GetReactionTorquePrecise(invDt);
} }
namespace Box2D.NetStandard.Dynamics.Joints.Revolute { public partial class RevoluteJoint {
 public float MotorSpeed =>(float)MotorSpeedPrecise;

} }
