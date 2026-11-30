using System.Runtime.InteropServices;
using Csos.Hardware.X64;

namespace Csos.Kernel.Traps;

/// <summary>
/// The global descriptor table: the kernel's code and data segments (flat, as long mode wants
/// them), and the task state segment, whose interrupt stack table gives the interrupts that
/// can't trust the current stack (double faults, NMIs, machine checks) stacks of their own.
/// Each processor has its own of both (a TSS is busy while loaded), and its own of those stacks:
/// the boot processor's are in the image, the others' are what starting them allocates.
/// </summary>
internal static unsafe class Gdt
{
    public const ushort KernelCode = 0x08;
    public const ushort KernelData = 0x10;
    public const ushort Tss = 0x18;

    /// <summary>The IST entries (1 to 7, as IDT entries name them) of the interrupts with their own stacks.</summary>
    public const byte DoubleFaultStack = 1, NmiStack = 2, MachineCheckStack = 3;

    [StructLayout(LayoutKind.Sequential, Size = 5 * 8)]
    private struct Table { private ulong _first; }

    /// <summary>The 64-bit task state segment: only the interrupt stack table matters in long mode.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 104)]
    private struct TaskStateSegment
    {
        [FieldOffset(4)] public ulong Rsp0;
        [FieldOffset(36)] public ulong Ist1;
        [FieldOffset(44)] public ulong Ist2;
        [FieldOffset(52)] public ulong Ist3;
        [FieldOffset(102)] public ushort IoMapBase;
    }

    /// <summary>What lgdt and lidt load: the table's size minus one, then its address.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 10)]
    public struct Descriptor
    {
        [FieldOffset(0)] public ushort Limit;
        [FieldOffset(2)] public ulong Base;
    }

    [StructLayout(LayoutKind.Sequential, Size = 16 * 1024)]
    private struct Stack { private ulong _first; }

    private static Table s_table;
    private static TaskStateSegment s_tss;
    private static Stack s_doubleFaultStack, s_nmiStack, s_machineCheckStack;

    [DllImport("*", EntryPoint = "csos_load_gdt")]
    private static extern void LoadGdt(Descriptor* descriptor, ushort codeSelector, ushort dataSelector);

    /// <summary>How much memory another processor's GDT and TSS take (InitializeProcessor's).</summary>
    public static int ProcessorMemorySize => sizeof(Table) + sizeof(TaskStateSegment);

    /// <summary>How big the stacks of the interrupts with their own are.</summary>
    public static ulong InterruptStackSize => (ulong)sizeof(Stack);

    /// <summary>Loads the boot processor's GDT and TSS, with its interrupts' stacks.</summary>
    public static void Initialize()
    {
        fixed (TaskStateSegment* tss = &s_tss)
        fixed (Stack* doubleFault = &s_doubleFaultStack)
        fixed (Stack* nmi = &s_nmiStack)
        fixed (Stack* machineCheck = &s_machineCheckStack)
        fixed (Table* table = &s_table)
        {
            // Stacks grow down: each starts at its end.
            Load(table, tss, (ulong)(doubleFault + 1), (ulong)(nmi + 1), (ulong)(machineCheck + 1));
        }
    }

    /// <summary>
    /// Loads another processor's GDT and TSS, which it keeps in the memory (ProcessorMemorySize
    /// bytes, zeroed, for good), with the tops of its interrupts' stacks.
    /// </summary>
    public static void InitializeProcessor(void* memory, ulong doubleFaultStackTop, ulong nmiStackTop, ulong machineCheckStackTop) =>
        Load((Table*)memory, (TaskStateSegment*)((byte*)memory + sizeof(Table)), doubleFaultStackTop, nmiStackTop, machineCheckStackTop);

    private static void Load(Table* table, TaskStateSegment* tss, ulong doubleFaultStackTop, ulong nmiStackTop, ulong machineCheckStackTop)
    {
        tss->Ist1 = doubleFaultStackTop;
        tss->Ist2 = nmiStackTop;
        tss->Ist3 = machineCheckStackTop;
        tss->IoMapBase = (ushort)sizeof(TaskStateSegment); // no I/O permission bitmap

        ulong* entries = (ulong*)table;
        entries[0] = 0;
        entries[1] = 0x00AF_9A00_0000_FFFF; // present, ring 0, code, long mode
        entries[2] = 0x00CF_9200_0000_FFFF; // present, ring 0, data, writable
        // A TSS descriptor takes two entries: its base is split across them.
        ulong tssBase = (ulong)tss;
        ulong limit = (ulong)sizeof(TaskStateSegment) - 1;
        entries[3] = (limit & 0xFFFF) | ((tssBase & 0xFF_FFFF) << 16) | (0x89UL << 40) | (((limit >> 16) & 0xF) << 48) | (((tssBase >> 24) & 0xFF) << 56);
        entries[4] = tssBase >> 32;

        Descriptor descriptor;
        descriptor.Limit = (ushort)(sizeof(Table) - 1);
        descriptor.Base = (ulong)table;
        LoadGdt(&descriptor, KernelCode, KernelData);
        SystemRegisters.LoadTaskRegister(Tss);
    }
}
