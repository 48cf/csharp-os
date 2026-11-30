using System.Threading;
using Csos.Fdt;
using Csos.Hardware.RiscV;
using Csos.Kernel.Devices;
using Csos.Kernel.Drivers;
using Csos.Kernel.Fdt;
using Csos.Kernel.Memory;

namespace Csos.Kernel.Interrupts;

/// <summary>
/// A RISC-V hart's local interrupts (the device tree's riscv,cpu-intc, under its cpu node): each
/// cause an interrupt trap has is a pin (the device tree's specifier for one is the cause). 1 is
/// the supervisor software interrupt, 5 the timer's, 9 the external one, which the PLIC raises.
/// Masking a pin clears its bit in sie; a cause has nothing to acknowledge (its source clears it:
/// the timer when it's set again, the PLIC when its interrupt completes).
/// </summary>
internal sealed class RiscVLocalInterrupts : IRiscVInterruptController, IFdtInterruptController
{
    public const int TimerCause = 5, ExternalCause = 9;

    private readonly LocalPin[] _pins = new LocalPin[64];

    private RiscVLocalInterrupts(FdtNode node) => Node = node;

    /// <summary>The boot hart's, once Start has found it.</summary>
    public static RiscVLocalInterrupts Boot { get; private set; }

    public FdtNode Node { get; }

    /// <summary>
    /// Takes the boot hart's local interrupts: its cpu node's (the one in /cpus whose reg is the
    /// hart's ID) riscv,cpu-intc. Then interrupt traps go to it, and so do the device tree's
    /// interrupts that go to it.
    /// </summary>
    public static RiscVLocalInterrupts Start(FlattenedDeviceTree tree, ulong hartId)
    {
        var cpus = tree.Root.Child("cpus");
        if (cpus == null)
            Panic.Halt("interrupts: no /cpus in the device tree");
        foreach (var cpu in cpus.Children)
        {
            var reg = cpu.Property("reg")?.AsCells();
            if (reg == null || reg[reg.Length - 1] != hartId)
                continue;
            foreach (var child in cpu.Children)
            {
                if (!child.IsCompatible("riscv,cpu-intc"))
                    continue;
                Boot = new RiscVLocalInterrupts(child);
                FdtDevices.RegisterInterruptController(child, Boot);
                TrapVectors.InterruptController = Boot;
                return Boot;
            }
        }
        Panic.Halt("interrupts: no riscv,cpu-intc for the boot hart in the device tree");
        return null;
    }

    /// <summary>The pin of a cause, made the first time it's asked for.</summary>
    public IrqPin Pin(int cause)
    {
        using var _ = InterruptState.Disable();
        return _pins[cause] ??= new LocalPin(cause);
    }

    /// <summary>
    /// A specifier for a riscv,cpu-intc: the cause. Its sources are level-triggered: they stay
    /// pending until cleared. One that's all ones is none: OpenSBI marks the M-mode contexts it
    /// keeps (a PLIC's and a CLINT's causes 11, 3 and 7) so, and they have no pin.
    /// </summary>
    public (IrqPin Pin, IrqConfiguration Configuration) Translate(uint[] specifier)
    {
        if (specifier.Length != 1)
            throw new System.ArgumentException("a riscv,cpu-intc interrupt specifier is one cell: the cause");
        var configuration = new IrqConfiguration(TriggerMode.Level, Polarity.High);
        return specifier[0] < 64 ? (Pin((int)specifier[0]), configuration) : (null, configuration);
    }

    public void HandleInterrupt(int cause) => _pins[cause]?.Raise();

    private sealed class LocalPin(int cause) : IrqPin($"hart:{cause}")
    {
        protected override void Program(TriggerMode trigger, Polarity polarity) { }
        protected override void Mask() => Supervisor.DisableInterrupts(1UL << cause);
        protected override void Unmask() => Supervisor.EnableInterrupts(1UL << cause);
        protected override void EndOfInterrupt() { }
    }
}

/// <summary>
/// A PLIC, RISC-V's platform-level interrupt controller (sifive,plic-1.0.0, riscv,plic0): devices'
/// interrupts (sources 1 to riscv,ndev) go through it to a hart's context, which raises the hart's
/// external interrupt. Its driver is subscribed to that, and claims each source pending, raising
/// its pin; the pin's end of interrupt completes it. The boot hart's S-mode context is the entry
/// of the PLIC's interrupts-extended that goes to the hart's external interrupt (cause 9).
/// </summary>
internal sealed unsafe class Plic : IFdtInterruptController
{
    // Its registers: a priority for each source (0: never), each context's enable bits (0x80
    // bytes apart), and each context's threshold and claim register (0x1000 bytes apart).
    private const int PriorityBase = 0x0, EnableBase = 0x2000, EnableStride = 0x80;
    private const int ContextBase = 0x200000, ContextStride = 0x1000, Threshold = 0x0, Claim = 0x4;

