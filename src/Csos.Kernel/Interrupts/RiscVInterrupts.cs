using Csos.Kernel.Threading;
using System;
using System.Collections.Generic;
using System.Threading;
using Csos.Hardware;
using Csos.Hardware.RiscV;
using Csos.Kernel.Memory;
using Csos.Kernel.Processors;
using Csos.Kernel.Traps;

namespace Csos.Kernel.Interrupts;

/// <summary>
/// A RISC-V hart's local interrupts: each cause an interrupt trap has is a pin. 1 is
/// the supervisor software interrupt, 5 the timer's, 9 the external one, which the PLIC raises.
/// Masking a pin clears its bit in sie (the boot hart's: another hart sets its own as it starts).
/// The software interrupt is acknowledged by clearing its bit in sip; the others' sources clear
/// them (the timer when it's set again, the PLIC when its interrupt completes).
/// </summary>
internal sealed class RiscVLocalInterrupts : IRiscVInterruptController
{
    public const int SoftwareCause = 1, TimerCause = 5, ExternalCause = 9;

    private readonly LocalPin[] _pins = new LocalPin[64];
    private readonly SpinLock _pinsLock = new("hart pins");

    private RiscVLocalInterrupts() { }

    /// <summary>The boot hart's, once Start has made it.</summary>
    public static RiscVLocalInterrupts Boot { get; private set; }

    /// <summary>Takes the boot hart's local interrupts: then interrupt traps go to it.</summary>
    public static RiscVLocalInterrupts Start()
    {
        Boot = new RiscVLocalInterrupts();
        TrapVectors.InterruptController = Boot;
        return Boot;
    }

    /// <summary>The pin of a cause, made the first time it's asked for.</summary>
    public IrqPin Pin(int cause)
    {
        // A handler only reads the slot, which it sees empty or filled; creating pins takes the lock.
        using var _ = _pinsLock.Lock();
        return _pins[cause] ??= new LocalPin(cause);
    }

    public void HandleInterrupt(int cause) => _pins[cause]?.Raise();

    private sealed class LocalPin(int cause) : IrqPin($"hart:{cause}")
    {
        // Each hart's own.
        protected override bool IsRoutable => false;

        protected override void Program(TriggerMode trigger, Polarity polarity) { }
        protected override void Mask() => Supervisor.DisableInterrupts(1UL << cause);
        protected override void Unmask() => Supervisor.EnableInterrupts(1UL << cause);
        protected override void EndOfInterrupt()
        {
            if (cause == SoftwareCause)
                Supervisor.ClearPending(1UL << SoftwareCause);
        }
    }
}

/// <summary>
/// A PLIC, RISC-V's platform-level interrupt controller: devices' interrupts (its sources, from
/// 1) go through it to a hart's context, which raises the hart's external interrupt. Each hart
/// takes its own S-mode context's: its driver is subscribed to the external interrupt, and claims
/// each source pending in the context of the hart it's on, raising the source's pin; the pin's
/// end of interrupt completes it there.
/// </summary>
internal sealed unsafe class Plic
{
    // Its registers: a priority for each source (0: never), each context's enable bits (0x80
    // bytes apart), and each context's threshold and claim register (0x1000 bytes apart).
    private const int PriorityBase = 0x0, EnableBase = 0x2000, EnableStride = 0x80;
    private const int ContextBase = 0x200000, ContextStride = 0x1000, Threshold = 0x0, Claim = 0x4;

    private readonly byte* _registers;
    // Each hart's S-mode context, by hart ID.
    private readonly Dictionary<ulong, int> _contexts;
    private readonly int _bootContext;
    private readonly uint _sources;
    private readonly PlicPin[] _pins;
    private readonly SpinLock _pinsLock = new("plic pins");
    // Guards the enable registers, each with 32 sources' bits, which pins on different harts may change at once.
    private readonly SpinLock _enableLock = new("plic enables");

    // The context of the hart running this: where it claims, and completes.
    [ProcessorStatic] private static int s_context;

    private Plic(byte* registers, Dictionary<ulong, int> contexts, int bootContext, uint sources)
    {
        _registers = registers;
        _contexts = contexts;
        _bootContext = bootContext;
        _sources = sources;
        _pins = new PlicPin[sources + 1];
    }

    /// <summary>The machine's PLIC, once <see cref="Start"/> has started it; null until then, if there's none, and on other architectures.</summary>
    public static Plic Current { get; private set; }

