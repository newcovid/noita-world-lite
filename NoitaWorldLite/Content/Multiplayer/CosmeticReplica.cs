using NoitaWorld.Core;
using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.Audio;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.UI;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>
/// The cosmetic side of the server's Noita entities for its clients (MP S3): particles, sprite effects (explosions, hits,
/// muzzle flashes), flashes of light, sounds and camera shakes. Each tick the server gathers what its particle system and
/// <see cref="Cosmetics"/> made and sends every client what happened around its player, within the traffic budget (when
/// it is short, the tick's cosmetics are left out for that client). Clients play them in a particle system of their own.
/// </summary>
public sealed class CosmeticReplica : ModSystem
{
	private const string MuzzleImageRoot = "data/particles/muzzle_flashes/";
	private const int MaxSpriteShotsPerPeer = 24;
	private static readonly List<SpriteShot> MuzzleBirths = new(MaxSpriteShotsPerPeer);
	private static readonly float[] StaticTint = new float[4];
	private static CosmeticBatch _tick = new();
	private static readonly CosmeticBatch PeerBatch = new();
	private static readonly MemoryStream SendStream = new(4096);
	private static int _sendPayloadBytes;
	internal static readonly Particles ClientParticles = new();
	internal static readonly Effects ClientEffects = new();
	// Other viewers still reconstruct these emitters from EntityLook. The caster receives the keyed members.
	internal static readonly List<ParticleShot> OwnerParticles = new();
	internal static readonly List<Core.Cells.FireParticles.Record> OwnerFire = new();
	internal static readonly List<Effects.Fx> OwnerFx = new();
	public static long Sent, Dropped, Received;
	internal static long AmbientAdmitted, AmbientExpired;
	internal static double LastBatchAgeMs;
	internal static uint LastAmbientCatchUpTicks;

	public override void Load()
	{
		MatterFlightReplica.Install();
		if (!Main.dedServ)
			On_Main.DrawProjectiles += Draw;
	}

	public override void Unload()
	{
		MatterFlightReplica.Uninstall();
		if (!Main.dedServ)
			On_Main.DrawProjectiles -= Draw;
	}

	public override void ModifyInterfaceLayers(List<GameInterfaceLayer> layers)
	{
		int at = layers.FindIndex(layer => layer.Name == "Vanilla: Mouse Text");
		layers.Insert(at < 0 ? layers.Count : at, new LegacyGameInterfaceLayer("NoitaWorld: Combat feedback", () => {
			NativeDamageNumbers.Draw(Main.spriteBatch);
			return true;
		}, InterfaceScaleType.None));
	}

	public static void Clear()
	{
		ClientParticles.Clear();
		ClientEffects.Clear();
		OwnerParticles.Clear(); OwnerFire.Clear(); OwnerFx.Clear();
		MuzzleBirths.Clear();
		NativeDamageNumbers.Clear();
		FogApertureReplica.Clear();
		NativeSoundReplica.Clear();
		AmbientAdmitted = AmbientExpired = 0;
		LastBatchAgeMs = 0;
		LastAmbientCatchUpTicks = 0;
		_tick.Clear();
		PeerBatch.Clear();
		SendStream.SetLength(0);
	}

	internal static bool IsMuzzle(string file) => file?.StartsWith(MuzzleImageRoot, StringComparison.OrdinalIgnoreCase) == true;

	internal static void PrepareMuzzleTextures()
	{
		if (NoitaRuntime.Vfs is not { } vfs) return;
		foreach (string file in vfs.List(MuzzleImageRoot)) {
			if (file.EndsWith(".png", StringComparison.Ordinal) && NoitaRuntime.Texture1x(file) is { IsLoaded: false } texture)
				texture.Wait?.Invoke();
		}
	}

	internal static bool RecordMuzzleBirth(string file, string animation, Vector2 at, float rotation, Vector2 scale, Color tint,
		bool additive, SpriteParticleLayer layer, CastStamp stamp = null)
	{
		if (!IsMuzzle(file) || MuzzleBirths.Count == MaxSpriteShotsPerPeer || tint.A == 0)
			return false;
		byte flags = SpriteShot.LayerBits(layer);
		if (additive) flags |= SpriteShot.Additive;
		if (layer == SpriteParticleLayer.AfterScene) flags |= SpriteShot.Emissive;
		MuzzleBirths.Add(new(file, animation, at.X, at.Y, 0, 0, rotation, 0, scale.X, scale.Y, 0, 0, 0, 0,
			tint.PackedValue, StaticTint, StaticTint, 1, flags, 0, 1) { Stamp = stamp });
		return true;
	}

