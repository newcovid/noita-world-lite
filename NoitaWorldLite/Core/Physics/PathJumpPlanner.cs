using System;
using System.Collections.Generic;
using System.Numerics;
using NoitaWorld.Core.Entities;
using Point = NoitaWorld.Core.Physics.FlyingPathSearch.Point;

namespace NoitaWorld.Core.Physics;

/// <summary>Noita's supported-node/ledge gate and initial scan, then mirrored configured trajectories.</summary>
public sealed class PathJumpPlanner(NoitaComponent config, float gravity, byte danger,
	Func<Point,byte> flags, Func<Point,bool> available = null)
{
	private bool _initialScan;
	public void BeginWorkerBatch() => _initialScan=false;
	public IEnumerable<PathJumpProbe.Result> From(Point at, Point? parent, int depth)
	{
		bool Solid(Point p) => (flags(p)&PathGridMask.AnySolid)!=0;
		var below=new Point(at.X,at.Y+4);
		bool supported=Solid(below);
		bool ledge=!supported && (available?.Invoke(below)??true) && parent is { } previous &&
			previous.Y==at.Y && Math.Abs(previous.X-at.X)==4 &&
			(!(available?.Invoke(new(previous.X,previous.Y+4))??true) || Solid(new(previous.X,previous.Y+4)));
		if (!(supported&&depth%5==0) && !ledge) yield break;
		float multiplier=config.F("jump_velocity_multiplier",1);
		if (!_initialScan) {
			_initialScan=true;
			float maxX=config.F("initial_jump_max_distance_x",100)*multiplier,maxY=config.F("initial_jump_max_distance_y",80)*multiplier;
			for(float x=-maxX;x<=maxX;x+=4)for(float y=-maxY;y<=maxY;y+=4) {
				if(x==0&&y==0)continue;
				if(Probe(x,y,config.F("initial_jump_lob",1)) is { } result)yield return result;
			}
		}
		else if(config.TryPeekObject("jump_trajectories",out var trajectories)) {
			for(int i=0;trajectories.ContainsKey($"{i}.x");i++) {
				float x=NoitaComponent.ToFloat(trajectories[$"{i}.x"]),y=NoitaComponent.ToFloat(trajectories.GetValueOrDefault($"{i}.y"));
				float lob=NoitaComponent.ToFloat(trajectories.GetValueOrDefault($"{i}.lob"),1);
				if(Probe(x*multiplier,y*multiplier,lob) is { } right)yield return right;
				if(Probe(-x*multiplier,y*multiplier,lob) is { } left)yield return left;
			}
		}
		PathJumpProbe.Result? Probe(float x,float y,float lob) => PathJumpProbe.Trace(at,new Vector2(x,y),config.F("jump_speed",200),lob,gravity,danger,flags,available);
	}
}
