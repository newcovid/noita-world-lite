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
// C# port of libtess2 tesselator.h / tess.h / tess.c (memononen/libtess2 56d5c87, 2018-05-23): adding contours,
// projection, the monotone tessellation, the constrained Delaunay refinement and the polygon / contour output. Only
// the 2D input, computed normal and TESS_POLYGONS / TESS_BOUNDARY_CONTOURS outputs are kept; out-of-memory paths are
// gone with the bucket allocator.

namespace NoitaWorld.Core.Physics.LibTess;

internal enum WindingRule
{
	Odd,
	NonZero,
	Positive,
	Negative,
	AbsGeqTwo,
}

internal enum ElementType
{
	Polygons,
	BoundaryContours,
}

internal sealed class Tesselator
{
	public const int UNDEF = ~0;

	/*** state needed for collecting the input data ***/
	public Mesh mesh;		/* stores the input contours, and eventually the tessellation itself */

	/*** state needed for projecting onto the sweep plane ***/

	private readonly float[] normal = new float[3];	/* user-specified normal (if provided) */
	private readonly float[] sUnit = new float[3];	/* unit vector in s-direction (debugging) */
	private readonly float[] tUnit = new float[3];	/* unit vector in t-direction (debugging) */

	public readonly float[] bmin = new float[2];
	public readonly float[] bmax = new float[2];

	public bool processCDT;	/* option to run Constrained Delayney pass. */
	public bool reverseContours; /* tessAddContour() will treat CCW contours as CW and vice versa */

	/*** state needed for the line sweep ***/
	public WindingRule windingRule;	/* rule for determining polygon interior */

	public Dict dict;		/* edge dictionary for sweep line */
	public PriorityQ pq;	/* priority queue of vertex events */
	public Vertex @event;	/* current sweep event being processed */

	private int vertexIndexCounter;

	public float[] vertices;
	public int[] vertexIndices;
	public int vertexCount;
	public int[] elements;
	public int elementCount;

	/* tessNewTess */
	public Tesselator()
	{
		normal[0] = 0;
		normal[1] = 0;
		normal[2] = 0;

		bmin[0] = 0;
		bmin[1] = 0;
		bmax[0] = 0;
		bmax[1] = 0;

		reverseContours = false;

		windingRule = WindingRule.Odd;
		processCDT = false;

		// Initialize to begin polygon.
		mesh = null;

		vertexIndexCounter = 0;

		vertices = null;
		vertexIndices = null;
		vertexCount = 0;
		elements = null;
		elementCount = 0;
	}

	private static float ABS(float x) => x < 0 ? -x : x;

	private static int LongAxis(float[] v)
	{
		int i = 0;

		if (ABS(v[1]) > ABS(v[0])) { i = 1; }
		if (ABS(v[2]) > ABS(v[i])) { i = 2; }
		return i;
	}

	private static int ShortAxis(float[] v)
	{
		int i = 0;

		if (ABS(v[1]) < ABS(v[0])) { i = 1; }
		if (ABS(v[2]) < ABS(v[i])) { i = 2; }
		return i;
	}

