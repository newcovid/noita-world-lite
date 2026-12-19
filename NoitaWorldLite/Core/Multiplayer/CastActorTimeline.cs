using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>Motion, collider layouts and callback graphs can arrive on different frames and transports.
/// An explicit motion sample wins over the pose embedded in a page captured on the same game tick.</summary>
internal sealed class CastActorTimeline
{
	internal long PoseFrame { get; private set; } = -1;
	internal long GeometryFrame { get; private set; } = -1;
	internal long DetailFrame { get; private set; } = -1;
	internal ulong Layout { get; private set; }
	private long _motionFrame = -1;

	internal bool Pose(long frame, bool motion)
	{
		if (frame < PoseFrame || !motion && frame == _motionFrame) return false;
		PoseFrame = frame;
		if (motion) _motionFrame = frame;
		return true;
	}

	internal (bool Geometry, bool Detail) Graph(long frame, ulong layout, bool complete)
	{
		bool geometry = frame >= GeometryFrame;
		bool detail = complete && frame >= DetailFrame && (geometry || layout == Layout);
		if (geometry) { GeometryFrame = frame; Layout = layout; }
		if (detail) DetailFrame = frame;
		return (geometry,detail);
	}
}

/// <summary>Try every in-flight actor before yielding an unsent page. Short final pages can pass a large new actor.</summary>
internal static class CastActorPages
{
	internal static int Fitting<T>(IReadOnlyList<T> streams, int start, int available, Func<T,int> size)
	{
		for (int i = 0; i < streams.Count; i++) {
			int at = (start+i)%streams.Count;
			if (size(streams[at]) <= available) return at;
		}
		return -1;
	}
}
