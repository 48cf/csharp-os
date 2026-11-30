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

/// <summary>Whether the processor takes interrupts, on any architecture (IRQs and FIQs alike, on AArch64).</summary>
internal static class InterruptState
{
    /// <summary>
    /// Makes disabling interrupts the heap's lock: no interrupt handler, nor another thread, may
    /// see the heap mid-allocation or mid-collection.
    /// </summary>
    public static unsafe void Initialize() => Heap.SetLock(&DisableReturningState, &Restore);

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
