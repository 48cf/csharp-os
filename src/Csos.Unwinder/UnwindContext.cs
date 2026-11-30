using System.Runtime.InteropServices;

namespace Csos.Unwinder;

/// <summary>The registers the unwinder tracks, by DWARF register number. x86-64 only, so far.</summary>
internal static class Registers
{
    /// <summary>rax 0, rdx 1, rcx 2, rbx 3, rsi 4, rdi 5, rbp 6, rsp 7, r8 to r15 8 to 15, and the return address 16.</summary>
    public const int Count = 17;
    public const int StackPointer = 7;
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
    /// <summary>Which column of the frame's CFI rules is its return address.</summary>
    public int ReturnAddressRegister;
    /// <summary>Whether IP is where the frame was interrupted (an instruction), rather than a return address (just past a call).</summary>
    public bool IPIsExact;
    /// <summary>Whether the frame's function is an interrupt entry (its CIE says 'S'): its caller's IP is exact.</summary>
    public bool IsSignalFrame;

    public static ulong* RegistersOf(UnwindContext* context) => (ulong*)&context->Registers;
}
