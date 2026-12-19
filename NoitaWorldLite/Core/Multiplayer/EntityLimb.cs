using System;
using System.Numerics;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>Indices of the connected sprites in one authoritative IK limb look.</summary>
public readonly record struct EntityLimb(byte Thigh, byte Calf, byte Knee)
{
	internal const byte NoKnee = byte.MaxValue;
	internal const int Bytes = 3;

	internal bool Valid(ReadOnlySpan<DrawPart> parts) =>
		Thigh < Calf && Calf < parts.Length && Segment(parts[Thigh]) && Segment(parts[Calf]) &&
		(Knee == NoKnee || Knee > Calf && Knee < parts.Length && Segment(parts[Knee]));

	internal bool Matches(DrawPart[] before, DrawPart[] after) =>
		SameSprite(before[Thigh], after[Thigh]) && SameSprite(before[Calf], after[Calf]) &&
		(Knee == NoKnee || SameSprite(before[Knee], after[Knee]));

	internal void Pose(DrawPart[] before, DrawPart[] after, DrawPart[] shown, float blend)
	{
		Vector2 hip = Position(shown[Thigh]), joint = Position(shown[Calf]);
		Vector2 foot = Vector2.Lerp(Foot(before[Calf]), Foot(after[Calf]), blend);
		float oldOverlap = Overlap(before[Thigh], before[Calf]);
		float overlap = oldOverlap + (Overlap(after[Thigh], after[Calf]) - oldOverlap) * blend;
		shown[Thigh] = PointAt(shown[Thigh], joint - hip, overlap);
		shown[Calf] = PointAt(shown[Calf], foot - joint, 0);
		if (Knee != NoKnee)
			shown[Knee] = shown[Knee] with { X = joint.X, Y = joint.Y, Rotation = shown[Calf].Rotation };
	}

	private static bool Segment(DrawPart part) =>
		part.Image != null && part.Width > 0 && part.Height > 0 && part.ScaleX > 0 &&
		part.Picture is DrawPictureKind.Ordinary or DrawPictureKind.DefaultSprite or DrawPictureKind.SmoothSprite &&
		part.Flags is 0 or DrawPart.Lit or DrawPart.Glow;

	private static bool SameSprite(DrawPart a, DrawPart b) =>
		a.SortKey == b.SortKey && a.Width == b.Width && a.Height == b.Height &&
		a.OriginX == b.OriginX && a.OriginY == b.OriginY && a.Effects == b.Effects;

	private static Vector2 Position(DrawPart part) => new(part.X, part.Y);
	private static float Overlap(DrawPart thigh, DrawPart calf) =>
		thigh.Width * thigh.ScaleX - Vector2.Distance(Position(thigh), Position(calf));

	private static Vector2 Foot(DrawPart calf)
	{
		var (sin, cos) = MathF.SinCos(calf.Rotation);
		return Position(calf) + new Vector2(cos, sin) * (calf.Width * calf.ScaleX);
	}

	private static DrawPart PointAt(DrawPart part, Vector2 bone, float overlap) => part with {
		Rotation = bone == Vector2.Zero ? part.Rotation : MathF.Atan2(bone.Y, bone.X),
		ScaleX = MathF.Max(0, bone.Length() + overlap) / part.Width,
	};
}
