using System;
using System.Runtime.InteropServices;

namespace Box2D.NetStandard.Common;

internal ref struct GrowableStack<T> where T : unmanaged
{
	private unsafe T* _stack;

	private bool _wasReallocated;

	internal int _count;

	private int _capacity;

	internal unsafe GrowableStack(Span<T> stackSpace)
	{
		fixed (T* stack = stackSpace)
		{
			_stack = stack;
		}
		_capacity = stackSpace.Length;
		_wasReallocated = false;
		_count = 0;
	}

	internal unsafe void Dispose()
	{
		if (_wasReallocated)
		{
			Marshal.FreeHGlobal((IntPtr)_stack);
			_stack = null;
		}
	}

	internal unsafe void Push(in T element)
	{
		if (_count == _capacity)
		{
			T* stack = _stack;
			_capacity *= 2;
			int num = _capacity * sizeof(T);
			_stack = (T*)(void*)Marshal.AllocHGlobal(num);
			Buffer.MemoryCopy(stack, _stack, num, _count * sizeof(T));
			if (_wasReallocated)
			{
				Marshal.FreeHGlobal((IntPtr)stack);
			}
			_wasReallocated = true;
		}
		_stack[_count] = element;
		_count++;
	}

	internal unsafe T Pop()
	{
		_count--;
		return _stack[_count];
	}
}
