using System;
using System.Collections.Generic;
using Csos.Fdt;
using Csos.Hardware;
using Csos.Kernel.Boot;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Startup;
using static Csos.Hardware.Architecture;

namespace Csos.Kernel.Fdt;

/// <summary>
/// Starts the interrupt controllers the device tree describes, and has each translate the
/// interrupt specifiers that go to its node, as its binding says: on AArch64, a GICv3
/// (arm,gic-v3); on RISC-V, the boot hart's local interrupts (riscv,cpu-intc, under its cpu
/// node) and the PLIC behind them (sifive,plic-1.0.0, riscv,plic0).
/// </summary>
internal static class FdtInterruptControllers
{
    /// <summary>
    /// Starts the boot processor's interrupt controllers, as the device tree describes them: on
    /// AArch64 the GICv3, which there must be; on RISC-V its local interrupts, and the PLIC if
    /// there's one.
    /// </summary>
    [StartupTask(AArch64, RiscV64), Requires<HeapReady>, Requires<BootProcessorReady>, Requires<DeviceTreeLoaded>, Provides<InterruptControllersReady>]
    public static void Start()
    {
        if (FdtDevices.Tree == null)
            Panic.Halt("interrupts: there's no device tree to say where the interrupt controllers are");
        if (Arch.IsRiscV64)
        {
            if (StartRiscV(FdtDevices.Tree, Limine.RiscVBootHartId) == null)
                Log.WriteLine("csos: interrupts: no PLIC, so devices' interrupts won't come");
        }
        else if (StartGic(FdtDevices.Tree) == null)
        {
            Panic.Halt("interrupts: no GICv3 in the device tree");
        }
    }

    /// <summary>Starts the GICv3; null if there's none.</summary>
    public static GicV3 StartGic(FlattenedDeviceTree tree)
    {
        var node = Find(tree, "arm,gic-v3");
        if (node == null)
            return null;
        // reg: the distributor, then each region of redistributors.
        var registers = node.Registers;
        if (registers.Length < 2)
            Panic.Halt("gic: no redistributors in the device tree");
        var redistributors = new (ulong Address, ulong Size)[registers.Length - 1];
        for (int i = 1; i < registers.Length; i++)
            redistributors[i - 1] = (registers[i].Address, registers[i].Size);
        var gic = GicV3.Start(registers[0].Address, registers[0].Size, redistributors);
        FdtDevices.RegisterInterruptController(node, new Gic(gic));
        return gic;
    }

    /// <summary>
    /// Starts the boot hart's local interrupts, its cpu node's (the one in /cpus whose reg is the
    /// hart's ID) riscv,cpu-intc; and the PLIC, if there's one, with each hart's S-mode context:
    /// the entry of the PLIC's interrupts-extended that goes to the hart's external interrupt.
    /// Null if there's no PLIC.
    /// </summary>
    public static Plic StartRiscV(FlattenedDeviceTree tree, ulong hartId)
    {
        var intc = FindHartInterrupts(tree, hartId);
        var hart = RiscVLocalInterrupts.Start();
        FdtDevices.RegisterInterruptController(intc, new CpuIntc(hart));

        var node = Find(tree, "sifive,plic-1.0.0") ?? Find(tree, "riscv,plic0");
        if (node == null)
            return null;
        // Its interrupts-extended: each context's hart and cause. Those to a hart's external
        // interrupt are its S-mode contexts.
        var specifiers = FdtInterrupts.Of(node);
        var contexts = new Dictionary<ulong, int>();
        for (int i = 0; i < specifiers.Length; i++)
        {
            var controller = specifiers[i].Controller;
            if (controller != null && controller.IsCompatible("riscv,cpu-intc") && specifiers[i].Specifier[0] == RiscVLocalInterrupts.ExternalCause
                && controller.Parent?.Property("reg")?.AsCells() is { Length: > 0 } reg)
                contexts[reg[reg.Length - 1]] = i;
        }
        if (!contexts.ContainsKey(hartId))
            Panic.Halt("plic: none of its contexts is the boot hart's S-mode one");
        var registers = node.Registers;
        uint sources = node.Property("riscv,ndev")?.AsU32() ?? 0;
        var plic = Plic.Start(registers[0].Address, registers[0].Size, contexts, hartId, sources, hart);
        FdtDevices.RegisterInterruptController(node, new PlicSpecifiers(plic));
        return plic;
    }

