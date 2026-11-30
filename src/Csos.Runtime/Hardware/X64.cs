using static Csos.Hardware.Architecture;

namespace Csos.Hardware.X64;

// x86-64 instructions: each call becomes the instruction itself (see InlineAssemblyAttribute).
#pragma warning disable CS0626 // extern without DllImport: csosc emits these inline

/// <summary>The I/O port space (in and out instructions).</summary>
public static class Port
{
    // ~{memory}: memory-mapped and port I/O are often ordered with respect to each other.
    [InlineAssembly(X86_64, "inb $1, $0", "={al},{dx},~{memory}")] public static extern byte In8(ushort port);
    [InlineAssembly(X86_64, "inw $1, $0", "={ax},{dx},~{memory}")] public static extern ushort In16(ushort port);
    [InlineAssembly(X86_64, "inl $1, $0", "={eax},{dx},~{memory}")] public static extern uint In32(ushort port);
    [InlineAssembly(X86_64, "outb $1, $0", "{dx},{al},~{memory}")] public static extern void Out8(ushort port, byte value);
    [InlineAssembly(X86_64, "outw $1, $0", "{dx},{ax},~{memory}")] public static extern void Out16(ushort port, ushort value);
    [InlineAssembly(X86_64, "outl $1, $0", "{dx},{eax},~{memory}")] public static extern void Out32(ushort port, uint value);
}

public static unsafe class Cpu
{
    /// <summary>hlt: waits for the next interrupt.</summary>
    [InlineAssembly(X86_64, "hlt", "~{memory}")] public static extern void Halt();
    /// <summary>cli</summary>
    [InlineAssembly(X86_64, "cli", "~{memory}")] public static extern void DisableInterrupts();
    /// <summary>sti</summary>
    [InlineAssembly(X86_64, "sti", "~{memory}")] public static extern void EnableInterrupts();
    /// <summary>
    /// sti; hlt: enables interrupts and waits for the next one. sti takes effect only after the
    /// next instruction, so an interrupt can't slip in between and be slept through: the way
    /// to wait after checking, with interrupts disabled, that there's nothing to do.
    /// </summary>
    [InlineAssembly(X86_64, "sti\n\thlt", "~{memory}")] public static extern void EnableInterruptsAndHalt();
    /// <summary>pause: a hint inside spin loops.</summary>
    [InlineAssembly(X86_64, "pause", "")] public static extern void Pause();

    [InlineAssembly(X86_64, "mov %cr0, $0", "=r,~{memory}")] public static extern ulong ReadCr0();
    [InlineAssembly(X86_64, "mov %cr2, $0", "=r,~{memory}")] public static extern ulong ReadCr2();
    [InlineAssembly(X86_64, "mov %cr3, $0", "=r,~{memory}")] public static extern ulong ReadCr3();
    [InlineAssembly(X86_64, "mov %cr4, $0", "=r,~{memory}")] public static extern ulong ReadCr4();
    [InlineAssembly(X86_64, "mov $0, %cr0", "r,~{memory}")] public static extern void WriteCr0(ulong value);
    [InlineAssembly(X86_64, "mov $0, %cr3", "r,~{memory}")] public static extern void WriteCr3(ulong value);
    [InlineAssembly(X86_64, "mov $0, %cr4", "r,~{memory}")] public static extern void WriteCr4(ulong value);

    /// <summary>rdmsr: reads a model-specific register (edx:eax).</summary>
    [InlineAssembly(X86_64, "rdmsr\n\tshlq $$32, %rdx\n\torq %rdx, %rax", "={rax},{ecx},~{rdx},~{memory}")]
    public static extern ulong ReadMsr(uint msr);
    /// <summary>wrmsr: writes a model-specific register (edx:eax).</summary>
    [InlineAssembly(X86_64, "movq %rax, %rdx\n\tshrq $$32, %rdx\n\twrmsr", "{ecx},{rax},~{rdx},~{memory}")]
    public static extern void WriteMsr(uint msr, ulong value);
    /// <summary>invlpg: drops the TLB's entry for the page holding the address.</summary>
    [InlineAssembly(X86_64, "invlpg ($0)", "r,~{memory}")] public static extern void InvalidatePage(ulong address);
    /// <summary>lidt: loads the interrupt descriptor table register from the 10 bytes at the address (limit, then base).</summary>
    [InlineAssembly(X86_64, "lidt ($0)", "r,~{memory}")] public static extern void LoadIdt(void* descriptor);
    /// <summary>ltr: loads the task register with the TSS's selector.</summary>
    [InlineAssembly(X86_64, "ltr $0", "r,~{memory}")] public static extern void LoadTaskRegister(ushort selector);
    /// <summary>int3: raises a breakpoint exception (vector 3).</summary>
    [InlineAssembly(X86_64, "int3", "~{memory}")] public static extern void Breakpoint();
    /// <summary>pushfq: RFLAGS (bit 9, IF: whether interrupts are enabled).</summary>
    [InlineAssembly(X86_64, "pushfq\n\tpopq $0", "=r,~{memory}")] public static extern ulong ReadFlags();
}
