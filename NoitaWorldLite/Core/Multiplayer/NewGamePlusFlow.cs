using System;

namespace NoitaWorld.Core.Multiplayer;

public enum NewGamePlusStage : byte { None, Countdown, Recall }

public enum NewGamePlusStep : byte { Wait, Announce, Recall, Stop, Apply }

/// <summary>
/// New Game+ in a multiplayer run (MP S5), on the main server. A request starts a ten-second countdown everyone is told
/// about; then the players in sub-worlds are recalled to the main world. The round goes on once every player is back in
/// the main world and no sub-world server holds a save; sub-world servers that have not exited a minute after the recall
/// are stopped. A player still joining the main world is waited for at most a minute.
/// </summary>
public sealed class NewGamePlusFlow
{
	public const int Seconds = 10, Frames = 60, Grace = 60 * Frames;

	public NewGamePlusStage Stage { get; private set; }
	public int FromWorld { get; private set; }
	public int NextRound { get; private set; }
	public int Player { get; private set; } = -1;
	public string PlayerName { get; private set; } = "";
	private long _start, _recall;
	private int _announced = -1;
	private bool _stopped;

	public bool Busy => Stage != NewGamePlusStage.None;

	/// <summary>Starts the countdown; false when New Game+ is already on its way.</summary>
	public bool Request(int fromWorld, int nextRound, int player, string name, long frame)
	{
		if (Busy || nextRound < 1)
			return false;
		(Stage, FromWorld, NextRound, Player, PlayerName) = (NewGamePlusStage.Countdown, fromWorld, nextRound, player, name ?? "");
		(_start, _announced, _stopped) = (frame, -1, false);
		return true;
	}

	public int SecondsLeft(long frame) => Stage != NewGamePlusStage.Countdown ? 0 :
		(int)Math.Clamp((_start + Seconds * Frames - frame + Frames - 1) / Frames, 0, Seconds);

	/// <summary>What to do this frame.</summary>
	public NewGamePlusStep Tick(long frame, bool everyoneHome, bool serversGone, bool everyoneJoined)
	{
		switch (Stage) {
			case NewGamePlusStage.Countdown:
				if (frame >= _start + Seconds * Frames) {
					Stage = NewGamePlusStage.Recall;
					_recall = frame;
					return NewGamePlusStep.Recall;
				}
				int left = SecondsLeft(frame);
				if (left != _announced) {
					_announced = left;
					return NewGamePlusStep.Announce;
				}
				return NewGamePlusStep.Wait;
			case NewGamePlusStage.Recall:
				if (everyoneHome && serversGone && (everyoneJoined || frame - _recall > Grace)) {
					Stage = NewGamePlusStage.None;
					return NewGamePlusStep.Apply;
				}
				if (!serversGone && !_stopped && frame - _recall > Grace) {
					_stopped = true;
					return NewGamePlusStep.Stop;
				}
				return NewGamePlusStep.Recall;
			default:
				return NewGamePlusStep.Wait;
		}
	}

	/// <summary>Forgets a request (the run ended otherwise).</summary>
	public void Reset() => (Stage, Player, PlayerName, _announced) = (NewGamePlusStage.None, -1, "", -1);
}
