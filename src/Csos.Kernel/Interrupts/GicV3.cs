using Csos.Kernel.Threading;
using System;
using System.Threading;
using Csos.Hardware;
using Csos.Hardware.Arm64;
using Csos.Kernel.Memory;
using Csos.Kernel.Processors;
using Csos.Kernel.Traps;

namespace Csos.Kernel.Interrupts;

/// <summary>
/// A GICv3, the interrupt controller AArch64 machines have (QEMU's virt among them): its
/// distributor, which SPIs (shared peripheral interrupts, INTIDs 32 to 1019) go through; this
/// processor's redistributor, which has its SGIs and PPIs (private to it: 0 to 15 and 16 to 31,
/// the timers' among them); and its CPU interface, the ICC_* system registers. Each INTID the
/// kernel uses is an <see cref="IrqPin"/>.
/// </summary>
/// <remarks>
/// Interrupts are Group 1, which are IRQs. With a single security state (no secure firmware, as
/// on QEMU's virt), Group 0 ones would be FIQs, acknowledged through their own registers: the
/// FIQ path takes those, though nothing is put in Group 0 yet. Every interrupt has the same
/// priority, and each SPI goes to its pin's target processor.
/// </remarks>
internal sealed unsafe class GicV3 : IArmInterruptController
{
    // Distributor registers.
    private const int DistributorControl = 0x0, DistributorType = 0x4;
    private const int GroupRegisters = 0x80, SetEnableRegisters = 0x100, ClearEnableRegisters = 0x180;
    private const int ClearPendingRegisters = 0x280, PriorityRegisters = 0x400, ConfigurationRegisters = 0xC00;
    private const int RouteRegisters = 0x6000;
    // GICD_CTLR: groups enabled (with one security state, Group 0 and Group 1; with two, as
    // non-secure software sees it, Group 1 twice over), affinity routing, and RWP: a write is
    // still taking effect.
    private const uint EnableGroup0 = 1 << 0, EnableGroup1 = 1 << 1, AffinityRouting = 1 << 4;
    private const uint DistributorWritePending = 1u << 31;

    // Redistributor registers (its first 64 KiB frame), and its SGI frame's after it.
    private const int RedistributorControl = 0x0, RedistributorType = 0x8, RedistributorWaker = 0x14;
    private const int SgiFrame = 0x10000;
    private const uint RedistributorWritePending = 1 << 3;
    private const uint ProcessorSleep = 1 << 1, ChildrenAsleep = 1 << 2;
    // GICR_TYPER: the last redistributor of its region; and VLPIs, whose two more frames each has.
    private const ulong LastRedistributor = 1 << 4, VirtualLpis = 1 << 1;

    /// <summary>INTIDs 1020 to 1023 aren't interrupts: acknowledging gives them when nothing is pending.</summary>
    private const uint FirstSpecial = 1020;
    private const byte Priority = 0xA0;

    private readonly byte* _distributor;
    // The boot processor's redistributor (another's is only touched as it starts), and every
    // redistributor region, mapped, where the other processors find theirs.
    private readonly byte* _redistributor;
    private (ulong Address, ulong Size)[] _regions;
    private readonly uint _lines;
    // The pins made so far, by INTID: made by Pin (never in an interrupt), read by the dispatch.
    private readonly GicPin[] _pins;
    private readonly SpinLock _pinsLock = new("gic pins");

    private GicV3(byte* distributor, byte* redistributor)
    {
        _distributor = distributor;
        _redistributor = redistributor;
        // GICD_TYPER's ITLinesNumber: 32 × (N + 1) INTIDs, up to the special ones.
        uint lines = 32 * ((Read32(_distributor, DistributorType) & 0x1F) + 1);
        _lines = Math.Min(lines, FirstSpecial);
        _pins = new GicPin[_lines];
    }

    /// <summary>The machine's GICv3, once <see cref="Start"/> has started it; null until then, and on other architectures.</summary>
    public static GicV3 Current { get; private set; }

