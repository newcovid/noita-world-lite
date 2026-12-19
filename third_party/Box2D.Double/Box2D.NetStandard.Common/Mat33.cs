using Box2D.NetStandard.Numerics;

namespace Box2D.NetStandard.Common;

internal struct Mat33
{
	internal Vector3d ex;

	internal Vector3d ey;

	internal Vector3d ez;

	internal Mat33(Vector3d c1, Vector3d c2, Vector3d c3)
	{
		ex = c1;
		ey = c2;
		ez = c3;
	}

	internal void SetZero()
	{
		ex = Vector3d.Zero;
		ey = Vector3d.Zero;
		ez = Vector3d.Zero;
	}

	internal Vector3d Solve33(Vector3d b)
	{
		double num = Vector3d.Dot(ex, Vector3d.Cross(ey, ez));
		if (num != 0f)
		{
			num = 1f / num;
		}
		return new Vector3d
		{
			X = num * Vector3d.Dot(b, Vector3d.Cross(ey, ez)),
			Y = num * Vector3d.Dot(ex, Vector3d.Cross(b, ez)),
			Z = num * Vector3d.Dot(ex, Vector3d.Cross(ey, b))
		};
	}

	internal Vector2d Solve22(Vector2d b)
	{
		double x = ex.X;
		double x2 = ey.X;
		double y = ex.Y;
		double y2 = ey.Y;
		double num = x * y2 - x2 * y;
		if (num != 0f)
		{
			num = 1f / num;
		}
		return new Vector2d
		{
			X = num * (y2 * b.X - x2 * b.Y),
			Y = num * (x * b.Y - y * b.X)
		};
	}

	internal Mat33 GetInverse22(Mat33 M)
	{
		double x = ex.X;
		double x2 = ey.X;
		double y = ex.Y;
		double y2 = ey.Y;
		double num = x * y2 - x2 * y;
		if (num != 0f)
		{
			num = 1f / num;
		}
		M.ex.X = num * y2;
		M.ey.X = (0f - num) * x2;
		M.ex.Z = 0f;
		M.ex.Y = (0f - num) * y;
		M.ey.Y = num * x;
		M.ey.Z = 0f;
		M.ez.X = 0f;
		M.ez.Y = 0f;
		M.ez.Z = 0f;
		return M;
	}

	internal Mat33 GetSymInverse33(Mat33 M)
	{
		double num = Vector3d.Dot(ex, Vector3d.Cross(ey, ez));
		if (num != 0f)
		{
			num = 1f / num;
		}
		double x = ex.X;
		double x2 = ey.X;
		double x3 = ez.X;
		double y = ey.Y;
		double y2 = ez.Y;
		double z = ez.Z;
		M.ex.X = num * (y * z - y2 * y2);
		M.ex.Y = num * (x3 * y2 - x2 * z);
		M.ex.Z = num * (x2 * y2 - x3 * y);
		M.ey.X = M.ex.Y;
		M.ey.Y = num * (x * z - x3 * x3);
		M.ey.Z = num * (x3 * x2 - x * y2);
		M.ez.X = M.ex.Z;
		M.ez.Y = M.ey.Z;
		M.ez.Z = num * (x * y - x2 * x2);
		return M;
	}
}
