using System.Runtime.InteropServices;
using Csos.Hardware;

namespace Csos.Unwinder;

/// <summary>
/// The registers the unwinder tracks, each in a slot of the register arrays: the ones calls
/// preserve, the stack pointer, the return address, and the two that pass a landing pad the
/// exception. The slot is the DWARF register number, but for floating-point registers and
/// trap entries' PC columns, which are packed in after the general registers.
/// </summary>
/// <remarks>
/// x86-64: rax 0, rdx 1, rcx 2, rbx 3, rsi 4, rdi 5, rbp 6, rsp 7, r8 to r15 8 to 15, and 16 for
/// the return address (a column of its own). AArch64: x0 to x30 0 to 30 (x30 is the link
/// register, which is the return address's column), sp 31, d8 to d15 (DWARF 72 to 79, the low
/// halves of v8 to v15, which calls preserve) in slots 32 to 39, and the PC (DWARF 32) in slot 40:
/// the return address's column in an exception entry's CFI, where the interrupted code's PC is
/// saved (its ELR), not its x30. RISC-V: x0 to x31 0 to 31 (x1, ra, is the return address's
/// column; x2 is sp), fs0 and fs1 (f8, f9: DWARF 40, 41) in slots 32 and 33, fs2 to fs11 (f18 to
/// f27: DWARF 50 to 59) in 34 to 43, and the PC column a trap entry's CFI uses (DWARF 64, as
/// libgcc has it for signal frames: its sepc) in slot 44.
/// </remarks>
internal static class Registers
{
    /// <summary>Slots in the register arrays: as many as RISC-V needs (x86-64 uses the first 17, AArch64 41).</summary>
    public const int Count = 45;

    public static int StackPointer => Arch.IsX86_64 ? 7 : Arch.IsAArch64 ? 31 : 2;

    /// <summary>The slot Context.Save puts the address it saved at in, and Context.Resume jumps to: the return address's column.</summary>
    public static int ReturnAddress => Arch.IsX86_64 ? 16 : Arch.IsAArch64 ? 30 : 1;

    /// <summary>The slot of a DWARF register number; -1 for registers the unwinder doesn't track (ones calls don't preserve).</summary>
    public static int Slot(int dwarf)
    {
        if (dwarf < 0)
            return -1;
        if (Arch.IsX86_64)
            return dwarf <= 16 ? dwarf : -1;
        if (dwarf <= 31)
            return dwarf;
        if (Arch.IsAArch64)
        {
            if (dwarf == 32)
                return 40;
            return dwarf is >= 72 and <= 79 ? dwarf - 40 : -1;
        }
        return dwarf switch
        {
            40 or 41 => dwarf - 8,
            >= 50 and <= 59 => dwarf - 16,
            64 => 44,
            _ => -1,
        };
    }
}

/// <summary>A value for each of the registers the unwinder tracks, by DWARF register number.</summary>
[StructLayout(LayoutKind.Sequential, Size = Registers.Count * 8)]
internal struct RegisterFile
{
    private ulong _first;
}

/// <summary>
/// One frame, as the unwinder walks the stack: what its registers hold where its code is (at
/// the call it's in), and what its function's unwind information says. The _Unwind_Context
/// personality routines get.
/// </summary>
internal unsafe struct UnwindContext
{
    public RegisterFile Registers;
    /// <summary>Where the frame's code is: the return address of the call it's in.</summary>
    public nuint IP;
    /// <summary>The canonical frame address: the stack pointer before the call into the frame's function.</summary>
    public nuint Cfa;
    public nuint FunctionStart;
    /// <summary>The function's LSDA (its table of landing pads), if it has one.</summary>
    public byte* Lsda;
    /// <summary>The function's personality routine, if it has landing pads.</summary>
    public void* Personality;
    /// <summary>The bytes of arguments pushed for the call (DW_CFA_GNU_args_size), which a landing pad expects popped.</summary>
    public nuint ArgsSize;
    /// <summary>The slot of the register its CFI says the return address is in.</summary>
    public int ReturnAddressRegister;
    /// <summary>Whether IP is where the frame was interrupted (an instruction), rather than a return address (just past a call).</summary>
    public bool IPIsExact;
    /// <summary>Whether the frame's function is an interrupt entry (its CIE says 'S'): its caller's IP is exact.</summary>
    public bool IsSignalFrame;

    public static ulong* RegistersOf(UnwindContext* context) => (ulong*)&context->Registers;
}
