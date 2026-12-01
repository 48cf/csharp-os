using System;
using System.Threading;
using Csos.Kernel.Devices;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Memory;
using Csos.Kernel.Processors;

namespace Csos.Kernel.Pci;

/// <summary>Which kind of message-signaled interrupts a function's pins are.</summary>
internal enum MessageSignaledKind { None, Msi, MsiX }

/// <summary>
/// Message-signaled interrupts: a PCI function interrupts by writing a message to an address
/// (the interrupt controller that takes messages gives both), instead of asserting a line, so it
/// needs no routing and shares with nobody. MSI-X gives each of up to 2048 messages its own address, data and mask, in a
/// table in one of the function's BARs; MSI has one message in its capability (several only as
/// an aligned block of vectors, which isn't used here). Each message is an IrqPin, which drivers
/// configure (edge-triggered, active high) and subscribe to as they do any other.
/// </summary>
internal static unsafe class MessageSignaledInterrupts
{
    public const ushort MsiCapability = 0x05, MsiXCapability = 0x11;

    /// <summary>
    /// Enables up to count message-signaled interrupts: MSI-X if the function has it (as many as
    /// its table has, at most), otherwise one MSI. Turns the function's legacy interrupt off, and
    /// bus mastering on (a message is a memory write). Empty if it has neither, or no interrupt
    /// controller takes messages.
    /// </summary>
    public static IrqPin[] Enable(PciFunction function, int count, out MessageSignaledKind kind)
    {
        kind = MessageSignaledKind.None;
        if (MessageInterrupts.Controller == null || count <= 0)
            return [];
        int msix = function.FindCapability(MsiXCapability);
        if (msix != 0)
        {
            kind = MessageSignaledKind.MsiX;
            return EnableMsiX(function, msix, count);
        }
        int msi = function.FindCapability(MsiCapability);
        if (msi != 0)
        {
            kind = MessageSignaledKind.Msi;
            return [new MsiPin(function, msi)];
        }
        return [];
    }

    /// <summary>How many MSI-X messages the function has (its table's size); 0 if it has no MSI-X.</summary>
    public static int MsiXCount(PciFunction function)
    {
        int capability = function.FindCapability(MsiXCapability);
        return capability == 0 ? 0 : (function.Read16(capability + 2) & 0x7FF) + 1;
    }

    private static IrqPin[] EnableMsiX(PciFunction function, int capability, int count)
    {
        ushort control = function.Read16(capability + 2);
        int tableSize = (control & 0x7FF) + 1;
        uint table = function.Read32(capability + 4);
        var bar = function.Bar((int)(table & 7)) as MemoryResource
            ?? throw new InvalidOperationException($"{function.Address}'s MSI-X table is in BAR {table & 7}, which isn't memory");
        byte* entries = (byte*)KernelAddressSpace.MapPhysical(bar.Start + (table & ~7u), (ulong)tableSize * 16, CacheMode.Uncached);

        // Enabled, but with the whole function masked while the entries are written.
        function.Write16(capability + 2, (ushort)(control | MsiXEnable | MsiXFunctionMask));
        int n = Math.Min(count, tableSize);
        var pins = new IrqPin[n];
        for (int i = 0; i < tableSize; i++)
        {
            uint* entry = (uint*)(entries + i * 16);
            Volatile.Write(ref entry[3], Volatile.Read(ref entry[3]) | 1); // masked
            if (i < n)
                pins[i] = new MsiXPin($"msix:{function.Address}:{i}", entry);
        }
        function.Command = (ushort)(function.Command | PciFunction.InterruptDisable | PciFunction.BusMasterEnable);
        function.Write16(capability + 2, (ushort)((control | MsiXEnable) & ~MsiXFunctionMask));
        return pins;
    }

    private const ushort MsiXEnable = 1 << 15, MsiXFunctionMask = 1 << 14;

    /// <summary>An MSI-X table entry: message address (low, high), data, and vector control (bit 0: masked).</summary>
    private sealed class MsiXPin(string name, uint* entry) : IrqPin(name)
    {
        private uint _data;

