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
// C# port of libtess2 sweep.h / sweep.c (memononen/libtess2 56d5c87, 2018-05-23): the plane sweep that computes the
// planar arrangement of the contours and marks each region inside or outside. The longjmp error paths are out-of-memory
// only and are gone with the bucket allocator; the debug-only asserts are left out.

namespace NoitaWorld.Core.Physics.LibTess;

/* For each pair of adjacent edges crossing the sweep line, there is
* an ActiveRegion to represent the region between them.  The active
* regions are kept in sorted order in a dynamic dictionary.  As the
* sweep line crosses each vertex, we update the affected regions.
*/
internal sealed class ActiveRegion
{
	public HalfEdge eUp;		/* upper edge, directed right to left */
	public DictNode nodeUp;		/* dictionary node corresponding to eUp */
	public int windingNumber;	/* used to determine which regions are inside the polygon */
	public bool inside;			/* is this region inside the polygon? */
	public bool sentinel;		/* marks fake edges at t = +/-infinity */
	public bool dirty;			/* marks regions where the upper or lower edge has changed, but we haven't checked
								 * whether they intersect yet */
	public bool fixUpperEdge;	/* marks temporary edges introduced when we process a "right vertex" (one without
								 * any edges leaving to the right) */
}

internal static class Sweep
{
	private static ActiveRegion RegionBelow(ActiveRegion r) => r.nodeUp.prev.key;
	private static ActiveRegion RegionAbove(ActiveRegion r) => r.nodeUp.next.key;

	/* When we merge two edges into one, we need to compute the combined
	* winding of the new edge.
	*/
	private static void AddWinding(HalfEdge eDst, HalfEdge eSrc)
	{
		eDst.winding += eSrc.winding;
		eDst.Sym.winding += eSrc.Sym.winding;
	}

	public static bool EdgeLeq(Tesselator tess, ActiveRegion reg1, ActiveRegion reg2)
	/*
	* Both edges must be directed from right to left (this is the canonical
	* direction for the upper edge of each region).
	*
	* The strategy is to evaluate a "t" value for each edge at the
	* current sweep line position, given by tess->event.  The calculations
	* are designed to be very stable, but of course they are not perfect.
	*
	* Special case: if both edge destinations are at the sweep event,
	* we sort the edges by slope (they would otherwise compare equally).
	*/
	{
		Vertex ev = tess.@event;
		HalfEdge e1, e2;
		float t1, t2;

		e1 = reg1.eUp;
		e2 = reg2.eUp;

		if (e1.Dst == ev) {
			if (e2.Dst == ev) {
				/* Two edges right of the sweep line which meet at the sweep event.
				* Sort them by slope.
				*/
				if (Geom.VertLeq(e1.Org, e2.Org)) {
					return Geom.EdgeSign(e2.Dst, e1.Org, e2.Org) <= 0;
				}
				return Geom.EdgeSign(e1.Dst, e2.Org, e1.Org) >= 0;
			}
			return Geom.EdgeSign(e2.Dst, ev, e2.Org) <= 0;
		}
		if (e2.Dst == ev) {
			return Geom.EdgeSign(e1.Dst, ev, e1.Org) >= 0;
		}

		/* General case - compute signed distance *from* e1, e2 to event */
		t1 = Geom.EdgeEval(e1.Dst, ev, e1.Org);
		t2 = Geom.EdgeEval(e2.Dst, ev, e2.Org);
		return (t1 >= t2);
	}


	private static void DeleteRegion(Tesselator tess, ActiveRegion reg)
	{
		reg.eUp.activeRegion = null;
		Dict.Delete(reg.nodeUp);
	}


	private static void FixUpperEdge(Tesselator tess, ActiveRegion reg, HalfEdge newEdge)
	/*
	* Replace an upper edge which needs fixing (see ConnectRightVertex).
	*/
	{
		tess.mesh.MeshDelete(reg.eUp);
		reg.fixUpperEdge = false;
		reg.eUp = newEdge;
		newEdge.activeRegion = reg;
	}

	private static ActiveRegion TopLeftRegion(Tesselator tess, ActiveRegion reg)
	{
		Vertex org = reg.eUp.Org;
		HalfEdge e;

		/* Find the region above the uppermost edge with the same origin */
		do {
			reg = RegionAbove(reg);
		} while (reg.eUp.Org == org);

		/* If the edge above was a temporary edge introduced by ConnectRightVertex,
		* now is the time to fix it.
		*/
		if (reg.fixUpperEdge) {
			e = tess.mesh.MeshConnect(RegionBelow(reg).eUp.Sym, reg.eUp.Lnext);
			FixUpperEdge(tess, reg, e);
			reg = RegionAbove(reg);
		}
		return reg;
	}

	private static ActiveRegion TopRightRegion(ActiveRegion reg)
	{
		Vertex dst = reg.eUp.Dst;

		/* Find the region above the uppermost edge with the same destination */
		do {
			reg = RegionAbove(reg);
		} while (reg.eUp.Dst == dst);
		return reg;
	}

	private static ActiveRegion AddRegionBelow(Tesselator tess, ActiveRegion regAbove, HalfEdge eNewUp)
	/*
	* Add a new active region to the sweep line, *somewhere* below "regAbove"
	* (according to where the new edge belongs in the sweep-line dictionary).
	* The upper edge of the new region will be "eNewUp".
	* Winding number and "inside" flag are not updated.
	*/
	{
		var regNew = new ActiveRegion();

		regNew.eUp = eNewUp;
		regNew.nodeUp = tess.dict.InsertBefore(regAbove.nodeUp, regNew);
		regNew.fixUpperEdge = false;
		regNew.sentinel = false;
		regNew.dirty = false;

		eNewUp.activeRegion = regNew;
		return regNew;
	}

