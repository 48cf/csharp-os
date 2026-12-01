using System;

namespace Csos.Kernel.Memory;

/// <summary>
/// Memory a device reads or writes by DMA: physically contiguous whole frames, zeroed, reached
/// through the direct map (x86's caches snoop DMA, so it can stay cached). It's not on the
/// garbage-collected heap, so it never moves, and it's freed by Dispose, not by the collector.
/// </summary>
internal sealed unsafe class DmaBuffer : IDisposable
{
    private readonly ulong _frames;

    /// <summary>At least length bytes, at a multiple of the alignment (a power of 2; a frame, at least). Throws if there's no physical memory for it.</summary>
    public DmaBuffer(ulong length, ulong alignment = PhysicalMemory.FrameSize)
    {
        _frames = (length + PhysicalMemory.FrameSize - 1) / PhysicalMemory.FrameSize;
        if (_frames == 0)
            _frames = 1;
        Physical = PhysicalMemory.AllocateContiguous(_frames, alignment);
        if (Physical == 0)
            throw new OutOfMemoryException($"no {_frames} contiguous physical frames for a DMA buffer");
        Length = _frames * PhysicalMemory.FrameSize;
        Pointer = (byte*)PhysicalMemory.ToVirtual(Physical);
        for (ulong i = 0; i < Length / 8; i++)
            ((ulong*)Pointer)[i] = 0;
    }

    /// <summary>Its physical address: what the device is given.</summary>
    public ulong Physical { get; }

    /// <summary>Where the kernel reaches it.</summary>
    public byte* Pointer { get; }

    /// <summary>How long it is: whole frames.</summary>
    public ulong Length { get; }

    /// <summary>Some of its bytes, for the kernel to read and write.</summary>
    public Span<byte> AsSpan(ulong offset, int length)
    {
        CheckRange(offset, (ulong)length);
        return new Span<byte>(Pointer + offset, length);
    }

    /// <summary>Copies bytes out of it.</summary>
    public byte[] Read(ulong offset, int count)
    {
        CheckRange(offset, (ulong)count);
        var bytes = new byte[count];
        for (int i = 0; i < count; i++)
            bytes[i] = Pointer[offset + (ulong)i];
        return bytes;
    }

    /// <summary>Copies bytes into it.</summary>
    public void Write(ulong offset, byte[] bytes)
    {
        CheckRange(offset, (ulong)bytes.Length);
        for (int i = 0; i < bytes.Length; i++)
            Pointer[offset + (ulong)i] = bytes[i];
    }

    /// <summary>Copies count bytes out of it, into the array from the index.</summary>
    public void CopyTo(ulong offset, byte[] destination, int index, int count)
    {
        CheckRange(offset, (ulong)count);
        if (index < 0 || count < 0 || count > destination.Length - index)
            throw new ArgumentOutOfRangeException(nameof(index));
        for (int i = 0; i < count; i++)
            destination[index + i] = Pointer[offset + (ulong)i];
    }

    /// <summary>Copies count bytes into it, from the array from the index.</summary>
    public void CopyFrom(ulong offset, byte[] source, int index, int count)
    {
        CheckRange(offset, (ulong)count);
        if (index < 0 || count < 0 || count > source.Length - index)
            throw new ArgumentOutOfRangeException(nameof(index));
        for (int i = 0; i < count; i++)
            Pointer[offset + (ulong)i] = source[index + i];
    }

    public byte ReadByte(ulong offset)
    {
        CheckRange(offset, 1);
        return Pointer[offset];
    }

    /// <summary>Writes a 32-bit value, little-endian.</summary>
    public void WriteUInt32(ulong offset, uint value)
    {
        CheckRange(offset, 4);
        *(uint*)(Pointer + offset) = value;
    }

    /// <summary>Writes a 64-bit value, little-endian.</summary>
    public void WriteUInt64(ulong offset, ulong value)
    {
        CheckRange(offset, 8);
        *(ulong*)(Pointer + offset) = value;
    }

    private void CheckRange(ulong offset, ulong count)
    {
        if (offset > Length || count > Length - offset)
            throw new ArgumentOutOfRangeException(nameof(offset), $"bytes 0x{offset:x}+0x{count:x} aren't in a 0x{Length:x}-byte DMA buffer");
    }

    public void Dispose()
    {
        if (Physical != 0 && !_disposed)
        {
            _disposed = true;
            PhysicalMemory.FreeContiguous(Physical, _frames);
        }
    }

    private bool _disposed;
}
