namespace NoitaWorld.Core.Entities;

/// <summary>The component-owned state sampled by a sprite resource, independently of drawing or GPU availability.</summary>
public sealed class SpriteResourceState
{
	public bool Initialized { get; private set; }
	public ulong Generation { get; private set; }
	public bool AfterScene { get; private set; }
	public bool Visible { get; private set; }
	public bool Ready { get; private set; }
	private long _refreshFrame = long.MinValue;

	public void Create(bool enabled, bool visible, bool afterScene)
	{
		Initialized = true;
		Generation = checked(Generation + 1);
		AfterScene = afterScene;
		Visible = visible;
		// Born-enabled PNG effects can die in their first Update, after having drawn at their creation pose.
		Ready = enabled;
	}

	public void Rebuild(bool afterScene, long frame, bool explicitRefresh)
	{
		Generation = checked(Generation + 1);
		AfterScene = afterScene;
		if (explicitRefresh) _refreshFrame = frame;
	}

	/// <summary>Only an enabled component update publishes visibility and completes first activation.</summary>
	public void Updated(bool visible)
	{
		Visible = visible;
		Ready = true;
	}

	public bool CanDraw(bool enabled, long frame) => Initialized && enabled && Ready && Visible && frame > _refreshFrame;
}