    /// <summary>
    /// Starts the PLIC whose registers are here, with its sources and each hart's S-mode context
    /// (by hart ID), which raises the hart's external interrupt: every source masked until a
    /// driver configures and subscribes to its pin. Then the boot hart takes its context's interrupts.
    /// </summary>
    public static Plic Start(ulong address, ulong size, Dictionary<ulong, int> contexts, ulong bootHartId, uint sources, RiscVLocalInterrupts hart)
    {
        var plic = new Plic((byte*)KernelAddressSpace.MapPhysical(address, size, CacheMode.Uncached), contexts, contexts[bootHartId], sources);
        for (uint source = 1; source <= sources; source++)
        {
            foreach (int context in contexts.Values)
                plic.SetEnabled(source, context, false);
            plic.Write(PriorityBase + (int)source * 4, 0);
        }
        plic.TakeContext(plic._bootContext);
        Current = plic;

        var external = hart.Pin(RiscVLocalInterrupts.ExternalCause);
        external.Configure(new IrqConfiguration(TriggerMode.Level, Polarity.High));
        external.Subscribe("plic", plic.ClaimAll);
        Log.WriteLine($"csos: interrupts: PLIC with {sources} sources, {contexts.Count} harts' contexts, the boot hart's {plic._bootContext}");
        return plic;
    }

    /// <summary>On another hart, as it starts: has it take its context's interrupts. It mustn't allocate.</summary>
    public void InitializeProcessor()
    {
        if (!_contexts.TryGetValue(Processor.Current.HardwareId, out int context))
        {
            Log.WriteLine("csos: plic: no S-mode context for this hart, so it takes no devices' interrupts");
            return;
        }
        TakeContext(context);
        Supervisor.EnableInterrupts(1UL << RiscVLocalInterrupts.ExternalCause);
    }

    /// <summary>Has the hart running this claim from the context, which lets every source's interrupts through.</summary>
    private void TakeContext(int context)
    {
        s_context = context;
        Write(ContextBase + context * ContextStride + Threshold, 0);
    }

    /// <summary>The source's pin (1 to the number of sources), made the first time it's asked for. Its sources are level-triggered.</summary>
    public IrqPin Pin(uint source)
    {
        if (source == 0 || source > _sources)
            throw new ArgumentOutOfRangeException(nameof(source), $"the PLIC has sources 1 to {_sources}");
        using var _ = _pinsLock.Lock();
        return _pins[source] ??= new PlicPin(this, source);
    }

    /// <summary>In the external interrupt: claims each source pending in this hart's context, and raises its pin (whose end of interrupt completes it).</summary>
    private IrqResult ClaimAll()
    {
        int claim = ContextBase + s_context * ContextStride + Claim;
        bool any = false;
        uint source;
        while ((source = Read(claim)) != 0)
        {
            any = true;
            var pin = source <= _sources ? _pins[source] : null;
            if (pin != null)
                pin.Raise();
            else
                Write(claim, source);
        }
        return any ? IrqResult.Handled : IrqResult.NotMine;
    }

    /// <summary>
    /// Enables or disables the source in the context. Then the context's threshold is written
    /// again, unchanged: some PLICs (QEMU's) only work out whether to interrupt the hart again
    /// when a source changes or a threshold, claim or completion is written, not when an enable
    /// bit is, so a source enabled while it's pending would otherwise wait for something else.
    /// </summary>
    private void SetEnabled(uint source, int context, bool enabled)
    {
        int register = EnableBase + context * EnableStride + (int)(source / 32) * 4;
        uint bit = 1u << (int)(source % 32);
        using var _ = _enableLock.LockDisablingInterrupts();
        uint value = Read(register);
        Write(register, enabled ? value | bit : value & ~bit);
        Write(ContextBase + context * ContextStride + Threshold, Read(ContextBase + context * ContextStride + Threshold));
    }

    private uint Read(int offset) => Volatile.Read(ref *(uint*)(_registers + offset));
    private void Write(int offset, uint value) => Volatile.Write(ref *(uint*)(_registers + offset), value);

    /// <summary>A source: enabled, while it's unmasked, in the context of the hart it goes to (its target).</summary>
    private sealed class PlicPin(Plic plic, uint source) : IrqPin($"plic:{source}")
    {
        private int _context = plic._bootContext;

        protected override void Program(TriggerMode trigger, Polarity polarity) =>
            plic.Write(PriorityBase + (int)source * 4, 1);

        protected override void Route(Processor target) =>
            _context = plic._contexts.TryGetValue(target.HardwareId, out int context) ? context
                : throw new InvalidOperationException($"the PLIC has no S-mode context for {target}");

        protected override void Mask() => plic.SetEnabled(source, _context, false);
        protected override void Unmask() => plic.SetEnabled(source, _context, true);

        /// <summary>
        /// Completes it, in the context of the hart that claimed it (this one). The PLIC ignores
        /// a completion of a source that isn't enabled in the context, so one masked while it was
        /// being handled (say, for running away) is enabled there for the completion, or its
        /// gateway would never forward it again.
        /// </summary>
        protected override void EndOfInterrupt()
        {
            int context = s_context;
            bool enabled = !IsMasked && _context == context;
            if (!enabled)
                plic.SetEnabled(source, context, true);
            plic.Write(ContextBase + context * ContextStride + Claim, source);
            if (!enabled)
                plic.SetEnabled(source, context, false);
        }
    }
}
