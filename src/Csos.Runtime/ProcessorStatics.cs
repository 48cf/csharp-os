using System.Runtime.CompilerServices;

namespace Csos.Runtime;

/// <summary>
/// The blocks [Csos.Hardware.ProcessorStatic] fields live in, one for each processor: what sets up
/// the processors gives each a block of <see cref="Size"/> bytes (the first processor has
/// <see cref="BootBlock"/>), set up with <see cref="Initialize"/>, and points the processor's
/// thread pointer register at it before anything there uses a processor static.
/// </summary>
/// <remarks>
/// csosc lays the block out: its first word is its own address (how code gets at a field's
/// address, on x86-64, where GS's base can't be read in an instruction), and the fields follow,
/// at offsets it picks. It's the collector's to scan for references, each processor's (GC.ScanProcessorStatics).
/// </remarks>
public static unsafe class ProcessorStatics
{
    /// <summary>How big each processor's block is, in bytes (a multiple of 16).</summary>
    public static nuint Size => GetSize();

    /// <summary>The first processor's block, which is ready to use: csosc gives it its address already.</summary>
    public static void* BootBlock => GetBootBlock();

    /// <summary>Makes the memory (Size bytes, 16-byte aligned) a block every processor static of which is zero.</summary>
    public static void Initialize(void* block)
    {
        ulong* words = (ulong*)block;
        for (nuint i = 0; i < Size / 8; i++)
            words[i] = 0;
        *(void**)block = block;
    }

    /// <summary>
    /// The field's copy in the block (another processor's, say): field must be a processor static
    /// itself, <c>ProcessorStatics.On(block, ref s_field)</c>, for csosc to know where it is in a
    /// block (anything else is an error). The other processor may be using its copy meanwhile,
    /// so reading or writing it takes what any memory processors share does: Volatile, Interlocked
    /// or a lock.
    /// </summary>
    [Intrinsic] public static extern ref T On<T>(void* block, ref T field);

    /// <summary>The offsets in a block of the fields that hold references, the count first.</summary>
    internal static uint* ReferenceOffsets => GetReferenceOffsets();

#pragma warning disable CS0626 // extern without DllImport: csosc implements these
    [Intrinsic] private static extern nuint GetSize();
    [Intrinsic] private static extern void* GetBootBlock();
    [Intrinsic] private static extern uint* GetReferenceOffsets();
#pragma warning restore CS0626
}