    /// <summary>INTIDs below this are the controller's (SGIs, PPIs and its SPIs).</summary>
    public uint Lines => _lines;

    /// <summary>
    /// Starts the GICv3 whose distributor's registers are at the address, with its redistributors
    /// in the regions: every interrupt masked until a driver configures and subscribes to its pin.
    /// Then it takes the processor's IRQs and FIQs.
    /// </summary>
    public static GicV3 Start(ulong distributorAddress, ulong distributorSize, (ulong Address, ulong Size)[] redistributorRegions)
    {
        var distributor = (byte*)KernelAddressSpace.MapPhysical(distributorAddress, distributorSize, CacheMode.Uncached);
        ulong affinity = Affinity(SystemRegisters.ReadMpidr());
        var regions = new (ulong Address, ulong Size)[redistributorRegions.Length];
        for (int i = 0; i < regions.Length; i++)
            regions[i] = ((ulong)KernelAddressSpace.MapPhysical(redistributorRegions[i].Address, redistributorRegions[i].Size, CacheMode.Uncached), redistributorRegions[i].Size);
        byte* redistributor = FindRedistributor(regions, affinity);
        if (redistributor == null)
            Panic.Halt("gic: no redistributor for this processor");

        var gic = new GicV3(distributor, redistributor) { _regions = regions };
        gic.InitializeDistributor();
        InitializeRedistributor(redistributor);
        InitializeCpuInterface();
        ExceptionVectors.InterruptController = gic;
        Current = gic;
        Log.WriteLine($"csos: interrupts: GICv3 with {gic._lines} INTIDs, this processor's affinity 0x{affinity:x}");
        return gic;
    }

    /// <summary>
    /// For another processor, as it starts: sets up its redistributor (with the private
    /// interrupts the boot processor's has enabled, enabled: its timer's, the inter-processor
    /// interrupt's) and its CPU interface.
    /// </summary>
    public void InitializeProcessor()
    {
        byte* redistributor = FindRedistributor(_regions, Affinity(SystemRegisters.ReadMpidr()));
        if (redistributor == null)
            Panic.Halt("gic: no redistributor for this processor");
        InitializeRedistributor(redistributor);
        Write32(redistributor + SgiFrame, SetEnableRegisters, Read32(_redistributor + SgiFrame, SetEnableRegisters));
        WaitForRedistributor(redistributor);
        InitializeCpuInterface();
    }

    /// <summary>Sends SGI intid (0 to 15) to the processor with the affinity (MPIDR's affinity fields).</summary>
    public static void SendSgi(ulong mpidr, uint intid)
    {
        ulong aff0 = mpidr & 0xFF, aff1 = mpidr >> 8 & 0xFF, aff2 = mpidr >> 16 & 0xFF, aff3 = mpidr >> 32 & 0xFF;
        GicCpuInterface.SendGroup1Sgi(aff3 << 48 | aff2 << 32 | (ulong)intid << 24 | aff1 << 16 | 1UL << (int)(aff0 & 15));
    }

    /// <summary>GICR_TYPER's affinity of the MPIDR: Aff3.Aff2.Aff1.Aff0.</summary>
    private static ulong Affinity(ulong mpidr) => (mpidr >> 32 & 0xFF) << 24 | (mpidr & 0xFF_FFFF);

    /// <summary>The redistributor among the (mapped) regions' whose affinity is the one given; null if none is.</summary>
    private static byte* FindRedistributor((ulong Address, ulong Size)[] regions, ulong affinity)
    {
        foreach (var (address, size) in regions)
        {
            var region = (byte*)address;
            for (ulong offset = 0; offset < size;)
            {
                ulong type = Read64(region + offset, RedistributorType);
                if (type >> 32 == affinity)
                    return region + offset;
                if ((type & LastRedistributor) != 0)
                    break;
                offset += (type & VirtualLpis) != 0 ? 0x40000UL : 0x20000UL;
            }
        }
        return null;
    }

