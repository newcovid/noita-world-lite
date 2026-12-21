using System;

namespace NoitaWorld.Core.Entities;

/// <summary>Sine wave pass (native): rotate the current velocity by m*sin(freq*lifetime), then increment.</summary>
public sealed class SineWaveMotion() : NoitaComponent("SineWaveComponent"), IOrdered
{
	// Apply the velocity edit before this frame's projectile movement.
	public int Order => 36;
	public override bool UsesTerrainScope => false;

	private uint _cachedVersion = uint.MaxValue;
	private float _freq, _m;
	private int _lifetime;
	private bool _hasUnboxedLifetime, _dirtyLifetime;

	protected override void OnBeforeFieldBagRead()
	{
		if (_dirtyLifetime) {
			_dirtyLifetime = false;
			base.Set("lifetime", _lifetime);
		}
	}

	public override object Get(string field)
	{
		if (!HasDirectFieldBagAccess && _hasUnboxedLifetime && field == "lifetime")
			return _lifetime;
		return base.Get(field);
	}

	public override void Set(string field, object value)
	{
		if (!HasDirectFieldBagAccess && field == "lifetime") {
			if (value is int lt) {
				_lifetime = lt;
				_hasUnboxedLifetime = true;
				_dirtyLifetime = true;
				return;
			}
			_hasUnboxedLifetime = false;
			_dirtyLifetime = false;
		}
		base.Set(field, value);
	}

	internal bool PrepareForParallel()
	{
		if (!LifecycleAdded || HasDirectFieldBagAccess)
			return false;
		if (_cachedVersion != FieldVersion) {
			int lifetime = _hasUnboxedLifetime ? _lifetime : I("lifetime", -1);
			_freq = F("sinewave_freq", 1);
			_m = F("sinewave_m", .6f);
			_lifetime = lifetime;
			_hasUnboxedLifetime = true;
			_cachedVersion = FieldVersion;
		}
		return true;
	}

	internal bool TryComputeParallelStep(float curVx, float curVy, out float nextVx, out float nextVy, out int nextLifetime)
	{
		if (!LifecycleAdded || HasDirectFieldBagAccess || _cachedVersion != FieldVersion) {
			nextVx = curVx;
			nextVy = curVy;
			nextLifetime = 0;
			return false;
		}
		int lifetime = _lifetime;
		float angle = (float)Math.Sin(_freq * lifetime) * _m;
		float cos = (float)Math.Cos(angle), sin = (float)Math.Sin(angle);
		nextVx = curVx * cos - curVy * sin;
		nextVy = curVy * cos + curVx * sin;
		nextLifetime = unchecked(lifetime + 1);
		return true;
	}

	internal void CommitParallelStep(int nextLifetime)
	{
		_lifetime = nextLifetime;
		_hasUnboxedLifetime = true;
		_dirtyLifetime = true;
	}

	public override void Update()
	{
		if (!Entity.TryGetFastVelocity(out float vx, out float vy)) return;
		int lifetime;
		float freq, m;
		if (!HasDirectFieldBagAccess && _cachedVersion == FieldVersion) {
			lifetime = _lifetime;
			freq = _freq;
			m = _m;
		}
		else {
			lifetime = _hasUnboxedLifetime && !HasDirectFieldBagAccess ? _lifetime : I("lifetime", -1);
			freq = F("sinewave_freq", 1);
			m = F("sinewave_m", .6f);
			if (!HasDirectFieldBagAccess) {
				_freq = freq;
				_m = m;
				_lifetime = lifetime;
				_hasUnboxedLifetime = true;
				_cachedVersion = FieldVersion;
			}
		}
		float angle = (float)Math.Sin(freq * lifetime) * m;
		float cos = (float)Math.Cos(angle), sin = (float)Math.Sin(angle);
		Entity.TrySetFastVelocity(vx * cos - vy * sin, vy * cos + vx * sin);
		int nextLifetime = unchecked(lifetime + 1);
		if (!HasDirectFieldBagAccess) {
			_lifetime = nextLifetime;
			_hasUnboxedLifetime = true;
			_dirtyLifetime = true;
		}
		else {
			base.Set("lifetime", nextLifetime);
		}
	}
}
