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
// C# port of libtess2 mesh.h / mesh.c (memononen/libtess2 56d5c87, 2018-05-23), only what the rigid-body outline uses
// (BodyOutline). The bucket allocator is the GC; the out-of-memory returns are gone with it.

namespace NoitaWorld.Core.Physics.LibTess;

internal sealed class Vertex
{
	public Vertex next;      /* next vertex (never NULL) */
	public Vertex prev;      /* previous vertex (never NULL) */
	public HalfEdge anEdge;  /* a half-edge with this origin */

	public readonly float[] coords = new float[3]; /* vertex location in 3D */
	public float s, t;       /* projection onto the sweep plane */
	public int pqHandle;     /* to allow deletion from priority queue */
	public int n;            /* to allow identify unique vertices */
	public int idx;          /* to allow map result to original verts */
}

internal sealed class Face
{
	public Face next;        /* next face (never NULL) */
	public Face prev;        /* previous face (never NULL) */
	public HalfEdge anEdge;  /* a half edge with this left face */

	public Face trail;       /* "stack" for conversion to strips */
	public int n;            /* to allow identiy unique faces */
	public bool marked;      /* flag for conversion to strips */
	public bool inside;      /* this face is in the polygon interior */
}

internal sealed class HalfEdge
{
	public HalfEdge next;    /* doubly-linked list (prev==Sym->next) */
	public HalfEdge Sym;     /* same edge, opposite direction */
	public HalfEdge Onext;   /* next edge CCW around origin */
	public HalfEdge Lnext;   /* next edge CCW around left face */
	public Vertex Org;       /* origin vertex (Overtex too long) */
	public Face Lface;       /* left face */

	public ActiveRegion activeRegion; /* a region with this upper edge (sweep.c) */
	public int winding;      /* change in winding number when crossing from the right face to the left face */
	public int mark;         /* Used by the Edge Flip algorithm */

	/// <summary>The second half of its EdgePair, the one at the higher address: C's <c>e->Sym &lt; e</c>.</summary>
	public readonly bool second;

	public HalfEdge(bool second) => this.second = second;

	public Face Rface { get => Sym.Lface; set => Sym.Lface = value; }
	public Vertex Dst { get => Sym.Org; set => Sym.Org = value; }
	public HalfEdge Oprev => Sym.Lnext;
	public HalfEdge Lprev => Onext.Sym;
	public HalfEdge Dprev => Lnext.Sym;
	public HalfEdge Rprev => Sym.Onext;
	public HalfEdge Dnext => Rprev.Sym;  /* 3 pointers */
	public HalfEdge Rnext => Oprev.Sym;  /* 3 pointers */
}

internal sealed class Mesh
{
	public readonly Vertex vHead = new();      /* dummy header for vertex list */
	public readonly Face fHead = new();        /* dummy header for face list */
	public readonly HalfEdge eHead = new(false);   /* dummy header for edge list */
	public readonly HalfEdge eHeadSym = new(true); /* and its symmetric counterpart */

	/* tessMeshNewMesh() creates a new mesh with no edges, no vertices,
	* and no loops (what we usually call a "face").
	*/
	public Mesh()
	{
		Vertex v = vHead;
		Face f = fHead;
		HalfEdge e = eHead;
		HalfEdge eSym = eHeadSym;

		v.next = v.prev = v;
		v.anEdge = null;

		f.next = f.prev = f;
		f.anEdge = null;
		f.trail = null;
		f.marked = false;
		f.inside = false;

		e.next = e;
		e.Sym = eSym;
		e.Onext = null;
		e.Lnext = null;
		e.Org = null;
		e.Lface = null;
		e.winding = 0;
		e.activeRegion = null;

		eSym.next = eSym;
		eSym.Sym = e;
		eSym.Onext = null;
		eSym.Lnext = null;
		eSym.Org = null;
		eSym.Lface = null;
		eSym.winding = 0;
		eSym.activeRegion = null;
	}

	/************************ Utility Routines ************************/

