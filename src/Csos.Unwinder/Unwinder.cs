using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Csos.Hardware;
using Csos.Runtime;

namespace Csos.Unwinder;

/// <summary>
/// The Itanium C++ ABI's base unwinder: the _Unwind_* functions Csos.Runtime throws exceptions
/// with and LLVM's landing pads resume them with, exported under their C names.
/// </summary>
/// <remarks>
/// It walks the stack with the unwind information LLVM writes for every function (uwtable):
/// each function's FDE in .eh_frame says, for each point in the function, how to find the
/// caller's stack pointer (the CFA) and where the registers calls preserve were saved. From one
/// frame's registers, that gives its caller's.
///
/// Throwing walks the stack twice from the thrower, asking the personality routine of each
/// frame that has one: first only searching for the frame that catches the exception, then
/// unwinding to it, stopping at each landing pad on the way. A landing pad is entered by
/// loading the registers of its frame, as the walk worked them out, and jumping to it.
///
/// For x86-64 and AArch64: on other architectures, every exception is unhandled.
/// </remarks>
public static unsafe class Unwinder
{
    /// <summary>Whether there's a Context.Save and Context.Resume for the architecture.</summary>
    private static bool Supported => Arch.IsX86_64 || Arch.IsAArch64;

    /// <summary>What every personality routine is: _Unwind_Personality_Fn.</summary>
    private static UnwindReasonCode CallPersonality(UnwindContext* context, UnwindActions actions, UnwindException* exception)
    {
        var personality = (delegate* unmanaged<int, UnwindActions, ulong, UnwindException*, UnwindContext*, UnwindReasonCode>)context->Personality;
        return personality(1, actions, exception->ExceptionClass, exception, context);
    }

    /// <summary>
    /// Throws: searches for a frame that catches the exception, and unwinds to it. Returns only
    /// if there's none (EndOfStack) or the walk fails.
    /// </summary>
    // Never inlined: unwinding starts by skipping this function's own frame.
    [UnmanagedCallersOnly(EntryPoint = "_Unwind_RaiseException")]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static UnwindReasonCode RaiseException(UnwindException* exception)
    {
        if (!Supported)
            return UnwindReasonCode.FatalPhase1Error;
        UnwindContext here;
        Capture(&here);

        // The first phase: find the handler's frame, changing nothing.
        UnwindContext frame = here;
        FrameState state;
        if (!Load(&frame, &state) || !Step(&frame, &state))
            return UnwindReasonCode.EndOfStack;
        while (true)
        {
            if (!Load(&frame, &state))
                return UnwindReasonCode.EndOfStack;
            if (frame.Personality != null)
            {
                var result = CallPersonality(&frame, UnwindActions.SearchPhase, exception);
                if (result == UnwindReasonCode.HandlerFound)
                    break;
                if (result != UnwindReasonCode.ContinueUnwind)
                    return UnwindReasonCode.FatalPhase1Error;
            }
            if (!Step(&frame, &state))
                return UnwindReasonCode.EndOfStack;
        }
        // The second phase knows the handler's frame by its CFA.
        exception->Private1 = 0;
        exception->Private2 = frame.Cfa;

        frame = here;
        if (!Load(&frame, &state) || !Step(&frame, &state))
            return UnwindReasonCode.FatalPhase2Error;
        return UnwindToHandler(&frame, exception);
    }