	private static bool IsWindingInside(Tesselator tess, int n)
	{
		switch (tess.windingRule) {
			case WindingRule.Odd:
				return (n & 1) != 0;
			case WindingRule.NonZero:
				return (n != 0);
			case WindingRule.Positive:
				return (n > 0);
			case WindingRule.Negative:
				return (n < 0);
			case WindingRule.AbsGeqTwo:
				return (n >= 2) || (n <= -2);
		}
		/*NOTREACHED*/

		return (false);
	}


	private static void ComputeWinding(Tesselator tess, ActiveRegion reg)
	{
		reg.windingNumber = RegionAbove(reg).windingNumber + reg.eUp.winding;
		reg.inside = IsWindingInside(tess, reg.windingNumber);
	}


	private static void FinishRegion(Tesselator tess, ActiveRegion reg)
	/*
	* Delete a region from the sweep line.  This happens when the upper
	* and lower chains of a region meet (at a vertex on the sweep line).
	* The "inside" flag is copied to the appropriate mesh face (we could
	* not do this before -- since the structure of the mesh is always
	* changing, this face may not have even existed until now).
	*/
	{
		HalfEdge e = reg.eUp;
		Face f = e.Lface;

		f.inside = reg.inside;
		f.anEdge = e;   /* optimization for tessMeshTessellateMonoRegion() */
		DeleteRegion(tess, reg);
	}


	private static HalfEdge FinishLeftRegions(Tesselator tess, ActiveRegion regFirst, ActiveRegion regLast)
	/*
	* We are given a vertex with one or more left-going edges.  All affected
	* edges should be in the edge dictionary.  Starting at regFirst->eUp,
	* we walk down deleting all regions where both edges have the same
	* origin vOrg.  At the same time we copy the "inside" flag from the
	* active region to the face, since at this point each face will belong
	* to at most one region (this was not necessarily true until this point
	* in the sweep).  The walk stops at the region above regLast; if regLast
	* is NULL we walk as far as possible.  At the same time we relink the
	* mesh if necessary, so that the ordering of edges around vOrg is the
	* same as in the dictionary.
	*/
	{
		ActiveRegion reg, regPrev;
		HalfEdge e, ePrev;

		regPrev = regFirst;
		ePrev = regFirst.eUp;
		while (regPrev != regLast) {
			regPrev.fixUpperEdge = false;	/* placement was OK */
			reg = RegionBelow(regPrev);
			e = reg.eUp;
			if (e.Org != ePrev.Org) {
				if (!reg.fixUpperEdge) {
					/* Remove the last left-going edge.  Even though there are no further
					* edges in the dictionary with this origin, there may be further
					* such edges in the mesh (if we are adding left edges to a vertex
					* that has already been processed).  Thus it is important to call
					* FinishRegion rather than just DeleteRegion.
					*/
					FinishRegion(tess, regPrev);
					break;
				}
				/* If the edge below was a temporary edge introduced by
				* ConnectRightVertex, now is the time to fix it.
				*/
				e = tess.mesh.MeshConnect(ePrev.Lprev, e.Sym);
				FixUpperEdge(tess, reg, e);
			}

			/* Relink edges so that ePrev->Onext == e */
			if (ePrev.Onext != e) {
				tess.mesh.MeshSplice(e.Oprev, e);
				tess.mesh.MeshSplice(ePrev, e);
			}
			FinishRegion(tess, regPrev);	/* may change reg->eUp */
			ePrev = reg.eUp;
			regPrev = reg;
		}
		return ePrev;
	}


	private static void AddRightEdges(Tesselator tess, ActiveRegion regUp, HalfEdge eFirst, HalfEdge eLast, HalfEdge eTopLeft,
		bool cleanUp)
	/*
	* Purpose: insert right-going edges into the edge dictionary, and update
	* winding numbers and mesh connectivity appropriately.  All right-going
	* edges share a common origin vOrg.  Edges are inserted CCW starting at
	* eFirst; the last edge inserted is eLast->Oprev.  If vOrg has any
	* left-going edges already processed, then eTopLeft must be the edge
	* such that an imaginary upward vertical segment from vOrg would be
	* contained between eTopLeft->Oprev and eTopLeft; otherwise eTopLeft
	* should be NULL.
	*/
	{
		ActiveRegion reg, regPrev;
		HalfEdge e, ePrev;
		bool firstTime = true;

		/* Insert the new right-going edges in the dictionary */
		e = eFirst;
		do {
			AddRegionBelow(tess, regUp, e.Sym);
			e = e.Onext;
		} while (e != eLast);

		/* Walk *all* right-going edges from e->Org, in the dictionary order,
		* updating the winding numbers of each region, and re-linking the mesh
		* edges to match the dictionary ordering (if necessary).
		*/
		if (eTopLeft == null) {
			eTopLeft = RegionBelow(regUp).eUp.Rprev;
		}
		regPrev = regUp;
		ePrev = eTopLeft;
		for (;;) {
			reg = RegionBelow(regPrev);
			e = reg.eUp.Sym;
			if (e.Org != ePrev.Org) break;

			if (e.Onext != ePrev) {
				/* Unlink e from its current position, and relink below ePrev */
				tess.mesh.MeshSplice(e.Oprev, e);
				tess.mesh.MeshSplice(ePrev.Oprev, e);
			}
			/* Compute the winding number and "inside" flag for the new regions */
			reg.windingNumber = regPrev.windingNumber - e.winding;
			reg.inside = IsWindingInside(tess, reg.windingNumber);

			/* Check for two outgoing edges with same slope -- process these
			* before any intersection tests (see example in tessComputeInterior).
			*/
			regPrev.dirty = true;
			if (!firstTime && CheckForRightSplice(tess, regPrev)) {
				AddWinding(e, ePrev);
				DeleteRegion(tess, regPrev);
				tess.mesh.MeshDelete(ePrev);
			}
			firstTime = false;
			regPrev = reg;
			ePrev = e;
		}
		regPrev.dirty = true;

		if (cleanUp) {
			/* Check for intersections between newly adjacent edges. */
			WalkDirtyRegions(tess, regPrev);
		}
	}