	/// <summary>Server, before sending to each peer: this tick's particles, effects as their makers left them, lights, sounds, shakes.</summary>
	public static void Collect()
	{
		var b = _tick;
		b.Clear();
		b.Tick = (uint)Main.GameUpdateCount;
		b.SampledAt = Environment.TickCount64;
		b.Sprites.AddRange(MuzzleBirths);
		MuzzleBirths.Clear();
		FogApertureReplica.Collect(b);
		if (TWorld.Instance is { } w) {
			w.Particles.Forward ??= new();
			w.Effects.Forward ??= new();
			b.Particles.AddRange(w.Particles.Forward);
			b.Fire.AddRange(w.Particles.FireForward);
			b.Particles.AddRange(OwnerParticles);
			b.Fire.AddRange(OwnerFire);
			w.Effects.Forward.AddRange(OwnerFx);
			foreach (Effects.Fx f in w.Effects.Forward) {
				if (f.Layer == SpriteParticleLayer.AfterScene || f.Sprite?.File is not { } file)
					continue;
				// Blood.Spray creates this sprite after the authoritative hit, including when the caster owns local presentation.
				var stamp = f is { Layer: SpriteParticleLayer.Legacy, AuthoritativeBloodSplatter: true, Stamp.OwnerOnly: false } ? null : f.Stamp;
				b.Sprites.Add(new(file, f.Anim?.Name, f.Pos.X, f.Pos.Y, f.Vel.X, f.Vel.Y, f.Rotation, f.AngularVel, f.Scale.X, f.Scale.Y, f.ScaleVel.X, f.ScaleVel.Y, f.Gravity, f.Slowdown,
					f.Color.PackedValue, new[] { f.Rgba.X, f.Rgba.Y, f.Rgba.Z, f.Rgba.W }, new[] { f.RgbaVel.X, f.RgbaVel.Y, f.RgbaVel.Z, f.RgbaVel.W },
					f.FadeStart, (byte)((f.Additive ? SpriteShot.Additive : 0) | (f.Emissive ? SpriteShot.Emissive : 0) | (f.Centered ? SpriteShot.Centered : 0) |
						(f.ExplosionAnimation ? SpriteShot.ExplosionAnimation : 0) | SpriteShot.LayerBits(f.Layer)),
					(ushort)Math.Clamp(f.Age, 0, ushort.MaxValue), (ushort)Math.Clamp(f.Lifetime, 0, ushort.MaxValue)) { Stamp = stamp });
			}
			w.Particles.Forward.Clear();
			w.Particles.FireForward.Clear();
			w.Effects.Forward.Clear();
		}
		OwnerParticles.Clear(); OwnerFire.Clear(); OwnerFx.Clear();
		b.Lights.AddRange(Cosmetics.Lights);
		b.Sounds.AddRange(Cosmetics.Sounds);
		b.Shakes.AddRange(Cosmetics.Shakes);
		b.DamageNumbers.AddRange(NativeDamageNumbers.Outgoing);
		NativeDamageNumbers.Outgoing.Clear();
		Cosmetics.Lights.Clear();
		Cosmetics.Sounds.Clear();
		Cosmetics.Shakes.Clear();
		NativeSoundReplica.Collect(b);
		_tick = b;
	}

	/// <summary>World px from the player beyond which a Noita camera shake has fallen off to nothing (about twice the view's width); nearer, the client falls it off.</summary>
	private const float ShakeReach = 4000;

