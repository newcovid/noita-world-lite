using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NoitaWorld.Core.Physics;

/// <summary>
/// Reusable zero-allocation spatial index for exact 2D integer AABB overlap and point containment queries.
/// Safe for lock-free concurrent reads after <see cref="EndBuild"/> completes.
/// </summary>
internal sealed class IntBoxSpatialIndex
{
	internal readonly record struct IntBox(int X0, int Y0, int X1, int Y1);

	private struct HashSlot
	{
		public int CX, CY, Start, End;
	}

	internal const byte ModeEmpty = 0;
	internal const byte ModeLinear = 1;
	internal const byte ModeLargeOnly = 2;
	internal const byte ModeDense = 3;
	internal const byte ModeHash = 4;

	private const int SmallLinearThreshold = 8;
	private const int MaxDenseCells = 16384;
	private const int MaxCellsPerBox = 64;
	private const long MaxHashTableSlots = 1L << 22;

	public static readonly IntBoxSpatialIndex Empty = new(cellShift: 5, readOnly: true);

	private readonly int _cellShift;
	private readonly bool _readOnly;

	private IntBox[] _boxes = Array.Empty<IntBox>();
	private int _count;
	private byte _mode;
	private int _minX, _minY, _maxX = -1, _maxY = -1;

	private int _gridMinX, _gridMinY, _gridMaxX = -1, _gridMaxY = -1;
	private int _gridOriginX, _gridOriginY, _gridWidth, _gridHeight;
	private int _gridBoxCount;

	private int[] _cellOffsets = Array.Empty<int>();
	private int[] _cellCursor = Array.Empty<int>();
	private int[] _entries = Array.Empty<int>();
	private IntBox[] _cellBoxes = Array.Empty<IntBox>();

	private HashSlot[] _hashSlots = Array.Empty<HashSlot>();
	private int _hashMask;

	private int[] _largeIndices = Array.Empty<int>();
	private IntBox[] _largeBoxes = Array.Empty<IntBox>();
	private int _largeCount;

	public IntBoxSpatialIndex(int cellShift = 5)
		: this(cellShift, readOnly: false)
	{
	}

	private IntBoxSpatialIndex(int cellShift, bool readOnly)
	{
		if (cellShift < 0 || cellShift > 16)
			throw new ArgumentOutOfRangeException(nameof(cellShift));
		_cellShift = cellShift;
		_readOnly = readOnly;
	}

	public int Count => _count;
	public int MinX => _minX;
	public int MinY => _minY;
	public int MaxX => _maxX;
	public int MaxY => _maxY;
	internal byte Mode => _mode;
	internal int LargeCount => _largeCount;

	public void Clear()
	{
		EnsureWritable();
		_count = 0;
		_gridBoxCount = 0;
		_largeCount = 0;
		_mode = ModeEmpty;
		_minX = _minY = 0;
		_maxX = _maxY = -1;
		_gridMinX = _gridMinY = 0;
		_gridMaxX = _gridMaxY = -1;
		_gridOriginX = _gridOriginY = _gridWidth = _gridHeight = 0;
		_hashMask = 0;
	}