	private void ComputeNormal(float[] norm)
	{
		Vertex v, v1, v2;
		float c, tLen2, maxLen2;
		float[] maxVal = new float[3], minVal = new float[3], d1 = new float[3], d2 = new float[3], tNorm = new float[3];
		Vertex[] maxVert = new Vertex[3], minVert = new Vertex[3];
		Vertex vHead = mesh.vHead;
		int i;

		v = vHead.next;
		for (i = 0; i < 3; ++i) {
			c = v.coords[i];
			minVal[i] = c;
			minVert[i] = v;
			maxVal[i] = c;
			maxVert[i] = v;
		}

		for (v = vHead.next; v != vHead; v = v.next) {
			for (i = 0; i < 3; ++i) {
				c = v.coords[i];
				if (c < minVal[i]) { minVal[i] = c; minVert[i] = v; }
				if (c > maxVal[i]) { maxVal[i] = c; maxVert[i] = v; }
			}
		}

		/* Find two vertices separated by at least 1/sqrt(3) of the maximum
		* distance between any two vertices
		*/
		i = 0;
		if (maxVal[1] - minVal[1] > maxVal[0] - minVal[0]) { i = 1; }
		if (maxVal[2] - minVal[2] > maxVal[i] - minVal[i]) { i = 2; }
		if (minVal[i] >= maxVal[i]) {
			/* All vertices are the same -- normal doesn't matter */
			norm[0] = 0; norm[1] = 0; norm[2] = 1;
			return;
		}

		/* Look for a third vertex which forms the triangle with maximum area
		* (Length of normal == twice the triangle area)
		*/
		maxLen2 = 0;
		v1 = minVert[i];
		v2 = maxVert[i];
		d1[0] = v1.coords[0] - v2.coords[0];
		d1[1] = v1.coords[1] - v2.coords[1];
		d1[2] = v1.coords[2] - v2.coords[2];
		for (v = vHead.next; v != vHead; v = v.next) {
			d2[0] = v.coords[0] - v2.coords[0];
			d2[1] = v.coords[1] - v2.coords[1];
			d2[2] = v.coords[2] - v2.coords[2];
			tNorm[0] = d1[1] * d2[2] - d1[2] * d2[1];
			tNorm[1] = d1[2] * d2[0] - d1[0] * d2[2];
			tNorm[2] = d1[0] * d2[1] - d1[1] * d2[0];
			tLen2 = tNorm[0] * tNorm[0] + tNorm[1] * tNorm[1] + tNorm[2] * tNorm[2];
			if (tLen2 > maxLen2) {
				maxLen2 = tLen2;
				norm[0] = tNorm[0];
				norm[1] = tNorm[1];
				norm[2] = tNorm[2];
			}
		}

		if (maxLen2 <= 0) {
			/* All points lie on a single line -- any decent normal will do */
			norm[0] = norm[1] = norm[2] = 0;
			norm[ShortAxis(d1)] = 1;
		}
	}


	private void CheckOrientation()
	{
		float area;
		Face f, fHead = mesh.fHead;
		Vertex v, vHead = mesh.vHead;
		HalfEdge e;

		/* When we compute the normal automatically, we choose the orientation
		* so that the the sum of the signed areas of all contours is non-negative.
		*/
		area = 0;
		for (f = fHead.next; f != fHead; f = f.next) {
			e = f.anEdge;
			if (e.winding <= 0) continue;
			do {
				area += (e.Org.s - e.Dst.s) * (e.Org.t + e.Dst.t);
				e = e.Lnext;
			} while (e != f.anEdge);
		}
		if (area < 0) {
			/* Reverse the orientation by flipping all the t-coordinates */
			for (v = vHead.next; v != vHead; v = v.next) {
				v.t = -v.t;
			}
			tUnit[0] = -tUnit[0];
			tUnit[1] = -tUnit[1];
			tUnit[2] = -tUnit[2];
		}
	}

	private const float S_UNIT_X = 1.0f;
	private const float S_UNIT_Y = 0.0f;

	private static float Dot(float[] u, float[] v) => u[0] * v[0] + u[1] * v[1] + u[2] * v[2];