	/// <summary>Server: what of this tick's cosmetics happened around the peer's player.</summary>
	public static void Send(NetworkPeer peer)
	{
		if (_tick.Empty)
			return;
		Vector2 c = Main.player[peer.Guard.Sender].Center;
		float hx = Math.Clamp(peer.ViewWidth / 2f + 480, 1100, 2400), hy = Math.Clamp(peer.ViewHeight / 2f + 360, 700, 1600);
		bool Near(float x, float y) => Math.Abs(x - c.X) <= hx && Math.Abs(y - c.Y) <= hy;
		uint actor = peer.Guard.ActorSession;
		bool Recipient(CastStamp stamp) => stamp?.OwnerOnly != true || stamp.Key.Cast.ActorSession == actor;
		int TagBytes(CastStamp stamp) => CastMemberWriter.VisibleTo(stamp?.Key,actor) ? CastMemberWriter.MaxEntryBytes : 0;
		var b = PeerBatch;
		b.Clear();
		b.Tick = _tick.Tick;
		b.SampledAt = _tick.SampledAt;
		Vector2 listener = NoitaScale.FromWorld(c);
		int nativeSoundBytes = NativeSoundReplica.CopyForPeer(peer, _tick, b, listener);
		foreach (var number in _tick.DamageNumbers)
			if (number.Sendable && Near(number.X, number.Y)) b.DamageNumbers.Add(number);
		int particleBudget = Protocol.MaxBody - 18 - sizeof(long) - nativeSoundBytes - b.DamageNumbers.Count * CosmeticBatch.DamageNumberBytes -
			300 * CosmeticBatch.ParticleBytes;
		foreach (ParticleShot p in _tick.Particles) {
			if (particleBudget < CosmeticBatch.ParticleBytes || b.Particles.Count == CosmeticBatch.MaxParticles)
				break;
			int bytes = p.Bytes + TagBytes(p.Stamp);
			if (bytes > particleBudget || !p.Sendable || !Near(p.X, p.Y) || !Recipient(p.Stamp))
				continue;
			b.Particles.Add(p);
			particleBudget -= bytes;
		}
		foreach (Core.Cells.FireParticles.Record fire in _tick.Fire) {
			if (particleBudget < CosmeticBatch.FireBytes || b.Fire.Count == CosmeticBatch.MaxParticles) break;
			int bytes = CosmeticBatch.FireBytes + TagBytes(fire.Stamp);
			if (bytes > particleBudget || !CosmeticBatch.SendableFire(fire) || !Near(fire.X * NoitaScale.Px, fire.Y * NoitaScale.Px) || !Recipient(fire.Stamp)) continue;
			b.Fire.Add(fire);
			particleBudget -= bytes;
		}
		foreach (SpriteShot s in _tick.Sprites)
			if (s.Sendable && Near(s.X, s.Y) && Recipient(s.Stamp) && b.Sprites.Count < MaxSpriteShotsPerPeer)
				b.Sprites.Add(s);
		foreach (var l in _tick.Lights)
			if (l.Sendable && Near(l.X, l.Y) && b.Lights.Count < 64)
				b.Lights.Add(l);
		foreach (SoundShot s in _tick.Sounds)
			if (s.Sendable && Vector2.Distance(c, new Vector2(s.X, s.Y)) < 2400 && b.Sounds.Count < 24)
				b.Sounds.Add(s);
		foreach (var s in _tick.Shakes)
			if (s.Sendable && Vector2.Distance(c, new Vector2(s.X, s.Y)) < ShakeReach && b.Shakes.Count < 8)
				b.Shakes.Add(s);
		if (b.Empty)
			return;
		SendStream.SetLength(0);
		using (var w = new BinaryWriter(SendStream, System.Text.Encoding.UTF8, true))
			b.Write(w,actor);
		int payloadBytes = (int)SendStream.Length;
		_sendPayloadBytes = payloadBytes;
		if (payloadBytes > Protocol.MaxBody - 8 ||
			!NetworkSession.SendPacket(peer, PacketKind.Cosmetics, static w => w.Write(SendStream.GetBuffer(), 0, _sendPayloadBytes), reserveBytes: 4096)) {
			Dropped++;
			return;
		}
		Sent++;
	}

