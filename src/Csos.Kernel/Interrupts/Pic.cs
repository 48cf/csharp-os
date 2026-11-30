using Csos.Hardware.X64;

namespace Csos.Kernel.Interrupts;

/// <summary>
/// The two cascaded 8259 programmable interrupt controllers: the ISA IRQs 0 to 15, on vectors
/// 32 to 47 (clear of the CPU's exceptions). With APICs they're just masked; without, each IRQ
/// is an IRQ pin, and the GSI with its number.
/// </summary>
internal static class Pic
{
    private const ushort MasterCommand = 0x20, MasterData = 0x21, SlaveCommand = 0xA0, SlaveData = 0xA1;
    private const byte EndOfInterruptCommand = 0x20;
    private const byte ReadInServiceCommand = 0x0B;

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

    /// <summary>Makes the 16 IRQs pins and GSIs 0 to 15 (for when there are no APICs).</summary>
    public static void RegisterPins()
    {
        for (int irq = 0; irq < 16; irq++)
        {
            var pin = new Pin(irq);
            IrqVectors.Link(IrqVectors.LegacyBase + irq, pin);
            GlobalIrqs.Register((uint)irq, pin);
        }
        // The cascade, so the slave's IRQs get through once they're unmasked.
        Port.Out8(MasterData, (byte)(Port.In8(MasterData) & ~(1 << 2)));
    }

    /// <summary>
    /// An 8259 IRQ: edge-triggered and active high, or level-triggered as PCI interrupts are
    /// (as the chipset's edge/level control registers, the ELCRs at 0x4D0 and 0x4D1, say).
    /// </summary>
    private sealed class Pin(int irq) : IrqPin($"8259:{irq}")
    {
        private ushort DataPort => irq < 8 ? MasterData : SlaveData;
        private ushort ElcrPort => irq < 8 ? (ushort)0x4D0 : (ushort)0x4D1;
        private byte Bit => (byte)(1 << (irq & 7));

        protected override void Program(TriggerMode trigger, Polarity polarity)
        {
            bool level = trigger == TriggerMode.Level;
            // An edge-triggered line is active high; a level-triggered one's polarity is the chipset's business.
            if (!level && polarity == Polarity.Low)
                Panic.Halt($"8259 IRQ {irq} can't be edge-triggered and active low");
            // The timer, the keyboard, the cascade, the RTC and the FPU's IRQs are always edge-triggered.
            if (level && irq is 0 or 1 or 2 or 8 or 13)
                Panic.Halt($"8259 IRQ {irq} can't be level-triggered");
            byte elcr = Port.In8(ElcrPort);
            Port.Out8(ElcrPort, level ? (byte)(elcr | Bit) : (byte)(elcr & ~Bit));
        }

        protected override void Mask() => Port.Out8(DataPort, (byte)(Port.In8(DataPort) | Bit));
        protected override void Unmask() => Port.Out8(DataPort, (byte)(Port.In8(DataPort) & ~Bit));

        protected override void EndOfInterrupt()
        {
            if (irq >= 8)
                Port.Out8(SlaveCommand, EndOfInterruptCommand);
            Port.Out8(MasterCommand, EndOfInterruptCommand);
        }

        /// <summary>
        /// IRQ 7 and 15 can be spurious: then their bit isn't set in the in-service register.
        /// A spurious IRQ 15 still needs an end of interrupt for the master (where the cascade's was real).
        /// </summary>
        public override bool IsSpurious()
        {
            if (irq != 7 && irq != 15)
                return false;
            ushort command = irq == 7 ? MasterCommand : SlaveCommand;
            Port.Out8(command, ReadInServiceCommand);
            if ((Port.In8(command) & 0x80) != 0)
                return false;
            if (irq == 15)
                Port.Out8(MasterCommand, EndOfInterruptCommand);
            return true;
        }
    }
}
