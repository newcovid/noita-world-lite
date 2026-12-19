using System.Buffers.Binary;

namespace NoitaWorld.Core.Entities;

/// <summary>The engine's seed allocator for the shared gameplay stream, main grid, grid particles and new workers.</summary>
internal sealed class NoitaSeedAllocator(uint state)
{
	internal uint State { get; set; } = state;

	// The native pass returns the old state, then advances the allocation stream.
	internal uint Take()
	{
		uint previous = State;
		State = unchecked(previous * 1103515245u + 12345u);
		return previous;
	}

	// The native pass mixes the engine's startup clock with the Unix time and process ID.
	internal static uint FromStartup(uint unixSeconds, double elapsedSeconds, uint processId)
	{
		uint bits = unchecked(unixSeconds - (uint)(long)(elapsedSeconds * 0.051 * unixSeconds));
		bits = ((bits & 0x55555555u) << 1) | ((bits >> 1) & 0x55555555u);
		bits = ((bits & 0x33333333u) << 2) | ((bits >> 2) & 0x33333333u);
		bits = ((bits & 0x0f0f0f0fu) << 4) | ((bits >> 4) & 0x0f0f0f0fu);
		return BinaryPrimitives.ReverseEndianness(bits) ^ processId;
	}

	// The native pass converts the allocated value from signed int and takes one Park–Miller step.
	internal static double MaterialParticleState(uint allocated)
	{
		double state = unchecked((int)allocated);
		if (state >= int.MaxValue) state *= 0.5;
		return NoitaRandom.Step(ref state);
	}
}