	private static void SpliceMergeVertices(Tesselator tess, HalfEdge e1, HalfEdge e2)
	/*
	* Two vertices with idential coordinates are combined into one.
	* e1->Org is kept, while e2->Org is discarded.
	*/
	{
		tess.mesh.MeshSplice(e1, e2);
	}

	private static void VertexWeights(Vertex isect, Vertex org, Vertex dst, float[] weights, int w)
	/*
	* Find some weights which describe how the intersection vertex is
	* a linear combination of "org" and "dest".  Each of the two edges
	* which generated "isect" is allocated 50% of the weight; each edge
	* splits the weight between its org and dst according to the
	* relative distance to "isect".
	*/
	{
		float t1 = Geom.VertL1dist(org, isect);
		float t2 = Geom.VertL1dist(dst, isect);

		weights[w + 0] = 0.5f * t2 / (t1 + t2);
		weights[w + 1] = 0.5f * t1 / (t1 + t2);
		isect.coords[0] += weights[w + 0] * org.coords[0] + weights[w + 1] * dst.coords[0];
		isect.coords[1] += weights[w + 0] * org.coords[1] + weights[w + 1] * dst.coords[1];
		isect.coords[2] += weights[w + 0] * org.coords[2] + weights[w + 1] * dst.coords[2];
	}


	private static void GetIntersectData(Tesselator tess, Vertex isect, Vertex orgUp, Vertex dstUp, Vertex orgLo, Vertex dstLo)
	/*
	* We've computed a new intersection point, now we need a "data" pointer
	* from the user so that we can refer to this new vertex in the
	* rendering callbacks.
	*/
	{
		var weights = new float[4];

		isect.coords[0] = isect.coords[1] = isect.coords[2] = 0;
		isect.idx = Tesselator.UNDEF;
		VertexWeights(isect, orgUp, dstUp, weights, 0);
		VertexWeights(isect, orgLo, dstLo, weights, 2);
	}

	private static bool CheckForRightSplice(Tesselator tess, ActiveRegion regUp)
	/*
	* Check the upper and lower edge of "regUp", to make sure that the
	* eUp->Org is above eLo, or eLo->Org is below eUp (depending on which
	* origin is leftmost).
	*
	* The main purpose is to splice right-going edges with the same
	* dest vertex and nearly identical slopes (ie. we can't distinguish
	* the slopes numerically).  However the splicing can also help us
	* to recover from numerical errors.  For example, suppose at one
	* point we checked eUp and eLo, and decided that eUp->Org is barely
	* above eLo.  Then later, we split eLo into two edges (eg. from
	* a splice operation like this one).  This can change the result of
	* our test so that now eUp->Org is incident to eLo, or barely below it.
	* We must correct this condition to maintain the dictionary invariants.
	*
	* One possibility is to check these edges for intersection again
	* (ie. CheckForIntersect).  This is what we do if possible.  However
	* CheckForIntersect requires that tess->event lies between eUp and eLo,
	* so that it has something to fall back on when the intersection
	* calculation gives us an unusable answer.  So, for those cases where
	* we can't check for intersection, this routine fixes the problem
	* by just splicing the offending vertex into the other edge.
	* This is a guaranteed solution, no matter how degenerate things get.
	* Basically this is a combinatorial solution to a numerical problem.
	*/
	{
		ActiveRegion regLo = RegionBelow(regUp);
		HalfEdge eUp = regUp.eUp;
		HalfEdge eLo = regLo.eUp;

		if (Geom.VertLeq(eUp.Org, eLo.Org)) {
			if (Geom.EdgeSign(eLo.Dst, eUp.Org, eLo.Org) > 0) return false;

			/* eUp->Org appears to be below eLo */
			if (!Geom.VertEq(eUp.Org, eLo.Org)) {
				/* Splice eUp->Org into eLo */
				tess.mesh.MeshSplitEdge(eLo.Sym);
				tess.mesh.MeshSplice(eUp, eLo.Oprev);
				regUp.dirty = regLo.dirty = true;

			} else if (eUp.Org != eLo.Org) {
				/* merge the two vertices, discarding eUp->Org */
				tess.pq.Delete(eUp.Org.pqHandle);
				SpliceMergeVertices(tess, eLo.Oprev, eUp);
			}
		} else {
			if (Geom.EdgeSign(eUp.Dst, eLo.Org, eUp.Org) <= 0) return false;

			/* eLo->Org appears to be above eUp, so splice eLo->Org into eUp */
			RegionAbove(regUp).dirty = regUp.dirty = true;
			tess.mesh.MeshSplitEdge(eUp.Sym);
			tess.mesh.MeshSplice(eLo.Oprev, eUp);
		}
		return true;
	}