	/* Determine the polygon normal and project vertices onto the plane
	* of the polygon.
	*/
	private void ProjectPolygon()
	{
		Vertex v, vHead = mesh.vHead;
		float[] norm = new float[3];
		float[] sUnit, tUnit;
		int i;
		bool first, computedNormal = false;

		norm[0] = normal[0];
		norm[1] = normal[1];
		norm[2] = normal[2];
		if (norm[0] == 0 && norm[1] == 0 && norm[2] == 0) {
			ComputeNormal(norm);
			computedNormal = true;
		}
		sUnit = this.sUnit;
		tUnit = this.tUnit;
		i = LongAxis(norm);

		/* Project perpendicular to a coordinate axis -- better numerically */
		sUnit[i] = 0;
		sUnit[(i + 1) % 3] = S_UNIT_X;
		sUnit[(i + 2) % 3] = S_UNIT_Y;

		tUnit[i] = 0;
		tUnit[(i + 1) % 3] = (norm[i] > 0) ? -S_UNIT_Y : S_UNIT_Y;
		tUnit[(i + 2) % 3] = (norm[i] > 0) ? S_UNIT_X : -S_UNIT_X;

		/* Project the vertices onto the sweep plane */
		for (v = vHead.next; v != vHead; v = v.next)
		{
			v.s = Dot(v.coords, sUnit);
			v.t = Dot(v.coords, tUnit);
		}
		if (computedNormal) {
			CheckOrientation();
		}

		/* Compute ST bounds. */
		first = true;
		for (v = vHead.next; v != vHead; v = v.next)
		{
			if (first)
			{
				bmin[0] = bmax[0] = v.s;
				bmin[1] = bmax[1] = v.t;
				first = false;
			}
			else
			{
				if (v.s < bmin[0]) bmin[0] = v.s;
				if (v.s > bmax[0]) bmax[0] = v.s;
				if (v.t < bmin[1]) bmin[1] = v.t;
				if (v.t > bmax[1]) bmax[1] = v.t;
			}
		}
	}

	/* tessMeshTessellateMonoRegion( face ) tessellates a monotone region
	* (what else would it do??)  The region must consist of a single
	* loop of half-edges (see mesh.h) oriented CCW.  "Monotone" in this
	* case means that any vertical line intersects the interior of the
	* region in a single interval.
	*
	* Tessellation consists of adding interior edges (actually pairs of
	* half-edges), to split the region into non-overlapping triangles.
	*
	* The basic idea is explained in Preparata and Shamos (which I don''t
	* have handy right now), although their implementation is more
	* complicated than this one.  The are two edge chains, an upper chain
	* and a lower chain.  We process all vertices from both chains in order,
	* from right to left.
	*
	* The algorithm ensures that the following invariant holds after each
	* vertex is processed: the untessellated region consists of two
	* chains, where one chain (say the upper) is a single edge, and
	* the other chain is concave.  The left vertex of the single edge
	* is always to the left of all vertices in the concave chain.
	*
	* Each step consists of adding the rightmost unprocessed vertex to one
	* of the two chains, and forming a fan of triangles from the rightmost
	* of two chain endpoints.  Determining whether we can add each triangle
	* to the fan is a simple orientation test.  By making the fan as large
	* as possible, we restore the invariant (check it yourself).
	*/
	private static void MeshTessellateMonoRegion(Mesh mesh, Face face)
	{
		HalfEdge up, lo;

		/* All edges are oriented CCW around the boundary of the region.
		* First, find the half-edge whose origin vertex is rightmost.
		* Since the sweep goes from left to right, face->anEdge should
		* be close to the edge we want.
		*/
		up = face.anEdge;

		for (; Geom.VertLeq(up.Dst, up.Org); up = up.Lprev)
			;
		for (; Geom.VertLeq(up.Org, up.Dst); up = up.Lnext)
			;
		lo = up.Lprev;

		while (up.Lnext != lo) {
			if (Geom.VertLeq(up.Dst, lo.Org)) {
				/* up->Dst is on the left.  It is safe to form triangles from lo->Org.
				* The EdgeGoesLeft test guarantees progress even when some triangles
				* are CW, given that the upper and lower chains are truly monotone.
				*/
				while (lo.Lnext != up && (Geom.EdgeGoesLeft(lo.Lnext)
					|| Geom.EdgeSign(lo.Org, lo.Dst, lo.Lnext.Dst) <= 0)) {
						HalfEdge tempHalfEdge = mesh.MeshConnect(lo.Lnext, lo);
						lo = tempHalfEdge.Sym;
				}
				lo = lo.Lprev;
			} else {
				/* lo->Org is on the left.  We can make CCW triangles from up->Dst. */
				while (lo.Lnext != up && (Geom.EdgeGoesRight(up.Lprev)
					|| Geom.EdgeSign(up.Dst, up.Org, up.Lprev.Org) >= 0)) {
						HalfEdge tempHalfEdge = mesh.MeshConnect(up, up.Lprev);
						up = tempHalfEdge.Sym;
				}
				up = up.Lnext;
			}
		}

		/* Now lo->Org == up->Dst == the leftmost vertex.  The remaining region
		* can be tessellated in a fan from this leftmost vertex.
		*/
		while (lo.Lnext.Lnext != up) {
			HalfEdge tempHalfEdge = mesh.MeshConnect(lo.Lnext, lo);
			lo = tempHalfEdge.Sym;
		}
	}

