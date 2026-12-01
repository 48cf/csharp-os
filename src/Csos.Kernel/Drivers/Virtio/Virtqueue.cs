using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Csos.Kernel.Memory;
using Csos.Kernel.Tasks;

namespace Csos.Kernel.Drivers.Virtio;

/// <summary>A buffer for the device, by physical address: one it reads (a request), or one it writes (room for a response).</summary>
internal readonly struct VirtqueueBuffer(ulong physical, uint length, bool deviceWritable)
{
    public ulong Physical { get; } = physical;
    public uint Length { get; } = length;
    public bool DeviceWritable { get; } = deviceWritable;
}

/// <summary>
/// A split virtqueue: the driver puts chains of buffers in the descriptor table and their heads
/// in the available ring, and notifies the device; the device puts each chain it's done with in
/// the used ring, with how many bytes it wrote, and interrupts. SubmitAsync's task completes
/// then, on the event loop: the interrupt handler only raises a signal. (Without an interrupt,
/// the queue is polled on the timer while there's something outstanding.) A submission that
/// doesn't fit waits for descriptors to come back. Only the event loop may use it.
/// </summary>
/// <remarks>
/// With indirect descriptors (VIRTIO_F_INDIRECT_DESC), a chain of more than two buffers goes in a
/// table of its own (a frame, from a pool), which takes one descriptor of the queue's: so a
/// chain can be longer than the queue, up to <see cref="MaxIndirect"/>.
/// </remarks>
internal sealed unsafe partial class Virtqueue : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Descriptor
    {
        public ulong Address;
        public uint Length;
        public ushort Flags;
        public ushort Next;
    }

    private const ushort DescriptorNext = 1, DescriptorWrite = 2, DescriptorIndirect = 4;

    /// <summary>The most buffers an indirect table holds: a frame of descriptors.</summary>
    public const int MaxIndirect = (int)(PhysicalMemory.FrameSize / 16);
    private const ushort UsedNoNotify = 1;

    private readonly VirtioTransport _transport;
    private readonly DmaBuffer _rings;
    private readonly Descriptor* _descriptors;
    private readonly ushort* _available; // flags, idx, ring[Size]
    private readonly ushort* _used;      // flags, idx, then (id, len) pairs of 32-bit words
    private readonly TaskCompletionSource<uint>[] _completions;
    private readonly ushort[] _chainLengths;
    private readonly bool _indirect;
    // Each chain's indirect table, by its head (null if it has none); and the tables free.
    private readonly DmaBuffer[] _tables;
    private readonly List<DmaBuffer> _freeTables = new();
    private readonly List<(VirtqueueBuffer[] Chain, TaskCompletionSource<uint> Completion)> _waiting = new();
    private readonly InterruptSignal _signal;
    private ushort _freeHead, _freeCount, _availableIndex, _lastUsed;
    private int _outstanding;
    private bool _polling;

    /// <summary>Sets up the queue with Size entries, its rings in memory of its own, and has the transport enable it.</summary>
    public Virtqueue(VirtioTransport transport, ushort index, ushort size, bool indirect)
    {
        _transport = transport;
        _indirect = indirect;
        _tables = new DmaBuffer[size];
        Index = index;
        Size = size;
        // The descriptor table (16-byte aligned), then the available ring, then the used ring (4-byte aligned).
        ulong availableOffset = 16UL * size;
        ulong usedOffset = PhysicalMemory.AlignUp(availableOffset + 6 + 2UL * size, 4);
        _rings = new DmaBuffer(usedOffset + 6 + 8UL * size);
        _descriptors = (Descriptor*)_rings.Pointer;
        _available = (ushort*)(_rings.Pointer + availableOffset);
        _used = (ushort*)(_rings.Pointer + usedOffset);
        // Every descriptor is free, each linked to the next.
        for (int i = 0; i < size; i++)
            _descriptors[i].Next = (ushort)(i + 1);
        _freeCount = size;
        _completions = new TaskCompletionSource<uint>[size];
        _chainLengths = new ushort[size];
        _signal = new InterruptSignal(EventLoop.Main, ProcessUsed);

        HasInterrupt = transport.SetUpQueue(this, _rings.Physical, _rings.Physical + availableOffset, _rings.Physical + usedOffset);
    }

    public ushort Index { get; }
    public ushort Size { get; }

    /// <summary>Whether the queue's interrupt comes; otherwise it's polled.</summary>
    public bool HasInterrupt { get; }

    /// <summary>The most buffers a chain may have.</summary>
    public int MaxChain => _indirect ? MaxIndirect : Size;

    /// <summary>Frees its rings and tables: only once the device has been reset, so it no longer uses them.</summary>
    public void Dispose()
    {
        _rings.Dispose();
        foreach (var table in _freeTables)
            table.Dispose();
        foreach (var table in _tables)
            table?.Dispose();
    }

    /// <summary>
    /// Gives the device the chain of buffers (the ones it reads before the ones it writes);
    /// completes with how many bytes it wrote into them, once it's done.
    /// </summary>
    public Task<uint> SubmitAsync(params VirtqueueBuffer[] chain)
    {
        if (chain.Length == 0 || chain.Length > MaxChain)
            throw new ArgumentException($"a chain of {chain.Length} buffers, in a queue that takes {MaxChain}");
        var completion = new TaskCompletionSource<uint>();
        if (DescriptorsFor(chain) <= _freeCount && _waiting.Count == 0)
            Post(chain, completion);
        else
            _waiting.Add((chain, completion));
        return completion.Task;
    }

    /// <summary>The queue's interrupt came: has the event loop look at the used ring. Safe in an interrupt handler.</summary>
    public void Interrupted() => _signal.Raise();

    /// <summary>How many of the queue's descriptors the chain takes: one, if it goes in an indirect table.</summary>
    private int DescriptorsFor(VirtqueueBuffer[] chain) => _indirect && chain.Length > 2 ? 1 : chain.Length;

    private void Post(VirtqueueBuffer[] chain, TaskCompletionSource<uint> completion)
    {
        // Free descriptors are already linked to each other through Next: the chain takes the first ones.
        ushort head = _freeHead, d = head;
        int taken = DescriptorsFor(chain);
        if (taken == 1 && chain.Length > 1)
        {
            // The chain in a table of its own, which the head descriptor points to.
            var table = TakeTable();
            var entries = (Descriptor*)table.Pointer;
            for (int i = 0; i < chain.Length; i++)
            {
                entries[i].Address = chain[i].Physical;
                entries[i].Length = chain[i].Length;
                entries[i].Flags = (ushort)((chain[i].DeviceWritable ? DescriptorWrite : 0) | (i + 1 < chain.Length ? DescriptorNext : 0));
                entries[i].Next = (ushort)(i + 1);
            }
            ref var descriptor = ref _descriptors[head];
            descriptor.Address = table.Physical;
            descriptor.Length = (uint)(chain.Length * sizeof(Descriptor));
            descriptor.Flags = DescriptorIndirect;
            _tables[head] = table;
        }
        else
        {
            for (int i = 0; i < chain.Length; i++)
            {
                ref var descriptor = ref _descriptors[d];
                descriptor.Address = chain[i].Physical;
                descriptor.Length = chain[i].Length;
                descriptor.Flags = (ushort)((chain[i].DeviceWritable ? DescriptorWrite : 0) | (i + 1 < chain.Length ? DescriptorNext : 0));
                if (i + 1 < chain.Length)
                    d = descriptor.Next;
            }
        }
        _freeHead = _descriptors[d].Next;
        _freeCount -= (ushort)taken;
        _completions[head] = completion;
        _chainLengths[head] = (ushort)taken;
        _outstanding++;

        // The head goes in the ring before the index that makes it the device's; then the device is told.
        Volatile.Write(ref _available[2 + _availableIndex % Size], head);
        _availableIndex++;
        Volatile.Write(ref _available[1], _availableIndex);
        if ((Volatile.Read(ref _used[0]) & UsedNoNotify) == 0)
            _transport.Notify(Index);
        if (!HasInterrupt && !_polling)
            _ = PollAsync();
    }

    private DmaBuffer TakeTable()
    {
        if (_freeTables.Count == 0)
            return new DmaBuffer(PhysicalMemory.FrameSize);
        var table = _freeTables[_freeTables.Count - 1];
        _freeTables.RemoveAt(_freeTables.Count - 1);
        return table;
    }

    /// <summary>Completes the chains the device has put in the used ring, and posts what was waiting for room.</summary>
    private void ProcessUsed()
    {
        while (_lastUsed != Volatile.Read(ref _used[1]))
        {
            uint* element = (uint*)(_used + 2) + 2 * (_lastUsed % Size);
            ushort id = (ushort)Volatile.Read(ref element[0]);
            uint written = Volatile.Read(ref element[1]);
            _lastUsed++;
            if (id >= Size || _completions[id] == null)
            {
                Log.WriteLine($"csos: virtio: queue {Index}: the device used descriptor {id}, which it wasn't given");
                continue;
            }
            // The chain goes back on the free list.
            ushort last = id;
            for (int i = 1; i < _chainLengths[id]; i++)
                last = _descriptors[last].Next;
            _descriptors[last].Next = _freeHead;
            _freeHead = id;
            _freeCount += _chainLengths[id];
            if (_tables[id] != null)
            {
                _freeTables.Add(_tables[id]);
                _tables[id] = null;
            }
            _outstanding--;
            var completion = _completions[id];
            _completions[id] = null;
            completion.TrySetResult(written);
        }
        while (_waiting.Count > 0 && DescriptorsFor(_waiting[0].Chain) <= _freeCount)
        {
            var (chain, completion) = _waiting[0];
            _waiting.RemoveAt(0);
            Post(chain, completion);
        }
    }

}

// Apart from the rest, which is unsafe: await isn't allowed in unsafe code.
internal sealed partial class Virtqueue
{
    /// <summary>Without an interrupt: looks at the used ring every tick while anything's outstanding.</summary>
    private async Task PollAsync()
    {
        _polling = true;
        while (_outstanding > 0 || _waiting.Count > 0)
        {
            await Clock.Delay(1);
            ProcessUsed();
        }
        _polling = false;
    }
}
