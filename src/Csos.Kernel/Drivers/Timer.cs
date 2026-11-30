using Csos.Hardware.X64;
using Csos.Kernel.Interrupts;

namespace Csos.Kernel.Drivers;

/// <summary>The programmable interval timer (8253/8254), interrupting at Frequency Hz on IRQ 0: the kernel's clock.</summary>
internal static unsafe class Timer
{
    public const int Frequency = 100;
    private const int InputFrequency = 1193182;
    private const int Irq = 0;

    private static ulong s_ticks;

    /// <summary>How many times the timer has interrupted since Initialize.</summary>
    public static ulong Ticks => System.Threading.Volatile.Read(ref s_ticks);

    /// <summary>Milliseconds since Initialize.</summary>
    public static ulong Milliseconds => Ticks * 1000 / Frequency;

    public static void Initialize()
    {
        // Channel 0, low then high byte of the divisor, mode 2 (rate generator), binary.
        int divisor = InputFrequency / Frequency;
        Port.Out8(0x43, 0x34);
        Port.Out8(0x40, (byte)divisor);
        Port.Out8(0x40, (byte)(divisor >> 8));
        Idt.Register(Pic.FirstVector + Irq, frame => s_ticks++);
        Pic.Unmask(Irq);
    }

    /// <summary>Waits (halting between interrupts) for the number of ticks. Interrupts must be enabled.</summary>
    public static void Sleep(ulong ticks)
    {
        ulong end = Ticks + ticks;
        while (Ticks < end)
            Cpu.Halt();
    }
}