	/* tessMeshTessellateInterior( mesh ) tessellates each region of
	* the mesh which is marked "inside" the polygon.  Each such region
	* must be monotone.
	*/
	private static void MeshTessellateInterior(Mesh mesh)
	{
		Face f, next;

		/*LINTED*/
		for (f = mesh.fHead.next; f != mesh.fHead; f = next) {
			/* Make sure we don''t try to tessellate the new triangles. */
			next = f.next;
			if (f.inside) {
				MeshTessellateMonoRegion(mesh, f);
			}
		}
	}

	//	Starting with a valid triangulation, uses the Edge Flip algorithm to
	//	refine the triangulation into a Constrained Delaunay Triangulation.
	private static void MeshRefineDelaunay(Mesh mesh)
	{
		// At this point, we have a valid, but not optimal, triangulation.
		// We refine the triangulation using the Edge Flip algorithm
		//
		//  1) Find all internal edges
		//	2) Mark all dual edges
		//	3) insert all dual edges into a queue

		Face f;
		var stack = new System.Collections.Generic.Stack<HalfEdge>();
		HalfEdge e;
		int maxFaces = 0, maxIter = 0, iter = 0;

		for (f = mesh.fHead.next; f != mesh.fHead; f = f.next) {
			if (f.inside) {
				e = f.anEdge;
				do {
					e.mark = Geom.EdgeIsInternal(e) ? 1 : 0; // Mark internal edges
					if (e.mark != 0 && e.Sym.mark == 0) stack.Push(e); // Insert into queue
					e = e.Lnext;
				} while (e != f.anEdge);
				maxFaces++;
			}
		}

		// The algorithm should converge on O(n^2), since the predicate is not robust,
		// we'll save guard against infinite loop.
		maxIter = maxFaces * maxFaces;

		// Pop stack until we find a reversed edge
		// Flip the reversed edge, and insert any of the four opposite edges
		// which are internal and not already in the stack (!marked)
		while (stack.Count > 0 && iter < maxIter) {
			e = stack.Pop();
			e.mark = e.Sym.mark = 0;
			if (!Geom.EdgeIsLocallyDelaunay(e)) {
				HalfEdge[] edges = new HalfEdge[4];
				int i;
				mesh.MeshFlipEdge(e);
				// for each opposite edge
				edges[0] = e.Lnext;
				edges[1] = e.Lprev;
				edges[2] = e.Sym.Lnext;
				edges[3] = e.Sym.Lprev;
				for (i = 0; i < 4; i++) {
					if (edges[i].mark == 0 && Geom.EdgeIsInternal(edges[i])) {
						edges[i].mark = edges[i].Sym.mark = 1;
						stack.Push(edges[i]);
					}
				}
			}
			iter++;
		}
	}

