using System;

namespace NoitaWorld.Core.Entities;

/// <summary>Where the costume's wearer is: on its own feet, riding, sitting, lying in a bed, or dead.</summary>
public enum WitchSeat : byte
{
	Free,
	/// <summary>On a mount or in a minecart: crouched on it (stand_crouched).</summary>
	Ride,
	/// <summary>On a mount the rider stands on (the Dark Mage's book): standing.</summary>
	RideStanding,
	/// <summary>On a chair, bench, sofa, throne or toilet, or a mount sat on (the golf cart, the witch's broom): sitting.</summary>
	Sit,
	/// <summary>In a bed: lying (intro_sleep).</summary>
	Sleep,
	/// <summary>Dead: the ragdoll thrown apart as Terraria throws a dead character's parts (lying when there is no ragdoll).</summary>
	Dead,
}

/// <summary>What the wearer's body does beyond moving about.</summary>
public enum WitchAct : byte
{
	None,
	/// <summary>Food and drink, potions included: eat, timed by the item's use.</summary>
	Eat,
	/// <summary>An item raised (life crystal, mirror, summoning item, lamp, umbrella), a rope or pulley held: idle_hold.</summary>
	HoldUp,
	/// <summary>A thrown weapon (shuriken, knife, bomb, boomerang, javelin): throw, timed by the item's use.</summary>
	Throw,
	/// <summary>A lawn mower pushed: push.</summary>
	Push,
	/// <summary>Clinging to or sliding down a wall (climbing claws, shoe spikes): push_start held at its end, the hand on the wall.</summary>
	Cling,
	/// <summary>A shield raised: push_start held at its end.</summary>
	Brace,
	/// <summary>Petting a town pet: grab_item bent down, the hand stroking.</summary>
	Pet,
	/// <summary>A golf club addressed or swung: lower_head, looking down at the ball.</summary>
	LookDown,
	/// <summary>A dash (Shield of Cthulhu, Tabi, Master Ninja Gear, solar armour): slide_start, then slide.</summary>
	Dash,
	/// <summary>Sliding on ice without walking: slide_start, then slide.</summary>
	Slip,
	/// <summary>Dragged or thrown about (the Wall of Flesh's tongue): knockback.</summary>
	Dragged,
}

/// <summary>How the costume's holding arm (player_arm, Noita's arm_r) shows a Terraria item.</summary>
public enum WitchArm : byte
{
	/// <summary>No holding arm: the hands are empty, or the body frame shows the arm itself.</summary>
	None,
	/// <summary>The arm reaches from the shoulder to where Terraria holds the item (a swung sword, a torch, a guitar).</summary>
	ToItem,
	/// <summary>The arm points the way the item is turned (guns, bows, staffs, spell books, yoyos, drills).</summary>
	Aim,
	/// <summary>The arm reaches for the grappling hooks the character hangs from (as Terraria's arm points at them).</summary>
	ToHook,
}

/// <summary>
/// The costume's mapping from Terraria's ways of using and holding items and of riding mounts to Noita's poses. The
/// numbers are Terraria's: Terraria.ID.ItemUseStyleID, ItemHoldStyleID and MountID (WitchSpriteTests checks them against
/// the installed tModLoader).
/// </summary>
public static class WitchRules
{
	public const int UseSwing = 1, UseEatFood = 2, UseThrust = 3, UseHoldUp = 4, UseShoot = 5, UseDrinkLong = 6, UseDrinkOld = 7,
		UseGolfPlay = 8, UseDrinkLiquid = 9, UseHiddenAnimation = 10, UseMowTheLawn = 11, UseGuitar = 12, UseRapier = 13, UseRaiseLamp = 14;
	public const int HoldNone = 0, HoldFront = 1, HoldUp = 2, HoldHeavy = 3, HoldGolfClub = 4, HoldGuitar = 5, HoldLamp = 6, HoldRadio = 7;
	/// <summary>Mounts Terraria draws its rider sitting on (PlayerDrawSet.isSitting): the golf cart, the witch's broom, the spooky wood mount.</summary>
	public const int MountGolfCart = 17, MountWitchBroom = 23, MountSpookyWood = 45;
	/// <summary>The mount its rider stands on: the Dark Mage's tome.</summary>
	public const int MountDarkMageBook = 48;

