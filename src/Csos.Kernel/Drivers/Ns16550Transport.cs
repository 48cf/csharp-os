using System;
using System.Threading;
using Csos.Hardware;
using Csos.Hardware.X64;
using Csos.Kernel.Memory;

namespace Csos.Kernel.Drivers;

/// <summary>
/// How a 16550's registers are reached: at eight consecutive I/O ports (x86-64's COM ports), or
/// memory-mapped, each 1 &lt;&lt; shift bytes after the last and width bytes wide (the device
/// tree's reg-shift and reg-io-width). A struct, so the console can have one before there's a
/// heap.
/// </summary>
internal readonly unsafe struct Ns16550Transport
{
    // Mapped uncached; null for I/O ports.
    private readonly byte* _registers;
    private readonly byte _shift, _width;

    private Ns16550Transport(ulong address, byte* registers, int shift, int width)
    {
        Address = address;
        _registers = registers;
        _shift = (byte)shift;
        _width = (byte)width;
    }

    /// <summary>The first register's I/O port, or physical address.</summary>
    public ulong Address { get; }

    public bool IsMemoryMapped => _registers != null;

    /// <summary>The registers at the eight I/O ports from port on (x86-64 only).</summary>
    public static Ns16550Transport IoPorts(ushort port) =>
        Arch.IsX86_64 ? new(port, null, 0, 1) : throw new InvalidOperationException("there are no I/O ports here");

    /// <summary>Maps the registers from the physical address on, 1 &lt;&lt; shift bytes apart and width (1, 2 or 4) bytes wide.</summary>
    public static Ns16550Transport MemoryMapped(ulong physical, int shift, int width)
    {
        if (width is not (1 or 2 or 4))
            throw new ArgumentException($"its registers can't be {width} bytes wide", nameof(width));
        var registers = (byte*)KernelAddressSpace.MapPhysical(physical, 8UL << shift, CacheMode.Uncached);
        return new(physical, registers, shift, width);
    }

    /// <summary>Whether it reaches the registers at the I/O port (memoryMapped false) or physical address.</summary>
    public bool IsAt(bool memoryMapped, ulong address) => IsMemoryMapped == memoryMapped && Address == address;

    public byte Read(int register)
    {
        if (_registers == null)
            return Arch.IsX86_64 ? Port.In8((ushort)(Address + (uint)register)) : (byte)0;
        byte* address = _registers + (register << _shift);
        return _width switch
        {
            4 => (byte)Volatile.Read(ref *(uint*)address),
            2 => (byte)Volatile.Read(ref *(ushort*)address),
            _ => Volatile.Read(ref *address),
        };
    }

    public void Write(int register, byte value)
    {
        if (_registers == null)
        {
            if (Arch.IsX86_64)
                Port.Out8((ushort)(Address + (uint)register), value);
            return;
        }
        byte* address = _registers + (register << _shift);
        if (_width == 4)
            Volatile.Write(ref *(uint*)address, value);
        else if (_width == 2)
            Volatile.Write(ref *(ushort*)address, value);
        else
            Volatile.Write(ref *address, value);
    }

    public override string ToString() => IsMemoryMapped ? $"mem 0x{Address:x}" : $"io 0x{Address:x4}";
}
