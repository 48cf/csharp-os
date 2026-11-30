using System.Runtime.CompilerServices;

namespace Csos.Runtime;

/// <summary>
/// The garbage collector: a mark-sweep collector over the Heap, which never moves objects.
/// </summary>
/// <remarks>
/// <para>
/// Marking starts from the roots: the static fields that hold references (a table csosc
/// writes), and the stack. The stack is scanned conservatively: every aligned word that points
/// into an object (anywhere inside it) keeps it alive, since csosc doesn't (yet) tell where
/// its compiled code keeps references. Registers are saved on the stack first, so references
/// only they hold are found too. From the roots, marking follows the references in objects
/// precisely, with each type's GCInfo; a mark stack keeps the work, and when it overflows, the
/// marked objects are traced again until nothing new is marked.
/// </para>
/// <para>
/// With threads, every thread's stack is a root: the kernel's scheduler, given as the stack
/// scanner, says where each one is (ScanStack). Collections happen when allocating, after the
/// heap has grown by as much as was alive after the last collection (or a minimum), and when
/// it's full, with the heap's lock held (Heap.SetLock), so nothing else runs meanwhile; and there
/// are no finalizers yet.
/// </para>
/// </remarks>
public static unsafe class GC
{
    private static byte* _stackTop;
    private static bool _collecting;
    private static nuint _collections;

    // The mark stack's memory, which the Heap gives it with its metadata.
    internal static void** MarkStack;
    internal static nuint MarkStackCapacity;
    private static nuint _markStackCount;
    private static bool _markStackOverflowed;

    /// <summary>How many collections there have been.</summary>
    public static nuint CollectionCount => _collections;

    /// <summary>
    /// Tells the collector where the stack ends: the highest address it scans for references
    /// (the stack grows down from it). Until it's set, there are no collections.
    /// </summary>
    public static void SetStackTop(void* top) => _stackTop = (byte*)top;

    /// <summary>Does nothing, but keeps the object alive until here: the compiler can't tell it isn't used.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void KeepAlive(object obj)
    {
    }

    internal static bool CanCollect => (_stackTop != null || _scanStacks != null) && !_collecting;

    private static delegate*<byte*, void> _scanStacks;

    /// <summary>
    /// Has the collector call scanStacks(sp) rather than scan from sp up to the stack's top: sp is
    /// where the collecting thread's stack is, and scanStacks calls ScanStack for it, from sp up,
    /// and for every other stack that may hold references (the scheduler's threads', each from
    /// where it stopped).
    /// </summary>
    public static void SetStackScanner(delegate*<byte*, void> scanStacks) => _scanStacks = scanStacks;

    /// <summary>
    /// For the stack scanner, while it's called: marks what the words in [low, high) point to, as
    /// a stack's are (conservatively).
    /// </summary>
    public static void ScanStack(void* low, void* high)
    {
        if (!_collecting)
            return;
        for (byte* p = (byte*)((nuint)low & ~(nuint)(sizeof(void*) - 1)); p + sizeof(void*) <= (byte*)high; p += sizeof(void*))
            MarkReference(*(void**)p);
    }

    /// <summary>
    /// For the stack scanner, while it's called: marks what a processor's block of processor
    /// statics refers to (each processor's, the boot one's too, is the scanner's to give).
    /// </summary>
    public static void ScanProcessorStatics(void* block)
    {
        if (!_collecting || block == null)
            return;
        uint* offsets = ProcessorStatics.ReferenceOffsets;
        for (uint i = 1; i <= offsets[0]; i++)
            MarkReference(*(void**)((byte*)block + offsets[i]));
    }

    private static delegate*<void> _stopOthers;
    private static delegate*<void> _resumeOthers;

    /// <summary>
    /// With several processors: has the collector call stopOthers before it marks, which returns
    /// once every other processor running threads has stopped (each with its registers saved on its
    /// stack, WithRegistersSaved, where the stack scanner finds them), and resumeOthers once
    /// it's swept.
    /// </summary>
    public static void SetCollectionHooks(delegate*<void> stopOthers, delegate*<void> resumeOthers)
    {
        _stopOthers = stopOthers;
        _resumeOthers = resumeOthers;
    }