	private static bool CheckForLeftSplice(Tesselator tess, ActiveRegion regUp)
	/*
	* Check the upper and lower edge of "regUp", to make sure that the
	* eUp->Dst is above eLo, or eLo->Dst is below eUp (depending on which
	* destination is rightmost).
	*
	* Theoretically, this should always be true.  However, splitting an edge
	* into two pieces can change the results of previous tests.  For example,
	* suppose at one point we checked eUp and eLo, and decided that eUp->Dst
	* is barely above eLo.  Then later, we split eLo into two edges (eg. from
	* a splice operation like this one).  This can change the result of
	* the test so that now eUp->Dst is incident to eLo, or barely below it.
	* We must correct this condition to maintain the dictionary invariants
	* (otherwise new edges might get inserted in the wrong place in the
	* dictionary, and bad stuff will happen).
	*
	* We fix the problem by just splicing the offending vertex into the
	* other edge.
	*/
	{
		ActiveRegion regLo = RegionBelow(regUp);
		HalfEdge eUp = regUp.eUp;
		HalfEdge eLo = regLo.eUp;
		HalfEdge e;

		if (Geom.VertLeq(eUp.Dst, eLo.Dst)) {
			if (Geom.EdgeSign(eUp.Dst, eLo.Dst, eUp.Org) < 0) return false;

			/* eLo->Dst is above eUp, so splice eLo->Dst into eUp */
			RegionAbove(regUp).dirty = regUp.dirty = true;
			e = tess.mesh.MeshSplitEdge(eUp);
			tess.mesh.MeshSplice(eLo.Sym, e);
			e.Lface.inside = regUp.inside;
		} else {
			if (Geom.EdgeSign(eLo.Dst, eUp.Dst, eLo.Org) > 0) return false;

			/* eUp->Dst is below eLo, so splice eUp->Dst into eLo */
			regUp.dirty = regLo.dirty = true;
			e = tess.mesh.MeshSplitEdge(eLo);
			tess.mesh.MeshSplice(eUp.Lnext, eLo.Sym);
			e.Rface.inside = regUp.inside;
		}
		return true;
	}


	private static bool CheckForIntersect(Tesselator tess, ActiveRegion regUp)
	/*
	* Check the upper and lower edges of the given region to see if
	* they intersect.  If so, create the intersection and add it
	* to the data structures.
	*
	* Returns TRUE if adding the new intersection resulted in a recursive
	* call to AddRightEdges(); in this case all "dirty" regions have been
	* checked for intersections, and possibly regUp has been deleted.
	*/
	{
		ActiveRegion regLo = RegionBelow(regUp);
		HalfEdge eUp = regUp.eUp;
		HalfEdge eLo = regLo.eUp;
		Vertex orgUp = eUp.Org;
		Vertex orgLo = eLo.Org;
		Vertex dstUp = eUp.Dst;
		Vertex dstLo = eLo.Dst;
		float tMinUp, tMaxLo;
		Vertex isect = new(), orgMin;
		HalfEdge e;

		if (orgUp == orgLo) return false;	/* right endpoints are the same */

		tMinUp = MIN(orgUp.t, dstUp.t);
		tMaxLo = MAX(orgLo.t, dstLo.t);
		if (tMinUp > tMaxLo) return false;	/* t ranges do not overlap */

		if (Geom.VertLeq(orgUp, orgLo)) {
			if (Geom.EdgeSign(dstLo, orgUp, orgLo) > 0) return false;
		} else {
			if (Geom.EdgeSign(dstUp, orgLo, orgUp) < 0) return false;
		}

		/* At this point the edges intersect, at least marginally */

		Geom.EdgeIntersect(dstUp, orgUp, dstLo, orgLo, isect);

		if (Geom.VertLeq(isect, tess.@event)) {
			/* The intersection point lies slightly to the left of the sweep line,
			* so move it until it''s slightly to the right of the sweep line.
			* (If we had perfect numerical precision, this would never happen
			* in the first place).  The easiest and safest thing to do is
			* replace the intersection by tess->event.
			*/
			isect.s = tess.@event.s;
			isect.t = tess.@event.t;
		}
		/* Similarly, if the computed intersection lies to the right of the
		* rightmost origin (which should rarely happen), it can cause
		* unbelievable inefficiency on sufficiently degenerate inputs.
		* (If you have the test program, try running test54.d with the
		* "X zoom" option turned on).
		*/
		orgMin = Geom.VertLeq(orgUp, orgLo) ? orgUp : orgLo;
		if (Geom.VertLeq(orgMin, isect)) {
			isect.s = orgMin.s;
			isect.t = orgMin.t;
		}

		if (Geom.VertEq(isect, orgUp) || Geom.VertEq(isect, orgLo)) {
			/* Easy case -- intersection at one of the right endpoints */
			CheckForRightSplice(tess, regUp);
			return false;
		}

		if ((!Geom.VertEq(dstUp, tess.@event)
			&& Geom.EdgeSign(dstUp, tess.@event, isect) >= 0)
			|| (!Geom.VertEq(dstLo, tess.@event)
			&& Geom.EdgeSign(dstLo, tess.@event, isect) <= 0))
		{
			/* Very unusual -- the new upper or lower edge would pass on the
			* wrong side of the sweep event, or through it.  This can happen
			* due to very small numerical errors in the intersection calculation.
			*/
			if (dstLo == tess.@event) {
				/* Splice dstLo into eUp, and process the new region(s) */
				tess.mesh.MeshSplitEdge(eUp.Sym);
				tess.mesh.MeshSplice(eLo.Sym, eUp);
				regUp = TopLeftRegion(tess, regUp);
				eUp = RegionBelow(regUp).eUp;
				FinishLeftRegions(tess, RegionBelow(regUp), regLo);
				AddRightEdges(tess, regUp, eUp.Oprev, eUp, eUp, true);
				return true;
			}
			if (dstUp == tess.@event) {
				/* Splice dstUp into eLo, and process the new region(s) */
				tess.mesh.MeshSplitEdge(eLo.Sym);
				tess.mesh.MeshSplice(eUp.Lnext, eLo.Oprev);
				regLo = regUp;
				regUp = TopRightRegion(regUp);
				e = RegionBelow(regUp).eUp.Rprev;
				regLo.eUp = eLo.Oprev;
				eLo = FinishLeftRegions(tess, regLo, null);
				AddRightEdges(tess, regUp, eLo.Onext, eUp.Rprev, e, true);
				return true;
			}
			/* Special case: called from ConnectRightVertex.  If either
			* edge passes on the wrong side of tess->event, split it
			* (and wait for ConnectRightVertex to splice it appropriately).
			*/
			if (Geom.EdgeSign(dstUp, tess.@event, isect) >= 0) {
				RegionAbove(regUp).dirty = regUp.dirty = true;
				tess.mesh.MeshSplitEdge(eUp.Sym);
				eUp.Org.s = tess.@event.s;
				eUp.Org.t = tess.@event.t;
			}
			if (Geom.EdgeSign(dstLo, tess.@event, isect) <= 0) {
				regUp.dirty = regLo.dirty = true;
				tess.mesh.MeshSplitEdge(eLo.Sym);
				eLo.Org.s = tess.@event.s;
				eLo.Org.t = tess.@event.t;
			}
			/* leave the rest for ConnectRightVertex */
			return false;
		}

		/* General case -- split both edges, splice into new vertex.
		* When we do the splice operation, the order of the arguments is
		* arbitrary as far as correctness goes.  However, when the operation
		* creates a new face, the work done is proportional to the size of
		* the new face.  We expect the faces in the processed part of
		* the mesh (ie. eUp->Lface) to be smaller than the faces in the
		* unprocessed original contours (which will be eLo->Oprev->Lface).
		*/
		tess.mesh.MeshSplitEdge(eUp.Sym);
		tess.mesh.MeshSplitEdge(eLo.Sym);
		tess.mesh.MeshSplice(eLo.Oprev, eUp);
		eUp.Org.s = isect.s;
		eUp.Org.t = isect.t;
		eUp.Org.pqHandle = tess.pq.Insert(eUp.Org);
		GetIntersectData(tess, eUp.Org, orgUp, dstUp, orgLo, dstLo);
		RegionAbove(regUp).dirty = regUp.dirty = regLo.dirty = true;
		return false;
	}

