using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Wand;

/// <summary>A wand's stats, in Noita units (frames, degrees, mana).</summary>
public sealed class WandStats
{
	public int ActionsPerRound { get; set; } = 1;
	public bool Shuffle { get; set; }
	/// <summary>Recharge time in frames.</summary>
	public int ReloadTime { get; set; } = 20;
	/// <summary>Cast delay in frames.</summary>
	public int FireRateWait { get; set; } = 10;
	public float SpreadDegrees { get; set; }
	public float SpeedMultiplier { get; set; } = 1;
	public int Capacity { get; set; } = 5;
	public float ManaMax { get; set; } = 300;
	/// <summary>Mana regained per second.</summary>
	public float ManaChargeSpeed { get; set; } = 100;
	public List<string> AlwaysCasts { get; private set; } = new();

	public WandStats Clone()
	{
		var s = (WandStats)MemberwiseClone();
		s.AlwaysCasts = new List<string>(AlwaysCasts);
		return s;
	}
}

/// <summary>One finite card or a stack of unlimited cards for a single deck action.</summary>
public sealed class WandSlot
{
	public Guid CardId { get; }
	public string ActionId { get; set; }
	private int _usesRemaining = -1;
	public int UsesRemaining {
		get => _usesRemaining;
		set {
			if (Count > 1 && value >= 0) throw new InvalidOperationException("A finite spell slot must contain one card.");
			_usesRemaining = value;
		}
	}
	public int Count { get; }

	public WandSlot(string actionId, int usesRemaining = -1, Guid cardId = default, int count = 1)
	{
		if (usesRemaining >= 0 && count > 1) throw new ArgumentOutOfRangeException(nameof(count), "A finite spell slot must contain one card.");
		CardId = cardId == Guid.Empty ? Guid.NewGuid() : cardId;
		ActionId = actionId;
		Count = count;
		UsesRemaining = usesRemaining;
	}
}

/// <summary>Runtime state of one wand: stats, slots, mana and timers, plus its gun.lua deck state.</summary>
public sealed class WandState
{
	public WandStats Stats { get; set; } = new();
	public WandSlot[] Slots { get; set; } = new WandSlot[5];
	public float Mana { get; set; } = 300;
	/// <summary>Game frame from which the wand may cast again.</summary>
	public long NextCastFrame { get; set; }
	public long CastDelayStartFrame { get; set; }
	public long CastDelayEndFrame { get; set; }
	public long ManaFlashEndFrame { get; set; }
	public const int ManaFlashFrames = 30;
	/// <summary>Set while a recharge is running: the frame it started and its length.</summary>
	public long ReloadStartFrame { get; set; }
	public long ReloadEndFrame { get; set; }

	/// <summary>Opaque gun.lua deck/discard/hand state owned by <see cref="WandEngine"/>.</summary>
	internal object LuaDeck { get; set; }
	internal double LuaCardsDrawn { get; set; }
	internal Entities.EntityWorld PredictionOwner { get; init; }
	internal bool LuaUnlimited { get; set; }
	internal bool DeckDirty { get; set; } = true;

	internal WandState CopyPhysical(Entities.EntityWorld predictionOwner = null)
	{
		var slots = new WandSlot[Slots.Length];
		for (int i = 0; i < slots.Length; i++)
			if (Slots[i] is { } card)
				slots[i] = new(card.ActionId, card.UsesRemaining, card.CardId, card.Count);
		return new WandState {
			Stats = Stats.Clone(), Slots = slots, Mana = Mana, PredictionOwner = predictionOwner,
			NextCastFrame = NextCastFrame, CastDelayStartFrame = CastDelayStartFrame, CastDelayEndFrame = CastDelayEndFrame,
			ManaFlashEndFrame = ManaFlashEndFrame, ReloadStartFrame = ReloadStartFrame, ReloadEndFrame = ReloadEndFrame,
		};
	}

	/// <summary>Call after changing slots or stats so the deck is rebuilt (and reshuffled) on the next cast.</summary>
	public void MarkDirty() => DeckDirty = true;

	public bool CanCast(long frame) => frame >= NextCastFrame;

	public void RegenerateMana(int frames = 1) => Mana = Math.Min(Stats.ManaMax, Mana + Stats.ManaChargeSpeed / WorldScale.TicksPerSecondF * frames);
}
