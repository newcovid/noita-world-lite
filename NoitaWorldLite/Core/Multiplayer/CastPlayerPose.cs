using System;
using System.IO;

namespace NoitaWorld.Core.Multiplayer;

public readonly record struct CastPlayerPose(float X, float Y, float VX, float VY)
{
	public void Write(BinaryWriter writer) { writer.Write(X); writer.Write(Y); writer.Write(VX); writer.Write(VY); }
	public static CastPlayerPose Read(BinaryReader reader)
	{
		var pose = new CastPlayerPose(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
		if (!float.IsFinite(pose.X) || !float.IsFinite(pose.Y) || !float.IsFinite(pose.VX) || !float.IsFinite(pose.VY))
			throw new InvalidDataException("non-finite cast movement");
		return pose;
	}
}
