using NoitaWorld.Core;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Dynamics.Bodies;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Runtime;

/// <summary>A later physical contact belongs to the birth or last cast operation which actually acted on this body.</summary>
internal static class CastBodyContacts
{
	private sealed class State { internal CastEventKey Cause; internal uint Cracks, Blasts; }
	private static readonly ConditionalWeakTable<Body, State> StateByBody = new();
	internal static void Remember(Body body, CastEventKey cause)
	{
		var state = StateByBody.GetOrCreateValue(body);
		if (state.Cause == cause) return;
		state.Cause = cause; state.Cracks = state.Blasts = 0;
	}
	internal static CastEventKey? Next(PhysicsWorld physics, Body body, bool blast = false)
	{
		if (!StateByBody.TryGetValue(body, out var state)) {
			CastEventKey birth; int slot;
			if (OwnerBodies.Current is { } owner && owner.Physics == physics && owner.TryBody(body, out var mirror) && mirror.Birth is { } known) {
				birth = known; slot = mirror.Slot;
			}
			else if (body.UserData is NoitaEntity entity && CastPredictionBridge.TryKey(entity, out birth)) slot = OwnerBodyImage.Slot(entity, body);
			else return null;
			var member = OwnerCastReconciliation.Link(birth, birth.Child((uint)CastEventSite.Body, 9, (uint)slot));
			Remember(body, member); state = StateByBody.GetOrCreateValue(body);
		}
		if (Main.netMode == NetmodeID.MultiplayerClient && (OwnerCastReconciliation.Abandoned(state.Cause) || OwnerCastReconciliation.Closed(state.Cause.Cast))) return null;
		if (Main.netMode == NetmodeID.Server) {
			bool live = false;
			foreach (var peer in NetworkSession.Peers.Values)
				if (peer.Guard.World.Session == state.Cause.Cast.WorldSession && peer.Guard.ActorSession == state.Cause.Cast.ActorSession &&
					!CastPredictionBridge.Finished(peer, state.Cause.Cast)) { live = true; break; }
			if (!live) return null;
		}
		return OwnerCastReconciliation.Link(state.Cause, blast ? state.Cause.Child((uint)CastEventSite.Body, 11, state.Blasts++)
			: state.Cause.Child((uint)CastEventSite.Body, 10, state.Cracks++));
	}
}