    private void InitializeDistributor()
    {
        Write32(_distributor, DistributorControl, 0);
        WaitForDistributor();
        // SPIs: Group 1, masked, not pending, the same priority, level-triggered.
        for (uint intid = 32; intid < _lines; intid += 32)
        {
            Write32(_distributor, GroupRegisters + (int)(intid / 8), 0xFFFF_FFFF);
            Write32(_distributor, ClearEnableRegisters + (int)(intid / 8), 0xFFFF_FFFF);
            Write32(_distributor, ClearPendingRegisters + (int)(intid / 8), 0xFFFF_FFFF);
        }
        for (uint intid = 32; intid < _lines; intid++)
            _distributor[PriorityRegisters + intid] = Priority;
        for (uint intid = 32; intid < _lines; intid += 16)
            Write32(_distributor, ConfigurationRegisters + (int)(intid / 4), 0);
        WaitForDistributor();
        // Affinity routing first, then the groups.
        Write32(_distributor, DistributorControl, AffinityRouting);
        WaitForDistributor();
        Write32(_distributor, DistributorControl, AffinityRouting | EnableGroup0 | EnableGroup1);
        WaitForDistributor();
    }

    private static void InitializeRedistributor(byte* redistributor)
    {
        // Wake it: it then forwards interrupts to the CPU interface.
        Write32(redistributor, RedistributorWaker, Read32(redistributor, RedistributorWaker) & ~ProcessorSleep);
        for (int i = 0; i < 1_000_000 && (Read32(redistributor, RedistributorWaker) & ChildrenAsleep) != 0; i++)
            Cpu.Pause();
        if ((Read32(redistributor, RedistributorWaker) & ChildrenAsleep) != 0)
            Panic.Halt("gic: the redistributor doesn't wake");
        // SGIs and PPIs: Group 1, masked, not pending, the same priority.
        byte* sgi = redistributor + SgiFrame;
        Write32(sgi, GroupRegisters, 0xFFFF_FFFF);
        Write32(sgi, ClearEnableRegisters, 0xFFFF_FFFF);
        Write32(sgi, ClearPendingRegisters, 0xFFFF_FFFF);
        for (int intid = 0; intid < 32; intid++)
            sgi[PriorityRegisters + intid] = Priority;
        WaitForRedistributor(redistributor);
    }

    private static void InitializeCpuInterface()
    {
        // The system register interface (SRE), with FIQ and IRQ bypass off (DFB, DIB).
        GicCpuInterface.WriteSre(GicCpuInterface.ReadSre() | 0x7);
        if ((GicCpuInterface.ReadSre() & 1) == 0)
            Panic.Halt("gic: the CPU interface can't be reached through system registers");
        GicCpuInterface.WritePriorityMask(0xFF);
        GicCpuInterface.WriteBinaryPoint1(0);
        GicCpuInterface.WriteControl(0);
        GicCpuInterface.WriteGroup0Enable(1);
        GicCpuInterface.WriteGroup1Enable(1);
    }

    /// <summary>The pin of an INTID (SGI, PPI or SPI), made the first time it's asked for.</summary>
    public IrqPin Pin(uint intid)
    {
        if (intid >= _lines)
            throw new ArgumentOutOfRangeException(nameof(intid), $"the GIC has INTIDs up to {_lines - 1}");
        // A handler only reads the slot, which it sees empty or filled; creating pins takes the lock.
        using var _ = _pinsLock.Lock();
        return _pins[intid] ??= new GicPin(this, intid);
    }

    // ---- Interrupts coming in (in the interrupt: no allocating) ----

    public bool HandleIrq() => Handle(GicCpuInterface.AcknowledgeGroup1(), group: 1);

    public bool HandleFiq() => Handle(GicCpuInterface.AcknowledgeGroup0(), group: 0);