	/* MakeEdge creates a new pair of half-edges which form their own loop.
	* No vertex or face structures are allocated, but these must be assigned
	* before the current edge operation is completed.
	*/
	private static HalfEdge MakeEdge(HalfEdge eNext)
	{
		HalfEdge ePrev;
		var e = new HalfEdge(false);
		var eSym = new HalfEdge(true);

		/* Make sure eNext points to the first edge of the edge pair */
		if (eNext.second) { eNext = eNext.Sym; }

		/* Insert in circular doubly-linked list before eNext.
		* Note that the prev pointer is stored in Sym->next.
		*/
		ePrev = eNext.Sym.next;
		eSym.next = ePrev;
		ePrev.Sym.next = e;
		e.next = eNext;
		eNext.Sym.next = eSym;

		e.Sym = eSym;
		e.Onext = e;
		e.Lnext = eSym;
		e.Org = null;
		e.Lface = null;
		e.winding = 0;
		e.activeRegion = null;
		e.mark = 0;

		eSym.Sym = e;
		eSym.Onext = eSym;
		eSym.Lnext = e;
		eSym.Org = null;
		eSym.Lface = null;
		eSym.winding = 0;
		eSym.activeRegion = null;
		eSym.mark = 0;

		return e;
	}

	/* Splice( a, b ) is best described by the Guibas/Stolfi paper or the
	* CS348a notes (see mesh.h).  Basically it modifies the mesh so that
	* a->Onext and b->Onext are exchanged.  This can have various effects
	* depending on whether a and b belong to different face or vertex rings.
	* For more explanation see tessMeshSplice() below.
	*/
	private static void Splice(HalfEdge a, HalfEdge b)
	{
		HalfEdge aOnext = a.Onext;
		HalfEdge bOnext = b.Onext;

		aOnext.Sym.Lnext = b;
		bOnext.Sym.Lnext = a;
		a.Onext = bOnext;
		b.Onext = aOnext;
	}

	/* MakeVertex( newVertex, eOrig, vNext ) attaches a new vertex and makes it the
	* origin of all edges in the vertex loop to which eOrig belongs. "vNext" gives
	* a place to insert the new vertex in the global vertex list.  We insert
	* the new vertex *before* vNext so that algorithms which walk the vertex
	* list will not see the newly created vertices.
	*/
	private static void MakeVertex(Vertex newVertex, HalfEdge eOrig, Vertex vNext)
	{
		HalfEdge e;
		Vertex vPrev;
		Vertex vNew = newVertex;

		/* insert in circular doubly-linked list before vNext */
		vPrev = vNext.prev;
		vNew.prev = vPrev;
		vPrev.next = vNew;
		vNew.next = vNext;
		vNext.prev = vNew;

		vNew.anEdge = eOrig;
		/* leave coords, s, t undefined */

		/* fix other edges on this vertex loop */
		e = eOrig;
		do {
			e.Org = vNew;
			e = e.Onext;
		} while (e != eOrig);
	}

	/* MakeFace( newFace, eOrig, fNext ) attaches a new face and makes it the left
	* face of all edges in the face loop to which eOrig belongs.  "fNext" gives
	* a place to insert the new face in the global face list.  We insert
	* the new face *before* fNext so that algorithms which walk the face
	* list will not see the newly created faces.
	*/
	private static void MakeFace(Face newFace, HalfEdge eOrig, Face fNext)
	{
		HalfEdge e;
		Face fPrev;
		Face fNew = newFace;

		/* insert in circular doubly-linked list before fNext */
		fPrev = fNext.prev;
		fNew.prev = fPrev;
		fPrev.next = fNew;
		fNew.next = fNext;
		fNext.prev = fNew;

		fNew.anEdge = eOrig;
		fNew.trail = null;
		fNew.marked = false;

		/* The new face is marked "inside" if the old one was.  This is a
		* convenience for the common case where a face has been split in two.
		*/
		fNew.inside = fNext.inside;

		/* fix other edges on this face loop */
		e = eOrig;
		do {
			e.Lface = fNew;
			e = e.Lnext;
		} while (e != eOrig);
	}

	/* KillEdge( eDel ) destroys an edge (the half-edges eDel and eDel->Sym),
	* and removes from the global edge list.
	*/
	private static void KillEdge(HalfEdge eDel)
	{
		HalfEdge ePrev, eNext;

		/* Half-edges are allocated in pairs, see EdgePair above */
		if (eDel.second) { eDel = eDel.Sym; }

		/* delete from circular doubly-linked list */
		eNext = eDel.next;
		ePrev = eDel.Sym.next;
		eNext.Sym.next = ePrev;
		ePrev.Sym.next = eNext;
	}

