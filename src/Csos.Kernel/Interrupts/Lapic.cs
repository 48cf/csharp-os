using System.Threading;
using Csos.Hardware.X64;
using Csos.Kernel.Drivers;
using Csos.Kernel.Memory;

namespace Csos.Kernel.Interrupts;

/// <summary>
/// The processor's local APIC (in xAPIC mode, through memory-mapped registers): where its
/// interrupts arrive, which is acknowledged at the end of each one, and its timer.
/// </summary>
internal static unsafe class Lapic
{
    /// <summary>Where interrupts the APIC can't deliver properly go: they need no end of interrupt.</summary>
    public const int SpuriousVector = 0xFF;
    public const int ErrorVector = 0xFE;

    // Register offsets.
    private const int Id = 0x20, TaskPriority = 0x80, EndOfInterruptRegister = 0xB0, SpuriousInterrupt = 0xF0, ErrorStatus = 0x280;
    private const int TimerLvt = 0x320, Lint0Lvt = 0x350, Lint1Lvt = 0x360, ErrorLvt = 0x370;
    private const int TimerInitialCount = 0x380, TimerCurrentCount = 0x390, TimerDivide = 0x3E0;

    private const uint Masked = 1 << 16;
    private const uint NmiDelivery = 4 << 8;
    private const uint Periodic = 1 << 17;

    private const uint ApicBaseMsr = 0x1B;
    private const ulong ApicGlobalEnable = 1 << 11;

    private static byte* s_registers;

    /// <summary>This processor's APIC ID.</summary>
    public static byte ApicId => (byte)(Read(Id) >> 24);

    /// <summary>Whether it's enabled: interrupts come through it (rather than the 8259s).</summary>
    public static bool Enabled { get; private set; }

    /// <summary>
    /// Enables the local APIC whose registers are at the address, with LINT0 masked (the 8259s
    /// are, too) and NMIs on the LINT pin given (LINT1 if it's negative: none was said). Its
    /// error and spurious vectors get handlers.
    /// </summary>
    public static void Initialize(ulong address, int nmiPin)
    {
        SystemRegisters.WriteMsr(ApicBaseMsr, SystemRegisters.ReadMsr(ApicBaseMsr) | ApicGlobalEnable);
        s_registers = (byte*)KernelAddressSpace.MapPhysical(address, 4096, CacheMode.Uncached);
        Enabled = true;
        MessageInterrupts.Controller = new Messages();

        Write(TaskPriority, 0); // accept every interrupt
        Write(Lint0Lvt, nmiPin == 0 ? NmiDelivery : Masked);
        Write(Lint1Lvt, nmiPin == 1 || nmiPin < 0 ? NmiDelivery : Masked);
        Write(ErrorLvt, ErrorVector);
        Write(ErrorStatus, 0);
        Write(ErrorStatus, 0);
        Write(TimerLvt, Masked);
        Write(SpuriousInterrupt, 0x100 | SpuriousVector); // software enable
        Idt.Register(ErrorVector, frame =>
        {
            Write(ErrorStatus, 0);
            Serial.Write("csos: local APIC error ");
            Serial.WriteHex(Read(ErrorStatus));
            Serial.Write('\n');
            EndOfInterrupt();
        });
        // A spurious interrupt needs no end of interrupt: its handler is to do nothing.
        Idt.Register(SpuriousVector, frame => { });
        EndOfInterrupt();
    }

    /// <summary>
    /// Turns the local APIC off (IA32_APIC_BASE's global enable), for when interrupts come from
    /// the 8259s: then their INTR goes straight to the CPU. Enabled, the APIC would take it on
    /// LINT0, which the bootloader leaves masked.
    /// </summary>
    public static void Disable() =>
        SystemRegisters.WriteMsr(ApicBaseMsr, SystemRegisters.ReadMsr(ApicBaseMsr) & ~ApicGlobalEnable);

    /// <summary>Acknowledges the interrupt being handled, so the APIC delivers the next.</summary>
    public static void EndOfInterrupt() => Write(EndOfInterruptRegister, 0);

    /// <summary>Starts the timer counting down from the initial count, at the bus clock divided by 16, without interrupting.</summary>
    public static void StartCountdown(uint initialCount)
    {
        Write(TimerDivide, 3); // divide by 16
        Write(TimerLvt, Masked);
        Write(TimerInitialCount, initialCount);
    }

    public static uint CurrentCount => Read(TimerCurrentCount);

    /// <summary>Has the timer interrupt on the vector every count ticks (of the bus clock divided by 16).</summary>
    public static void StartPeriodic(int vector, uint count)
    {
        Write(TimerDivide, 3);
        Write(TimerLvt, Periodic | (uint)vector);
        Write(TimerInitialCount, count);
    }

    /// <summary>
    /// Messages to the local APIC: the address is 0xFEE00000, with the destination APIC ID in bits
    /// 12-19 (this processor's), and the data is the vector, edge-triggered, delivered fixed.
    /// </summary>
    private sealed class Messages : IMessageInterruptController
    {
        public (ulong Address, uint Data) Allocate(IrqPin pin) =>
            (0xFEE0_0000u | (uint)ApicId << 12, (uint)IrqVectors.Allocate(pin));

        public void EndOfInterrupt(uint data) => Lapic.EndOfInterrupt();
    }

    private static uint Read(int register) => Volatile.Read(ref *(uint*)(s_registers + register));
    private static void Write(int register, uint value) => Volatile.Write(ref *(uint*)(s_registers + register), value);
}
