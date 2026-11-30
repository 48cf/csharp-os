using System;
using System.Runtime.CompilerServices;
using Csos.Hardware;

namespace Csos.Runtime;

/// <summary>
/// Throwing exceptions, and the personality routine that tells the unwinder what compiled code
/// does with them.
/// </summary>
/// <remarks>
/// This is the Itanium C++ ABI's exception handling, as LLVM implements it. Throwing calls
/// _Unwind_RaiseException, which walks the stack twice: first it searches for a frame that
/// catches the exception, without changing anything; then it unwinds to that frame, stopping
/// at each landing pad on the way (finally blocks) and finally at the handler's. In both phases
/// it asks each frame's personality routine, which reads the frame's LSDA: the table LLVM writes
/// of the function's calls, their landing pads and the types those catch.
///
/// csosc gives each try block one landing pad, which does .NET's dispatch itself: it tries the
/// catch clauses in order, runs filters and finally blocks, and resumes unwinding if nothing
/// caught the exception. Its clauses in the LSDA only tell the first phase whether the frame
/// will catch: a type for each catch clause, and null (anything) for a filter, which can only
/// run once unwinding has reached its frame.
/// </remarks>
public static unsafe class Exceptions
{
    /// <summary>
    /// What's done with an exception nothing catches: it's passed to this function, if set,
    /// which mustn't return. Otherwise, or if it returns, the program stops (Environment.FailFast).
    /// </summary>
    public static delegate*<Exception, void> UnhandledExceptionHandler { get; set; }

    /// <summary>The exception class (the language's tag) of csos's exceptions: "CSOS\0C#\0", as C++'s is "GNUCC++\0".</summary>
    public const ulong ExceptionClass = 0x43534F53_00432300;

    /// <summary>
    /// Where an exception's UnwindException is: System.Exception's first fields, right after the
    /// object header. csosc checks that's where Exception declares them.
    /// </summary>
    private const int HeaderOffset = 8;

    /// <summary>
    /// Throws the exception. Compiled code calls this for throw and rethrow (and after a filter
    /// rejects an exception, to search on from its frame).
    /// </summary>
    public static void Throw(Exception exception)
    {
        if (exception == null)
            ThrowHelpers.ThrowNullReferenceException();
        UnwindException* header = (UnwindException*)(*(byte**)Unsafe.AsPointer(ref exception) + HeaderOffset);
        header->ExceptionClass = ExceptionClass;
        header->ExceptionCleanup = null;
        header->Private1 = 0;
        header->Private2 = 0;
        Unwind.RaiseException(header);
        // Back here: nothing catches it.
        var handler = UnhandledExceptionHandler;
        if (handler != null)
            handler(exception);
        Environment.FailFast("unhandled exception");
    }

    /// <summary>
    /// The personality routine of every function csosc compiles with landing pads: whether the
    /// frame catches the exception (in the search phase), and where it continues (in the cleanup
    /// phase). The unwinder calls it with the C calling convention.
    /// </summary>
    public static UnwindReasonCode Personality(int version, UnwindActions actions, ulong exceptionClass, UnwindException* exception, void* context)
    {
        bool search = (actions & UnwindActions.SearchPhase) != 0;
        if (version != 1)
            return search ? UnwindReasonCode.FatalPhase1Error : UnwindReasonCode.FatalPhase2Error;
        byte* lsda = Unwind.GetLanguageSpecificData(context);
        if (lsda == null)
            return UnwindReasonCode.ContinueUnwind;

        int ipBefore;
        nuint ip = Unwind.GetIPInfo(context, &ipBefore);
        // A return address is just past the call; the call itself is what the table lists.
        if (ipBefore == 0)
            ip--;
        var table = new Lsda(lsda, Unwind.GetRegionStart(context));
        if (!table.FindCallSite(ip, out nuint landingPad, out byte* action))
        {
            // Every call that can throw is in the table; anything else threw where it couldn't.
            return search ? UnwindReasonCode.FatalPhase1Error : UnwindReasonCode.FatalPhase2Error;
        }
        // Another language's exception (C++ through csos frames): never caught, and csos's
        // landing pads can't even clean up for it, as they expect an Exception.
        if (landingPad == 0 || exceptionClass != ExceptionClass)
            return UnwindReasonCode.ContinueUnwind;

        TypeInfo* type = *(TypeInfo**)((byte*)exception - HeaderOffset);
        table.Match(action, type, out bool catches, out bool cleanup);
        if (search)
            return catches ? UnwindReasonCode.HandlerFound : UnwindReasonCode.ContinueUnwind;
        if (!catches && !cleanup && (actions & UnwindActions.HandlerFrame) == 0)
            return UnwindReasonCode.ContinueUnwind;

        // The landing pad gets the exception and a selector, which csosc's landing pads ignore,
        // in the registers __builtin_eh_return_data_regno names.
        int exceptionRegister = Arch.IsRiscV64 ? 10 : 0;
        Unwind.SetGR(context, exceptionRegister, (nuint)exception);
        Unwind.SetGR(context, exceptionRegister + 1, 0);
        Unwind.SetIP(context, landingPad);
        return UnwindReasonCode.InstallContext;
    }
}