	/* KillVertex( vDel ) destroys a vertex and removes it from the global
	* vertex list.  It updates the vertex loop to point to a given new vertex.
	*/
	private static void KillVertex(Vertex vDel, Vertex newOrg)
	{
		HalfEdge e, eStart = vDel.anEdge;
		Vertex vPrev, vNext;

		/* change the origin of all affected edges */
		e = eStart;
		do {
			e.Org = newOrg;
			e = e.Onext;
		} while (e != eStart);

		/* delete from circular doubly-linked list */
		vPrev = vDel.prev;
		vNext = vDel.next;
		vNext.prev = vPrev;
		vPrev.next = vNext;
	}

	/* KillFace( fDel ) destroys a face and removes it from the global face
	* list.  It updates the face loop to point to a given new face.
	*/
	private static void KillFace(Face fDel, Face newLface)
	{
		HalfEdge e, eStart = fDel.anEdge;
		Face fPrev, fNext;

		/* change the left face of all affected edges */
		e = eStart;
		do {
			e.Lface = newLface;
			e = e.Lnext;
		} while (e != eStart);

		/* delete from circular doubly-linked list */
		fPrev = fDel.prev;
		fNext = fDel.next;
		fNext.prev = fPrev;
		fPrev.next = fNext;
	}

	/****************** Basic Edge Operations **********************/

	/* tessMeshMakeEdge creates one edge, two vertices, and a loop (face).
	* The loop consists of the two new half-edges.
	*/
	public HalfEdge MeshMakeEdge()
	{
		var newVertex1 = new Vertex();
		var newVertex2 = new Vertex();
		var newFace = new Face();
		HalfEdge e;

		e = MakeEdge(eHead);

		MakeVertex(newVertex1, e, vHead);
		MakeVertex(newVertex2, e.Sym, vHead);
		MakeFace(newFace, e, fHead);
		return e;
	}

	/* tessMeshSplice( eOrg, eDst ) is the basic operation for changing the
	* mesh connectivity and topology.  It changes the mesh so that
	*	eOrg->Onext <- OLD( eDst->Onext )
	*	eDst->Onext <- OLD( eOrg->Onext )
	* where OLD(...) means the value before the meshSplice operation.
	*
	* This can have two effects on the vertex structure:
	*  - if eOrg->Org != eDst->Org, the two vertices are merged together
	*  - if eOrg->Org == eDst->Org, the origin is split into two vertices
	* In both cases, eDst->Org is changed and eOrg->Org is untouched.
	*
	* Similarly (and independently) for the face structure,
	*  - if eOrg->Lface == eDst->Lface, one loop is split into two
	*  - if eOrg->Lface != eDst->Lface, two distinct loops are joined into one
	* In both cases, eDst->Lface is changed and eOrg->Lface is unaffected.
	*
	* Some special cases:
	* If eDst == eOrg, the operation has no effect.
	* If eDst == eOrg->Lnext, the new face will have a single edge.
	* If eDst == eOrg->Lprev, the old face will have a single edge.
	* If eDst == eOrg->Onext, the new vertex will have a single edge.
	* If eDst == eOrg->Oprev, the old vertex will have a single edge.
	*/
	public void MeshSplice(HalfEdge eOrg, HalfEdge eDst)
	{
		bool joiningLoops = false;
		bool joiningVertices = false;

		if (eOrg == eDst) return;

		if (eDst.Org != eOrg.Org) {
			/* We are merging two disjoint vertices -- destroy eDst->Org */
			joiningVertices = true;
			KillVertex(eDst.Org, eOrg.Org);
		}
		if (eDst.Lface != eOrg.Lface) {
			/* We are connecting two disjoint loops -- destroy eDst->Lface */
			joiningLoops = true;
			KillFace(eDst.Lface, eOrg.Lface);
		}

		/* Change the edge structure */
		Splice(eDst, eOrg);

		if (!joiningVertices) {
			/* We split one vertex into two -- the new vertex is eDst->Org.
			* Make sure the old vertex points to a valid half-edge.
			*/
			MakeVertex(new Vertex(), eDst, eOrg.Org);
			eOrg.Org.anEdge = eOrg;
		}
		if (!joiningLoops) {
			/* We split one loop into two -- the new loop is eDst->Lface.
			* Make sure the old face points to a valid half-edge.
			*/
			MakeFace(new Face(), eDst, eOrg.Lface);
			eOrg.Lface.anEdge = eOrg;
		}
	}

