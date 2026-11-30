using System;
using System.Runtime.InteropServices;
using Csos.Runtime;

namespace Csos.Unwinder;

/// <summary>
/// The _Unwind_* functions Csos.Runtime and LLVM's landing pads call, exported under their C
/// names.
/// </summary>
/// <remarks>
/// TODO: this one can't unwind yet. It finds no handler for any exception, so every exception is
/// unhandled; it needs to read the kernel's .eh_frame to walk the stack.
/// </remarks>
public static unsafe class Unwinder
{
    [UnmanagedCallersOnly(EntryPoint = "_Unwind_RaiseException")]
    private static UnwindReasonCode RaiseException(UnwindException* exception) => UnwindReasonCode.EndOfStack;

    // Nothing gets this far without RaiseException finding a handler, so these are never called.

    [UnmanagedCallersOnly(EntryPoint = "_Unwind_Resume")]
    private static void Resume(UnwindException* exception) => Environment.FailFast("_Unwind_Resume");

    [UnmanagedCallersOnly(EntryPoint = "_Unwind_GetLanguageSpecificData")]
    private static byte* GetLanguageSpecificData(void* context) => null;

    [UnmanagedCallersOnly(EntryPoint = "_Unwind_GetRegionStart")]
    private static nuint GetRegionStart(void* context) => 0;

    [UnmanagedCallersOnly(EntryPoint = "_Unwind_GetIPInfo")]
    private static nuint GetIPInfo(void* context, int* ipBefore) => 0;

    [UnmanagedCallersOnly(EntryPoint = "_Unwind_SetGR")]
    private static void SetGR(void* context, int register, nuint value) => Environment.FailFast("_Unwind_SetGR");

    [UnmanagedCallersOnly(EntryPoint = "_Unwind_SetIP")]
    private static void SetIP(void* context, nuint value) => Environment.FailFast("_Unwind_SetIP");
}