	/// <summary>The pose for an item in use (Player.itemAnimation running); <paramref name="thrown"/>: a swung item that is not drawn and shoots (it leaves the hand).</summary>
	public static (WitchAct Act, WitchArm Arm) ForUse(int useStyle, bool thrown) => useStyle switch {
		UseSwing => thrown ? (WitchAct.Throw, WitchArm.None) : (WitchAct.None, WitchArm.ToItem),
		UseEatFood or UseDrinkLong or UseDrinkOld or UseDrinkLiquid => (WitchAct.Eat, WitchArm.None),
		UseHoldUp or UseRaiseLamp => (WitchAct.HoldUp, WitchArm.None),
		UseShoot => (WitchAct.None, WitchArm.Aim),
		UseGolfPlay => (WitchAct.LookDown, WitchArm.ToItem),
		UseHiddenAnimation => (WitchAct.None, WitchArm.None),
		UseMowTheLawn => (WitchAct.Push, WitchArm.None),
		// thrust, rapier, guitar and the styles other mods add: the hand goes where the item is
		_ => (WitchAct.None, WitchArm.ToItem),
	};

	/// <summary>The pose for an item held while not in use (Player.HeldItem.holdStyle, drawn by Terraria).</summary>
	public static (WitchAct Act, WitchArm Arm) ForHold(int holdStyle) => holdStyle switch {
		HoldNone => (WitchAct.None, WitchArm.None),
		HoldUp or HoldLamp => (WitchAct.HoldUp, WitchArm.None),
		HoldGolfClub => (WitchAct.LookDown, WitchArm.ToItem),
		// held in front (torches, fishing poles), heavy, guitar, radio and the styles other mods add
		_ => (WitchAct.None, WitchArm.ToItem),
	};

	/// <summary>
	/// How Terraria draws the rider: its sitting flag bends the legs; otherwise leg frame zero stands and the mounted
	/// leg frame (six) crouches. Read the resulting leg frame, including mount hooks, not MountData.bodyFrame (arms) or
	/// its offsets (placement). A mod's other leg frames keep the riding pose until their meaning is known.
	/// </summary>
	public static WitchSeat ForMount(int legFrame, bool sitting) => sitting ? WitchSeat.Sit
		: legFrame == 0 ? WitchSeat.RideStanding : WitchSeat.Ride;

	/// <summary>
	/// What the body shows of an act on a seat: sitting, lying and the dead show none; a crouched rider eats and throws,
	/// and holds anything else in the holding arm.
	/// </summary>
	public static WitchAct BodyAct(WitchSeat seat, WitchAct act) => seat switch {
		WitchSeat.Sit or WitchSeat.Sleep or WitchSeat.Dead => WitchAct.None,
		WitchSeat.Ride => act is WitchAct.Eat or WitchAct.Throw ? act : WitchAct.None,
		_ => act,
	};

	/// <summary>
	/// The holding arm for an item on a seat: none lying or dead; where the body cannot show an act with its own arm
	/// (sitting, a rider raising or pushing something), the arm reaches for the item instead.
	/// </summary>
	public static WitchArm ArmFor(WitchSeat seat, WitchAct act, WitchArm arm, bool itemShown)
	{
		if (seat is WitchSeat.Sleep or WitchSeat.Dead)
			return WitchArm.None;
		if (arm != WitchArm.None || !itemShown)
			return arm;
		// the act moved off the body (BodyAct): the item is still held, so the arm holds it
		return act != WitchAct.None && BodyAct(seat, act) == WitchAct.None ? WitchArm.ToItem : WitchArm.None;
	}

	/// <summary>Acts whose body frames show the arm doing it (no holding arm is drawn over them).</summary>
	public static bool BodyShowsArm(WitchAct act) => act is WitchAct.Eat or WitchAct.HoldUp or WitchAct.Throw or WitchAct.Push or
		WitchAct.Cling or WitchAct.Brace or WitchAct.Pet;
}

/// <summary>
/// What the costume's wearer is doing in a tick, as its host reads it from its own character. <paramref name="Progress"/>
/// is how far the item's use has gone (0 to 1) for the acts timed by it; <paramref name="Held"/>: frozen, webbed or turned to
/// stone, the pose stays as it was; <paramref name="Burning"/>: on fire; <paramref name="Ailing"/>: poisoned or choking.
/// </summary>
public readonly record struct WitchPose(bool OnGround, bool Flying, bool Swimming, bool Moving, bool Running, bool Backwards, bool Rising,
	WitchSeat Seat = WitchSeat.Free, WitchAct Act = WitchAct.None, float Progress = 0, bool Held = false, bool Burning = false, bool Ailing = false);

