using System;
using System.Collections.Generic;
using System.IO;

namespace NoitaWorld.Core.Cells;

public sealed partial class CellWorld
{
	// Both shuffles permute their previous order. A world already running for days can fork its current
	// schedule in O(cameras), without replaying its entire lifetime on the first shot.
	internal void WriteClock(BinaryWriter writer, int streamLimit)
	{
		writer.Write(_passFrame);
		for (int i = 0; i < 4; i++) writer.Write((byte)_passOrder[i]);
		writer.Write(PassOrderRngSalt); writer.Write(ForcedUpdateRngSalt); writer.Write(InitialPhaseRngSalt);
		writer.Write(WorkerRngSalt); writer.Write(FactoryRandom); writer.Write(DamageModelRandom); writer.Write(MaterialParticleRandom);
		writer.Write(checked((ushort)_cameraCycles.Count));
		foreach (var (camera, cycle) in _cameraCycles) {
			writer.Write(camera); writer.Write(cycle.Round); writer.Write(cycle.Salt);
			writer.Write(checked((ushort)cycle.Order.Length));
			foreach (int offset in cycle.Order) writer.Write(checked((ushort)offset));
		}
		writer.Write(_workerSeeds.State);
		// The enclosing messages put the clock last. Fit the top of the reuse stack
		// in the remaining bytes and record whether the advertised stack has an end.
		int room = (int)Math.Max(0, streamLimit - writer.BaseStream.Position - sizeof(ushort));
		int available = Math.Min(0x7fff, Math.Min(_idleWorkerSeeds.Count, room / sizeof(uint)));
		writer.Write((ushort)(available | (available < _idleWorkerSeeds.Count || _workerSeedPoolIncomplete ? 0x8000 : 0)));
		foreach (uint seed in _idleWorkerSeeds) {
			if (available == 0) break;
			writer.Write(seed);
			available--;
		}
	}

	internal readonly record struct CameraClock(int Id, long Round, uint Salt, int[] Order);
	internal sealed record WorkerClock(long Frame, int[] Order, uint Shuffle, uint Force, uint Phase, uint Worker,
		uint Factory, double Damage, double Particle, CameraClock[] Cameras, uint NextWorkerSeed, uint[] IdleWorkerSeeds, bool PoolIncomplete);

	internal static WorkerClock ReadWorkerClock(BinaryReader reader)
	{
		long pass = reader.ReadInt64();
		var order = new int[4];
		int seen = 0;
		for (int i = 0; i < 4; i++) {
			int index = reader.ReadByte();
			if (index >= 4 || (seen & (1 << index)) != 0) throw new InvalidDataException("cell pass order");
			order[i] = index; seen |= 1 << index;
		}
		uint shuffle = reader.ReadUInt32(), force = reader.ReadUInt32(), phase = reader.ReadUInt32(), worker = reader.ReadUInt32();
		uint factory = reader.ReadUInt32();
		double damage = reader.ReadDouble(), particle = reader.ReadDouble();
		int count = reader.ReadUInt16();
		if (pass < 0 || count > 256 || !double.IsFinite(damage) || !double.IsFinite(particle)) throw new InvalidDataException("cell worker clock");
		var cameras = new CameraClock[count];
		Span<bool> ids = stackalloc bool[256];
		ids.Clear();
		for (int i = 0; i < count; i++) {
			int camera = reader.ReadInt32(); long round = reader.ReadInt64(); uint salt = reader.ReadUInt32();
			int n = reader.ReadUInt16();
			if (camera is < 0 or >= 256 || ids[camera] || n is < 1 or > 4096) throw new InvalidDataException("cell camera order");
			ids[camera] = true;
			var visited = new bool[n];
			var offsets = new int[n];
			for (int k = 0; k < n; k++) {
				int x = reader.ReadUInt16();
				if (x >= n || visited[x]) throw new InvalidDataException("cell camera offset");
				visited[x] = true;
				offsets[k] = x;
			}
			cameras[i] = new(camera, round, salt, offsets);
		}
		uint next = reader.ReadUInt32();
		ushort pool = reader.ReadUInt16();
		int idle = pool & 0x7fff;
		if (idle > (reader.BaseStream.Length - reader.BaseStream.Position) / sizeof(uint))
			throw new InvalidDataException("cell worker seed pool");
		var available = new uint[idle];
		for (int i = 0; i < idle; i++) available[i] = reader.ReadUInt32();
		return new(pass, order, shuffle, force, phase, worker, factory, damage, particle, cameras, next, available, (pool & 0x8000) != 0);
	}

