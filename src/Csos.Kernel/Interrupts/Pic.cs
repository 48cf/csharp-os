using Csos.Hardware.X64;

namespace Csos.Kernel.Interrupts;

/// <summary>
/// The two cascaded 8259 programmable interrupt controllers, which the APICs replace: remapped
/// to vectors 32 to 47 (clear of the CPU's exceptions), and masked.
/// </summary>
internal static class Pic
{
    private const ushort MasterCommand = 0x20, MasterData = 0x21, SlaveCommand = 0xA0, SlaveData = 0xA1;

    /// <summary>Moves the IRQs to vectors 32 to 47, all masked (the cascade too: nothing comes through).</summary>
    public static void RemapAndMask()
    {
        // ICW1: initialize, expect ICW4. ICW2: the vector offsets. ICW3: the slave is on IRQ 2.
        // ICW4: 8086 mode.
        Port.Out8(MasterCommand, 0x11);
        Port.Out8(SlaveCommand, 0x11);
        Port.Out8(MasterData, IrqVectors.LegacyBase);
        Port.Out8(SlaveData, IrqVectors.LegacyBase + 8);
        Port.Out8(MasterData, 4);
        Port.Out8(SlaveData, 2);
        Port.Out8(MasterData, 1);
        Port.Out8(SlaveData, 1);
        Port.Out8(MasterData, 0xFF);
        Port.Out8(SlaveData, 0xFF);
    }
}