/// <summary>
/// Picks and advances the body animation of <see cref="WitchSprite"/> the way Noita's player plays it. Moving about: stand,
/// walk / run (burn when on fire), walk_backwards (moving against the facing, as when aiming a wand behind), jump_up,
/// jump_fall, land (once, on touching down from a jump or fall without walking on), fly_idle / fly_move, swim_idle /
/// swim_move, hurt / hurt_fly / hurt_swim (once, when hit), cough (now and then while poisoned or choking) and
/// intro_stand_up (once after respawning, as a run starts in Noita). Seats: stand_crouched riding, the sitting frame of
/// intro_stand_up on a chair, intro_sleep in a bed, intro_sleep's first frame still for the dead. Acts: see
/// <see cref="WitchAct"/>. Frames advance with each animation's frame_wait; one-shot animations (loop="0") hold their last
/// frame; eat and throw follow the item's use. An animation missing from the install falls back to a near one, ending at
/// the stand.
/// </summary>
public sealed class WitchAnimator
{
	/// <summary>Seconds in the air before touching down plays the landing (a step down a ledge does not).</summary>
	public const float LandAfter = 0.15f;
	/// <summary>Seconds between coughs while the wearer is ailing and standing still.</summary>
	public const float CoughEvery = 3.5f;
	public const string Ride = "stand_crouched";
	/// <summary>Noita's opening: the witch lying asleep, then getting up (its sitting frame is the seat).</summary>
	public const string Lie = "intro_sleep", GetUp = "intro_stand_up";
	/// <summary>Where in <see cref="GetUp"/> the witch sits upright (frame 14 of Noita's 21).</summary>
	public const float SitAt = 2f / 3f;

	public string Animation { get; private set; } = WitchSprite.Stand;
	public int Frame { get; private set; }
	/// <summary>A one-shot animation has shown its last frame for its whole wait.</summary>
	public bool Finished { get; private set; }

	/// <summary>Not stepped since <see cref="Reset"/>: the robe has only just been put on.</summary>
	public bool Fresh { get; private set; } = true;
	private float _clock, _airTime, _coughClock;
	private bool _hurt, _respawned;
	private string _oneShot;
	private string _vomit;
	private float _vomitAge;
	private WitchAct _act;
	private float _progress;

	/// <summary>The wearer was hit: hurt plays once (hurt_fly in the air, hurt_swim in water).</summary>
	public void Hurt()
	{
		_hurt = true;
		if (_vomit != null) {
			_vomit = null;
			Frame = 0;
			_clock = 0;
			Finished = false;
		}
	}

	internal void Vomit(bool swimming, float elapsedSeconds)
	{
		_vomit = swimming ? "hurt_swim" : "hurt";
		_vomitAge = elapsedSeconds;
		_hurt = false;
	}

	/// <summary>The wearer came back to life: the witch gets up as at the start of a run (once, unless it moves first).</summary>
	public void Respawned() => _respawned = true;

	public void Reset()
	{
		Animation = WitchSprite.Stand;
		Frame = 0;
		Finished = false;
		_clock = _airTime = _coughClock = _progress = 0;
		_hurt = _respawned = false;
		_oneShot = null;
		_vomit = null;
		_act = WitchAct.None;
		Fresh = true;
	}

	/// <summary>The frame of an animation the costume holds still in a seat or act (null: the animation plays).</summary>
	private readonly record struct Want(string Name, int[] Pin = null, float? Progress = null, bool Restart = false);