    /// <summary>
    /// Saves the registers calls preserve in this frame, then calls the function: anything it
    /// does to find where its stack is (taking a local's address) is below them, so a scan from
    /// there up sees references only they held. For a processor stopping for another's collection.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void WithRegistersSaved(delegate*<void> function)
    {
        SpillRegisters();
        function();
        // Something after the call, so it isn't a tail call, which would pop this frame first.
        KeepAlive(null);
    }

    /// <summary>Frees every object nothing refers to any more.</summary>
    public static void Collect()
    {
        bool locked = Heap.Lock();
        CollectLocked();
        Heap.Unlock(locked);
    }

    /// <summary>Collect's work, with the heap's lock held (allocating finds the heap full while it holds it).</summary>
    internal static void CollectLocked()
    {
        if (CanCollect)
        {
            _collecting = true;
            if (_stopOthers != null)
                _stopOthers();
            MarkWithRegistersSaved();
            Heap.Sweep();
            if (_resumeOthers != null)
                _resumeOthers();
            _collecting = false;
        }
    }

    /// <summary>Saves the registers in this frame, then marks: so the stack scan, from a frame below this one, sees them.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void MarkWithRegistersSaved()
    {
        SpillRegisters();
        Mark();
        // Something after the call, so it isn't a tail call, which would pop this frame first.
        _collections++;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Mark()
    {
        // Everything from here up is the stacks of the callers, which may hold references.
        nuint here = 0;
        byte* bottom = (byte*)&here;
        if (_scanStacks != null)
            _scanStacks(bottom);
        else
            ScanStack(bottom, _stackTop);

        for (void** root = GetStaticRoots(); *root != null; root++)
            MarkReference(*(void**)*root);

        Drain();
        while (_markStackOverflowed)
        {
            _markStackOverflowed = false;
            Heap.TraceMarkedObjects();
        }
    }

    /// <summary>If the value points into an object not yet marked, marks it and queues it to be traced.</summary>
    private static void MarkReference(void* value)
    {
        byte* obj = Heap.FindObject(value);
        if (obj == null || !Heap.TryMark(obj))
            return;
        if (_markStackCount == MarkStackCapacity)
        {
            _markStackOverflowed = true;
            return;
        }
        MarkStack[_markStackCount++] = obj;
    }

    /// <summary>Traces the objects on the mark stack, and what they refer to, until it's empty.</summary>
    private static void Drain()
    {
        while (_markStackCount > 0)
            Trace((byte*)MarkStack[--_markStackCount]);
    }

    internal static void TraceAndDrain(byte* obj)
    {
        Trace(obj);
        Drain();
    }

    /// <summary>Marks what the object refers to, as its type's GCInfo says.</summary>
    private static void Trace(byte* obj)
    {
        TypeInfo* type = *(TypeInfo**)obj;
        if (type == null || type->GCInfo == null)
            return;
        GCInfo* info = type->GCInfo;
        uint* offsets = info->Offsets;
        for (uint i = 0; i < info->ReferenceCount; i++)
            MarkReference(*(void**)(obj + offsets[i]));
        if (info->ElementReferenceCount == 0)
            return;

        uint* elementOffsets = offsets + info->ReferenceCount;
        int length = *(int*)(obj + Arrays.LengthOffset);
        byte* element = obj + type->BaseSize;
        for (int e = 0; e < length; e++, element += type->ComponentSize)
        {
            for (uint i = 0; i < info->ElementReferenceCount; i++)
                MarkReference(*(void**)(element + elementOffsets[i]));
        }
    }

#pragma warning disable CS0626 // extern without DllImport: csosc implements these
    /// <summary>Saves every register calls preserve in the calling function's stack frame.</summary>
    [Intrinsic] private static extern void SpillRegisters();

    /// <summary>The addresses of the static fields that hold references (and of the references in struct ones), null-terminated.</summary>
    [Intrinsic] private static extern void** GetStaticRoots();
#pragma warning restore CS0626
}