	/* tessMeshSetWindingNumber( mesh, value, keepOnlyBoundary ) resets the
	* winding numbers on all edges so that regions marked "inside" the
	* polygon have a winding number of "value", and regions outside
	* have a winding number of 0.
	*
	* If keepOnlyBoundary is TRUE, it also deletes all edges which do not
	* separate an interior region from an exterior one.
	*/
	private static void MeshSetWindingNumber(Mesh mesh, int value, bool keepOnlyBoundary)
	{
		HalfEdge e, eNext;

		for (e = mesh.eHead.next; e != mesh.eHead; e = eNext) {
			eNext = e.next;
			if (e.Rface.inside != e.Lface.inside) {

				/* This is a boundary edge (one side is interior, one is exterior). */
				e.winding = (e.Lface.inside) ? value : -value;
			} else {

				/* Both regions are interior, or both are exterior. */
				if (!keepOnlyBoundary) {
					e.winding = 0;
				} else {
					mesh.MeshDelete(e);
				}
			}
		}
	}

	private void OutputPolymesh(Mesh mesh, ElementType elementType, int polySize, int vertexSize)
	{
		Vertex v = null;
		Face f = null;
		HalfEdge edge = null;
		int maxFaceCount = 0;
		int maxVertexCount = 0;
		int faceVerts, i;
		int el;
		int vert;

		// Assume that the input data is triangles now.
		// Try to merge as many polygons as possible
		if (polySize > 3)
		{
			mesh.MeshMergeConvexFaces(polySize);
		}

		// Mark unused
		for (v = mesh.vHead.next; v != mesh.vHead; v = v.next)
			v.n = UNDEF;

		// Create unique IDs for all vertices and faces.
		for (f = mesh.fHead.next; f != mesh.fHead; f = f.next)
		{
			f.n = UNDEF;
			if (!f.inside) continue;

			edge = f.anEdge;
			faceVerts = 0;
			do
			{
				v = edge.Org;
				if (v.n == UNDEF)
				{
					v.n = maxVertexCount;
					maxVertexCount++;
				}
				faceVerts++;
				edge = edge.Lnext;
			}
			while (edge != f.anEdge);

			f.n = maxFaceCount;
			++maxFaceCount;
		}

		elementCount = maxFaceCount;
		elements = new int[maxFaceCount * polySize];

		vertexCount = maxVertexCount;
		vertices = new float[vertexCount * vertexSize];

		vertexIndices = new int[vertexCount];

		// Output vertices.
		for (v = mesh.vHead.next; v != mesh.vHead; v = v.next)
		{
			if (v.n != UNDEF)
			{
				// Store coordinate
				vert = v.n * vertexSize;
				vertices[vert + 0] = v.coords[0];
				vertices[vert + 1] = v.coords[1];
				if (vertexSize > 2)
					vertices[vert + 2] = v.coords[2];
				// Store vertex index.
				vertexIndices[v.n] = v.idx;
			}
		}

		// Output indices.
		el = 0;
		for (f = mesh.fHead.next; f != mesh.fHead; f = f.next)
		{
			if (!f.inside) continue;

			// Store polygon
			edge = f.anEdge;
			faceVerts = 0;
			do
			{
				v = edge.Org;
				elements[el++] = v.n;
				faceVerts++;
				edge = edge.Lnext;
			}
			while (edge != f.anEdge);
			// Fill unused.
			for (i = faceVerts; i < polySize; ++i)
				elements[el++] = UNDEF;
		}
	}