	public void Step(SpriteDef sprite, in WitchPose pose, float seconds)
	{
		if (pose.Seat == WitchSeat.Dead) _vomit = null;
		if (sprite == null) return;
		if (pose.Held) {
			if (_vomit != null) _vomitAge += seconds;
			return;
		}
		Fresh = false;
		if (_vomit != null) {
			if (sprite.Animations.TryGetValue(_vomit, out var retch) && _vomitAge < retch.FrameCount * retch.FrameWait) {
				Animation = _vomit;
				Frame = Math.Min(retch.FrameCount - 1, (int)(_vomitAge / retch.FrameWait));
				_vomitAge += seconds;
				_oneShot = null;
				Finished = false;
				return;
			}
			_vomit = null;
		}
		Want want = Choose(sprite, pose, seconds);
		string name = Resolve(sprite, want.Name);
		if (name != Animation || want.Restart)
			Switch(sprite, name, want.Restart);
		RectAnimation a = sprite.Get(Animation);
		if (a == null)
			return;
		if (want.Pin != null && name == want.Name) {
			// held frames (alternating when there are two) at the animation's pace
			_clock += seconds;
			int i = (int)(_clock / Math.Max(0.001f, a.FrameWait * 2)) % want.Pin.Length;
			Frame = Math.Clamp(want.Pin[i], 0, a.FrameCount - 1);
			Finished = true;
		}
		else if (want.Progress is float t && name == want.Name) {
			Frame = Math.Clamp((int)(t * a.FrameCount), 0, a.FrameCount - 1);
			Finished = t >= 1;
		}
		else
			Advance(sprite, seconds);
	}

	/// <summary>The frame of <see cref="GetUp"/> the witch sits in.</summary>
	public static int SitFrame(SpriteDef s) => s.Animations.TryGetValue(GetUp, out RectAnimation a) ? Math.Min(a.FrameCount - 1, (int)MathF.Round(a.FrameCount * SitAt)) : 0;

	private Want Choose(SpriteDef s, in WitchPose p, float seconds)
	{
		WitchAct act = WitchRules.BodyAct(p.Seat, p.Act);
		// a new use of an item restarts the acts timed by it
		bool restart = act != _act || (act is WitchAct.Eat or WitchAct.Throw && p.Progress + 0.001f < _progress);
		bool entering = act != _act;
		_act = act;
		_progress = p.Progress;
		switch (p.Seat) {
			case WitchSeat.Dead:
				Clear();
				return new Want(Lie, new[] { 0 });
			case WitchSeat.Sleep:
				Clear();
				return new Want(Lie);
			case WitchSeat.Sit:
				Clear();
				return new Want(GetUp, new[] { SitFrame(s) });
			case WitchSeat.Ride:
				Clear();
				return act switch {
					WitchAct.Eat => new Want("eat", Progress: p.Progress, Restart: restart),
					WitchAct.Throw => new Want("throw_crouched", Progress: p.Progress, Restart: restart),
					_ => new Want(Ride),
				};
			case WitchSeat.RideStanding:
				Clear();
				return new Want(WitchSprite.Stand);
		}
		switch (act) {
			case WitchAct.Eat:
				return Act(new Want("eat", Progress: p.Progress, Restart: restart));
			case WitchAct.Throw:
				return Act(new Want("throw", Progress: p.Progress, Restart: restart));
			case WitchAct.HoldUp:
				return Act(new Want("idle_hold"));
			case WitchAct.Push:
				return Act(new Want("push"));
			case WitchAct.Cling or WitchAct.Brace:
				return Act(new Want("push_start", new[] { Last(s, "push_start") }));
			case WitchAct.Pet: {
				int mid = s.Animations.TryGetValue("grab_item", out RectAnimation g) ? (g.FrameCount - 1) / 2 : 0;
				return Act(new Want("grab_item", new[] { Math.Max(0, mid - 1), mid }));
			}
			case WitchAct.LookDown:
				return Act(new Want("lower_head"));
			case WitchAct.Dragged:
				return Act(new Want("knockback"));
			case WitchAct.Dash or WitchAct.Slip:
				// slide_start once, then the slide
				if (entering && s.Animations.ContainsKey("slide_start"))
					_oneShot = "slide_start";
				if (_oneShot == "slide_start" && !(Animation == "slide_start" && Finished))
					return new Want("slide_start");
				_oneShot = null;
				return new Want("slide");
		}
		// coming out of a dash or a slip standing: slide_end once
		bool slideEnds = entering && (Animation is "slide" or "slide_start") && p.OnGround && !p.Moving;
		return new Want(Moving(s, p, seconds, slideEnds));
	}

	/// <summary>An act's animation: it cancels the one-shots of moving about.</summary>
	private Want Act(Want w)
	{
		Clear();
		return w;
	}

	private void Clear()
	{
		_oneShot = null;
		_hurt = _respawned = false;
		_airTime = _coughClock = 0;
	}

