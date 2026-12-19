using System;

namespace NoitaWorld.Core.Entities;

/// <summary>Native AudioLoopComponent requests, separate from a client's disposable playback handle.</summary>
public sealed class AudioLoopComponent : NoitaComponent
{
	private long _createdFrame;
	private Vec2 _previousPosition;
	private bool _autoplayAccounted;

	public AudioLoopComponent() : base("AudioLoopComponent") { }

	public bool Active { get; private set; }
	public float Volume { get; private set; }
	public float Intensity { get; private set; }
	public float? Intensity2 { get; private set; }
	public float? Speed { get; private set; }
	protected override bool InitializeWhileDisabled => true;
	private bool Autoplays => B("auto_play") || Enabled && B("auto_play_if_enabled");

	internal bool AccountAutoplay()
	{
		if (LifecycleAdded || _autoplayAccounted || !Autoplays) return false;
		_autoplayAccounted = true;
		return true;
	}

	public override void OnAdded()
	{
		_createdFrame = World.Frame;
		if (Autoplays)
			Drive(1, null);
	}

	protected override void OnEnabledChanged(bool enabled)
	{
		if (!enabled)
			Stop(World.Frame);
		else if (B("play_on_component_enable"))
			Drive(1, null);
	}

	public override void Update()
	{
		if (!Active)
			return;
		Volume -= F("volume_autofade_speed");
		if (Volume <= 0 || !float.IsFinite(Volume))
			Stop(World.Frame);
		else {
			Vec2 position = new(Entity.X, Entity.Y);
			Speed = null;
			if (B("set_speed_parameter")) {
				float dx = B("set_speed_parameter_only_based_on_y_movement") ? 0 : position.X - _previousPosition.X;
				float dy = B("set_speed_parameter_only_based_on_x_movement") ? 0 : position.Y - _previousPosition.Y;
				Speed = MathF.Sqrt(dx * dx + dy * dy);
			}
			_previousPosition = position;
			World.PresentAudioLoop(this);
		}
	}

	internal void Drive(float intensity, float? intensity2)
	{
		bool starting = !Active;
		if (starting)
			_previousPosition = new Vec2(Entity.X, Entity.Y);
		Volume = 1;
		Intensity = intensity;
		Intensity2 = intensity2;
		Active = true;
		if (starting) {
			if (!_autoplayAccounted) World.StartAudioLoop(this);
			_autoplayAccounted = false;
		}
		World.PresentAudioLoop(this);
	}

	internal void Removed() => Stop(Math.Max(World.Frame, _createdFrame + 2));

	internal void Ended()
	{
		Active = false;
		Volume = 0;
		Speed = null;
	}

	private void Stop(long frame)
	{
		if (!Active)
			return;
		Ended();
		World.StopAudioLoop(this, frame);
	}
}
