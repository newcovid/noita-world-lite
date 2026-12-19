using System;

namespace NoitaWorld.Core.Cells;

internal readonly record struct ImageEmitterPoint(float X, float Y, byte Chance, byte Frame);

/// <summary>Orders the emitter's row-major source pixels as Noita loads them.</summary>
internal static class ImageEmitterOrder
{
	internal static void Sort(Span<ImageEmitterPoint> points) => SortRange(points, points.Length);

	private static void SortRange(Span<ImageEmitterPoint> points, int budget)
	{
		while (points.Length > 32) {
			if (budget <= 0) {
				HeapSort(points);
				return;
			}
			var (first, last) = Partition(points);
			budget = budget / 2 + budget / 4;
			var lower = points[..first];
			var upper = points[last..];
			if (lower.Length < upper.Length) {
				SortRange(lower, budget);
				points = upper;
			}
			else {
				SortRange(upper, budget);
				points = lower;
			}
		}
		for (int i = 1; i < points.Length; i++) {
			ImageEmitterPoint next = points[i];
			int j = i;
			while (j > 0 && points[j - 1].Frame > next.Frame) {
				points[j] = points[j - 1];
				j--;
			}
			points[j] = next;
		}
	}

	private static (int First, int Last) Partition(Span<ImageEmitterPoint> points)
	{
		int middle = points.Length / 2, end = points.Length - 1;
		if (end > 40) {
			int spacing = points.Length / 8;
			OrderThree(points, 0, spacing, 2 * spacing);
			OrderThree(points, middle - spacing, middle, middle + spacing);
			OrderThree(points, end - 2 * spacing, end - spacing, end);
			OrderThree(points, spacing, middle, end - spacing);
		}
		else {
			OrderThree(points, 0, middle, end);
		}

		// Identical frame keys are moved together. Their order decides which positions get which random samples.
		byte frame = points[middle].Frame;
		int equalStart = middle, equalEnd = middle + 1;
		while (equalStart > 0 && points[equalStart - 1].Frame == frame) equalStart--;
		while (equalEnd < points.Length && points[equalEnd].Frame == frame) equalEnd++;

		int left = equalStart, right = equalEnd;
		for (;;) {
			while (right < points.Length && points[right].Frame >= frame) {
				if (points[right].Frame == frame) Swap(points, equalEnd++, right);
				right++;
			}
			while (left > 0 && points[left - 1].Frame <= frame) {
				left--;
				if (points[left].Frame == frame) Swap(points, --equalStart, left);
			}
			if (left == 0 && right == points.Length) return (equalStart, equalEnd);
			if (left == 0) {
				if (equalEnd != right) Swap(points, equalStart, equalEnd);
				equalEnd++;
				Swap(points, equalStart++, right++);
			}
			else if (right == points.Length) {
				Swap(points, --left, --equalStart);
				Swap(points, equalStart, --equalEnd);
			}
			else {
				Swap(points, --left, right++);
			}
		}
	}

	private static void OrderThree(Span<ImageEmitterPoint> points, int first, int middle, int last)
	{
		if (points[middle].Frame < points[first].Frame) Swap(points, first, middle);
		if (points[last].Frame >= points[middle].Frame) return;
		Swap(points, middle, last);
		if (points[middle].Frame < points[first].Frame) Swap(points, first, middle);
	}

	private static void HeapSort(Span<ImageEmitterPoint> points)
	{
		for (int parent = points.Length / 2 - 1; parent >= 0; parent--) {
			PlaceInHeap(points, parent, points[parent]);
		}
		for (int end = points.Length - 1; end > 0; end--) {
			ImageEmitterPoint next = points[end];
			points[end] = points[0];
			PlaceInHeap(points[..end], 0, next);
		}
	}

	private static void PlaceInHeap(Span<ImageEmitterPoint> heap, int top, ImageEmitterPoint element)
	{
		int hole = top;
		while (hole < heap.Length / 2) {
			int child = 2 * hole + 1;
			if (child + 1 < heap.Length && heap[child + 1].Frame >= heap[child].Frame) child++;
			heap[hole] = heap[child];
			hole = child;
		}
		while (hole > top) {
			int parent = (hole - 1) / 2;
			if (heap[parent].Frame >= element.Frame) break;
			heap[hole] = heap[parent];
			hole = parent;
		}
		heap[hole] = element;
	}

	private static void Swap(Span<ImageEmitterPoint> points, int i, int j) => (points[i], points[j]) = (points[j], points[i]);
}