	private static void WalkDirtyRegions(Tesselator tess, ActiveRegion regUp)
	/*
	* When the upper or lower edge of any region changes, the region is
	* marked "dirty".  This routine walks through all the dirty regions
	* and makes sure that the dictionary invariants are satisfied
	* (see the comments at the beginning of this file).  Of course
	* new dirty regions can be created as we make changes to restore
	* the invariants.
	*/
	{
		ActiveRegion regLo = RegionBelow(regUp);
		HalfEdge eUp, eLo;

		for (;;) {
			/* Find the lowest dirty region (we walk from the bottom up). */
			while (regLo.dirty) {
				regUp = regLo;
				regLo = RegionBelow(regLo);
			}
			if (!regUp.dirty) {
				regLo = regUp;
				regUp = RegionAbove(regUp);
				if (regUp == null || !regUp.dirty) {
					/* We've walked all the dirty regions */
					return;
				}
			}
			regUp.dirty = false;
			eUp = regUp.eUp;
			eLo = regLo.eUp;

			if (eUp.Dst != eLo.Dst) {
				/* Check that the edge ordering is obeyed at the Dst vertices. */
				if (CheckForLeftSplice(tess, regUp)) {

					/* If the upper or lower edge was marked fixUpperEdge, then
					* we no longer need it (since these edges are needed only for
					* vertices which otherwise have no right-going edges).
					*/
					if (regLo.fixUpperEdge) {
						DeleteRegion(tess, regLo);
						tess.mesh.MeshDelete(eLo);
						regLo = RegionBelow(regUp);
						eLo = regLo.eUp;
					} else if (regUp.fixUpperEdge) {
						DeleteRegion(tess, regUp);
						tess.mesh.MeshDelete(eUp);
						regUp = RegionAbove(regLo);
						eUp = regUp.eUp;
					}
				}
			}
			if (eUp.Org != eLo.Org) {
				if (eUp.Dst != eLo.Dst
					&& !regUp.fixUpperEdge && !regLo.fixUpperEdge
					&& (eUp.Dst == tess.@event || eLo.Dst == tess.@event))
				{
					/* When all else fails in CheckForIntersect(), it uses tess->event
					* as the intersection location.  To make this possible, it requires
					* that tess->event lie between the upper and lower edges, and also
					* that neither of these is marked fixUpperEdge (since in the worst
					* case it might splice one of these edges into tess->event, and
					* violate the invariant that fixable edges are the only right-going
					* edge from their associated vertex).
					*/
					if (CheckForIntersect(tess, regUp)) {
						/* WalkDirtyRegions() was called recursively; we're done */
						return;
					}
				} else {
					/* Even though we can't use CheckForIntersect(), the Org vertices
					* may violate the dictionary edge ordering.  Check and correct this.
					*/
					CheckForRightSplice(tess, regUp);
				}
			}
			if (eUp.Org == eLo.Org && eUp.Dst == eLo.Dst) {
				/* A degenerate loop consisting of only two edges -- delete it. */
				AddWinding(eLo, eUp);
				DeleteRegion(tess, regUp);
				tess.mesh.MeshDelete(eUp);
				regUp = RegionAbove(regLo);
			}
		}
	}


