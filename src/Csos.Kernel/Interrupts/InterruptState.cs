using Csos.Hardware;
using Csos.Runtime;

namespace Csos.Kernel.Interrupts;

/// <summary>From InterruptState.Disable: disposing it enables interrupts again if they were before.</summary>
internal readonly ref struct InterruptsDisabled
{
    private readonly bool _wereEnabled;

    internal InterruptsDisabled(bool wereEnabled) => _wereEnabled = wereEnabled;

    public void Dispose() => InterruptState.Restore(_wereEnabled);
}

/// <summary>From InterruptState.EnterHandler: disposing it says the handler's done.</summary>
internal readonly ref struct HandlerScope
{
    public void Dispose() => InterruptState.LeaveHandler();
}

/// <summary>
/// Whether the processor takes interrupts, on any architecture (IRQs and FIQs alike, on AArch64);
/// and whether it's handling one.
/// </summary>
internal static unsafe class InterruptState
{
    // How deep in interrupt handlers this processor is (each processor's: one handling an
    // interrupt mustn't keep the others from allocating).
    [ProcessorStatic] private static int s_handlers;

    /// <summary>Whether this processor is in an interrupt (or exception) handler.</summary>
    public static bool InHandler => s_handlers > 0;

    /// <summary>
    /// Has the heap refuse to allocate on a processor in an interrupt handler, which may have
    /// interrupted an allocation there: once the heap's up.
    /// </summary>
    public static void Initialize() => Heap.SetAllocationCheck(&MayAllocate);

    private static bool MayAllocate() => s_handlers == 0;

    /// <summary>
    /// For the traps' dispatch: this processor is in a handler until the guard is disposed. With
    /// interrupts disabled (as a handler runs), so the count stays this processor's.
    /// </summary>
    public static HandlerScope EnterHandler()
    {
        s_handlers++;
        return default;
    }

    internal static void LeaveHandler() => s_handlers--;

    /// <summary>
    /// Disables interrupts until the guard is disposed, then enables them again if they were
    /// before: <c>using (InterruptState.Disable()) { ... }</c>. A ref struct, so it can't be held
    /// across an await.
    /// </summary>
    public static InterruptsDisabled Disable() => new(DisableReturningState());

    /// <summary>Disables interrupts; returns whether they were enabled, for Restore.</summary>
    private static bool DisableReturningState()
    {
        bool enabled = Cpu.InterruptsEnabled;
        Cpu.DisableInterrupts();
        return enabled;
    }

    /// <summary>Enables interrupts again if they were before they were disabled.</summary>
    public static void Restore(bool enabled)
    {
        if (enabled)
            Cpu.EnableInterrupts();
    }
}
