using System.Threading;
using Csos.Hardware;
using Csos.Runtime;

namespace Csos.Kernel.Processors;

/// <summary>
/// Stopping the other processors while one collects garbage, so none changes what the collector
/// is looking at: the collector asks each to stop (with an inter-processor interrupt), and waits
/// until it has. Each stops where it is, its registers saved on its stack, and records where its
/// stack is, so the scan sees everything its running thread holds; then spins until the collection
/// is over, and says it's going on.
/// </summary>
/// <remarks>
/// A processor spinning for a spin lock with interrupts disabled can't take the interrupt, and
/// the lock may be one the collector holds (the heap's): so spinning stops too, when asked
/// (<see cref="StopIfAsked"/>). A processor that can't be interrupted (without inter-processor
/// interrupts) only ever runs its idle thread, which refers to nothing, so isn't stopped.
/// </remarks>
internal static unsafe class CollectionPause
{
    // Whether a collection wants the other processors stopped.
    private static bool s_stopping;

    // Each processor's: whether it's stopped, and where its stack was when it did.
    [ProcessorStatic] private static bool s_stopped;
    [ProcessorStatic] private static nuint s_stoppedAt;

    /// <summary>How long the collector waits for a processor to stop (or go on) before giving up on the kernel: spins, not ticks (its interrupts are off).</summary>
    private const long WaitLimit = 2_000_000_000;

    /// <summary>Has the collector stop the other processors while it collects.</summary>
    public static void Initialize() => GC.SetCollectionHooks(&StopOthers, &ResumeOthers);

    /// <summary>Where the processor's stack was when it stopped for the collection going on (null if it didn't: it can't be interrupted).</summary>
    public static byte* StoppedAt(Processor processor) =>
        Volatile.Read(ref ProcessorStatics.On(processor.Block, ref s_stopped)) ? (byte*)ProcessorStatics.On(processor.Block, ref s_stoppedAt) : null;

    /// <summary>On a processor spinning (for a lock, say), or interrupted to stop: stops, if a collection wants it to.</summary>
    public static void StopIfAsked()
    {
        if (Volatile.Read(ref s_stopping))
            GC.WithRegistersSaved(&Stop);
    }

    private static void Stop()
    {
        // The registers are saved above here: this frame's local is below everything to scan.
        byte here = 0;
        s_stoppedAt = (nuint)(&here);
        Volatile.Write(ref s_stopped, true);
        while (Volatile.Read(ref s_stopping))
            Cpu.Pause();
        Volatile.Write(ref s_stopped, false);
        GC.KeepAlive(null);
    }

    private static void StopOthers()
    {
        if (!InterProcessorInterrupts.Available)
            return;
        Volatile.Write(ref s_stopping, true);
        var current = Processor.Current;
        // By index: enumerating the list would allocate, which a collection can't.
        var all = Processor.All;
        for (int i = 0; i < all.Count; i++)
        {
            if (all[i] != current && all[i].IsStarted)
                InterProcessorInterrupts.Send(all[i], ProcessorRequest.Stop);
        }
        for (int i = 0; i < all.Count; i++)
        {
            if (all[i] != current && all[i].IsStarted)
                WaitFor(all[i], stopped: true);
        }
    }

    private static void ResumeOthers()
    {
        if (!InterProcessorInterrupts.Available)
            return;
        Volatile.Write(ref s_stopping, false);
        // Each says it's going on: otherwise the next collection could take it for stopped already.
        var current = Processor.Current;
        var all = Processor.All;
        for (int i = 0; i < all.Count; i++)
        {
            if (all[i] != current && all[i].IsStarted)
                WaitFor(all[i], stopped: false);
        }
    }

    private static void WaitFor(Processor processor, bool stopped)
    {
        for (long i = 0; i < WaitLimit; i++)
        {
            if (Volatile.Read(ref ProcessorStatics.On(processor.Block, ref s_stopped)) == stopped)
                return;
            Cpu.Pause();
        }
        // Mid-collection: nothing may allocate, a message neither.
        Log.Write("csos: panic: processors: processor ");
        Log.WriteDecimal((ulong)processor.Id);
        Log.Write(stopped ? " didn't stop for a collection\n" : " didn't go on after a collection\n");
        Panic.Stop();
    }
}
