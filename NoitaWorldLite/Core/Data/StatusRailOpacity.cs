namespace NoitaWorld.Core.Data;

/// <summary>All rows in one status rail advance the same Noita GUI widget.</summary>
internal struct StatusRailOpacity
{
	private int _step;

	internal byte DrawRow()
	{
		if (_step < 10) _step++;
		return (byte)(102 * _step * _step / 100);
	}
}