	private static void ConnectRightVertex(Tesselator tess, ActiveRegion regUp, HalfEdge eBottomLeft)
	/*
	* Purpose: connect a "right" vertex vEvent (one where all edges go left)
	* to the unprocessed portion of the mesh.  Since there are no right-going
	* edges, two regions (one above vEvent and one below) are being merged
	* into one.  "regUp" is the upper of these two regions.
	*
	* There are two reasons for doing this (adding a right-going edge):
	*  - if the two regions being merged are "inside", we must add an edge
	*    to keep them separated (the combined region would not be monotone).
	*  - in any case, we must leave some record of vEvent in the dictionary,
	*    so that we can merge vEvent with features that we have not seen yet.
	*    For example, maybe there is a vertical edge which passes just to
	*    the right of vEvent; we would like to splice vEvent into this edge.
	*
	* However, we don't want to connect vEvent to just any vertex.  We don''t
	* want the new edge to cross any other edges; otherwise we will create
	* intersection vertices even when the input data had no self-intersections.
	* (This is a bad thing; if the user's input data has no intersections,
	* we don't want to generate any false intersections ourselves.)
	*
	* Our eventual goal is to connect vEvent to the leftmost unprocessed
	* vertex of the combined region (the union of regUp and regLo).
	* But because of unseen vertices with all right-going edges, and also
	* new vertices which may be created by edge intersections, we don''t
	* know where that leftmost unprocessed vertex is.  In the meantime, we
	* connect vEvent to the closest vertex of either chain, and mark the region
	* as "fixUpperEdge".  This flag says to delete and reconnect this edge
	* to the next processed vertex on the boundary of the combined region.
	* Quite possibly the vertex we connected to will turn out to be the
	* closest one, in which case we won''t need to make any changes.
	*/
	{
		HalfEdge eNew;
		HalfEdge eTopLeft = eBottomLeft.Onext;
		ActiveRegion regLo = RegionBelow(regUp);
		HalfEdge eUp = regUp.eUp;
		HalfEdge eLo = regLo.eUp;
		bool degenerate = false;

		if (eUp.Dst != eLo.Dst) {
			CheckForIntersect(tess, regUp);
		}

		/* Possible new degeneracies: upper or lower edge of regUp may pass
		* through vEvent, or may coincide with new intersection vertex
		*/
		if (Geom.VertEq(eUp.Org, tess.@event)) {
			tess.mesh.MeshSplice(eTopLeft.Oprev, eUp);
			regUp = TopLeftRegion(tess, regUp);
			eTopLeft = RegionBelow(regUp).eUp;
			FinishLeftRegions(tess, RegionBelow(regUp), regLo);
			degenerate = true;
		}
		if (Geom.VertEq(eLo.Org, tess.@event)) {
			tess.mesh.MeshSplice(eBottomLeft, eLo.Oprev);
			eBottomLeft = FinishLeftRegions(tess, regLo, null);
			degenerate = true;
		}
		if (degenerate) {
			AddRightEdges(tess, regUp, eBottomLeft.Onext, eTopLeft, eTopLeft, true);
			return;
		}

		/* Non-degenerate situation -- need to add a temporary, fixable edge.
		* Connect to the closer of eLo->Org, eUp->Org.
		*/
		if (Geom.VertLeq(eLo.Org, eUp.Org)) {
			eNew = eLo.Oprev;
		} else {
			eNew = eUp;
		}
		eNew = tess.mesh.MeshConnect(eBottomLeft.Lprev, eNew);

		/* Prevent cleanup, otherwise eNew might disappear before we've even
		* had a chance to mark it as a temporary edge.
		*/
		AddRightEdges(tess, regUp, eNew, eNew.Onext, eNew.Onext, false);
		eNew.Sym.activeRegion.fixUpperEdge = true;
		WalkDirtyRegions(tess, regUp);
	}

	/* Because vertices at exactly the same location are merged together
	* before we process the sweep event, some degenerate cases can't occur.
	* However if someone eventually makes the modifications required to
	* merge features which are close together, the cases below marked
	* TOLERANCE_NONZERO will be useful.  They were debugged before the
	* code to merge identical vertices in the main loop was added.
	*/

	private static void ConnectLeftDegenerate(Tesselator tess, ActiveRegion regUp, Vertex vEvent)
	/*
	* The event vertex lies exacty on an already-processed edge or vertex.
	* Adding the new vertex involves splicing it into the already-processed
	* part of the mesh.
	*/
	{
		HalfEdge e, eTopLeft, eTopRight, eLast;
		ActiveRegion reg;

		e = regUp.eUp;
		if (Geom.VertEq(e.Org, vEvent)) {
			/* e->Org is an unprocessed vertex - just combine them, and wait
			* for e->Org to be pulled from the queue
			*/
			SpliceMergeVertices(tess, e, vEvent.anEdge);
			return;
		}

		if (!Geom.VertEq(e.Dst, vEvent)) {
			/* General case -- splice vEvent into edge e which passes through it */
			tess.mesh.MeshSplitEdge(e.Sym);
			if (regUp.fixUpperEdge) {
				/* This edge was fixable -- delete unused portion of original edge */
				tess.mesh.MeshDelete(e.Onext);
				regUp.fixUpperEdge = false;
			}
			tess.mesh.MeshSplice(vEvent.anEdge, e);
			SweepEvent(tess, vEvent);	/* recurse */
			return;
		}

		/* vEvent coincides with e->Dst, which has already been processed.
		* Splice in the additional right-going edges.
		*/
		regUp = TopRightRegion(regUp);
		reg = RegionBelow(regUp);
		eTopRight = reg.eUp.Sym;
		eTopLeft = eLast = eTopRight.Onext;
		if (reg.fixUpperEdge) {
			/* Here e->Dst has only a single fixable edge going right.
			* We can delete it since now we have some real right-going edges.
			*/
			DeleteRegion(tess, reg);
			tess.mesh.MeshDelete(eTopRight);
			eTopRight = eTopLeft.Oprev;
		}
		tess.mesh.MeshSplice(vEvent.anEdge, eTopRight);
		if (!Geom.EdgeGoesLeft(eTopLeft)) {
			/* e->Dst had no left-going edges -- indicate this to AddRightEdges() */
			eTopLeft = null;
		}
		AddRightEdges(tess, regUp, eTopRight.Onext, eLast, eTopLeft, true);
	}