    private bool Handle(ulong acknowledged, int group)
    {
        uint intid = (uint)acknowledged & 0xFF_FFFF;
        if (intid >= FirstSpecial)
            return false;
        var pin = intid < _lines ? _pins[intid] : null;
        if (pin != null)
            pin.Raise();
        else if (group == 0)
            GicCpuInterface.EndGroup0(intid);
        else
            GicCpuInterface.EndGroup1(intid);
        return true;
    }

    // ---- What pins do to the GIC ----

    private void SetEnabled(uint intid, bool enabled)
    {
        int register = enabled ? SetEnableRegisters : ClearEnableRegisters;
        if (intid < 32)
        {
            Write32(_redistributor + SgiFrame, register, 1u << (int)intid);
            WaitForRedistributor();
        }
        else
        {
            Write32(_distributor, register + (int)(intid / 32 * 4), 1u << (int)(intid % 32));
            WaitForDistributor();
        }
    }

    private void Program(uint intid, TriggerMode trigger)
    {
        // Two bits each in GICD_ICFGR (GICR_ICFGR1 for PPIs; SGIs' are fixed): the upper one says edge-triggered.
        if (intid < 16)
            return;
        byte* configuration = intid < 32 ? _redistributor + SgiFrame + ConfigurationRegisters : _distributor + ConfigurationRegisters;
        int offset = (int)(intid / 16 * 4);
        uint bit = 2u << (int)(intid % 16 * 2);
        uint value = Read32(configuration, offset);
        Write32(configuration, offset, trigger == TriggerMode.Edge ? value | bit : value & ~bit);
    }

    /// <summary>Sends an SPI to the processor: GICD_IROUTER's affinity fields are where MPIDR has them (Aff3 at 32), and IRM 0.</summary>
    private void Route(uint intid, Processor target) =>
        Write64(_distributor, RouteRegisters + (int)(intid * 8), target.HardwareId & 0xFF_00FF_FFFF);

    private void WaitForDistributor()
    {
        for (int i = 0; i < 1_000_000 && (Read32(_distributor, DistributorControl) & DistributorWritePending) != 0; i++)
            Cpu.Pause();
    }

    private void WaitForRedistributor() => WaitForRedistributor(_redistributor);

    private static void WaitForRedistributor(byte* redistributor)
    {
        for (int i = 0; i < 1_000_000 && (Read32(redistributor, RedistributorControl) & RedistributorWritePending) != 0; i++)
            Cpu.Pause();
    }

    private static uint Read32(byte* registers, int offset) => Volatile.Read(ref *(uint*)(registers + offset));
    private static void Write32(byte* registers, int offset, uint value) => Volatile.Write(ref *(uint*)(registers + offset), value);
    private static ulong Read64(byte* registers, ulong offset) => Volatile.Read(ref *(ulong*)(registers + offset));
    private static void Write64(byte* registers, int offset, ulong value) => Volatile.Write(ref *(ulong*)(registers + offset), value);

    /// <summary>An INTID of the GIC's.</summary>
    private sealed class GicPin(GicV3 gic, uint intid) : IrqPin($"gic:{intid}")
    {
        /// <summary>The group it's in: 1 (IRQs), or 0 (FIQs, with one security state).</summary>
        private readonly int _group = 1;

        // SGIs and PPIs are each processor's own.
        protected override bool IsRoutable => intid >= 32;

        protected override void Program(TriggerMode trigger, Polarity polarity)
        {
            // The GIC only takes rising edges and high levels; a low one must be inverted on the way.
            if (polarity == Polarity.Low)
                Panic.Halt($"gic: INTID {intid} is configured active low, which a GIC can't take");
            gic.Program(intid, trigger);
        }

        protected override void Route(Processor target) => gic.Route(intid, target);

        protected override void Mask() => gic.SetEnabled(intid, false);
        protected override void Unmask() => gic.SetEnabled(intid, true);

        protected override void EndOfInterrupt()
        {
            if (_group == 0)
                GicCpuInterface.EndGroup0(intid);
            else
                GicCpuInterface.EndGroup1(intid);
        }
    }
}