	/* tessMeshDelete( eDel ) removes the edge eDel.  There are several cases:
	* if (eDel->Lface != eDel->Rface), we join two loops into one; the loop
	* eDel->Lface is deleted.  Otherwise, we are splitting one loop into two;
	* the newly created loop will contain eDel->Dst.  If the deletion of eDel
	* would create isolated vertices, those are deleted as well.
	*
	* This function could be implemented as two calls to tessMeshSplice
	* plus a few calls to memFree, but this would allocate and delete
	* unnecessary vertices and faces.
	*/
	public void MeshDelete(HalfEdge eDel)
	{
		HalfEdge eDelSym = eDel.Sym;
		bool joiningLoops = false;

		/* First step: disconnect the origin vertex eDel->Org.  We make all
		* changes to get a consistent mesh in this "intermediate" state.
		*/
		if (eDel.Lface != eDel.Rface) {
			/* We are joining two loops into one -- remove the left face */
			joiningLoops = true;
			KillFace(eDel.Lface, eDel.Rface);
		}

		if (eDel.Onext == eDel) {
			KillVertex(eDel.Org, null);
		} else {
			/* Make sure that eDel->Org and eDel->Rface point to valid half-edges */
			eDel.Rface.anEdge = eDel.Oprev;
			eDel.Org.anEdge = eDel.Onext;

			Splice(eDel, eDel.Oprev);
			if (!joiningLoops) {
				/* We are splitting one loop into two -- create a new loop for eDel. */
				MakeFace(new Face(), eDel, eDel.Lface);
			}
		}

		/* Claim: the mesh is now in a consistent state, except that eDel->Org
		* may have been deleted.  Now we disconnect eDel->Dst.
		*/
		if (eDelSym.Onext == eDelSym) {
			KillVertex(eDelSym.Org, null);
			KillFace(eDelSym.Lface, null);
		} else {
			/* Make sure that eDel->Dst and eDel->Lface point to valid half-edges */
			eDel.Lface.anEdge = eDelSym.Oprev;
			eDelSym.Org.anEdge = eDelSym.Onext;
			Splice(eDelSym, eDelSym.Oprev);
		}

		/* Any isolated vertices or faces have already been freed. */
		KillEdge(eDel);
	}

	/******************** Other Edge Operations **********************/

	/* All these routines can be implemented with the basic edge
	* operations above.  They are provided for convenience and efficiency.
	*/


	/* tessMeshAddEdgeVertex( eOrg ) creates a new edge eNew such that
	* eNew == eOrg->Lnext, and eNew->Dst is a newly created vertex.
	* eOrg and eNew will have the same left face.
	*/
	public HalfEdge MeshAddEdgeVertex(HalfEdge eOrg)
	{
		HalfEdge eNewSym;
		HalfEdge eNew = MakeEdge(eOrg);

		eNewSym = eNew.Sym;

		/* Connect the new edge appropriately */
		Splice(eNew, eOrg.Lnext);

		/* Set the vertex and face information */
		eNew.Org = eOrg.Dst;
		MakeVertex(new Vertex(), eNewSym, eNew.Org);
		eNew.Lface = eNewSym.Lface = eOrg.Lface;

		return eNew;
	}


	/* tessMeshSplitEdge( eOrg ) splits eOrg into two edges eOrg and eNew,
	* such that eNew == eOrg->Lnext.  The new vertex is eOrg->Dst == eNew->Org.
	* eOrg and eNew will have the same left face.
	*/
	public HalfEdge MeshSplitEdge(HalfEdge eOrg)
	{
		HalfEdge eNew;
		HalfEdge tempHalfEdge = MeshAddEdgeVertex(eOrg);

		eNew = tempHalfEdge.Sym;

		/* Disconnect eOrg from eOrg->Dst and connect it to eNew->Org */
		Splice(eOrg.Sym, eOrg.Sym.Oprev);
		Splice(eOrg.Sym, eNew);

		/* Set the vertex and face information */
		eOrg.Dst = eNew.Org;
		eNew.Dst.anEdge = eNew.Sym;	/* may have pointed to eOrg->Sym */
		eNew.Rface = eOrg.Rface;
		eNew.winding = eOrg.winding;	/* copy old winding information */
		eNew.Sym.winding = eOrg.Sym.winding;

		return eNew;
	}