	public static void Receive(NetworkPeer peer, BinaryReader r)
	{
		CosmeticBatch b = CosmeticBatch.Read(r);
		Protocol.End(r);
		Received++;
		uint receivedAt = Main.GameUpdateCount;
		long receivedTime = Environment.TickCount64;
		// All claims and their watermarks advance on the world thread, including transient sound and light.
		if (Program.IsMainThread) Present(peer, b, receivedAt, receivedTime);
		else NetworkSession.QueueClientAction(peer, () => Present(peer, b, receivedAt, receivedTime));
	}
	private static void Present(NetworkPeer peer, CosmeticBatch b, uint receivedAt, long receivedTime)
	{
		NativeSoundReplica.Receive(peer, b.NativeSounds);
		bool hasClock = b.SampledAt != 0 && WorldReplication.HasClockSample;
		double estimatedAge = hasClock ? WorldReplication.EstimatedAge(b.SampledAt) : 0.0;
		double queueWait = Environment.TickCount64 - receivedTime;
		double age = Core.Cells.CosmeticParticleMotion.EffectivePacketAgeMs(hasClock, estimatedAge, queueWait);
		// Preserve the normal short first-presentation window. Expire ambient births when a delayed
		// packet (or a stalled presentation thread) would otherwise give them a fresh full lifetime.
		uint ambientAge = Core.Cells.CosmeticParticleMotion.AmbientCatchUpTicks(age);
		LastBatchAgeMs = age;
		LastAmbientCatchUpTicks = ambientAge;
		ReplayDrawState(b, receivedAt, ambientAge);
		foreach (var light in b.Lights) if (CastPredictionBridge.Formal(light.Stamp)) {
			var (x, y, rgb) = light;
			Lighting.AddLight(new Vector2(x, y), (rgb & 0xFF) / 100f, (rgb >> 8 & 0xFF) / 100f, (rgb >> 16 & 0xFF) / 100f);
		}
		foreach (SoundShot s in b.Sounds) {
			if (!CastPredictionBridge.Formal(s.Stamp)) continue;
			var style = new SoundStyle(s.Path, s.Variants) {
				Volume = s.Volume, Pitch = s.Pitch, PitchVariance = s.PitchVariance, MaxInstances = s.MaxInstances,
				SoundLimitBehavior = (SoundLimitBehavior)Math.Min(s.Limit, (byte)SoundLimitBehavior.ReplaceOldest),
			};
			SoundEngine.PlaySound(style, new Vector2(s.X, s.Y));
		}
		foreach (var shake in b.Shakes)
			if (CastPredictionBridge.Formal(shake.Stamp)) Cosmetics.Punch(new Vector2(shake.X, shake.Y), shake.Strength);
	}

	private static void ReplayDrawState(CosmeticBatch batch, uint receivedAt, uint ambientAge)
	{
		foreach (var number in batch.DamageNumbers)
			NativeDamageNumbers.Accept(number, receivedAt);
		foreach (var fire in batch.Fire) {
			if (CastPredictionBridge.NeedsStandby(fire.Stamp))
				CastPredictionBridge.Standby(fire.Stamp, () => ReplayFire(fire, Main.GameUpdateCount - receivedAt));
			else ReplayFire(fire, 0);
		}
		int nativeSlots = 0, ambientAdmitted = 0, ambientExpired = 0;
		foreach (var particle in batch.Particles) {
			if (CastPredictionBridge.NeedsStandby(particle.Stamp))
				CastPredictionBridge.Standby(particle.Stamp, () => ClientParticles.Replay(particle, Main.GameUpdateCount - receivedAt));
			else {
				// Stain drips and other short ambient births can be caught up without replaying a whole stalled scene.
				bool shortAmbient = particle.Stamp == null && !particle.NativeSlot &&
					particle.Life > 0f && particle.Life <= Core.Cells.CosmeticParticleMotion.ShortAmbientMaxLifeTicks;
				uint elapsed = Core.Cells.CosmeticParticleMotion.ReplicaElapsedTicks(
					particle.Stamp != null, particle.NativeSlot, particle.Life, ambientAge);
				if (ClientParticles.Replay(particle, elapsed)) {
					if (particle.NativeSlot) nativeSlots++;
					if (shortAmbient) ambientAdmitted++;
				}
				else if (shortAmbient && particle.Life <= elapsed) {
					ambientExpired++;
				}
			}
		}
		AmbientAdmitted += ambientAdmitted;
		AmbientExpired += ambientExpired;
		if (nativeSlots != 0)
			RuntimeDiagnostics.Observer?.Event("native_particle_replay", new { batch.Tick, admitted = nativeSlots });
		foreach (SpriteShot s in batch.Sprites) {
			if (s.TryGetFogAperture(out long sentAt)) {
				// The synchronized clock includes the queue delay. Before the first clock sample use the elapsed game ticks.
				uint elapsed = WorldReplication.HasClockSample ? 0 : unchecked(Main.GameUpdateCount - receivedAt);
				if (elapsed < s.Lifetime - s.Age)
					FogApertureReplica.Receive(elapsed == 0 ? s : s with { Age = (ushort)(s.Age + elapsed) }, sentAt);
				continue;
			}
			if (CastPredictionBridge.NeedsStandby(s.Stamp))
				CastPredictionBridge.Standby(s.Stamp, () => ReplaySprite(s, Main.GameUpdateCount - receivedAt));
			else ReplaySprite(s, 0);
		}
	}

	private static void ReplayFire(Core.Cells.FireParticles.Record fire, uint elapsed)
	{
		if (ClientParticles.Fire.Count >= Core.Cells.FireParticles.Max || !CastPredictionBridge.Formal(fire.Stamp)) return;
		if (elapsed == 0) ClientParticles.Fire.Add(fire);
		else ClientParticles.RestoreFire(fire, elapsed);
	}

