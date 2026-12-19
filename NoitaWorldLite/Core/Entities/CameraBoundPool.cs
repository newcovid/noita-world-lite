using System;
using System.Collections.Generic;
using System.Linq;

namespace NoitaWorld.Core.Entities;

/// <summary>camera bound pass: file recreation, separately from retained entities.</summary>
public sealed class CameraBoundPool
{
	public enum Removal { Keep, Kill, Freeze }
	/// <summary>The camera centre and visible dimensions, in Noita pixels.</summary>
	public readonly record struct View(float X, float Y, float Width, float Height);
	public readonly record struct Bounds(float Left, float Top, float Right, float Bottom)
	{
		public bool Contains(float x, float y) => Left <= x && x < Right && Top <= y && y < Bottom;
	}
	public readonly record struct Entry(string File, float X, float Y, float RadiusSquared, int MaxCount, int Token = 0);
	private readonly Dictionary<int, List<Entry>> _buckets = new();
	private static readonly (int x, int y)[] Offsets = MakeOffsets();
	public IEnumerable<Entry> Entries => _buckets.OrderBy(p => p.Key).SelectMany(p => p.Value);
	public int Count => _buckets.Values.Sum(b => b.Count);
	public void Clear() => _buckets.Clear();

	/// <summary>Native Noita's population ordering, including equal-distance identities.</summary>
	public static void SortPopulation<T>(T[] entries, Func<T,float> distanceSquared)
	{
		bool Less(int a,int b) => distanceSquared(entries[a])<distanceSquared(entries[b]);
		void Swap(int a,int b) => (entries[a],entries[b])=(entries[b],entries[a]);
		void Median(int a,int b,int c)
		{
			if (Less(b,a)) Swap(a,b);
			if (!Less(c,b)) return;
			Swap(b,c); if (Less(b,a)) Swap(a,b);
		}
		(int first,int last) Partition(int first,int last)
		{
			int mid=first+(last-first)/2,end=last-1;
			// The native pass switches to a median of nine when end-first >=41.
			if (end-first<41) Median(first,mid,end);
			else {
				int step=(last-first)/8;
				Median(first,first+step,first+2*step); Median(mid-step,mid,mid+step);
				Median(end-2*step,end-step,end); Median(first+step,mid,end-step);
			}
			int equalFirst=mid,equalLast=mid+1;
			while (first<equalFirst && !Less(equalFirst-1,equalFirst) && !Less(equalFirst,equalFirst-1)) equalFirst--;
			while (equalLast<last && !Less(equalLast,equalFirst) && !Less(equalFirst,equalLast)) equalLast++;
			int right=equalLast,left=equalFirst;
			while (true) {
				for (;right<last;right++) {
					if (Less(equalFirst,right)) continue;
					if (Less(right,equalFirst)) break;
					if (equalLast!=right) Swap(equalLast,right);
					equalLast++;
				}
				for (;first<left;left--) {
					if (Less(left-1,equalFirst)) continue;
					if (Less(equalFirst,left-1)) break;
					equalFirst--; if (equalFirst!=left-1) Swap(equalFirst,left-1);
				}
				if (left==first && right==last) return (equalFirst,equalLast);
				if (left==first) {
					if (equalLast!=right) Swap(equalFirst,equalLast);
					equalLast++; Swap(equalFirst,right); equalFirst++; right++;
				}
				else if (right==last) {
					left--; equalFirst--; if (left!=equalFirst) Swap(left,equalFirst);
					equalLast--; Swap(equalFirst,equalLast);
				}
				else { left--; Swap(right,left); right++; }
			}
		}
		void Heap(int first,int last)
		{
			void Adjust(int hole,int length,T value)
			{
				int top=hole,child=2*hole+2;
				while (child<length) {
					if (Less(first+child,first+child-1)) child--;
					entries[first+hole]=entries[first+child];hole=child;child=2*hole+2;
				}
				if (child==length) {entries[first+hole]=entries[first+child-1];hole=child-1;}
				while (hole>top && distanceSquared(entries[first+(hole-1)/2])<distanceSquared(value)) {
					entries[first+hole]=entries[first+(hole-1)/2];hole=(hole-1)/2;
				}
				entries[first+hole]=value;
			}
			int length=last-first;
			for (int parent=length/2-1;parent>=0;parent--) Adjust(parent,length,entries[first+parent]);
			while (length>1) {T value=entries[first+length-1];entries[first+length-1]=entries[first];Adjust(0,--length,value);}
		}
		void Sort(int first,int last,int budget)
		{
			while (last-first>32) {
				if (budget<=0) {Heap(first,last);return;}
				var (a,b)=Partition(first,last); budget=budget/2+budget/4;
				if (a-first<last-b) {Sort(first,a,budget);first=b;}
				else {Sort(b,last,budget);last=a;}
			}
			for (int i=first+1;i<last;i++) {
				T value=entries[i];int j=i;
				while (j>first && distanceSquared(value)<distanceSquared(entries[j-1])) {entries[j]=entries[j-1];j--;}
				entries[j]=value;
			}
		}
		Sort(0,entries.Length,entries.Length);
	}

