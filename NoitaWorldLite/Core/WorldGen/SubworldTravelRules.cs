using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.WorldGen;

public enum ArrivalKind { Tile, Map, MainSky, HellExit, GroundWest, GroundEast, ParentHell, SkyWest, SkyEast, HellEntry }

/// <summary>Tile or map coordinates; ground arrivals are resolved after the destination is loaded.</summary>
public readonly record struct WorldJourney(int Destination, ArrivalKind Arrival, float X = 0, float Y = 0);

public static class SubworldTravelRules
{
	public const int ArrivalDelay = 120;
	public const int VerticalEdge = 50, HellArrival = 75;

	public static int HellReturnY(int compactSize) => compactSize >= 0 ? VerticalEdge : SubworldArea.Margin;

	public static int? VerticalEntry(int world, float tileY, int height, int compactSize)
	{
		if (!SubworldArea.IsFused(world)) return null;
		if (tileY < VerticalEdge) return SubworldArea.SkyOf(world);
		return compactSize >= 0 && tileY > height - VerticalEdge ? SubworldArea.HellOf(world) : null;
	}

	/// <summary>
	/// The world a Noita position belongs to, seen from <paramref name="current"/>. Noita's absolute targets are taken
	/// as they are (its teleport pass adds no parallel-world offset), so a position in another horizontal world's span
	/// is that world, or its sky or hell: a parallel world's holy-mountain portals (target x −677) lead into the main
	/// world.
	/// </summary>
	public static int? Destination(int current, float x, float y, WorldGenerator.Kind kind, bool inMain, int compactSize = -1)
	{
		if (!SubworldArea.IsFused(current) && SubworldArea.For(current, kind, compactSize) is { } area && area.Contains(x, y))
			return current;
		int parent = SubworldArea.Horizontal(current);
		int? vertical = Vertical(parent, x, y, kind, compactSize);
		if (vertical != null)
			return vertical;
		if (inMain)
			return parent;
		var (k, row) = SubworldArea.ParallelPosition(x, y, SubworldArea.MapWidth(kind));
		if (k == parent || !SubworldArea.IsFused(k))
			return null;
		return Vertical(k, x, y, kind, compactSize) ?? (row == 0 ? k : null);
	}

	private static int? Vertical(int world, float x, float y, WorldGenerator.Kind kind, int compactSize) =>
		SubworldArea.For(SubworldArea.SkyOf(world), kind, compactSize).Value.Contains(x, y) ? SubworldArea.SkyOf(world) :
		SubworldArea.For(SubworldArea.HellOf(world), kind, compactSize).Value.Contains(x, y) ? SubworldArea.HellOf(world) : null;

	public static WorldJourney? Check(int world, float tileX, float tileY, int width, int height,
		float mapX, float mapY, IReadOnlyList<HellZone> hell, bool alive = true, bool menu = false, int sinceArrival = ArrivalDelay,
		WorldGenerator.Kind kind = WorldGenerator.Kind.Normal, VerticalConnection connection = null, int compactSize = -1, int? rockExit = null)
	{
		if (!alive || menu || sinceArrival < ArrivalDelay)
			return null;
		if (SubworldArea.IsFused(world)) {
			if (VerticalEntry(world, tileY, height, compactSize) is int destination) {
				SubworldArea area = SubworldArea.For(destination, kind, compactSize).Value;
				float? sourceX = connection?.ToSource(tileX);
				if (connection == null && compactSize < 0 && SubworldArea.IsSky(destination))
					sourceX = mapX;
				if (sourceX is { } x && x >= area.X0 && x < (connection?.Right ?? area.Right)) {
					bool sky = SubworldArea.IsSky(destination);
					return new(destination, sky ? ArrivalKind.Tile : ArrivalKind.HellEntry, area.ToTile(x, 0).x,
						sky ? area.Height - 140 : HellArrival);
				}
			}
			if (compactSize < 0)
				foreach (HellZone zone in hell)
					if (zone.Contains(tileX, tileY) && tileY >= zone.Y + 3) {
						var (x, y) = zone.ToMap(tileX, tileY);
						return new(SubworldArea.HellOf(world), ArrivalKind.Map, x, y);
					}
			int edge = world == 0 ? 45 : 100;
			if ((rockExit.HasValue ? rockExit == -1 : tileX < edge) && world > -SubworldArea.ParallelLimit)
				return new(world - 1, ArrivalKind.GroundEast);
			if ((rockExit.HasValue ? rockExit == 1 : tileX > width - edge) && world < SubworldArea.ParallelLimit)
				return new(world + 1, ArrivalKind.GroundWest);
		}
		else if (SubworldArea.IsSky(world)) {
			SubworldArea sky = SubworldArea.For(world, kind, compactSize).Value;
			if (tileY > sky.SkyExit && (compactSize < 0 || mapX >= sky.X0 && mapX < sky.Right))
				return new(SubworldArea.Horizontal(world), ArrivalKind.MainSky, mapX, 60);
			int parent = SubworldArea.Horizontal(world);
			if (rockExit == -1 && parent > -SubworldArea.ParallelLimit)
				return new(SubworldArea.SkyOf(parent - 1), ArrivalKind.SkyEast, mapX, mapY);
			if (rockExit == 1 && parent < SubworldArea.ParallelLimit)
				return new(SubworldArea.SkyOf(parent + 1), ArrivalKind.SkyWest, mapX, mapY);
		}
		else if (SubworldArea.IsHell(world) && tileY < HellReturnY(compactSize)) {
			SubworldArea area = SubworldArea.For(world, kind, compactSize, width).Value;
			if (compactSize < 0) return new(SubworldArea.Horizontal(world), ArrivalKind.HellExit);
			if (mapX >= area.X0 && mapX < area.Right)
				return new(SubworldArea.Horizontal(world), ArrivalKind.ParentHell, mapX);
		}
		return null;
	}

	public static (float x, float y) Arrival(WorldJourney trip, int width, int height, Func<float, float, (float x, float y)> toTile,
		Func<int, float> ground, HellZone exit, VerticalConnection connection = null, int sideInset = 0)
	{
		switch (trip.Arrival) {
			case ArrivalKind.Map: return toTile(trip.X, trip.Y);
			case ArrivalKind.MainSky:
			case ArrivalKind.ParentHell:
				bool sky = trip.Arrival == ArrivalKind.MainSky;
				float fallback = toTile(trip.X, sky ? -2048 : SubworldArea.Hell.Y0).x;
				return (connection?.ToParent(trip.X, fallback) ?? fallback, sky ? 60 : height - VerticalEdge - 10);
			case ArrivalKind.HellExit: return exit.Exit;
			case ArrivalKind.SkyWest:
			case ArrivalKind.SkyEast:
				int inset = Math.Max(RockBoundary.SideWidth + 8, sideInset);
				return (trip.Arrival == ArrivalKind.SkyWest ? inset : width - inset, toTile(trip.X, trip.Y).y);
			case ArrivalKind.GroundEast:
			case ArrivalKind.GroundWest:
				int margin = Math.Max(sideInset, trip.Destination == 0 ? 60 : 120);
				int x = trip.Arrival == ArrivalKind.GroundWest ? margin : width - margin;
				return (x, ground(x));
			default: return (trip.X, trip.Y);
		}
	}
}
