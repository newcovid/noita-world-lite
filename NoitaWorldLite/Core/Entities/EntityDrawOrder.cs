using System;

namespace NoitaWorld.Core.Entities;

/// <summary>A sprite whose render resource is rebuilt by EntityRefreshSprite.</summary>
public interface IRefreshableSprite
{
	void RefreshSprite();
}

/// <summary>World sprites draw larger native z first. The host key keeps equal-depth pieces consistent between peers.</summary>
public static class EntityDrawOrder
{
	public static float Depth(float value, float fallback = 1f) => float.IsFinite(value) && Math.Abs(value) <= 1e4f ? value : fallback;

	public static int Compare(float aDepth, int aKey, float bDepth, int bKey)
	{
		int depth = bDepth.CompareTo(aDepth);
		return depth != 0 ? depth : aKey.CompareTo(bKey);
	}
}