	public static Removal Check(float x, float y, View view, Bounds loaded, float distance, bool freeze)
	{
		// Outside the loaded rectangle, native always records the file.
		if (!loaded.Contains(x, y)) return Removal.Freeze;
		float dx = view.X - x, dy = view.Y - y;
		if (dx * dx + dy * dy <= distance * distance) return Removal.Keep;
		return freeze ? Removal.Freeze : Removal.Kill;
	}

	public bool Store(string file, float x, float y, float distance, float border, int maxCount)
	{
		if (!TryFreeze(file,x,y,distance,border,maxCount,out var entry)) return false;
		Import(entry);
		return true;
	}
	public static bool TryFreeze(string file,float x,float y,float distance,float border,int maxCount,out Entry entry)
	{
		entry=default;
		if (string.IsNullOrEmpty(file) || MathF.Abs(x)>1024000 || MathF.Abs(y)>1024000) return false;
		float inner=distance-border;entry=new(file,x,y,inner*inner,maxCount);return true;
	}
	public void Import(Entry entry)
	{
		int key = Key(entry.X, entry.Y);
		if (!_buckets.TryGetValue(key, out var list)) _buckets.Add(key, list = new());
		list.Add(entry);
	}

	public void RemoveWhere(Predicate<Entry> remove)
	{
		foreach (int key in _buckets.Keys.ToArray()) {
			_buckets[key].RemoveAll(remove);
			if (_buckets[key].Count==0) _buckets.Remove(key);
		}
	}
	public void Restore(View view, Bounds loaded, Func<string, int> liveCount, Action<Entry> spawn, Func<Entry,bool> canSpawn=null)
	{
		float edge = MathF.Max(view.Width * .6f, view.Height * .6f), visibleSquared = edge * edge;
		foreach (var (ox, oy) in Offsets) {
			int key = Key(view.X + ox, view.Y + oy);
			if (!_buckets.TryGetValue(key, out var entries)) continue;
			for (int i = 0; i < entries.Count;) {
				Entry entry = entries[i];
				float dx = entry.X - view.X, dy = entry.Y - view.Y, squared = dx * dx + dy * dy;
				if (visibleSquared>0 && !loaded.Contains(entry.X, entry.Y) || unchecked((uint)liveCount(entry.File)) >= unchecked((uint)entry.MaxCount) ||
					squared <= visibleSquared || squared >= entry.RadiusSquared || canSpawn?.Invoke(entry)==false) { i++; continue; }
				spawn(entry);
				// Native removes the consumed record even if loading failed, and examines
				// the swapped last record before incrementing its cursor.
				entries[i] = entries[^1]; entries.RemoveAt(entries.Count - 1);
			}
			if (entries.Count == 0) _buckets.Remove(key);
		}
	}

	private static int Key(float x, float y) => unchecked((int)MathF.Floor(x * .001953125f) +
		2000 * (int)MathF.Floor(y * .001953125f));
	private static (int x, int y)[] MakeOffsets()
	{
		var offsets = new List<(int, int)> {
			(0,0),(512,0),(-512,0),(0,512),(0,-512),(512,-512),(512,512),(-512,-512),(-512,512),
		};
		for (int x = -1024; x <= 1024; x += 512)
			for (int y = -1024; y <= 1024; y += 512)
				if (!offsets.Contains((x,y))) offsets.Add((x,y));
		return offsets.ToArray();
	}
}