    private static FdtNode FindHartInterrupts(FlattenedDeviceTree tree, ulong hartId)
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
                if (child.IsCompatible("riscv,cpu-intc"))
                    return child;
            }
        }
        Panic.Halt("interrupts: no riscv,cpu-intc for the boot hart in the device tree");
        return null;
    }

    /// <summary>The first enabled node compatible with the ID; null if there's none.</summary>
    private static FdtNode Find(FlattenedDeviceTree tree, string compatible)
    {
        foreach (var node in tree.AllNodes())
        {
            if (node.IsCompatible(compatible) && node.IsEnabled)
                return node;
        }
        return null;
    }

    private sealed class Gic(GicV3 gic) : IFdtInterruptController
    {
        /// <summary>
        /// A device tree interrupt specifier for the GIC (its binding's): the kind (0: SPI, 1: PPI),
        /// the number among them, and the trigger in the flags' low 4 bits (1: rising edge, 2: falling
        /// edge, 4: high level, 8: low level).
        /// </summary>
        public (IrqPin Pin, IrqConfiguration Configuration) Translate(uint[] specifier)
        {
            if (specifier.Length < 3)
                throw new ArgumentException($"a GIC interrupt specifier has 3 cells or more, not {specifier.Length}");
            uint intid = specifier[0] switch
            {
                0 => 32 + specifier[1],
                1 => 16 + specifier[1],
                _ => throw new ArgumentException($"GIC interrupts of kind {specifier[0]} (extended SPIs or PPIs) aren't supported"),
            };
            var configuration = (specifier[2] & 0xF) switch
            {
                1 => new IrqConfiguration(TriggerMode.Edge, Polarity.High),
                2 => new IrqConfiguration(TriggerMode.Edge, Polarity.Low),
                8 => new IrqConfiguration(TriggerMode.Level, Polarity.Low),
                _ => new IrqConfiguration(TriggerMode.Level, Polarity.High),
            };
            return (gic.Pin(intid), configuration);
        }
    }

    private sealed class CpuIntc(RiscVLocalInterrupts hart) : IFdtInterruptController
    {
        /// <summary>
        /// A specifier for a riscv,cpu-intc: the cause. Its sources are level-triggered: they stay
        /// pending until cleared. One that's all ones is none: OpenSBI marks the M-mode contexts it
        /// keeps (a PLIC's and a CLINT's causes 11, 3 and 7) so, and they have no pin.
        /// </summary>
        public (IrqPin Pin, IrqConfiguration Configuration) Translate(uint[] specifier)
        {
            if (specifier.Length != 1)
                throw new ArgumentException("a riscv,cpu-intc interrupt specifier is one cell: the cause");
            var configuration = new IrqConfiguration(TriggerMode.Level, Polarity.High);
            return specifier[0] < 64 ? (hart.Pin((int)specifier[0]), configuration) : (null, configuration);
        }
    }

    private sealed class PlicSpecifiers(Plic plic) : IFdtInterruptController
    {
        /// <summary>A specifier for the PLIC: the source. Its sources are level-triggered (how a source really signals is its gateway's to know).</summary>
        public (IrqPin Pin, IrqConfiguration Configuration) Translate(uint[] specifier)
        {
            if (specifier.Length != 1)
                throw new ArgumentException("a PLIC interrupt specifier is one cell: a source");
            return (plic.Pin(specifier[0]), new IrqConfiguration(TriggerMode.Level, Polarity.High));
        }
    }
}
