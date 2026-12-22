using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace NoitaWorld.Core.Cells;

internal readonly record struct NaturalBarrelSoil(int X, int Y, int SoilX, int SoilY,
	long WaterGeneration, int GroundVersion, ushort Water, ushort Soil, ushort Mud, byte Flags);

public sealed partial class CellChunk
{
	private static long _waterGeneration;
	private ConcurrentDictionary<int, long> _barrelWater;
	private ulong[] _barrelMask;
	internal List<NaturalBarrelSoil> BarrelSoil;
	internal bool MayHaveBarrelWater => Volatile.Read(ref _barrelWater) != null;

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	internal long BarrelGeneration(int index)
	{
		ulong[] mask = Volatile.Read(ref _barrelMask);
		if (mask == null || (Volatile.Read(ref mask[index >> 6]) & (1UL << (index & 63))) == 0)
			return 0;
		return Volatile.Read(ref _barrelWater)?.TryGetValue(index, out long generation) == true ? generation : 0;
	}

	internal void PrepareBarrelSlot()
	{
		if (Volatile.Read(ref _barrelMask) == null)
			Interlocked.CompareExchange(ref _barrelMask, new ulong[Area / 64], null);
		if (Volatile.Read(ref _barrelWater) == null)
			Interlocked.CompareExchange(ref _barrelWater, new(), null);
	}

	internal void SetBarrelWater(int index, bool present)
	{
		int word = index >> 6;
		ulong bit = 1UL << (index & 63);
		if (!present) {
			ulong[] mask = Volatile.Read(ref _barrelMask);
			if (mask == null || (Volatile.Read(ref mask[word]) & bit) == 0)
				return;
			Interlocked.And(ref mask[word], ~bit);
			Volatile.Read(ref _barrelWater)?.TryRemove(index, out _);
			return;
		}
		PrepareBarrelSlot();
		_barrelWater[index] = Interlocked.Increment(ref _waterGeneration);
		Interlocked.Or(ref _barrelMask[word], bit);
	}

	internal int[] SnapshotBarrelWater()
	{
		if (_barrelWater == null || _barrelWater.IsEmpty) return Array.Empty<int>();
		var indices = new List<int>(_barrelWater.Keys);
		indices.Sort();
		return indices.ToArray();
	}

	internal void QueueBarrelSoil(NaturalBarrelSoil request)
	{
		var pending = BarrelSoil ??= new();
		if (pending.Count < CellWorld.BarrelSoilBudget)
			pending.Add(request);
	}
}

public sealed partial class CellWorld
{
	internal const int BarrelSoilBudget = 64;
	internal readonly List<NaturalBarrelSoil> BarrelSoilRequests = new(BarrelSoilBudget);
	internal long UnsupportedBarrelReaction;
	internal bool IsBarrelMaterial(ushort m) => m != 0 && (m == Water || m == Steam ||
		m == Rules.Id("ice_static") || m == Rules.Id("mud"));

	internal bool IsBarrelPhase(ushort from,ushort to) =>
		from==Water && (to==Steam || to==Rules.Id("ice_static")) ||
		to==Water && (from==Steam || from==Rules.Id("ice_static"));

	internal long BarrelGenerationAt(int x, int y) =>
		GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits)?.BarrelGeneration(
			(y & CellChunk.Mask) << CellChunk.Bits | x & CellChunk.Mask) ?? 0;

	internal readonly record struct PreparedBarrelSoil(NaturalBarrelSoil Request, CellChunk WaterChunk,
		CellChunk DirtChunk, int WaterIndex, int DirtIndex, ushort HostMaterial, ulong HostMask);

	internal bool TryPrepareBarrelSoil(NaturalBarrelSoil request, ushort hostMaterial, ulong hostMask,
		out PreparedBarrelSoil ready)
	{
		ready = default;
		if (DisplayOnly || !InBounds(request.X, request.Y) || !InBounds(request.SoilX, request.SoilY) ||
			GetChunk(request.X >> CellChunk.Bits, request.Y >> CellChunk.Bits) is not { } water ||
			GetChunk(request.SoilX >> CellChunk.Bits, request.SoilY >> CellChunk.Bits) is not { } dirt ||
			dirt.SolidVersion != request.GroundVersion)
			return false;
		int wx = request.X & CellChunk.Mask, wy = request.Y & CellChunk.Mask;
		int dx = request.SoilX & CellChunk.Mask, dy = request.SoilY & CellChunk.Mask;
		int wi = wy << CellChunk.Bits | wx, di = dy << CellChunk.Bits | dx;
		if (request.WaterGeneration == 0 || water.BarrelGeneration(wi) != request.WaterGeneration ||
			water.Mat[wi] != request.Water || water.IsSolidAt(wx, wy) || water.HostAt(wx, wy) != 0 ||
			!dirt.IsSolidAt(dx, dy) || dirt.SolidMatAt(di) != request.Soil || dirt.Mat[di] != 0 ||
			dirt.HostAt(dx, dy) != 0 || PixelMasks.Has(hostMask, dx & WorldScale.TileMask, dy & WorldScale.TileMask))
			return false;
		dirt.PrepareBarrelSlot();
		ready = new(request, water, dirt, wi, di, hostMaterial, hostMask);
		return true;
	}

	internal void CommitBarrelSoil(PreparedBarrelSoil prepared)
	{
		var r = prepared.Request;
		var dirt = prepared.DirtChunk;
		int lx = r.SoilX & CellChunk.Mask, ly = r.SoilY & CellChunk.Mask;
		int block = CellChunk.BlockOf(lx, ly);
		dirt.SetSolid(lx, ly, false);
		dirt.SolidVersion++;
		dirt.HostMat[block] = prepared.HostMaterial;
		dirt.HostCells[block] = prepared.HostMask;
		using var origin = CellOrigin.Enter(r.Flags);
		WritePreparedBarrelCell(prepared.WaterChunk, prepared.WaterIndex, r.X, r.Y, 0);
		WritePreparedBarrelCell(dirt, prepared.DirtIndex, r.SoilX, r.SoilY, r.Mud);
	}

	private void WritePreparedBarrelCell(CellChunk chunk, int index, int x, int y, ushort material)
	{
		chunk.Population += material == 0 ? -1 : 1;
		InitCell(chunk, index, material, RollCellBirth(material, ref FactoryRandom));
		chunk.SetBarrelWater(index, material != 0);
		_host.MatterChangedAt(x);
		chunk.MarkBlock(x & CellChunk.Mask, y & CellChunk.Mask, (int)Frame, Liquids != null);
	}

	internal void PublishBarrelSoil(NaturalBarrelSoil r)
	{
		WakeAround(r.X, r.Y);
		WakeAround(r.SoilX, r.SoilY);
		MarkForced(r.X - 1, r.Y - 2, r.X + 1, r.Y + 1);
		MarkForced(r.SoilX - 1, r.SoilY - 1, r.SoilX + 1, r.SoilY + 1);
	}

	internal void CollectBarrelSoil(CellChunk chunk)
	{
		if (chunk.BarrelSoil is not { Count: > 0 } list) return;
		for (int i = 0; i < list.Count && BarrelSoilRequests.Count < BarrelSoilBudget; i++)
			BarrelSoilRequests.Add(list[i]);
		list.Clear();
	}
}
