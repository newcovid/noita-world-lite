namespace Box2D.NetStandard.Dynamics.World;

public struct Color
{
	public double R;

	public double G;

	public double B;

	public double A;

	public Color(double r, double g, double b, double a = 1f)
	{
		R = r;
		G = g;
		B = b;
		A = a;
	}

	public void Set(double r, double g, double b, double a = 1f)
	{
		R = r;
		G = g;
		B = b;
		A = a;
	}
}