        protected override void Program(TriggerMode trigger, Polarity polarity)
        {
            if (trigger == TriggerMode.Level)
                throw new InvalidOperationException("message-signaled interrupts are edge-triggered");
        }

        protected override void Route(Processor target)
        {
            var (address, data) = MessageInterrupts.Controller.Allocate(this, target);
            Volatile.Write(ref entry[0], (uint)address);
            Volatile.Write(ref entry[1], (uint)(address >> 32));
            Volatile.Write(ref entry[2], data);
            _data = data;
        }

        protected override void Mask()
        {
            Volatile.Write(ref entry[3], Volatile.Read(ref entry[3]) | 1);
            // Read back, so the mask has taken effect before anything relies on it.
            Volatile.Read(ref entry[3]);
        }

        protected override void Unmask() => Volatile.Write(ref entry[3], Volatile.Read(ref entry[3]) & ~1u);

        protected override void EndOfInterrupt() => MessageInterrupts.Controller.EndOfInterrupt(_data);
    }

    /// <summary>
    /// The MSI capability's one message: control (enable, 64-bit addresses, per-vector masking),
    /// address, data, and maybe a mask register. Without per-vector masking, masking turns MSI
    /// off (the legacy interrupt stays disabled, so nothing comes meanwhile).
    /// </summary>
    private sealed class MsiPin : IrqPin
    {
        private readonly PciFunction _function;
        private readonly int _capability;
        private readonly bool _is64Bit, _maskable;
        private uint _data;

        public MsiPin(PciFunction function, int capability) : base($"msi:{function.Address}")
        {
            _function = function;
            _capability = capability;
            ushort control = function.Read16(capability + 2);
            _is64Bit = (control & (1 << 7)) != 0;
            _maskable = (control & (1 << 8)) != 0;
            // Off until it's programmed (and masked, if it can be); one message (MME 0).
            function.Write16(capability + 2, (ushort)(control & ~(MsiEnable | 0x70)));
            if (_maskable)
                function.Write32(MaskRegister, function.Read32(MaskRegister) | 1);
            function.Command = (ushort)(function.Command | PciFunction.InterruptDisable | PciFunction.BusMasterEnable);
        }

        private const ushort MsiEnable = 1;
        private int DataRegister => _capability + (_is64Bit ? 0x0C : 0x08);
        private int MaskRegister => _capability + (_is64Bit ? 0x10 : 0x0C);

        protected override void Program(TriggerMode trigger, Polarity polarity)
        {
            if (trigger == TriggerMode.Level)
                throw new InvalidOperationException("message-signaled interrupts are edge-triggered");
        }

        protected override void Route(Processor target)
        {
            var (address, data) = MessageInterrupts.Controller.Allocate(this, target);
            if (!_is64Bit && address >> 32 != 0)
                throw new InvalidOperationException($"its MSI capability has 32-bit addresses, and the message's is 0x{address:x}");
            _function.Write32(_capability + 4, (uint)address);
            if (_is64Bit)
                _function.Write32(_capability + 8, (uint)(address >> 32));
            _function.Write16(DataRegister, (ushort)data);
            _data = data;
            // Masked with its mask bit, it can be on.
            if (_maskable)
                SetEnabled(true);
        }

        protected override void Mask()
        {
            if (_maskable)
                _function.Write32(MaskRegister, _function.Read32(MaskRegister) | 1);
            else
                SetEnabled(false);
        }

        protected override void Unmask()
        {
            if (_maskable)
                _function.Write32(MaskRegister, _function.Read32(MaskRegister) & ~1u);
            else
                SetEnabled(true);
        }

        protected override void EndOfInterrupt() => MessageInterrupts.Controller.EndOfInterrupt(_data);

        private void SetEnabled(bool enabled)
        {
            ushort control = _function.Read16(_capability + 2);
            _function.Write16(_capability + 2, (ushort)(enabled ? control | MsiEnable : control & ~MsiEnable));
        }
    }
}
