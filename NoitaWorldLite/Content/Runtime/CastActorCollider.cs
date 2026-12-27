using System;
using System.IO;
using Microsoft.Xna.Framework;
using NoitaWorld.Core;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Content.Runtime;

/// <summary>Collision inputs captured from the same authoritative actor as the outline or bare notice.</summary>
internal readonly record struct CastActorCollider(ulong Parts, bool HasParts, string Herd, string BaseHerd)
{
	internal static (string Herd,string Base) HerdOf(NoitaEntity entity)
	{
		string original=entity.First("GenomeDataComponent")?.S("herd_id","-1")??"-1";
		return (CreatureAllegiance.Herd(entity),entity.World?.HerdRelations?.Resolve(original)??original);
	}

	internal void Write(BinaryWriter w,bool bare)
	{
		w.Write(Parts);
		if (!bare) return;
		w.Write(HasParts);
		Protocol.Text(w,Herd); Protocol.Text(w,BaseHerd);
	}

	internal static CastActorCollider Read(BinaryReader r,bool bare)
	{
		ulong parts=r.ReadUInt64();
		return bare ? new(parts,r.ReadBoolean(),Protocol.Text(r),Protocol.Text(r)) : new(parts,false,null,null);
	}

	internal static bool NativePart(NoitaEntity node,NoitaComponent component) =>
		component.TypeName=="HitboxComponent" && component.Enabled && node.Alive && !node.Dying &&
		node is not PlayerProxy && (node is not NpcProxy || node is CreatureProxy or global::NoitaWorld.Content.Creatures.PhysicsCreatureProxy);

	// Binding, tag filtering, segment clipping, native herd and registered order are the projectile reader's inputs.
	internal static Rectangle Include(ref ulong hash,NoitaEntity root,NoitaEntity node,NoitaComponent box)
	{
		Mix(ref hash,node.Id); Mix(ref hash,node.PersistentId.GetHashCode());
		Mix(ref hash,node.FilePath?.GetHashCode(StringComparison.Ordinal)??0);
		ulong nodeTagXor = 0, nodeTagSum = 0;
		int nodeTagCount = 0;
		foreach (string tag in node.Tags) {
			ulong th = NoitaHashing.Fnv1a64Step(NoitaHashing.Fnv64OffsetBasis, (uint)tag.GetHashCode(StringComparison.Ordinal));
			nodeTagXor ^= th;
			nodeTagSum = unchecked(nodeTagSum + th);
			nodeTagCount++;
		}
		Mix(ref hash, nodeTagCount);
		Mix(ref hash, (int)nodeTagXor);
		Mix(ref hash, (int)(nodeTagXor >> 32));
		Mix(ref hash, (int)nodeTagSum);
		Mix(ref hash, (int)(nodeTagSum >> 32));
		Mix(ref hash,box.Id); Mix(ref hash,box.PersistentId.GetHashCode());
		var born=HitboxRegistration.Read(box);
		Mix(ref hash,(int)born.Frame); Mix(ref hash,(int)(born.Frame>>32)); Mix(ref hash,born.Ordinal);
		// The pose stream supplies translation of the root independently from its attachment layout.
		var offset=box.V("offset");
		Mix(ref hash,BitConverter.SingleToInt32Bits(node.X-root.X+offset.X*node.ScaleX));
		Mix(ref hash,BitConverter.SingleToInt32Bits(node.Y-root.Y+offset.Y*node.ScaleY));
		Mix(ref hash,BitConverter.SingleToInt32Bits(box.F("aabb_min_x",-5))); Mix(ref hash,BitConverter.SingleToInt32Bits(box.F("aabb_max_x",5)));
		Mix(ref hash,BitConverter.SingleToInt32Bits(box.F("aabb_min_y",-5))); Mix(ref hash,BitConverter.SingleToInt32Bits(box.F("aabb_max_y",5)));
		Mix(ref hash,BitConverter.SingleToInt32Bits(box.F("damage_multiplier",1)));
		foreach (var pair in box.EnumerateFields()) {
			Mix(ref hash,pair.Key.GetHashCode(StringComparison.Ordinal)); Mix(ref hash,pair.Value?.GetHashCode()??0);
		}
		var herd=HerdOf(node);
		Mix(ref hash,herd.Herd.GetHashCode(StringComparison.Ordinal)); Mix(ref hash,herd.Base.GetHashCode(StringComparison.Ordinal));
		Mix(ref hash,node.First("DamageModelComponent")==null?0:1);
		Mix(ref hash,node.First<ProjectileBehaviour>()?.I("mShooterHerdId",-1)??int.MinValue);
		TileRay.HitboxBounds(node,box,out var lo,out var hi);
		int x=(int)MathF.Floor(lo.X*NoitaScale.Px), y=(int)MathF.Floor(lo.Y*NoitaScale.Px);
		return new Rectangle(x,y,Math.Max(1,(int)MathF.Ceiling(hi.X*NoitaScale.Px)-x),Math.Max(1,(int)MathF.Ceiling(hi.Y*NoitaScale.Px)-y));
	}

	private static void Mix(ref ulong h, int value) => h = NoitaHashing.Fnv1a64Step(h, (uint)value);
}
