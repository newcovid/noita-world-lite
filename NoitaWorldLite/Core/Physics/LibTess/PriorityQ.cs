/*
** SGI FREE SOFTWARE LICENSE B (Version 2.0, Sept. 18, 2008)
** Copyright (C) [dates of first publication] Silicon Graphics, Inc.
** All Rights Reserved.
**
** Permission is hereby granted, free of charge, to any person obtaining a copy
** of this software and associated documentation files (the "Software"), to deal
** in the Software without restriction, including without limitation the rights
** to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies
** of the Software, and to permit persons to whom the Software is furnished to do so,
** subject to the following conditions:
**
** The above copyright notice including the dates of first publication and either this
** permission notice or a reference to http://oss.sgi.com/projects/FreeB/ shall be
** included in all copies or substantial portions of the Software.
**
** THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED,
** INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A
** PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL SILICON GRAPHICS, INC.
** BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT,
** TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE
** OR OTHER DEALINGS IN THE SOFTWARE.
**
** Except as contained in this notice, the name of Silicon Graphics, Inc. shall not
** be used in advertising or otherwise to promote the sale, use or other dealings in
** this Software without prior written authorization from Silicon Graphics, Inc.
*/
/*
** Author: Eric Veach, July 1994.
*/
// C# port of libtess2 priorityq.h / priorityq.c (memononen/libtess2 56d5c87, 2018-05-23): the vertex event queue, a
// sorted array for the initial vertices plus a heap for vertices made during the sweep. Keys compare with VertLeq.

using System;

namespace NoitaWorld.Core.Physics.LibTess;

/* Since we support deletion the data structure is a little more
* complicated than an ordinary heap.  "nodes" is the heap itself;
* active nodes are stored in the range 1..pq->size.  When the
* heap exceeds its allocated size (pq->max), its size doubles.
* The children of node i are nodes 2i and 2i+1.
*
* Each node stores an index into an array "handles".  Each handle
* stores a key, plus a pointer back to the node which currently
* represents that key (ie. nodes[handles[i].node].handle == i).
*/
internal sealed class PriorityQHeap
{
	private int[] nodes;          /* PQnode.handle */
	private Vertex[] handleKey;   /* PQhandleElem.key */
	private int[] handleNode;     /* PQhandleElem.node */
	private int size, max;
	private int freeList;
	private bool initialized;

	private static bool LEQ(Vertex x, Vertex y) => Geom.VertLeq(x, y);

	public Vertex Minimum => handleKey[nodes[1]];
	public bool IsEmpty => size == 0;

	/* really pqHeapNewPriorityQHeap */
	public PriorityQHeap(int size)
	{
		this.size = 0;
		max = size;
		nodes = new int[size + 1];
		handleKey = new Vertex[size + 1];
		handleNode = new int[size + 1];

		initialized = false;
		freeList = 0;

		nodes[1] = 1;	/* so that Minimum() returns NULL */
		handleKey[1] = null;
	}

	private void FloatDown(int curr)
	{
		int[] n = nodes;
		Vertex[] hk = handleKey;
		int[] hn = handleNode;
		int hCurr, hChild;
		int child;

		hCurr = n[curr];
		for (;;) {
			child = curr << 1;
			if (child < size && LEQ(hk[n[child + 1]], hk[n[child]])) {
				++child;
			}

			// the C reads this node also past the heap's end, where it is used only when child <= size
			hChild = child < n.Length ? n[child] : 0;
			if (child > size || LEQ(hk[hCurr], hk[hChild])) {
				n[curr] = hCurr;
				hn[hCurr] = curr;
				break;
			}
			n[curr] = hChild;
			hn[hChild] = curr;
			curr = child;
		}
	}

	private void FloatUp(int curr)
	{
		int[] n = nodes;
		Vertex[] hk = handleKey;
		int[] hn = handleNode;
		int hCurr, hParent;
		int parent;

		hCurr = n[curr];
		for (;;) {
			parent = curr >> 1;
			hParent = n[parent];
			if (parent == 0 || LEQ(hk[hParent], hk[hCurr])) {
				n[curr] = hCurr;
				hn[hCurr] = curr;
				break;
			}
			n[curr] = hParent;
			hn[hParent] = curr;
			curr = parent;
		}
	}

	/* really pqHeapInit */
	public void Init()
	{
		int i;

		/* This method of building a heap is O(n), rather than O(n lg n). */
		for (i = size; i >= 1; --i) {
			FloatDown(i);
		}
		initialized = true;
	}

	/* really pqHeapInsert */
	public int Insert(Vertex keyNew)
	{
		int curr;
		int free;

		curr = ++size;
		if ((curr * 2) > max) {
			// If the heap overflows, double its size.
			max <<= 1;
			Array.Resize(ref nodes, max + 1);
			Array.Resize(ref handleKey, max + 1);
			Array.Resize(ref handleNode, max + 1);
		}

		if (freeList == 0) {
			free = curr;
		} else {
			free = freeList;
			freeList = handleNode[free];
		}

		nodes[curr] = free;
		handleNode[free] = curr;
		handleKey[free] = keyNew;

		if (initialized) {
			FloatUp(curr);
		}
		return free;
	}

