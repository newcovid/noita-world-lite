using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>Noita's sampling gate, shared by consumers of the same DamageModel scan.</summary>
public static class DamageModelCellScan
{
	internal sealed class Sample
	{
		public long Frame = long.MinValue;
		public bool Due;
		public bool HasCheck;
		public bool DirtyCheck;
		public int LastCheckX;
		public int LastCheckY;
		public int LastCheckTime;
		public int LastMaterialDamageFrame;
		public uint LastFieldVersion = uint.MaxValue;

		internal void Flush(NoitaComponent component)
		{
			if (!DirtyCheck) return;
			DirtyCheck = false;
			component.Set("mLastCheckX", LastCheckX);
			component.Set("mLastCheckY", LastCheckY);
			component.Set("mLastCheckTime", LastCheckTime);
			LastFieldVersion = component.FieldVersion;
		}
	}

	internal static void RecordDamageFeedback(NoitaComponent damage, uint kinds)
	{
		// The native pass enables the clock write unless the hit is pure fire or includes material or drowning.
		const uint MaterialOrDrowning = 0x120;
		if (kinds == AnimalDamageReaction.Fire || (kinds & MaterialOrDrowning) != 0) return;
		int frame = unchecked((int)damage.World.Frame);
		if (unchecked(frame - damage.I("mLastMaterialDamageFrame")) > 4)
			damage.Set("mLastMaterialDamageFrame", frame);
	}

	public static bool Due(NoitaComponent damage)
	{
		var sample = damage.DamageScanSample ??= new Sample();
		long now = damage.World.Frame;
		if (sample.Frame == now) return sample.Due;
		sample.Frame = now;
		var entity = damage.Entity;
		int frame = unchecked((int)now);
		int ex = (int)entity.X, ey = (int)entity.Y;
		int lastMatDmgFrame;
		if (!damage.HasDirectFieldBagAccess && sample.HasCheck && sample.LastFieldVersion == damage.FieldVersion) {
			lastMatDmgFrame = sample.LastMaterialDamageFrame;
		}
		else {
			lastMatDmgFrame = damage.I("mLastMaterialDamageFrame");
			sample.LastMaterialDamageFrame = lastMatDmgFrame;
			if (!sample.DirtyCheck || damage.HasDirectFieldBagAccess) {
				sample.LastCheckTime = damage.I("mLastCheckTime");
				sample.LastCheckX = damage.I("mLastCheckX");
				sample.LastCheckY = damage.I("mLastCheckY");
			}
			sample.HasCheck = !damage.HasDirectFieldBagAccess;
			sample.LastFieldVersion = damage.FieldVersion;
		}
		sample.Due = frame == unchecked(lastMatDmgFrame + 1) ||
			unchecked(frame - sample.LastCheckTime) > 20 || ex != sample.LastCheckX || ey != sample.LastCheckY;
		if (sample.Due) {
			if (!damage.HasDirectFieldBagAccess) {
				sample.LastCheckX = ex;
				sample.LastCheckY = ey;
				sample.LastCheckTime = frame;
				sample.HasCheck = true;
				sample.DirtyCheck = true;
				sample.LastFieldVersion = damage.FieldVersion;
			}
			else {
				damage.Set("mLastCheckX", ex);
				damage.Set("mLastCheckY", ey);
				damage.Set("mLastCheckTime", frame);
			}
		}
		return sample.Due;
	}
}
