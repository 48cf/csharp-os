using System.Runtime.InteropServices;

namespace Csos.Runtime;

// The Itanium C++ ABI's base unwinding interface (the _Unwind_* functions and their types),
// which Csos.Runtime throws exceptions with. Under lli, the host's libgcc implements it; in the
// kernel, Csos.Unwinder does.

/// <summary>What the unwinder knows of an exception being thrown (_Unwind_Exception). System.Exception has one in its first fields.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct UnwindException
{
    /// <summary>Which language threw it: <see cref="Exceptions.ExceptionClass"/> for csos's.</summary>
    public ulong ExceptionClass;
    /// <summary>What _Unwind_DeleteException calls; null for csos's exceptions, which the GC frees.</summary>
    public void* ExceptionCleanup;
    /// <summary>The unwinder's own: libgcc keeps the handler frame's identity here between the two phases.</summary>
    public nuint Private1;
    public nuint Private2;
}

/// <summary>_Unwind_Reason_Code: what the unwinder and personality routines answer.</summary>
public enum UnwindReasonCode
{
    NoReason = 0,
    ForeignExceptionCaught = 1,
    FatalPhase2Error = 2,
    FatalPhase1Error = 3,
    NormalStop = 4,
    /// <summary>The search reached the end of the stack without finding a handler.</summary>
    EndOfStack = 5,
    /// <summary>From a personality routine in the first phase: this frame catches the exception.</summary>
    HandlerFound = 6,
    /// <summary>From a personality routine in the second phase: continue at the landing pad it set.</summary>
    InstallContext = 7,
    /// <summary>From a personality routine: nothing to do in this frame.</summary>
    ContinueUnwind = 8,
}

/// <summary>_Unwind_Action: why the unwinder calls a personality routine.</summary>
public enum UnwindActions
{
    /// <summary>The first phase: is there a handler in this frame?</summary>
    SearchPhase = 1,
    /// <summary>The second phase: unwinding, so run this frame's cleanups (or its handler).</summary>
    CleanupPhase = 2,
    /// <summary>With CleanupPhase: this is the frame the first phase found.</summary>
    HandlerFrame = 4,
    ForceUnwind = 8,
    EndOfStack = 16,
}

/// <summary>The _Unwind_* functions Csos.Runtime calls; an _Unwind_Context is opaque to it.</summary>
public static unsafe class Unwind
{
    /// <summary>Throws: returns only if no frame catches the exception (or the unwinder fails).</summary>
    [DllImport("*", EntryPoint = "_Unwind_RaiseException")]
    public static extern UnwindReasonCode RaiseException(UnwindException* exception);

    /// <summary>The frame's LSDA: the table of its landing pads, which LLVM writes for each function that has any.</summary>
    [DllImport("*", EntryPoint = "_Unwind_GetLanguageSpecificData")]
    public static extern byte* GetLanguageSpecificData(void* context);

    /// <summary>The start of the frame's function.</summary>
    [DllImport("*", EntryPoint = "_Unwind_GetRegionStart")]
    public static extern nuint GetRegionStart(void* context);

    /// <summary>
    /// Where the frame's code is: the return address of its call, unless *ipBefore says the
    /// address is of the instruction itself (in a frame interrupted by a signal).
    /// </summary>
    [DllImport("*", EntryPoint = "_Unwind_GetIPInfo")]
    public static extern nuint GetIPInfo(void* context, int* ipBefore);

    /// <summary>Sets a register (by its DWARF number) for when the frame's landing pad is entered.</summary>
    [DllImport("*", EntryPoint = "_Unwind_SetGR")]
    public static extern void SetGR(void* context, int register, nuint value);

    /// <summary>Sets where the frame continues: its landing pad.</summary>
    [DllImport("*", EntryPoint = "_Unwind_SetIP")]
    public static extern void SetIP(void* context, nuint value);
}