	public void BeginBuild(int expectedCapacity = 0)
	{
		Clear();
		if (expectedCapacity > _boxes.Length)
			_boxes = new IntBox[Math.Max(expectedCapacity, _boxes.Length * 2)];
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void Add(int x0, int y0, int x1, int y1)
	{
		if (_readOnly)
			ThrowReadOnly();
		if (x0 > x1 || y0 > y1)
			return;
		if (_count == _boxes.Length)
			Array.Resize(ref _boxes, Math.Max(8, _boxes.Length * 2));
		_boxes[_count++] = new IntBox(x0, y0, x1, y1);
	}

	public void EndBuild()
	{
		EnsureWritable();
		int count = _count;
		if (count == 0) {
			_mode = ModeEmpty;
			return;
		}
		int ux0 = int.MaxValue, uy0 = int.MaxValue, ux1 = int.MinValue, uy1 = int.MinValue;
		for (int i = 0; i < count; i++) {
			IntBox b = _boxes[i];
			if (b.X0 < ux0) ux0 = b.X0;
			if (b.Y0 < uy0) uy0 = b.Y0;
			if (b.X1 > ux1) ux1 = b.X1;
			if (b.Y1 > uy1) uy1 = b.Y1;
		}
		_minX = ux0; _minY = uy0; _maxX = ux1; _maxY = uy1;

		if (count <= SmallLinearThreshold) {
			_mode = ModeLinear;
			return;
		}

		int shift = _cellShift;
		int gx0 = int.MaxValue, gy0 = int.MaxValue, gx1 = int.MinValue, gy1 = int.MinValue;
		int gridBoxCount = 0;
		int largeCount = 0;
		long totalEntriesLong = 0;
		for (int i = 0; i < count; i++) {
			IntBox b = _boxes[i];
			int cx0 = b.X0 >> shift, cx1 = b.X1 >> shift;
			int cy0 = b.Y0 >> shift, cy1 = b.Y1 >> shift;
			long spanX = (long)cx1 - cx0 + 1L;
			long spanY = (long)cy1 - cy0 + 1L;
			if (spanX > MaxCellsPerBox || spanY > MaxCellsPerBox || spanX * spanY > MaxCellsPerBox) {
				if (largeCount == _largeIndices.Length) {
					int nextCap = Math.Max(4, _largeIndices.Length * 2);
					Array.Resize(ref _largeIndices, nextCap);
					Array.Resize(ref _largeBoxes, nextCap);
				}
				_largeIndices[largeCount] = i;
				_largeBoxes[largeCount] = b;
				largeCount++;
			}
			else {
				if (b.X0 < gx0) gx0 = b.X0;
				if (b.Y0 < gy0) gy0 = b.Y0;
				if (b.X1 > gx1) gx1 = b.X1;
				if (b.Y1 > gy1) gy1 = b.Y1;
				gridBoxCount++;
				totalEntriesLong += spanX * spanY;
			}
		}

		_largeCount = largeCount;
		_gridBoxCount = gridBoxCount;
		if (gridBoxCount == 0) {
			_mode = ModeLargeOnly;
			return;
		}
		if (totalEntriesLong <= 0 || totalEntriesLong > int.MaxValue / 4) {
			_largeCount = 0;
			_gridBoxCount = 0;
			_mode = ModeLinear;
			return;
		}

		int totalEntries = (int)totalEntriesLong;
		_gridMinX = gx0; _gridMinY = gy0; _gridMaxX = gx1; _gridMaxY = gy1;
		int originX = gx0 >> shift;
		int originY = gy0 >> shift;
		long gwLong = (long)(gx1 >> shift) - originX + 1L;
		long ghLong = (long)(gy1 >> shift) - originY + 1L;

		if (gwLong <= MaxDenseCells && ghLong <= MaxDenseCells && gwLong * ghLong <= MaxDenseCells) {
			BuildDense(count, totalEntries, originX, originY, (int)gwLong, (int)ghLong);
		}
		else if (!BuildHash(count, totalEntries)) {
			_largeCount = 0;
			_gridBoxCount = 0;
			_mode = ModeLinear;
		}
	}

	private void BuildDense(int count, int totalEntries, int originX, int originY, int width, int height)
	{
		int cellCount = width * height;
		int offsetsNeeded = cellCount + 1;
		if (_cellOffsets.Length < offsetsNeeded)
			_cellOffsets = new int[Math.Max(offsetsNeeded, _cellOffsets.Length * 2)];
		Array.Clear(_cellOffsets, 0, offsetsNeeded);
		if (_cellCursor.Length < cellCount)
			_cellCursor = new int[Math.Max(cellCount, _cellCursor.Length * 2)];
		EnsureEntryBuffers(totalEntries);

		int shift = _cellShift;
		int largePtr = 0;
		for (int i = 0; i < count; i++) {
			if (largePtr < _largeCount && _largeIndices[largePtr] == i) {
				largePtr++;
				continue;
			}
			IntBox b = _boxes[i];
			int cx0 = (b.X0 >> shift) - originX, cx1 = (b.X1 >> shift) - originX;
			int cy0 = (b.Y0 >> shift) - originY, cy1 = (b.Y1 >> shift) - originY;
			for (int cy = cy0; cy <= cy1; cy++) {
				int row = cy * width + 1;
				for (int cx = cx0; cx <= cx1; cx++)
					_cellOffsets[row + cx]++;
			}
		}

		int sum = 0;
		for (int c = 0; c < cellCount; c++) {
			_cellCursor[c] = sum;
			sum += _cellOffsets[c + 1];
			_cellOffsets[c + 1] = sum;
		}

		largePtr = 0;
		for (int i = 0; i < count; i++) {
			if (largePtr < _largeCount && _largeIndices[largePtr] == i) {
				largePtr++;
				continue;
			}
			IntBox b = _boxes[i];
			int cx0 = (b.X0 >> shift) - originX, cx1 = (b.X1 >> shift) - originX;
			int cy0 = (b.Y0 >> shift) - originY, cy1 = (b.Y1 >> shift) - originY;
			for (int cy = cy0; cy <= cy1; cy++) {
				int row = cy * width;
				for (int cx = cx0; cx <= cx1; cx++) {
					int dst = _cellCursor[row + cx]++;
					_entries[dst] = i;
					_cellBoxes[dst] = b;
				}
			}
		}

		_gridOriginX = originX;
		_gridOriginY = originY;
		_gridWidth = width;
		_gridHeight = height;
		_mode = ModeDense;
	}

	private bool BuildHash(int count, int totalEntries)
	{
		long minCap = Math.Max(16L, (long)totalEntries * 2L);
		if (minCap > MaxHashTableSlots)
			return false;
		int cap = (int)BitOperations.RoundUpToPowerOf2((uint)minCap);
		int mask = cap - 1;
		if (_hashSlots.Length < cap)
			_hashSlots = new HashSlot[cap];
		Array.Clear(_hashSlots, 0, cap);
		if (_cellCursor.Length < cap)
			_cellCursor = new int[cap];
		EnsureEntryBuffers(totalEntries);

		int shift = _cellShift;
		int largePtr = 0;
		for (int i = 0; i < count; i++) {
			if (largePtr < _largeCount && _largeIndices[largePtr] == i) {
				largePtr++;
				continue;
			}
			IntBox b = _boxes[i];
			int cx0 = b.X0 >> shift, cx1 = b.X1 >> shift;
			int cy0 = b.Y0 >> shift, cy1 = b.Y1 >> shift;
			int cols = cx1 - cx0 + 1;
			int rows = cy1 - cy0 + 1;
			for (int dy = 0; dy < rows; dy++) {
				int cy = cy0 + dy;
				for (int dx = 0; dx < cols; dx++) {
					int cx = cx0 + dx;
					int slot = HashCell(cx, cy) & mask;
					while (true) {
						ref HashSlot s = ref _hashSlots[slot];
						if (s.End == 0) {
							s.CX = cx;
							s.CY = cy;
							s.End = 1;
							break;
						}
						if (s.CX == cx && s.CY == cy) {
							s.End++;
							break;
						}
						slot = (slot + 1) & mask;
					}
				}
			}
		}

		int sum = 0;
		for (int s = 0; s < cap; s++) {
			int cellCount = _hashSlots[s].End;
			if (cellCount != 0) {
				_hashSlots[s].Start = sum;
				_cellCursor[s] = sum;
				sum += cellCount;
				_hashSlots[s].End = sum;
			}
		}

		largePtr = 0;
		for (int i = 0; i < count; i++) {
			if (largePtr < _largeCount && _largeIndices[largePtr] == i) {
				largePtr++;
				continue;
			}
			IntBox b = _boxes[i];
			int cx0 = b.X0 >> shift, cx1 = b.X1 >> shift;
			int cy0 = b.Y0 >> shift, cy1 = b.Y1 >> shift;
			int cols = cx1 - cx0 + 1;
			int rows = cy1 - cy0 + 1;
			for (int dy = 0; dy < rows; dy++) {
				int cy = cy0 + dy;
				for (int dx = 0; dx < cols; dx++) {
					int cx = cx0 + dx;
					int slot = HashCell(cx, cy) & mask;
					while (true) {
						ref readonly HashSlot s = ref _hashSlots[slot];
						if (s.End != 0 && s.CX == cx && s.CY == cy) {
							int dst = _cellCursor[slot]++;
							_entries[dst] = i;
							_cellBoxes[dst] = b;
							break;
						}
						slot = (slot + 1) & mask;
					}
				}
			}
		}

		_hashMask = mask;
		_mode = ModeHash;
		return true;
	}

	private void EnsureEntryBuffers(int totalEntries)
	{
		if (_entries.Length < totalEntries)
			_entries = new int[Math.Max(totalEntries, _entries.Length * 2)];
		if (_cellBoxes.Length < totalEntries)
			_cellBoxes = new IntBox[Math.Max(totalEntries, _cellBoxes.Length * 2)];
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool Overlaps(int minX, int minY, int maxX, int maxY)
	{
		if (_count == 0 || minX > maxX || minY > maxY ||
			maxX < _minX || minX > _maxX || maxY < _minY || minY > _maxY)
			return false;
		if (_mode == ModeDense && _largeCount == 0) {
			int qx0 = minX > _gridMinX ? minX : _gridMinX;
			int qx1 = maxX < _gridMaxX ? maxX : _gridMaxX;
			int qy0 = minY > _gridMinY ? minY : _gridMinY;
			int qy1 = maxY < _gridMaxY ? maxY : _gridMaxY;
			int shift = _cellShift;
			int cx0 = qx0 >> shift, cx1 = qx1 >> shift;
			int cy0 = qy0 >> shift, cy1 = qy1 >> shift;
			if (cx0 == cx1 && cy0 == cy1) {
				int cell = (cy0 - _gridOriginY) * _gridWidth + (cx0 - _gridOriginX);
				int start = _cellOffsets[cell];
				int end = _cellOffsets[cell + 1];
				if (start == end)
					return false;
				return OverlapsCellSlice(start, end, minX, minY, maxX, maxY);
			}
			return OverlapsDenseMultiCell(cx0, cy0, cx1, cy1, minX, minY, maxX, maxY);
		}
		return OverlapsSlow(minX, minY, maxX, maxY);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool Contains(int x, int y)
	{
		if (_count == 0 || x < _minX || x > _maxX || y < _minY || y > _maxY)
			return false;
		if (_mode == ModeDense && _largeCount == 0) {
			int cell = ((y >> _cellShift) - _gridOriginY) * _gridWidth + ((x >> _cellShift) - _gridOriginX);
			int start = _cellOffsets[cell];
			int end = _cellOffsets[cell + 1];
			if (start == end)
				return false;
			return ContainsCellSlice(start, end, x, y);
		}
		return ContainsSlow(x, y);
	}

	/// <summary>
	/// Populates <paramref name="results"/> with all box indices containing (x, y) in strictly ascending index order.
	/// </summary>
	public void CollectContaining(int x, int y, List<int> results)
	{
		results.Clear();
		if (_count == 0 || x < _minX || x > _maxX || y < _minY || y > _maxY)
			return;
		switch (_mode) {
			case ModeLinear:
				for (int i = 0; i < _count; i++) {
					ref readonly IntBox b = ref _boxes[i];
					if (x >= b.X0 && x <= b.X1 && y >= b.Y0 && y <= b.Y1)
						results.Add(i);
				}
				return;
			case ModeLargeOnly:
				for (int i = 0; i < _largeCount; i++) {
					ref readonly IntBox b = ref _largeBoxes[i];
					if (x >= b.X0 && x <= b.X1 && y >= b.Y0 && y <= b.Y1)
						results.Add(_largeIndices[i]);
				}
				return;
			case ModeDense: {
				int start = 0, end = 0;
				if (x >= _gridMinX && x <= _gridMaxX && y >= _gridMinY && y <= _gridMaxY) {
					int cell = ((y >> _cellShift) - _gridOriginY) * _gridWidth + ((x >> _cellShift) - _gridOriginX);
					start = _cellOffsets[cell];
					end = _cellOffsets[cell + 1];
				}
				CollectFromSliceAndLarge(x, y, start, end, results);
				return;
			}
			case ModeHash: {
				int start = 0, end = 0;
				if (x >= _gridMinX && x <= _gridMaxX && y >= _gridMinY && y <= _gridMaxY)
					TryGetHashSlice(x >> _cellShift, y >> _cellShift, out start, out end);
				CollectFromSliceAndLarge(x, y, start, end, results);
				return;
			}
		}
	}

	public int CopyBoxes(ref (int X0, int Y0, int X1, int Y1)[] buffer, out int minX, out int minY, out int maxX, out int maxY)
	{
		int count = _count;
		minX = _minX; minY = _minY; maxX = _maxX; maxY = _maxY;
		if (count == 0)
			return 0;
		if (buffer == null || buffer.Length < count)
			Array.Resize(ref buffer, count);
		for (int i = 0; i < count; i++) {
			IntBox b = _boxes[i];
			buffer[i] = (b.X0, b.Y0, b.X1, b.Y1);
		}
		return count;
	}

	private bool OverlapsSlow(int minX, int minY, int maxX, int maxY)
	{
		if (_mode == ModeLinear)
			return OverlapsLinearAll(minX, minY, maxX, maxY);
		if (_largeCount != 0) {
			ref IntBox largeBase = ref MemoryMarshal.GetArrayDataReference(_largeBoxes);
			for (int i = 0; i < _largeCount; i++) {
				ref readonly IntBox b = ref Unsafe.Add(ref largeBase, i);
				if (b.X1 >= minX && b.X0 <= maxX && b.Y1 >= minY && b.Y0 <= maxY)
					return true;
			}
			if (_mode == ModeLargeOnly)
				return false;
		}
		if (maxX < _gridMinX || minX > _gridMaxX || maxY < _gridMinY || minY > _gridMaxY)
			return false;
		int qx0 = minX > _gridMinX ? minX : _gridMinX;
		int qx1 = maxX < _gridMaxX ? maxX : _gridMaxX;
		int qy0 = minY > _gridMinY ? minY : _gridMinY;
		int qy1 = maxY < _gridMaxY ? maxY : _gridMaxY;
		int shift = _cellShift;
		int cx0 = qx0 >> shift, cx1 = qx1 >> shift;
		int cy0 = qy0 >> shift, cy1 = qy1 >> shift;
		if (_mode == ModeDense) {
			if (cx0 == cx1 && cy0 == cy1) {
				int cell = (cy0 - _gridOriginY) * _gridWidth + (cx0 - _gridOriginX);
				int start = _cellOffsets[cell];
				int end = _cellOffsets[cell + 1];
				return start != end && OverlapsCellSlice(start, end, minX, minY, maxX, maxY);
			}
			return OverlapsDenseMultiCell(cx0, cy0, cx1, cy1, minX, minY, maxX, maxY);
		}
		if (cx0 == cx1 && cy0 == cy1)
			return TryGetHashSlice(cx0, cy0, out int start, out int end) && OverlapsCellSlice(start, end, minX, minY, maxX, maxY);
		return OverlapsHashMultiCell(cx0, cy0, cx1, cy1, minX, minY, maxX, maxY);
	}

	private bool ContainsSlow(int x, int y)
	{
		if (_mode == ModeLinear) {
			ref IntBox boxBase = ref MemoryMarshal.GetArrayDataReference(_boxes);
			for (int i = 0; i < _count; i++) {
				ref readonly IntBox b = ref Unsafe.Add(ref boxBase, i);
				if (x >= b.X0 && x <= b.X1 && y >= b.Y0 && y <= b.Y1)
					return true;
			}
			return false;
		}
		if (_largeCount != 0) {
			ref IntBox largeBase = ref MemoryMarshal.GetArrayDataReference(_largeBoxes);
			for (int i = 0; i < _largeCount; i++) {
				ref readonly IntBox b = ref Unsafe.Add(ref largeBase, i);
				if (x >= b.X0 && x <= b.X1 && y >= b.Y0 && y <= b.Y1)
					return true;
			}
			if (_mode == ModeLargeOnly)
				return false;
		}
		if (x < _gridMinX || x > _gridMaxX || y < _gridMinY || y > _gridMaxY)
			return false;
		if (_mode == ModeDense) {
			int cell = ((y >> _cellShift) - _gridOriginY) * _gridWidth + ((x >> _cellShift) - _gridOriginX);
			int start = _cellOffsets[cell];
			int end = _cellOffsets[cell + 1];
			return start != end && ContainsCellSlice(start, end, x, y);
		}
		return TryGetHashSlice(x >> _cellShift, y >> _cellShift, out int hStart, out int hEnd) &&
			ContainsCellSlice(hStart, hEnd, x, y);
	}

	private void CollectFromSliceAndLarge(int x, int y, int start, int end, List<int> results)
	{
		if (_largeCount == 0) {
			for (int i = start; i < end; i++) {
				ref readonly IntBox b = ref _cellBoxes[i];
				if (x >= b.X0 && x <= b.X1 && y >= b.Y0 && y <= b.Y1)
					results.Add(_entries[i]);
			}
			return;
		}
		int gi = start, li = 0;
		while (gi < end && li < _largeCount) {
			int gIdx = _entries[gi];
			int lIdx = _largeIndices[li];
			if (gIdx < lIdx) {
				ref readonly IntBox b = ref _cellBoxes[gi];
				if (x >= b.X0 && x <= b.X1 && y >= b.Y0 && y <= b.Y1)
					results.Add(gIdx);
				gi++;
			}
			else {
				ref readonly IntBox b = ref _largeBoxes[li];
				if (x >= b.X0 && x <= b.X1 && y >= b.Y0 && y <= b.Y1)
					results.Add(lIdx);
				li++;
			}
		}
		for (; gi < end; gi++) {
			ref readonly IntBox b = ref _cellBoxes[gi];
			if (x >= b.X0 && x <= b.X1 && y >= b.Y0 && y <= b.Y1)
				results.Add(_entries[gi]);
		}
		for (; li < _largeCount; li++) {
			ref readonly IntBox b = ref _largeBoxes[li];
			if (x >= b.X0 && x <= b.X1 && y >= b.Y0 && y <= b.Y1)
				results.Add(_largeIndices[li]);
		}
	}

	private bool OverlapsDenseMultiCell(int cx0, int cy0, int cx1, int cy1, int minX, int minY, int maxX, int maxY)
	{
		long spanX = (long)cx1 - cx0 + 1L;
		long spanY = (long)cy1 - cy0 + 1L;
		if (spanX > _gridBoxCount || spanY > _gridBoxCount || spanX * spanY > _gridBoxCount)
			return OverlapsLinearAll(minX, minY, maxX, maxY);
		ref int offsetBase = ref MemoryMarshal.GetArrayDataReference(_cellOffsets);
		ref IntBox boxBase = ref MemoryMarshal.GetArrayDataReference(_cellBoxes);
		int width = _gridWidth;
		int rowBase = (cy0 - _gridOriginY) * width + (cx0 - _gridOriginX);
		int cols = (int)spanX;
		int rows = (int)spanY;
		for (int ry = 0; ry < rows; ry++) {
			int cell = rowBase + ry * width;
			for (int rx = 0; rx < cols; rx++, cell++) {
				int start = Unsafe.Add(ref offsetBase, cell);
				int end = Unsafe.Add(ref offsetBase, cell + 1);
				for (int i = start; i < end; i++) {
					ref readonly IntBox b = ref Unsafe.Add(ref boxBase, i);
					if (b.X1 >= minX && b.X0 <= maxX && b.Y1 >= minY && b.Y0 <= maxY)
						return true;
				}
			}
		}
		return false;
	}

	private bool OverlapsHashMultiCell(int cx0, int cy0, int cx1, int cy1, int minX, int minY, int maxX, int maxY)
	{
		long spanX = (long)cx1 - cx0 + 1L;
		long spanY = (long)cy1 - cy0 + 1L;
		if (spanX > _gridBoxCount || spanY > _gridBoxCount || spanX * spanY > _gridBoxCount)
			return OverlapsLinearAll(minX, minY, maxX, maxY);
		int cols = (int)spanX;
		int rows = (int)spanY;
		for (int dy = 0; dy < rows; dy++) {
			int cy = cy0 + dy;
			for (int dx = 0; dx < cols; dx++) {
				int cx = cx0 + dx;
				if (TryGetHashSlice(cx, cy, out int start, out int end) && OverlapsCellSlice(start, end, minX, minY, maxX, maxY))
					return true;
			}
		}
		return false;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool TryGetHashSlice(int cx, int cy, out int start, out int end)
	{
		int mask = _hashMask;
		int slot = HashCell(cx, cy) & mask;
		ref HashSlot slotBase = ref MemoryMarshal.GetArrayDataReference(_hashSlots);
		while (true) {
			ref readonly HashSlot s = ref Unsafe.Add(ref slotBase, slot);
			int sEnd = s.End;
			if (sEnd == 0) {
				start = end = 0;
				return false;
			}
			if (s.CX == cx && s.CY == cy) {
				start = s.Start;
				end = sEnd;
				return true;
			}
			slot = (slot + 1) & mask;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool OverlapsCellSlice(int start, int end, int minX, int minY, int maxX, int maxY)
	{
		ref IntBox boxBase = ref MemoryMarshal.GetArrayDataReference(_cellBoxes);
		for (int i = start; i < end; i++) {
			ref readonly IntBox b = ref Unsafe.Add(ref boxBase, i);
			if (b.X1 >= minX && b.X0 <= maxX && b.Y1 >= minY && b.Y0 <= maxY)
				return true;
		}
		return false;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool ContainsCellSlice(int start, int end, int x, int y)
	{
		ref IntBox boxBase = ref MemoryMarshal.GetArrayDataReference(_cellBoxes);
		for (int i = start; i < end; i++) {
			ref readonly IntBox b = ref Unsafe.Add(ref boxBase, i);
			if (x >= b.X0 && x <= b.X1 && y >= b.Y0 && y <= b.Y1)
				return true;
		}
		return false;
	}

	private bool OverlapsLinearAll(int minX, int minY, int maxX, int maxY)
	{
		ref IntBox boxBase = ref MemoryMarshal.GetArrayDataReference(_boxes);
		for (int i = 0; i < _count; i++) {
			ref readonly IntBox b = ref Unsafe.Add(ref boxBase, i);
			if (b.X1 >= minX && b.X0 <= maxX && b.Y1 >= minY && b.Y0 <= maxY)
				return true;
		}
		return false;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static int HashCell(int cx, int cy)
	{
		uint h = (uint)(cx * 73856093) ^ (uint)(cy * 19349663);
		h ^= h >> 16;
		return (int)h;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void EnsureWritable()
	{
		if (_readOnly)
			ThrowReadOnly();
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static void ThrowReadOnly() =>
		throw new InvalidOperationException("Cannot mutate IntBoxSpatialIndex.Empty.");
}