	private static void ConnectLeftVertex(Tesselator tess, Vertex vEvent)
	/*
	* Purpose: connect a "left" vertex (one where both edges go right)
	* to the processed portion of the mesh.  Let R be the active region
	* containing vEvent, and let U and L be the upper and lower edge
	* chains of R.  There are two possibilities:
	*
	* - the normal case: split R into two regions, by connecting vEvent to
	*   the rightmost vertex of U or L lying to the left of the sweep line
	*
	* - the degenerate case: if vEvent is close enough to U or L, we
	*   merge vEvent into that edge chain.  The subcases are:
	*	- merging with the rightmost vertex of U or L
	*	- merging with the active edge of U or L
	*	- merging with an already-processed portion of U or L
	*/
	{
		ActiveRegion regUp, regLo, reg;
		HalfEdge eUp, eLo, eNew;
		var tmp = new ActiveRegion();

		/* assert( vEvent->anEdge->Onext->Onext == vEvent->anEdge ); */

		/* Get a pointer to the active region containing vEvent */
		tmp.eUp = vEvent.anEdge.Sym;
		/* __GL_DICTLISTKEY */ /* tessDictListSearch */
		regUp = tess.dict.Search(tmp).key;
		regLo = RegionBelow(regUp);
		if (regLo == null) {
			// This may happen if the input polygon is coplanar.
			return;
		}
		eUp = regUp.eUp;
		eLo = regLo.eUp;

		/* Try merging with U or L first */
		if (Geom.EdgeSign(eUp.Dst, vEvent, eUp.Org) == 0) {
			ConnectLeftDegenerate(tess, regUp, vEvent);
			return;
		}

		/* Connect vEvent to rightmost processed vertex of either chain.
		* e->Dst is the vertex that we will connect to vEvent.
		*/
		reg = Geom.VertLeq(eLo.Dst, eUp.Dst) ? regUp : regLo;

		if (regUp.inside || reg.fixUpperEdge) {
			if (reg == regUp) {
				eNew = tess.mesh.MeshConnect(vEvent.anEdge.Sym, eUp.Lnext);
			} else {
				HalfEdge tempHalfEdge = tess.mesh.MeshConnect(eLo.Dnext, vEvent.anEdge);
				eNew = tempHalfEdge.Sym;
			}
			if (reg.fixUpperEdge) {
				FixUpperEdge(tess, reg, eNew);
			} else {
				ComputeWinding(tess, AddRegionBelow(tess, regUp, eNew));
			}
			SweepEvent(tess, vEvent);
		} else {
			/* The new vertex is in a region which does not belong to the polygon.
			* We don''t need to connect this vertex to the rest of the mesh.
			*/
			AddRightEdges(tess, regUp, vEvent.anEdge, vEvent.anEdge, null, true);
		}
	}


	private static void SweepEvent(Tesselator tess, Vertex vEvent)
	/*
	* Does everything necessary when the sweep line crosses a vertex.
	* Updates the mesh and the edge dictionary.
	*/
	{
		ActiveRegion regUp, reg;
		HalfEdge e, eTopLeft, eBottomLeft;

		tess.@event = vEvent;		/* for access in EdgeLeq() */

		/* Check if this vertex is the right endpoint of an edge that is
		* already in the dictionary.  In this case we don't need to waste
		* time searching for the location to insert new edges.
		*/
		e = vEvent.anEdge;
		while (e.activeRegion == null) {
			e = e.Onext;
			if (e == vEvent.anEdge) {
				/* All edges go right -- not incident to any processed edges */
				ConnectLeftVertex(tess, vEvent);
				return;
			}
		}

		/* Processing consists of two phases: first we "finish" all the
		* active regions where both the upper and lower edges terminate
		* at vEvent (ie. vEvent is closing off these regions).
		* We mark these faces "inside" or "outside" the polygon according
		* to their winding number, and delete the edges from the dictionary.
		* This takes care of all the left-going edges from vEvent.
		*/
		regUp = TopLeftRegion(tess, e.activeRegion);
		reg = RegionBelow(regUp);
		eTopLeft = reg.eUp;
		eBottomLeft = FinishLeftRegions(tess, reg, null);

		/* Next we process all the right-going edges from vEvent.  This
		* involves adding the edges to the dictionary, and creating the
		* associated "active regions" which record information about the
		* regions between adjacent dictionary edges.
		*/
		if (eBottomLeft.Onext == eTopLeft) {
			/* No right-going edges -- add a temporary "fixable" edge */
			ConnectRightVertex(tess, regUp, eBottomLeft);
		} else {
			AddRightEdges(tess, regUp, eBottomLeft.Onext, eTopLeft, eTopLeft, true);
		}
	}


	/* Make the sentinel coordinates big enough that they will never be
	* merged with real input features.
	*/

	private static void AddSentinel(Tesselator tess, float smin, float smax, float t)
	/*
	* We add two sentinel edges above and below all other edges,
	* to avoid special cases at the top and bottom.
	*/
	{
		HalfEdge e;
		var reg = new ActiveRegion();

		e = tess.mesh.MeshMakeEdge();

		e.Org.s = smax;
		e.Org.t = t;
		e.Dst.s = smin;
		e.Dst.t = t;
		tess.@event = e.Dst;		/* initialize it */

		reg.eUp = e;
		reg.windingNumber = 0;
		reg.inside = false;
		reg.fixUpperEdge = false;
		reg.sentinel = true;
		reg.dirty = false;
		reg.nodeUp = tess.dict.Insert(reg);
	}


	private static void InitEdgeDict(Tesselator tess)
	/*
	* We maintain an ordering of edge intersections with the sweep line.
	* This order is maintained in a dynamic dictionary.
	*/
	{
		float w, h;
		float smin, smax, tmin, tmax;

		tess.dict = new Dict(tess);

		/* If the bbox is empty, ensure that sentinels are not coincident by slightly enlarging it. */
		w = (tess.bmax[0] - tess.bmin[0]) + 0.01f;
		h = (tess.bmax[1] - tess.bmin[1]) + 0.01f;

		smin = tess.bmin[0] - w;
		smax = tess.bmax[0] + w;
		tmin = tess.bmin[1] - h;
		tmax = tess.bmax[1] + h;

		AddSentinel(tess, smin, smax, tmin);
		AddSentinel(tess, smin, smax, tmax);
	}


