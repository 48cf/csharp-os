using Csos.Hardware.X64;

namespace Csos.Kernel.Interrupts;

/// <summary>
/// The two cascaded 8259 programmable interrupt controllers: legacy IRQs 0 to 15 (the timer,
/// the keyboard, ...), moved to vectors 32 to 47, clear of the CPU's exceptions.
/// </summary>
internal static class Pic
{
    public const int FirstVector = 32;

    private const ushort MasterCommand = 0x20, MasterData = 0x21, SlaveCommand = 0xA0, SlaveData = 0xA1;
    private const byte EndOfInterruptCommand = 0x20;
    private const byte ReadInServiceCommand = 0x0B;

    /// <summary>Remaps the IRQs to vectors 32 to 47, all masked.</summary>
    public static void Initialize()
    {
        // ICW1: initialize, expect ICW4. ICW2: the vector offsets. ICW3: the slave is on IRQ 2.
        // ICW4: 8086 mode.
        Port.Out8(MasterCommand, 0x11);
        Port.Out8(SlaveCommand, 0x11);
        Port.Out8(MasterData, FirstVector);
        Port.Out8(SlaveData, FirstVector + 8);
        Port.Out8(MasterData, 4);
        Port.Out8(SlaveData, 2);
        Port.Out8(MasterData, 1);
        Port.Out8(SlaveData, 1);
        // Everything masked but the cascade (IRQ 2), until drivers unmask their IRQs.
        Port.Out8(MasterData, 0xFB);
        Port.Out8(SlaveData, 0xFF);
    }

    /// <summary>Masks every IRQ: for when the APICs deliver interrupts instead.</summary>
    public static void MaskAll()
    {
        Port.Out8(MasterData, 0xFF);
        Port.Out8(SlaveData, 0xFF);
    }

    /// <summary>Stops the IRQ.</summary>
    public static void Mask(int irq)
    {
        ushort port = irq < 8 ? MasterData : SlaveData;
        Port.Out8(port, (byte)(Port.In8(port) | (1 << (irq & 7))));
    }

    /// <summary>Lets the IRQ through.</summary>
    public static void Unmask(int irq)
    {
        ushort port = irq < 8 ? MasterData : SlaveData;
        Port.Out8(port, (byte)(Port.In8(port) & ~(1 << (irq & 7))));
    }

    /// <summary>Acknowledges the vector's IRQ, if it's one, after its handler.</summary>
    public static void EndOfInterrupt(int vector)
    {
        int irq = vector - FirstVector;
        if (irq < 0 || irq >= 16)
            return;
        // IRQ 7 and 15 can be spurious: then their bit isn't set in the in-service register, and
        // they get no end of interrupt (a spurious IRQ 15 still needs one for the master).
        if (irq == 7 && (InService(MasterCommand) & 0x80) == 0)
            return;
        if (irq == 15 && (InService(SlaveCommand) & 0x80) == 0)
        {
            Port.Out8(MasterCommand, EndOfInterruptCommand);
            return;
        }
        if (irq >= 8)
            Port.Out8(SlaveCommand, EndOfInterruptCommand);
        Port.Out8(MasterCommand, EndOfInterruptCommand);
    }

    private static byte InService(ushort command)
    {
        Port.Out8(command, ReadInServiceCommand);
        return Port.In8(command);
    }
}