	/* tessMeshConnect( eOrg, eDst ) creates a new edge from eOrg->Dst
	* to eDst->Org, and returns the corresponding half-edge eNew.
	* If eOrg->Lface == eDst->Lface, this splits one loop into two,
	* and the newly created loop is eNew->Lface.  Otherwise, two disjoint
	* loops are merged into one, and the loop eDst->Lface is destroyed.
	*
	* If (eOrg == eDst), the new face will have only two edges.
	* If (eOrg->Lnext == eDst), the old face is reduced to a single edge.
	* If (eOrg->Lnext->Lnext == eDst), the old face is reduced to two edges.
	*/
	public HalfEdge MeshConnect(HalfEdge eOrg, HalfEdge eDst)
	{
		HalfEdge eNewSym;
		bool joiningLoops = false;
		HalfEdge eNew = MakeEdge(eOrg);

		eNewSym = eNew.Sym;

		if (eDst.Lface != eOrg.Lface) {
			/* We are connecting two disjoint loops -- destroy eDst->Lface */
			joiningLoops = true;
			KillFace(eDst.Lface, eOrg.Lface);
		}

		/* Connect the new edge appropriately */
		Splice(eNew, eOrg.Lnext);
		Splice(eNewSym, eDst);

		/* Set the vertex and face information */
		eNew.Org = eOrg.Dst;
		eNewSym.Org = eDst.Org;
		eNew.Lface = eNewSym.Lface = eOrg.Lface;

		/* Make sure the old face points to a valid half-edge */
		eOrg.Lface.anEdge = eNewSym;

		if (!joiningLoops) {
			/* We split one loop into two -- the new loop is eNew->Lface */
			MakeFace(new Face(), eNew, eOrg.Lface);
		}
		return eNew;
	}

	private static int CountFaceVerts(Face f)
	{
		HalfEdge eCur = f.anEdge;
		int n = 0;
		do
		{
			n++;
			eCur = eCur.Lnext;
		}
		while (eCur != f.anEdge);
		return n;
	}

	public void MeshMergeConvexFaces(int maxVertsPerFace)
	{
		HalfEdge e, eNext, eSym;
		HalfEdge eHead = this.eHead;
		Vertex va, vb, vc, vd, ve, vf;
		int leftNv, rightNv;

		for (e = eHead.next; e != eHead; e = eNext)
		{
			eNext = e.next;
			eSym = e.Sym;
			if (eSym == null)
				continue;

			// Both faces must be inside
			if (e.Lface == null || !e.Lface.inside)
				continue;
			if (eSym.Lface == null || !eSym.Lface.inside)
				continue;

			leftNv = CountFaceVerts(e.Lface);
			rightNv = CountFaceVerts(eSym.Lface);
			if ((leftNv + rightNv - 2) > maxVertsPerFace)
				continue;

			// Merge if the resulting poly is convex.
			//
			//      vf--ve--vd
			//          ^|
			// left   e ||   right
			//          |v
			//      va--vb--vc

			va = e.Lprev.Org;
			vb = e.Org;
			vc = e.Sym.Lnext.Dst;

			vd = e.Sym.Lprev.Org;
			ve = e.Sym.Org;
			vf = e.Lnext.Dst;

			if (Geom.VertCCW(va, vb, vc) && Geom.VertCCW(vd, ve, vf)) {
				if (e == eNext || e == eNext.Sym) { eNext = eNext.next; }
				MeshDelete(e);
			}
		}
	}

	public void MeshFlipEdge(HalfEdge edge)
	{
		HalfEdge a0 = edge;
		HalfEdge a1 = a0.Lnext;
		HalfEdge a2 = a1.Lnext;
		HalfEdge b0 = edge.Sym;
		HalfEdge b1 = b0.Lnext;
		HalfEdge b2 = b1.Lnext;

		Vertex aOrg = a0.Org;
		Vertex aOpp = a2.Org;
		Vertex bOrg = b0.Org;
		Vertex bOpp = b2.Org;

		Face fa = a0.Lface;
		Face fb = b0.Lface;

		a0.Org = bOpp;
		a0.Onext = b1.Sym;
		b0.Org = aOpp;
		b0.Onext = a1.Sym;
		a2.Onext = b0;
		b2.Onext = a0;
		b1.Onext = a2.Sym;
		a1.Onext = b2.Sym;

		a0.Lnext = a2;
		a2.Lnext = b1;
		b1.Lnext = a0;

		b0.Lnext = b2;
		b2.Lnext = a1;
		a1.Lnext = b0;

		a1.Lface = fb;
		b1.Lface = fa;

		fa.anEdge = a0;
		fb.anEdge = b0;

		if (aOrg.anEdge == a0) aOrg.anEdge = b1;
		if (bOrg.anEdge == b0) bOrg.anEdge = a1;
	}
}
