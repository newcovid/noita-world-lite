using System;

namespace Box2D.NetStandard.Common;

public class Settings
{
	public const int MaxTOIIterations = 20;

	public const double AABBMultiplier = 4f;

	public const double AABBExtension = 0.1f;

	public const int MaxTOIContacts = 32;

	public const int MaxSubSteps = 8;

	public const double FLT_EPSILON = double.Epsilon;

	public const double FLT_EPSILON_SQUARED = 0f;

	public const double Pib2 = System.Math.PI;

	public const double Pi = System.Math.PI;

	public const double Pi2 = System.Math.PI;

	public const double Tau = System.Math.PI * 2f;

	public const int MaxManifoldPoints = 2;

	public const int MaxPolygonVertices = 8;

	public const int MaxProxies = 512;

	public const int MaxPairs = 4096;

	public const double LinearSlop = 0.005f;

	public const double AngularSlop = 0.03490659f;

	public const double PolygonRadius = 0.01f;

	public const double ToiSlop = 0.04f;

	public const int MaxTOIContactsPerIsland = 32;

	public const int MaxTOIJointsPerIsland = 32;

	public const double VelocityThreshold = 1f;

	public const double MaxLinearCorrection = 0.2f;

	public const double MaxAngularCorrection = 0.13962635f;

	public const double MaxLinearVelocity = 200f;

	public const double MaxLinearVelocitySquared = 40000f;

	public const double MaxAngularVelocity = 250f;

	public const double MaxTranslation = 2f;

	public const double MaxTranslationSquared = 4f;

	public const double MaxRotation = System.Math.PI / 2f;

	public const double MaxRotationSquared = 2.4674013f;

	public const double ContactBaumgarte = 0.2f;

	public const double TimeToSleep = 0.5f;

	public const double LinearSleepTolerance = 0.01f;

	public const double AngularSleepTolerance = 2.0 * System.Math.PI / 180.0;

	public const bool BlockSolve = true;

	public const double Baumgarte = 0.2f;

	public const double TOIBaumgarte = 0.75f;

	public static double FORCE_SCALE(double x)
	{
		return x;
	}

	public static double FORCE_INV_SCALE(double x)
	{
		return x;
	}

	public static double MixFriction(double friction1, double friction2)
	{
		return (double)System.Math.Sqrt(friction1 * friction2);
	}

	public static double MixRestitution(double restitution1, double restitution2)
	{
		if (!(restitution1 > restitution2))
		{
			return restitution2;
		}
		return restitution1;
	}
}