	private static void ReplaySprite(SpriteShot s, uint elapsed)
	{
		if (elapsed >= s.Lifetime - s.Age && elapsed > 0) return;
		SpriteDef def = SpriteDef.Load(NoitaRuntime.Vfs, s.Sprite);
		bool muzzleBirth = s is { Age: 0, Lifetime: 1 } && s.Sprite.StartsWith(MuzzleImageRoot, StringComparison.OrdinalIgnoreCase);
		if ((muzzleBirth || s.Sprite.StartsWith(Perks.LitePerkMatter.BloodSplatterRoot, StringComparison.Ordinal)) &&
			def != null && NoitaRuntime.Texture1x(def.ImageFile) is { IsLoaded: false } texture)
			texture.Wait?.Invoke();
		if (ClientEffects.Add(def, new Vector2(s.X, s.Y), s.Lifetime, s.Rotation, (s.Flags & SpriteShot.Additive) != 0,
			(s.Flags & SpriteShot.Emissive) != 0, s.Layer, replica: s.Stamp) is not { } fx)
			return;
		if (!string.IsNullOrEmpty(s.Animation) && def.Get(s.Animation) is { } anim)
			fx.Anim = anim;
		fx.Vel = new Vector2(s.VX, s.VY);
		fx.AngularVel = s.AngularVel;
		fx.Scale = new Vector2(s.ScaleX, s.ScaleY);
		fx.ScaleVel = new Vector2(s.ScaleVelX, s.ScaleVelY);
		fx.Gravity = s.Gravity;
		fx.Slowdown = s.Slowdown;
		fx.Color = new Color { PackedValue = s.Color };
		fx.Rgba = new Vector4(s.Rgba[0], s.Rgba[1], s.Rgba[2], s.Rgba[3]);
		fx.RgbaVel = new Vector4(s.RgbaVel[0], s.RgbaVel[1], s.RgbaVel[2], s.RgbaVel[3]);
		fx.FadeStart = s.FadeStart;
		fx.Centered = (s.Flags & SpriteShot.Centered) != 0;
		fx.Age = s.Age;
		fx.ExplosionAnimation = (s.Flags & SpriteShot.ExplosionAnimation) != 0;
		if (fx.ExplosionAnimation) {
			fx.PendingBirthStep = s.Age == 1;
			for (int age = 1; age < s.Age; age++)
				fx.Anim?.AdvanceShadedFrame(ref fx.ExplosionFrame, ref fx.ExplosionFrameRemainder);
		}
		if (muzzleBirth) fx.Delay = 1;
		for (uint i = 0; i < elapsed; i++) {
			if (Effects.Step(fx)) continue;
			fx.Stamp.Hidden = true;
			break;
		}
	}

	public override void PostUpdateEverything()
	{
		if (Main.netMode != NetmodeID.MultiplayerClient)
			return;
		ClientParticles.Update();
		ClientEffects.Update();
		if (NetworkSession.Ready)
			Main.LocalPlayer.GetModPlayer<Perks.LitePerkPlayer>().UpdateProjectilePerkVisuals(ClientParticles);
		FogApertureReplica.Update();
	}

	private static void Draw(On_Main.orig_DrawProjectiles orig, Main self)
	{
		orig(self);
		if (Main.netMode != NetmodeID.MultiplayerClient)
			return;
		FogApertureReplica.Draw();
		if (ClientParticles.Count == 0 && ClientParticles.Fire.Count == 0 && ClientEffects.Count == 0)
			return;
		SpriteBatch sb = Main.spriteBatch;
		for (int pass = 0; pass < 2; pass++) {
			bool additive = pass == 1;
			sb.Begin(SpriteSortMode.Deferred, additive ? SpriteRenderer.ParticleAdditiveBlend : BlendState.AlphaBlend, SamplerState.PointClamp,
				DepthStencilState.None, Main.Rasterizer, null, Main.GameViewMatrix.TransformationMatrix);
			try {
				ClientParticles.Draw(sb, additive);
				if (additive) {
					sb.End();
					sb.Begin(SpriteSortMode.Deferred, SpriteRenderer.AdditiveBlend, SamplerState.PointClamp,
						DepthStencilState.None, Main.Rasterizer, null, Main.GameViewMatrix.TransformationMatrix);
				}
				ClientEffects.Draw(sb, additive);
			}
			finally {
				sb.End();
			}
		}
	}
}
