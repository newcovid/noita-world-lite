namespace NoitaWorld.Core.Entities;

/// <summary>A body's origin, angle and velocities in Box2D units, as exposed by PhysicsBodyIDGetTransform.</summary>
public readonly record struct PhysicsBodyTransform(Vec2 Position, float Angle, Vec2 Velocity, float AngularVelocity);