    /// <summary>
    /// Goes on unwinding after a landing pad that didn't catch the exception (LLVM's resume
    /// instruction calls this). Doesn't return.
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "_Unwind_Resume")]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Resume(UnwindException* exception)
    {
        if (Supported)
        {
            UnwindContext frame;
            Capture(&frame);
            FrameState state;
            if (Load(&frame, &state) && Step(&frame, &state))
                UnwindToHandler(&frame, exception);
        }
        Environment.FailFast("_Unwind_Resume: unwinding failed");
    }

    /// <summary>
    /// The second phase, from the frame: runs each landing pad until the handler's frame's.
    /// Returns only if something goes wrong.
    /// </summary>
    private static UnwindReasonCode UnwindToHandler(UnwindContext* frame, UnwindException* exception)
    {
        FrameState state;
        while (true)
        {
            if (!Load(frame, &state))
                return UnwindReasonCode.FatalPhase2Error;
            bool isHandler = frame->Cfa == exception->Private2;
            if (frame->Personality != null)
            {
                var actions = UnwindActions.CleanupPhase | (isHandler ? UnwindActions.HandlerFrame : 0);
                var result = CallPersonality(frame, actions, exception);
                if (result == UnwindReasonCode.InstallContext)
                    Install(frame);
                if (result != UnwindReasonCode.ContinueUnwind)
                    return UnwindReasonCode.FatalPhase2Error;
            }
            // The first phase found a handler here, so the personality must have installed it.
            if (isHandler || !Step(frame, &state))
                return UnwindReasonCode.FatalPhase2Error;
        }
    }

    /// <summary>The state of the function calling this (never inlined), where this call is.</summary>
    private static void Capture(UnwindContext* context)
    {
        *context = default;
        ulong* registers = UnwindContext.RegistersOf(context);
        Context.Save(registers);
        context->IP = (nuint)registers[Registers.ReturnAddress];
    }

    /// <summary>
    /// Finds the unwind information of the frame's function, and works out its CFA. False if
    /// there's none: the end of the stack, or code csosc didn't compile.
    /// </summary>
    private static bool Load(UnwindContext* frame, FrameState* state)
    {
        // A return address is just past the call, maybe past the function's end (a call that
        // doesn't return can be its last instruction): the call itself is at the address before.
        // An interrupted frame's IP is the instruction itself.
        nuint pc = frame->IPIsExact ? frame->IP : frame->IP - 1;
        FrameInfo info;
        if (!EhFrame.Find(pc, &info))
            return false;
        frame->FunctionStart = info.FunctionStart;
        frame->IsSignalFrame = info.IsSignalFrame;
        frame->Lsda = info.Lsda;
        frame->Personality = info.Personality;
        frame->ReturnAddressRegister = Registers.Slot(info.ReturnAddressRegister);

        *state = default;
        if (!FrameState.Execute(state, info.CieInstructions, info.CieInstructionsEnd, info.FunctionStart, ~(nuint)0, &info))
            return false;
        state->Initial = state->Row;
        if (!FrameState.Execute(state, info.FdeInstructions, info.FdeInstructionsEnd, info.FunctionStart, pc, &info))
            return false;

        int cfaRegister = Registers.Slot(state->Row.CfaRegister);
        if (cfaRegister < 0 || frame->ReturnAddressRegister < 0)
            return false;
        frame->Cfa = (nuint)((nint)UnwindContext.RegistersOf(frame)[cfaRegister] + state->Row.CfaOffset);
        frame->ArgsSize = state->ArgsSize;
        return true;
    }

    /// <summary>Moves from the frame (once loaded) to its caller's. False at the end of the stack.</summary>
    private static bool Step(UnwindContext* frame, FrameState* state)
    {
        ulong* registers = UnwindContext.RegistersOf(frame);
        RegisterFile callerRegisters = frame->Registers;
        ulong* caller = (ulong*)&callerRegisters;
        Rule* rules = FrameState.RulesOf(&state->Row);
        nuint cfa = frame->Cfa;
        for (int i = 0; i < Registers.Count; i++)
        {
            switch (rules[i].Kind)
            {
                case RuleKind.Offset:
                    caller[i] = *(ulong*)((nint)cfa + rules[i].Value);
                    break;
                case RuleKind.ValueOffset:
                    caller[i] = (ulong)((nint)cfa + rules[i].Value);
                    break;
                case RuleKind.Register:
                    int source = Registers.Slot((int)rules[i].Value);
                    if (source < 0)
                        return false;
                    caller[i] = registers[source];
                    break;
                case RuleKind.Undefined:
                    // No return address: the stack ends here (entry.S says so for _start).
                    if (i == frame->ReturnAddressRegister)
                        return false;
                    caller[i] = 0;
                    break;
            }
        }
        // The caller's stack pointer is the CFA, unless the rules say otherwise (as an interrupt
        // entry's do: the interrupted code's is saved in the interrupt's frame).
        if (rules[Registers.StackPointer].Kind is RuleKind.SameValue or RuleKind.Undefined)
            caller[Registers.StackPointer] = cfa;
        nuint returnAddress = (nuint)caller[frame->ReturnAddressRegister];
        if (returnAddress == 0)
            return false;
        frame->Registers = callerRegisters;
        frame->IP = returnAddress;
        frame->IPIsExact = frame->IsSignalFrame;
        return true;
    }

    /// <summary>Continues in the frame, at the IP its personality routine set (its landing pad). Doesn't return.</summary>
    private static void Install(UnwindContext* frame)
    {
        ulong* registers = UnwindContext.RegistersOf(frame);
        registers[Registers.ReturnAddress] = frame->IP;
        Context.Resume(registers);
    }

    /// <summary>
    /// Walks the stack from the caller up, calling trace(context, argument) for each frame until
    /// it returns something other than NoReason (NormalStop is returned then) or the stack ends
    /// (EndOfStack). For backtraces.
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "_Unwind_Backtrace")]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static UnwindReasonCode Backtrace(delegate* unmanaged<UnwindContext*, void*, UnwindReasonCode> trace, void* argument)
    {
        if (!Supported)
            return UnwindReasonCode.FatalPhase1Error;
        UnwindContext frame;
        Capture(&frame);
        FrameState state;
        if (!Load(&frame, &state) || !Step(&frame, &state))
            return UnwindReasonCode.EndOfStack;
        while (Load(&frame, &state))
        {
            if (trace(&frame, argument) != UnwindReasonCode.NoReason)
                return UnwindReasonCode.NormalStop;
            if (!Step(&frame, &state))
                break;
        }
        return UnwindReasonCode.EndOfStack;
    }

    [UnmanagedCallersOnly(EntryPoint = "_Unwind_DeleteException")]
    private static void DeleteException(UnwindException* exception)
    {
        // csos's exceptions have no cleanup function (the GC frees them), and there are no others.
    }

    [UnmanagedCallersOnly(EntryPoint = "_Unwind_GetGR")]
    private static nuint GetGR(UnwindContext* context, int register) => (nuint)UnwindContext.RegistersOf(context)[CheckRegister(register)];

    [UnmanagedCallersOnly(EntryPoint = "_Unwind_SetGR")]
    private static void SetGR(UnwindContext* context, int register, nuint value) => UnwindContext.RegistersOf(context)[CheckRegister(register)] = value;

    [UnmanagedCallersOnly(EntryPoint = "_Unwind_GetIP")]
    private static nuint GetIP(UnwindContext* context) => context->IP;

    [UnmanagedCallersOnly(EntryPoint = "_Unwind_GetIPInfo")]
    private static nuint GetIPInfo(UnwindContext* context, int* ipBefore)
    {
        *ipBefore = context->IPIsExact ? 1 : 0;
        return context->IP;
    }

    /// <summary>Sets where the frame continues, popping the arguments pushed for its call, as its landing pad expects.</summary>
    [UnmanagedCallersOnly(EntryPoint = "_Unwind_SetIP")]
    private static void SetIP(UnwindContext* context, nuint ip)
    {
        context->IP = ip;
        UnwindContext.RegistersOf(context)[Registers.StackPointer] += context->ArgsSize;
        context->ArgsSize = 0;
    }

    [UnmanagedCallersOnly(EntryPoint = "_Unwind_GetLanguageSpecificData")]
    private static byte* GetLanguageSpecificData(UnwindContext* context) => context->Lsda;

    [UnmanagedCallersOnly(EntryPoint = "_Unwind_GetRegionStart")]
    private static nuint GetRegionStart(UnwindContext* context) => context->FunctionStart;

    [UnmanagedCallersOnly(EntryPoint = "_Unwind_GetCFA")]
    private static nuint GetCFA(UnwindContext* context) => context->Cfa;

    /// <summary>The slot of a register personality routines ask for by DWARF number.</summary>
    private static int CheckRegister(int register)
    {
        int slot = Registers.Slot(register);
        if (slot < 0)
            Environment.FailFast("_Unwind_GetGR or _Unwind_SetGR of a register the unwinder doesn't track");
        return slot;
    }
}
