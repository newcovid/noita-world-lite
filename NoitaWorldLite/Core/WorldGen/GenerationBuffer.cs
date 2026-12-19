using System;
using System.Collections.Generic;
using System.IO;

namespace NoitaWorld.Core.WorldGen;

/// <summary>Append-only compressed generation bytes, without growing/copying one large contiguous array.</summary>
internal sealed class GenerationBuffer : Stream
{
	private const int BlockSize = 16 * 1024;
	private readonly List<byte[]> _blocks = new();
	private long _length;
	private byte[][] _sealed;
	internal long AllocatedBytes => (long)_blocks.Count * BlockSize;
	public override bool CanRead => false;
	public override bool CanSeek => false;
	public override bool CanWrite => _sealed == null;
	public override long Length => _length;
	public override long Position { get => _length; set => throw new NotSupportedException(); }
	public override void Flush() { }
	public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
	public override void Write(ReadOnlySpan<byte> buffer)
	{
		if (_sealed != null) throw new InvalidOperationException("The generation buffer is sealed.");
		while (!buffer.IsEmpty) {
			int offset = (int)(_length % BlockSize);
			if (offset == 0) _blocks.Add(new byte[BlockSize]);
			int take = Math.Min(buffer.Length, BlockSize - offset);
			buffer[..take].CopyTo(_blocks[^1].AsSpan(offset));
			_length += take; buffer = buffer[take..];
		}
	}
	/// <summary>Seal the writer before making a reader. Only references are copied, never encoded payload bytes.</summary>
	public Stream OpenRead() => new Reader(_sealed ??= _blocks.ToArray(), _length);
	public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
	public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
	public override void SetLength(long value) => throw new NotSupportedException();
	private sealed class Reader(byte[][] blocks, long length) : Stream
	{
		private long _position;
		public override bool CanRead => true;
		public override bool CanSeek => false;
		public override bool CanWrite => false;
		public override long Length => length;
		public override long Position { get => _position; set => throw new NotSupportedException(); }
		public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
		public override int Read(Span<byte> buffer)
		{
			int total = 0;
			while (!buffer.IsEmpty && _position < length) {
				int offset = (int)(_position % BlockSize);
				int take = (int)Math.Min(Math.Min(buffer.Length, BlockSize - offset), length - _position);
				blocks[(int)(_position / BlockSize)].AsSpan(offset, take).CopyTo(buffer);
				_position += take; total += take; buffer = buffer[take..];
			}
			return total;
		}
		public override void Flush() { }
		public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
		public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
		public override void SetLength(long value) => throw new NotSupportedException();
	}
}
