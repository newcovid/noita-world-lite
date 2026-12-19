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
// C# port of libtess2 dict.h / dict.c (memononen/libtess2 56d5c87, 2018-05-23): the sweep line's edge dictionary, a
// sorted doubly-linked list of active regions ordered by EdgeLeq.

namespace NoitaWorld.Core.Physics.LibTess;

internal sealed class DictNode
{
	public ActiveRegion key;
	public DictNode next;
	public DictNode prev;
}

internal sealed class Dict
{
	public readonly DictNode head = new();
	private readonly Tesselator frame;

	/* really tessDictListNewDict */
	public Dict(Tesselator frame)
	{
		head.key = null;
		head.next = head;
		head.prev = head;
		this.frame = frame;
	}

	private bool Leq(ActiveRegion key1, ActiveRegion key2) => Sweep.EdgeLeq(frame, key1, key2);

	/* really tessDictListInsertBefore */
	public DictNode InsertBefore(DictNode node, ActiveRegion key)
	{
		DictNode newNode;

		do {
			node = node.prev;
		} while (node.key != null && !Leq(node.key, key));

		newNode = new DictNode();
		newNode.key = key;
		newNode.next = node.next;
		node.next.prev = newNode;
		newNode.prev = node;
		node.next = newNode;

		return newNode;
	}

	/* really tessDictListDelete */
	public static void Delete(DictNode node) /*ARGSUSED*/
	{
		node.next.prev = node.prev;
		node.prev.next = node.next;
	}

	/* really tessDictListSearch */
	public DictNode Search(ActiveRegion key)
	{
		DictNode node = head;

		do {
			node = node.next;
		} while (node.key != null && !Leq(key, node.key));

		return node;
	}

	public DictNode Min => head.next;
	public DictNode Insert(ActiveRegion key) => InsertBefore(head, key);
}
