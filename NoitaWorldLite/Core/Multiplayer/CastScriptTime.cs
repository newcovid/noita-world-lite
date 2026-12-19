using System;
using System.IO;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>The server update at which this peer's clock probe arrived, and elapsed input updates on that peer.</summary>
public readonly record struct CastTimeClaim(ulong Ticket, short Elapsed)
{
	internal const int MaxAge = 180, MaxLag = 48, MaxLead = 12;
	public void Write(BinaryWriter w) { w.Write(Ticket); w.Write(Elapsed); }
	public static CastTimeClaim Read(BinaryReader r)
	{
		var claim = new CastTimeClaim(r.ReadUInt64(),r.ReadInt16());
		if (claim.Elapsed is < -MaxLag or > MaxAge || claim.Ticket == 0 && claim.Elapsed != 0)
			throw new InvalidDataException("cast script clock claim");
		return claim;
	}
}

/// <summary>A probe and an input cross the same uplink. Extrapolate its receiving update in elapsed
/// milliseconds, using the server's measured update rate even when the caster drops rendered updates.</summary>
internal sealed class CastArrivalClock
{
	internal const int ProbeIntervalMs = 250;
	private const double NominalRate = 60d / 1000d;
	private readonly int[] _late = new int[4];
	private int _next;
	private long _sent, _server;
	private double _rate = NominalRate;
	internal long Frame { get; private set; } = -1;
	internal long GridFrame { get; private set; } = -1;
	internal ulong Ticket { get; private set; }

	internal void Observe(long sent, long server, long frame, long gridFrame, ulong ticket)
	{
		if (ticket == 0 || frame <= Frame || Ticket != 0 && (sent <= _sent || server <= _server)) return;
		if (Ticket != 0) {
			// Changing uplink or scheduling delay can move an input past its predicted update.
			// Keep a short allowance on this connection. Actual payment still waits for the server clock.
			long additional = (server - _server) - (sent - _sent);
			_late[_next++ & 3] = Math.Clamp((int)Math.Ceiling(Math.Clamp(additional, 0L, 1000L) * _rate), 0, CastTimeClaim.MaxLead / 2);
			_rate = Math.Clamp((frame - Frame) / (double)(server - _server), 0d, NominalRate);
		}
		_sent = sent; _server = server; Frame = frame; GridFrame = gridFrame; Ticket = ticket;
	}

	internal long Estimate(long sent)
	{
		if (Ticket == 0 || sent < _sent) return -1;
		int allowance = Math.Max(Math.Max(_late[0], _late[1]), Math.Max(_late[2], _late[3]));
		long advance = (long)Math.Ceiling((sent - _sent) * _rate) + 1 + allowance;
		return advance <= CastTimeClaim.MaxAge ? Frame + advance : -1;
	}

	internal long BeforeCastGrid(long inputFrame) => GridFrame < 0 ? -1 : GridFrame + inputFrame - Frame;
}

/// <summary>A probe travels in the same direction as input. Its server receipt gives both sides a common tick
/// without using client wall time to schedule authoritative physics, damage or resource spending.</summary>
internal sealed class CastTimeGrants
{
	internal const int Retained = 16;
	private readonly (ulong Ticket,long Frame)[] _issued = new (ulong,long)[Retained];
	private int _head;
	private long _latest = -1, _lastInputFrame = -1, _pressFrame;
	private ulong _latestTicket;
	private uint _press;
	private bool _timedPress;
	internal ulong Issue(long frame)
	{
		lock (_issued) {
			if (frame <= _latest) return _latestTicket;
			Span<byte> token=stackalloc byte[sizeof(ulong)];
			do { RandomNumberGenerator.Fill(token); _latestTicket=BinaryPrimitives.ReadUInt64LittleEndian(token); } while (_latestTicket==0);
			_latest = frame;
			_issued[_head++ & (_issued.Length - 1)] = (_latestTicket,frame);
			return _latestTicket;
		}
	}
	internal long Accept(CastTimeClaim claim, uint press, uint input, long received)
	{
		if (press==0 || input<press) return -1;
		if (input==press && press>_press) {
			_press=press;
			_timedPress=false;
		}
		if (_press!=press || claim.Ticket==0 || claim.Elapsed is < -CastTimeClaim.MaxLag or > CastTimeClaim.MaxAge) return -1;
		long basis=-1;
		lock (_issued) {
			foreach(var grant in _issued) if (grant.Ticket==claim.Ticket) { basis=grant.Frame; break; }
		}
		if (basis < 0 || basis > received || received-basis>CastTimeClaim.MaxAge) return -1;
		long at=basis+claim.Elapsed;
		if (at <= _lastInputFrame || at < received - CastTimeClaim.MaxLag || at > received + CastTimeClaim.MaxLead) return -1;
		long first=at-(input-press);
		if (_timedPress && _pressFrame!=first) return -1;
		_pressFrame=first;
		_timedPress=true;
		_lastInputFrame=at;
		return at;
	}
}