/// <summary>
/// A function's LSDA, as LLVM writes it (the format of GCC's .gcc_except_table): a header, the
/// call-site table (for each range of calls, its landing pad and the first of its actions),
/// the action table (chains of type filters), and the type table (the catch clauses' types,
/// indexed backwards from its end).
/// </summary>
internal unsafe struct Lsda
{
    private readonly nuint _functionStart;
    private readonly nuint _landingPadBase;
    private readonly byte _typeEncoding;
    private readonly byte* _typeTableEnd;
    private readonly byte _callSiteEncoding;
    private readonly byte* _callSites;
    private readonly byte* _actions;

    public Lsda(byte* lsda, nuint functionStart)
    {
        _functionStart = functionStart;
        byte* p = lsda;
        byte landingPadBaseEncoding = *p++;
        _landingPadBase = landingPadBaseEncoding == Dwarf.Omit ? functionStart : Dwarf.ReadEncoded(&p, landingPadBaseEncoding, 0);
        _typeEncoding = *p++;
        _typeTableEnd = null;
        if (_typeEncoding != Dwarf.Omit)
        {
            nuint offset = Dwarf.ReadULeb128(&p);
            _typeTableEnd = p + offset;
        }
        _callSiteEncoding = *p++;
        nuint length = Dwarf.ReadULeb128(&p);
        _callSites = p;
        _actions = p + length;
    }

    /// <summary>
    /// The call-site entry for the code address: its landing pad (0 for none: the exception
    /// passes through) and its first action (null for none: the landing pad only cleans up).
    /// False if no entry covers the address.
    /// </summary>
    public bool FindCallSite(nuint ip, out nuint landingPad, out byte* action)
    {
        byte* p = _callSites;
        while (p < _actions)
        {
            nuint start = _functionStart + Dwarf.ReadValue(&p, _callSiteEncoding);
            nuint length = Dwarf.ReadValue(&p, _callSiteEncoding);
            nuint pad = Dwarf.ReadValue(&p, _callSiteEncoding);
            nuint first = Dwarf.ReadULeb128(&p);
            // The entries are in order.
            if (ip < start)
                break;
            if (ip < start + length)
            {
                landingPad = pad == 0 ? 0 : _landingPadBase + pad;
                action = first == 0 ? null : _actions + (first - 1);
                return true;
            }
        }
        landingPad = 0;
        action = null;
        return false;
    }

    /// <summary>
    /// Follows the chain of actions from the first: whether one catches an exception of the type
    /// (a type it derives from, or null: any), and whether one is a cleanup. A landing pad
    /// without actions only cleans up.
    /// </summary>
    public void Match(byte* action, TypeInfo* type, out bool catches, out bool cleanup)
    {
        catches = false;
        cleanup = action == null;
        while (action != null)
        {
            nint filter = Dwarf.ReadSLeb128(&action);
            byte* nextField = action;
            nint next = Dwarf.ReadSLeb128(&action);
            if (filter > 0)
            {
                // The type table's (1-based) entry, counting back from its end.
                byte* entry = _typeTableEnd - filter * Dwarf.Size(_typeEncoding);
                TypeInfo* caught = (TypeInfo*)Dwarf.ReadEncoded(&entry, _typeEncoding, 0);
                if (caught == null || Objects.IsAssignable(type, caught))
                {
                    catches = true;
                    return;
                }
            }
            else if (filter == 0)
            {
                cleanup = true;
            }
            // A negative filter is a C++ exception specification, which csosc doesn't emit.
            action = next == 0 ? null : nextField + next;
        }
    }
}