	private static int Last(SpriteDef s, string name) => s.Animations.TryGetValue(name, out RectAnimation a) ? a.FrameCount - 1 : 0;

	private string Moving(SpriteDef s, in WitchPose p, float seconds, bool slideEnds)
	{
		string state = p.Swimming ? p.Moving ? "swim_move" : "swim_idle"
			: p.Flying ? p.Moving ? "fly_move" : "fly_idle"
			: !p.OnGround ? p.Rising ? "jump_up" : "jump_fall"
			: p.Moving ? p.Backwards ? "walk_backwards" : p.Burning ? "burn" : p.Running ? "run" : "walk"
			: WitchSprite.Stand;
		bool landed = p.OnGround && !p.Swimming && _airTime >= LandAfter;
		_airTime = !p.OnGround && !p.Swimming ? _airTime + seconds : 0;
		bool still = state == WitchSprite.Stand;
		if (landed && still && s.Animations.ContainsKey("land"))
			_oneShot = "land";
		if (slideEnds && s.Animations.ContainsKey("slide_end"))
			_oneShot = "slide_end";
		// after respawning: getting up once standing still (falling onto the spawn point keeps it waiting; moving off drops it)
		if (_respawned && (still || p.Moving || p.Flying || p.Swimming)) {
			_respawned = false;
			if (still && s.Animations.ContainsKey(GetUp))
				_oneShot = GetUp;
		}
		// now and then a cough while poisoned or choking, standing still
		_coughClock = p.Ailing && still ? _coughClock + seconds : 0;
		if (_coughClock >= CoughEvery && _oneShot == null && s.Animations.ContainsKey("cough")) {
			_coughClock = 0;
			_oneShot = "cough";
		}
		if (_hurt) {
			_hurt = false;
			string hurt = p.Swimming ? "hurt_swim" : !p.OnGround ? "hurt_fly" : "hurt";
			if (s.Animations.ContainsKey(hurt))
				_oneShot = hurt;
		}
		if (_oneShot != null) {
			// a one-shot gives way to any other state (a hurt to none while its own state lasts), and ends after its last frame
			bool hurtGoesOn = _oneShot == "hurt" && p.OnGround && !p.Swimming || _oneShot == "hurt_fly" && !p.OnGround && !p.Swimming ||
				_oneShot == "hurt_swim" && p.Swimming;
			if ((!still && !hurtGoesOn) || (Animation == _oneShot && Finished))
				_oneShot = null;
			else
				return _oneShot;
		}
		return state;
	}

	/// <summary>The state's animation, or the nearest one the sprite has.</summary>
	public static string Resolve(SpriteDef s, string name)
	{
		for (int guard = 0; guard < 8 && name != WitchSprite.Stand && !s.Animations.ContainsKey(name); guard++)
			name = name switch {
				"run" or "walk_backwards" or "burn" => "walk",
				"fly_move" or "knockback" => "fly_idle",
				"fly_idle" or "swim_idle" => "jump_fall",
				"swim_move" => "swim_idle",
				Ride or "eat" or "grab_item" => "crouch",
				"throw_crouched" => "throw",
				"throw" => "throw_old",
				"push" => "push_start",
				"slide" => "slide_start",
				_ => WitchSprite.Stand,
			};
		return name;
	}

	private void Switch(SpriteDef s, string name, bool restart)
	{
		RectAnimation from = s.Get(Animation), to = s.Get(name);
		Animation = name;
		Finished = false;
		// walk, run, burn and walk_backwards share their strip in Noita's sheet: the step goes on where it was
		if (!restart && from != null && to != null && from.PosX == to.PosX && from.PosY == to.PosY && from.FrameCount == to.FrameCount && to.Loop)
			return;
		Frame = 0;
		_clock = 0;
	}

	private void Advance(SpriteDef s, float seconds)
	{
		RectAnimation a = s.Get(Animation);
		if (a == null)
			return;
		Frame = Math.Clamp(Frame, 0, a.FrameCount - 1);
		float wait = Math.Max(0.001f, a.FrameWait);
		_clock += seconds;
		while (_clock >= wait) {
			_clock -= wait;
			if (Frame + 1 < a.FrameCount)
				Frame++;
			else if (a.Loop)
				Frame = 0;
			else {
				Finished = true;
				_clock = 0;
				break;
			}
		}
	}
}