	private void OutputContours(Mesh mesh, int vertexSize)
	{
		Face f = null;
		HalfEdge edge = null;
		HalfEdge start = null;
		int verts = 0;
		int el = 0;
		int vertInds = 0;
		int startVert = 0;
		int vertCount = 0;

		vertexCount = 0;
		elementCount = 0;

		for (f = mesh.fHead.next; f != mesh.fHead; f = f.next)
		{
			if (!f.inside) continue;

			start = edge = f.anEdge;
			do
			{
				++vertexCount;
				edge = edge.Lnext;
			}
			while (edge != start);

			++elementCount;
		}

		elements = new int[elementCount * 2];

		vertices = new float[vertexCount * vertexSize];

		vertexIndices = new int[vertexCount];

		startVert = 0;

		for (f = mesh.fHead.next; f != mesh.fHead; f = f.next)
		{
			if (!f.inside) continue;

			vertCount = 0;
			start = edge = f.anEdge;
			do
			{
				vertices[verts++] = edge.Org.coords[0];
				vertices[verts++] = edge.Org.coords[1];
				if (vertexSize > 2)
					vertices[verts++] = edge.Org.coords[2];
				vertexIndices[vertInds++] = edge.Org.idx;
				++vertCount;
				edge = edge.Lnext;
			}
			while (edge != start);

			elements[el + 0] = startVert;
			elements[el + 1] = vertCount;
			el += 2;

			startVert += vertCount;
		}
	}

	/* tessAddContour, for 2D vertices: count points, xy pairs from offset in coords. */
	public void AddContour(float[] coords, int offset, int numVertices)
	{
		HalfEdge e;
		int i;

		if (mesh == null)
			mesh = new Mesh();

		e = null;

		for (i = 0; i < numVertices; ++i)
		{
			int c = offset + i * 2;

			if (e == null) {
				/* Make a self-loop (one vertex, one edge). */
				e = mesh.MeshMakeEdge();
				mesh.MeshSplice(e, e.Sym);
			} else {
				/* Create a new vertex and edge which immediately follow e
				* in the ordering around the left face.
				*/
				mesh.MeshSplitEdge(e);
				e = e.Lnext;
			}

			/* The new vertex is now e->Org. */
			e.Org.coords[0] = coords[c + 0];
			e.Org.coords[1] = coords[c + 1];
			e.Org.coords[2] = 0;
			/* Store the insertion number so that the vertex can be later recognized. */
			e.Org.idx = vertexIndexCounter++;

			/* The winding of an edge says how the winding number changes as we
			* cross from the edge''s right face to its left face.  We add the
			* vertices in such an order that a CCW contour will add +1 to
			* the winding number of the region inside the contour.
			*/
			e.winding = reverseContours ? -1 : 1;
			e.Sym.winding = reverseContours ? 1 : -1;
		}
	}

	/* tessTesselate with vertexSize 2 and the normal computed (NULL). */
	public bool Tesselate(WindingRule windingRule, ElementType elementType, int polySize)
	{
		Mesh mesh;
		const int vertexSize = 2;

		vertices = null;
		elements = null;
		vertexIndices = null;

		vertexIndexCounter = 0;

		this.windingRule = windingRule;

		if (this.mesh == null)
		{
			return false;
		}

		/* Determine the polygon normal and project vertices onto the plane
		* of the polygon.
		*/
		ProjectPolygon();

		/* tessComputeInterior( tess ) computes the planar arrangement specified
		* by the given contours, and further subdivides this arrangement
		* into regions.  Each region is marked "inside" if it belongs
		* to the polygon, according to the rule given by tess->windingRule.
		* Each interior region is guaranteed be monotone.
		*/
		Sweep.ComputeInterior(this);

		mesh = this.mesh;

		/* If the user wants only the boundary contours, we throw away all edges
		* except those which separate the interior from the exterior.
		* Otherwise we tessellate all the regions marked "inside".
		*/
		if (elementType == ElementType.BoundaryContours) {
			MeshSetWindingNumber(mesh, 1, true);
		} else {
			MeshTessellateInterior(mesh);
			if (processCDT)
				MeshRefineDelaunay(mesh);
		}

		if (elementType == ElementType.BoundaryContours) {
			OutputContours(mesh, vertexSize);     /* output contours */
		}
		else
		{
			OutputPolymesh(mesh, elementType, polySize, vertexSize);     /* output polygons */
		}

		this.mesh = null;

		return true;
	}
}