	internal void InstallClock(WorkerClock sample)
	{
		_passFrame = sample.Frame; sample.Order.CopyTo(_passOrder, 0);
		PassOrderRngSalt = sample.Shuffle; ForcedUpdateRngSalt = sample.Force; InitialPhaseRngSalt = sample.Phase;
		WorkerRngSalt = sample.Worker; FactoryRandom = sample.Factory; DamageModelRandom = sample.Damage; MaterialParticleRandom = sample.Particle;
		_workerSeeds.State = sample.NextWorkerSeed;
		_idleWorkerSeeds.Clear();
		for (int i = sample.IdleWorkerSeeds.Length - 1; i >= 0; i--) _idleWorkerSeeds.Push(sample.IdleWorkerSeeds[i]);
		_workerSeedPoolIncomplete = sample.PoolIncomplete;
		_cameraCycles.Clear();
		foreach (var camera in sample.Cameras)
			_cameraCycles.Add(camera.Id, new() { Order = (int[])camera.Order.Clone(), Round = camera.Round, Salt = camera.Salt });
	}

	private readonly record struct CameraStep(long Round, int Slot, int X, int Y, int Width, int Count)
	{
		internal static CameraStep At(int x, int y, long frame)
		{
			var bounds = CameraUpdateBounds(x, y);
			int count = bounds.Width * bounds.Height;
			long round = Math.DivRem(frame, count, out long slot);
			if (slot < 0) (round, slot) = (round - 1, slot + count);
			return new(round, (int)slot, bounds.X, bounds.Y, bounds.Width, count);
		}

		internal (int X, int Y) Page(int offset) => (X + offset % Width, Y + offset / Width);
	}

	// A private world can recover nearby camera selections from a checkpoint without visiting
	// the pages, allocating workers, or rewinding the live world's scheduler.
	internal sealed class WorkerCameraSchedule(WorkerClock checkpoint)
	{
		private const int NearbyRounds = 4;
		private readonly Dictionary<(int Camera, long Round), int[]> _orders = new();

		internal bool TryPick(int camera, int x, int y, long frame, out (int X, int Y) page)
		{
			page = default;
			var step = CameraStep.At(x, y, frame);
			var key = (camera, step.Round);
			if (!_orders.TryGetValue(key, out var order)) {
				int id = Array.FindIndex(checkpoint.Cameras, item => item.Id == camera);
				if (id < 0) return false;
				var start = checkpoint.Cameras[id];
				if (start.Order.Length != step.Count || start.Salt != checkpoint.Force ||
					step.Round < 0 || start.Round < step.Round - NearbyRounds || start.Round > step.Round + NearbyRounds)
					return false;
				if (start.Round == step.Round) order = start.Order;
				else {
					order = (int[])start.Order.Clone();
					for (long round = start.Round + 1; round <= step.Round; round++) {
						uint seed = Hash((int)round, camera, 0x7a11) ^ start.Salt;
						ShuffleUpdateOrder(order, ref seed);
					}
					Span<int> swaps = stackalloc int[step.Count];
					for (long round = start.Round; round > step.Round; round--) {
						uint seed = Hash((int)round, camera, 0x7a11) ^ start.Salt;
						for (int i = 1; i < order.Length; i++) swaps[i] = ShuffleIndex(i + 1, ref seed);
						for (int i = order.Length - 1; i > 0; i--) {
							int j = swaps[i];
							(order[i], order[j]) = (order[j], order[i]);
						}
					}
				}
				_orders.Add(key, order);
			}
			page = step.Page(order[step.Slot]);
			return true;
		}
	}

	internal void AdvanceIdleClock(long frame)
	{
		if (frame < _passFrame) return;
		while (_passFrame < frame) ShufflePasses(++_passFrame);
		foreach (var (camera, cycle) in _cameraCycles) CameraOrder(camera, cycle.Order.Length, frame / cycle.Order.Length);
		SetFrame(frame);
	}
}
