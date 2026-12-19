using System;

namespace NoitaWorld.Core.Cells;

/// <summary>Find the page at a rank of the native active-worker order. Processor passes still use their explicit
/// order, so the sort only needs the partition containing the selected rank.</summary>
internal static class CellWorkerOrder
{
	internal static (int X, int Y) At(Span<(int X, int Y)> workers, int rank)
	{
		const int insertionLimit = 32;
		int budget = workers.Length;
		while (workers.Length > insertionLimit && budget > 0) {
			var (firstEqual, pastEqual) = Partition(workers);
			budget = budget / 2 + budget / 4;
			if (rank < firstEqual)
				workers = workers[..firstEqual];
			else if (rank >= pastEqual) {
				workers = workers[pastEqual..];
				rank -= pastEqual;
			}
			else
				return workers[rank];
		}
		if (workers.Length > insertionLimit)
			HeapSort(workers);
		else
			InsertionSort(workers);
		return workers[rank];
	}

	private static void InsertionSort(Span<(int X, int Y)> workers)
	{
		for (int i = 1; i < workers.Length; i++) {
			var worker = workers[i];
			int at = i;
			while (at > 0 && worker.Y > workers[at - 1].Y) {
				workers[at] = workers[at - 1];
				at--;
			}
			workers[at] = worker;
		}
	}

	// The native pass groups workers with the pivot's Y together without imposing an X order.
	private static (int First, int End) Partition(Span<(int X, int Y)> workers)
	{
		int middle = workers.Length / 2, last = workers.Length - 1;
		if (last > 40) {
			int stride = workers.Length / 8;
			OrderThree(workers, 0, stride, 2 * stride);
			OrderThree(workers, middle - stride, middle, middle + stride);
			OrderThree(workers, last - 2 * stride, last - stride, last);
			OrderThree(workers, stride, middle, last - stride);
		}
		else
			OrderThree(workers, 0, middle, last);
		int y = workers[middle].Y, firstEqual = middle, pastEqual = middle + 1;
		while (firstEqual > 0 && workers[firstEqual - 1].Y == y) firstEqual--;
		while (pastEqual < workers.Length && workers[pastEqual].Y == y) pastEqual++;
		int left = firstEqual, right = pastEqual;
		while (true) {
			while (right < workers.Length && workers[right].Y <= y) {
				if (workers[right].Y == y) Swap(workers, pastEqual++, right);
				right++;
			}
			while (left > 0 && workers[left - 1].Y >= y) {
				left--;
				if (workers[left].Y == y) Swap(workers, --firstEqual, left);
			}
			if (left == 0) {
				if (right == workers.Length) return (firstEqual, pastEqual);
				if (pastEqual != right) Swap(workers, firstEqual, pastEqual);
				pastEqual++;
				Swap(workers, firstEqual++, right++);
			}
			else if (right == workers.Length) {
				Swap(workers, --left, --firstEqual);
				Swap(workers, firstEqual, --pastEqual);
			}
			else
				Swap(workers, --left, right++);
		}
	}

	private static void OrderThree(Span<(int X, int Y)> workers, int first, int middle, int last)
	{
		if (workers[middle].Y > workers[first].Y) Swap(workers, first, middle);
		if (workers[last].Y > workers[middle].Y) {
			Swap(workers, middle, last);
			if (workers[middle].Y > workers[first].Y) Swap(workers, first, middle);
		}
	}

	private static void Swap(Span<(int X, int Y)> workers, int left, int right) =>
		(workers[left], workers[right]) = (workers[right], workers[left]);

	private static void HeapSort(Span<(int X, int Y)> workers)
	{
		for (int i = workers.Length / 2 - 1; i >= 0; i--)
			FillHeap(workers, i, workers[i]);
		for (int i = workers.Length - 1; i > 0; i--) {
			var value = workers[i];
			workers[i] = workers[0];
			FillHeap(workers[..i], 0, value);
		}
	}

	// The native pass selects the right child on equal Y, then the native pass raises the held item from the resulting hole.
	private static void FillHeap(Span<(int X, int Y)> workers, int start, (int X, int Y) value)
	{
		int hole = start;
		while (hole < workers.Length / 2) {
			int child = 2 * hole + 1;
			if (child + 1 < workers.Length && workers[child + 1].Y <= workers[child].Y) child++;
			workers[hole] = workers[child];
			hole = child;
		}
		while (hole > start) {
			int parent = (hole - 1) / 2;
			if (workers[parent].Y <= value.Y) break;
			workers[hole] = workers[parent];
			hole = parent;
		}
		workers[hole] = value;
	}
}