	private static void DoneEdgeDict(Tesselator tess)
	{
		ActiveRegion reg;

		while ((reg = tess.dict.Min.key) != null) {
			/*
			* At the end of all processing, the dictionary should contain
			* only the two sentinel edges, plus at most one "fixable" edge
			* created by ConnectRightVertex().
			*/
			DeleteRegion(tess, reg);
			/*    tessMeshDelete( reg->eUp );*/
		}
		tess.dict = null;
	}


	private static void RemoveDegenerateEdges(Tesselator tess)
	/*
	* Remove zero-length edges, and contours with fewer than 3 vertices.
	*/
	{
		HalfEdge e, eNext, eLnext;
		HalfEdge eHead = tess.mesh.eHead;

		/*LINTED*/
		for (e = eHead.next; e != eHead; e = eNext) {
			eNext = e.next;
			eLnext = e.Lnext;

			if (Geom.VertEq(e.Org, e.Dst) && e.Lnext.Lnext != e) {
				/* Zero-length edge, contour has at least 3 edges */

				SpliceMergeVertices(tess, eLnext, e);	/* deletes e->Org */
				tess.mesh.MeshDelete(e); /* e is a self-loop */
				e = eLnext;
				eLnext = e.Lnext;
			}
			if (eLnext.Lnext == e) {
				/* Degenerate contour (one or two edges) */

				if (eLnext != e) {
					if (eLnext == eNext || eLnext == eNext.Sym) { eNext = eNext.next; }
					tess.mesh.MeshDelete(eLnext);
				}
				if (e == eNext || e == eNext.Sym) { eNext = eNext.next; }
				tess.mesh.MeshDelete(e);
			}
		}
	}

	private static void InitPriorityQ(Tesselator tess)
	/*
	* Insert all vertices into the priority queue which determines the
	* order in which vertices cross the sweep line.
	*/
	{
		PriorityQ pq;
		Vertex v, vHead;
		int vertexCount = 0;

		vHead = tess.mesh.vHead;
		for (v = vHead.next; v != vHead; v = v.next) {
			vertexCount++;
		}
		/* Make sure there is enough space for sentinels. */
		vertexCount += MAX(8, 0 /* tess->alloc.extraVertices */);

		pq = tess.pq = new PriorityQ(vertexCount);

		vHead = tess.mesh.vHead;
		for (v = vHead.next; v != vHead; v = v.next) {
			v.pqHandle = pq.Insert(v);
		}
		pq.Init();
	}


	private static void DonePriorityQ(Tesselator tess)
	{
		tess.pq = null;
	}


	private static void RemoveDegenerateFaces(Tesselator tess, Mesh mesh)
	/*
	* Delete any degenerate faces with only two edges.  WalkDirtyRegions()
	* will catch almost all of these, but it won't catch degenerate faces
	* produced by splice operations on already-processed edges.
	* The two places this can happen are in FinishLeftRegions(), when
	* we splice in a "temporary" edge produced by ConnectRightVertex(),
	* and in CheckForLeftSplice(), where we splice already-processed
	* edges to ensure that our dictionary invariants are not violated
	* by numerical errors.
	*
	* In both these cases it is *very* dangerous to delete the offending
	* edge at the time, since one of the routines further up the stack
	* will sometimes be keeping a pointer to that edge.
	*/
	{
		Face f, fNext;
		HalfEdge e;

		/*LINTED*/
		for (f = mesh.fHead.next; f != mesh.fHead; f = fNext) {
			fNext = f.next;
			e = f.anEdge;

			if (e.Lnext.Lnext == e) {
				/* A face with only two edges */
				AddWinding(e.Onext, e);
				tess.mesh.MeshDelete(e);
			}
		}
	}

	public static void ComputeInterior(Tesselator tess)
	/*
	* tessComputeInterior( tess ) computes the planar arrangement specified
	* by the given contours, and further subdivides this arrangement
	* into regions.  Each region is marked "inside" if it belongs
	* to the polygon, according to the rule given by tess->windingRule.
	* Each interior region is guaranteed be monotone.
	*/
	{
		Vertex v, vNext;

		/* Each vertex defines an event for our sweep line.  Start by inserting
		* all the vertices in a priority queue.  Events are processed in
		* lexicographic order, ie.
		*
		*	e1 < e2  iff  e1.x < e2.x || (e1.x == e2.x && e1.y < e2.y)
		*/
		RemoveDegenerateEdges(tess);
		InitPriorityQ(tess);
		InitEdgeDict(tess);

		while ((v = tess.pq.ExtractMin()) != null) {
			for (;;) {
				vNext = tess.pq.Minimum();
				if (vNext == null || !Geom.VertEq(vNext, v)) break;

				/* Merge together all vertices at exactly the same location.
				* This is more efficient than processing them one at a time,
				* simplifies the code (see ConnectLeftDegenerate), and is also
				* important for correct handling of certain degenerate cases.
				* For example, suppose there are two identical edges A and B
				* that belong to different contours (so without this code they would
				* be processed by separate sweep events).  Suppose another edge C
				* crosses A and B from above.  When A is processed, we split it
				* at its intersection point with C.  However this also splits C,
				* so when we insert B we may compute a slightly different
				* intersection point.  This might leave two edges with a small
				* gap between them.  This kind of error is especially obvious
				* when using boundary extraction (TESS_BOUNDARY_ONLY).
				*/
				vNext = tess.pq.ExtractMin();
				SpliceMergeVertices(tess, v.anEdge, vNext.anEdge);
			}
			SweepEvent(tess, v);
		}

		/* Set tess->event for debugging purposes */
		tess.@event = tess.dict.Min.key.eUp.Org;
		DoneEdgeDict(tess);
		DonePriorityQ(tess);

		RemoveDegenerateFaces(tess, tess.mesh);
	}

	private static float MAX(float x, float y) => x >= y ? x : y;
	private static float MIN(float x, float y) => x <= y ? x : y;
	private static int MAX(int x, int y) => x >= y ? x : y;
}