	/* really pqHeapExtractMin */
	public Vertex ExtractMin()
	{
		int[] n = nodes;
		Vertex[] hk = handleKey;
		int[] hn = handleNode;
		int hMin = n[1];
		Vertex min = hk[hMin];

		if (size > 0) {
			n[1] = n[size];
			hn[n[1]] = 1;

			hk[hMin] = null;
			hn[hMin] = freeList;
			freeList = hMin;

			if (--size > 0) {
				FloatDown(1);
			}
		}
		return min;
	}

	/* really pqHeapDelete */
	public void Delete(int hCurr)
	{
		int[] n = nodes;
		Vertex[] hk = handleKey;
		int[] hn = handleNode;
		int curr;

		curr = hn[hCurr];
		n[curr] = n[size];
		hn[n[curr]] = curr;

		if (curr <= --size) {
			if (curr <= 1 || LEQ(hk[n[curr >> 1]], hk[n[curr]])) {
				FloatDown(curr);
			} else {
				FloatUp(curr);
			}
		}
		hk[hCurr] = null;
		hn[hCurr] = freeList;
		freeList = hCurr;
	}
}

internal sealed class PriorityQ
{
	private readonly PriorityQHeap heap;
	private Vertex[] keys;
	/* the C's indirect pointers into keys: order[i] is the index of a key */
	private int[] order;
	private int size, max;
	private bool initialized;

	private static bool LEQ(Vertex x, Vertex y) => Geom.VertLeq(x, y);
	private static bool LT(Vertex x, Vertex y) => !LEQ(y, x);
	private static bool GT(Vertex x, Vertex y) => !LEQ(x, y);

	/* really tessPqSortNewPriorityQ */
	public PriorityQ(int size)
	{
		heap = new PriorityQHeap(size);
		keys = new Vertex[size];
		this.size = 0;
		max = size; //INIT_SIZE;
		initialized = false;
	}

	/* really tessPqSortInit */
	public void Init()
	{
		int p, r, i, j, piv;
		var stack = new (int p, int r)[50];
		int top = 0;
		uint seed = 2016473283;

		/* Create an array of indirect pointers to the keys, so that we
		* the handles we have returned are still valid.
		*/
		order = new int[size + 1];
		p = 0;
		r = p + size - 1;
		for (piv = 0, i = p; i <= r; ++piv, ++i) {
			order[i] = piv;
		}

		/* Sort the indirect pointers in descending order,
		* using randomized Quicksort
		*/
		stack[top].p = p; stack[top].r = r; ++top;
		while (--top >= 0) {
			p = stack[top].p;
			r = stack[top].r;
			while (r > p + 10) {
				seed = seed * 1539415821 + 1;
				i = p + (int)(seed % (uint)(r - p + 1));
				piv = order[i];
				order[i] = order[p];
				order[p] = piv;
				i = p - 1;
				j = r + 1;
				do {
					do { ++i; } while (GT(keys[order[i]], keys[piv]));
					do { --j; } while (LT(keys[order[j]], keys[piv]));
					(order[i], order[j]) = (order[j], order[i]);
				} while (i < j);
				(order[i], order[j]) = (order[j], order[i]); /* Undo last swap */
				if (i - p < r - j) {
					stack[top].p = j + 1; stack[top].r = r; ++top;
					r = i - 1;
				} else {
					stack[top].p = p; stack[top].r = i - 1; ++top;
					p = j + 1;
				}
			}
			/* Insertion sort small lists */
			for (i = p + 1; i <= r; ++i) {
				piv = order[i];
				for (j = i; j > p && LT(keys[order[j - 1]], keys[piv]); --j) {
					order[j] = order[j - 1];
				}
				order[j] = piv;
			}
		}
		max = size;
		initialized = true;
		heap.Init();  /* always succeeds */
	}

	/* really tessPqSortInsert */
	public int Insert(Vertex keyNew)
	{
		int curr;

		if (initialized) {
			return heap.Insert(keyNew);
		}
		curr = size;
		if (++size >= max) {
			// If the heap overflows, double its size.
			max <<= 1;
			Array.Resize(ref keys, max);
		}
		keys[curr] = keyNew;

		/* Negative handles index the sorted array. */
		return -(curr + 1);
	}

	/* really tessPqSortExtractMin */
	public Vertex ExtractMin()
	{
		Vertex sortMin, heapMin;

		if (size == 0) {
			return heap.ExtractMin();
		}
		sortMin = keys[order[size - 1]];
		if (!heap.IsEmpty) {
			heapMin = heap.Minimum;
			if (LEQ(heapMin, sortMin)) {
				return heap.ExtractMin();
			}
		}
		do {
			--size;
		} while (size > 0 && keys[order[size - 1]] == null);
		return sortMin;
	}

	/* really tessPqSortMinimum */
	public Vertex Minimum()
	{
		Vertex sortMin, heapMin;

		if (size == 0) {
			return heap.Minimum;
		}
		sortMin = keys[order[size - 1]];
		if (!heap.IsEmpty) {
			heapMin = heap.Minimum;
			if (LEQ(heapMin, sortMin)) {
				return heapMin;
			}
		}
		return sortMin;
	}

	/* really tessPqSortIsEmpty */
	public bool IsEmpty => (size == 0) && heap.IsEmpty;

	/* really tessPqSortDelete */
	public void Delete(int curr)
	{
		if (curr >= 0) {
			heap.Delete(curr);
			return;
		}
		curr = -(curr + 1);
		keys[curr] = null;
		while (size > 0 && keys[order[size - 1]] == null) {
			--size;
		}
	}
}