    private readonly byte* _registers;
    private readonly int _context;
    private readonly uint _sources;
    private readonly PlicPin[] _pins;

    private Plic(byte* registers, int context, uint sources)
    {
        _registers = registers;
        _context = context;
        _sources = sources;
        _pins = new PlicPin[sources + 1];
    }

    /// <summary>
    /// Starts the device tree's PLIC, if there's one, for the boot hart's S-mode context: every
    /// source masked until a driver configures and subscribes to its pin. Null if there's none.
    /// </summary>
    public static Plic Start(FlattenedDeviceTree tree, RiscVLocalInterrupts hart)
    {
        FdtNode node = null;
        foreach (var candidate in tree.AllNodes())
        {
            if ((candidate.IsCompatible("sifive,plic-1.0.0") || candidate.IsCompatible("riscv,plic0")) && candidate.IsEnabled)
            {
                node = candidate;
                break;
            }
        }
        if (node == null)
            return null;
        var contexts = FdtInterrupts.Of(node);
        int context = -1;
        for (int i = 0; i < contexts.Length && context < 0; i++)
        {
            if (contexts[i].Controller == hart.Node && contexts[i].Specifier[0] == RiscVLocalInterrupts.ExternalCause)
                context = i;
        }
        if (context < 0)
            Panic.Halt("plic: none of its contexts is the boot hart's S-mode one");
        var registers = node.Registers;
        uint sources = node.Property("riscv,ndev")?.AsU32() ?? 0;
        var plic = new Plic((byte*)KernelAddressSpace.MapPhysical(registers[0].Address, registers[0].Size, CacheMode.Uncached), context, sources);
        for (uint source = 1; source <= sources; source++)
        {
            plic.SetEnabled(source, false);
            plic.Write(PriorityBase + (int)source * 4, 0);
        }
        plic.Write(ContextBase + context * ContextStride + Threshold, 0);
        FdtDevices.RegisterInterruptController(node, plic);

        var external = hart.Pin(RiscVLocalInterrupts.ExternalCause);
        external.Configure(new IrqConfiguration(TriggerMode.Level, Polarity.High));
        external.Subscribe("plic", plic.ClaimAll);
        Serial.WriteLine($"csos: interrupts: PLIC with {sources} sources, context {context}");
        return plic;
    }

    /// <summary>A specifier for the PLIC: the source. How it signals is the source's gateway's to know.</summary>
    public (IrqPin Pin, IrqConfiguration Configuration) Translate(uint[] specifier)
    {
        if (specifier.Length != 1 || specifier[0] == 0 || specifier[0] > _sources)
            throw new System.ArgumentException($"a PLIC interrupt specifier is one cell: a source, 1 to {_sources}");
        uint source = specifier[0];
        using var _ = InterruptState.Disable();
        return (_pins[source] ??= new PlicPin(this, source), new IrqConfiguration(TriggerMode.Level, Polarity.High));
    }

    /// <summary>In the external interrupt: claims each source pending, and raises its pin (whose end of interrupt completes it).</summary>
    private IrqResult ClaimAll()
    {
        int claim = ContextBase + _context * ContextStride + Claim;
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

    private void SetEnabled(uint source, bool enabled)
    {
        int register = EnableBase + _context * EnableStride + (int)(source / 32) * 4;
        uint bit = 1u << (int)(source % 32);
        uint value = Read(register);
        Write(register, enabled ? value | bit : value & ~bit);
    }

    private uint Read(int offset) => Volatile.Read(ref *(uint*)(_registers + offset));
    private void Write(int offset, uint value) => Volatile.Write(ref *(uint*)(_registers + offset), value);

    private sealed class PlicPin(Plic plic, uint source) : IrqPin($"plic:{source}")
    {
        protected override void Program(TriggerMode trigger, Polarity polarity) =>
            plic.Write(PriorityBase + (int)source * 4, 1);

        protected override void Mask() => plic.SetEnabled(source, false);
        protected override void Unmask() => plic.SetEnabled(source, true);

        protected override void EndOfInterrupt() => plic.Write(ContextBase + plic._context * ContextStride + Claim, source);
    }
}
