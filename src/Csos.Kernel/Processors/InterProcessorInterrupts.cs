using System;
using System.Threading;
using Csos.Hardware;
using Csos.Hardware.RiscV;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Startup;
using Csos.Kernel.Threading;
using Csos.Kernel.Traps;
using Csos.Runtime;

namespace Csos.Kernel.Processors;

/// <summary>What one processor asks another for, with an inter-processor interrupt.</summary>
[Flags]
internal enum ProcessorRequest
{
    None = 0,
    /// <summary>Answer, to show it can be interrupted (a check at boot).</summary>
    Ping = 1,
    /// <summary>Stop until the collection going on is over (CollectionPause).</summary>
    Stop = 2,
    /// <summary>Look for a thread to run: one's ready, and it's idle.</summary>
    Reschedule = 4,
    /// <summary>Set its timer again: it's the timekeeper, and what it keeps time for came sooner.</summary>
    Timer = 8,
}

/// <summary>
/// Interrupting another processor, to ask it for something: the requests go in its processor
/// statics (atomically, so they add up), then an interrupt makes it look: a local APIC's IPI on
/// x86-64, an SGI on AArch64, the SBI's IPI on RISC-V.
/// </summary>
internal static unsafe class InterProcessorInterrupts
{
    /// <summary>The x86-64 vector, and the AArch64 SGI, it interrupts on.</summary>
    private const int Vector = 0xF0;
    private const uint Sgi = 0;

    [ProcessorStatic] private static int s_requests;
    [ProcessorStatic] private static int s_pings;

    /// <summary>
    /// On the boot processor, once its interrupt controller is up: has its interrupt (and each
    /// other processor's, enabled as it starts) come here.
    /// </summary>
    [StartupTask, Requires<InterruptControllersReady>, Provides<InterProcessorInterruptsReady>]
    public static void Initialize()
    {
        if (Arch.IsX86_64)
        {
            Idt.Register(Vector, frame =>
            {
                Lapic.EndOfInterrupt();
                Handle();
            });
        }
        else
        {
            var pin = Arch.IsAArch64 ? GicV3.Current.Pin(Sgi) : RiscVLocalInterrupts.Boot.Pin(RiscVLocalInterrupts.SoftwareCause);
            var configuration = new IrqConfiguration(Arch.IsAArch64 ? TriggerMode.Edge : TriggerMode.Level, Polarity.High);
            pin.Configure(configuration);
            pin.Subscribe("inter-processor interrupt", () =>
            {
                Handle();
                return IrqResult.Handled;
            });
        }
    }

    /// <summary>On another processor, as it starts: lets it be interrupted (the AArch64 GIC's start enables its SGI).</summary>
    public static void InitializeProcessor()
    {
        if (Arch.IsRiscV64)
            Supervisor.EnableInterrupts(1UL << RiscVLocalInterrupts.SoftwareCause);
    }

    /// <summary>Asks the processor for what the request says, interrupting it. Safe anywhere, an interrupt handler too.</summary>
    public static void Send(Processor target, ProcessorRequest request)
    {
        Interlocked.Or(ref ProcessorStatics.On(target.Block, ref s_requests), (int)request);
        if (Arch.IsX86_64)
            Lapic.SendInterrupt((uint)target.HardwareId, Vector);
        else if (Arch.IsAArch64)
            GicV3.SendSgi(target.HardwareId, Sgi);
        else
            Supervisor.SendIpi(1, target.HardwareId);
    }

    /// <summary>How many pings the processor has answered.</summary>
    public static int PingsAnswered(Processor processor) => Volatile.Read(ref ProcessorStatics.On(processor.Block, ref s_pings));

    /// <summary>In the interrupt, on the processor interrupted: does what it was asked (all of it, however many times it was asked).</summary>
    private static void Handle()
    {
        var requests = (ProcessorRequest)Interlocked.Exchange(ref s_requests, 0);
        if ((requests & ProcessorRequest.Ping) != 0)
            Interlocked.Increment(ref s_pings);
        if ((requests & ProcessorRequest.Stop) != 0)
            CollectionPause.StopIfAsked();
        if ((requests & ProcessorRequest.Reschedule) != 0)
            Scheduler.RequestReschedule();
        if ((requests & ProcessorRequest.Timer) != 0)
            Scheduler.ResetTimer();
    }
}
