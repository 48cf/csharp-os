using System.Runtime.InteropServices;

namespace Csos.Kernel.Boot;

/// <summary>
/// Where the kernel's sections and boot stack are, in its virtual address space: what
/// platform/x86_64/entry.S passes Main, from the symbols in the linker script. Each range is
/// page-aligned, and they come in this order, one after another.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct KernelImage
{
    /// <summary>Code: read and execute.</summary>
    public ulong TextStart, TextEnd;
    /// <summary>Constants and unwind tables: read only.</summary>
    public ulong RodataStart, RodataEnd;
    /// <summary>Data and bss (the boot stack among it): read and write.</summary>
    public ulong DataStart, DataEnd;
    /// <summary>The stack Main runs on: it grows down from StackTop.</summary>
    public ulong StackBottom, StackTop;
}
