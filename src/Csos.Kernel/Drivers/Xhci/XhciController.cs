using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Csos.Kernel.Devices;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Memory;
using Csos.Kernel.Pci;
using Csos.Kernel.Tasks;
using Csos.Kernel.Usb;

namespace Csos.Kernel.Drivers.Xhci;

/// <summary>What the controller keeps for a device: its slot, its contexts, and its endpoints' transfer rings (by device context index).</summary>
internal sealed class XhciSlot(int id, int port, uint speedId)
{
    public int Id { get; } = id;
    /// <summary>The root port it's on.</summary>
    public int Port { get; } = port;
    /// <summary>Its port's speed, as PORTSC says it (the protocol speed ID).</summary>
    public uint SpeedId { get; } = speedId;
    /// <summary>Where the controller keeps the device's state (the output device context).</summary>
    public DmaBuffer DeviceContext { get; } = new DmaBuffer(PhysicalMemory.FrameSize);
    /// <summary>What commands that change the device's state are given (the input context).</summary>
    public DmaBuffer InputContext { get; } = new DmaBuffer(PhysicalMemory.FrameSize);
    public XhciRing[] Rings { get; } = new XhciRing[32];
    public UsbDevice Device { get; set; }

    public void Dispose()
    {
        DeviceContext.Dispose();
        InputContext.Dispose();
        foreach (var ring in Rings)
            ring?.Dispose();
    }
}

/// <summary>
/// A transfer given to the controller and not yet completed: its TRBs (an error is reported on
/// whichever the controller was running, a Setup Stage's included), those whose events say how
/// it went, and what to complete when it's done.
/// </summary>
internal sealed class XhciTransfer(XhciSlot slot, int endpoint, XhciRing ring, int length, ulong[] trbs, object data = null)
{
    public XhciSlot Slot { get; } = slot;
    /// <summary>The endpoint's device context index.</summary>
    public int Endpoint { get; } = endpoint;
    public XhciRing Ring { get; } = ring;
    /// <summary>The bytes of data asked for.</summary>
    public int Length { get; } = length;
    /// <summary>Where each of its TRBs is on the ring.</summary>
    public ulong[] Trbs { get; } = trbs;
    /// <summary>
    /// Where in the data each TRB's starts (-1 for a TRB without data: a setup or status stage),
    /// and how long it is: a TRB's event says how much of it didn't move, so how much moved in all.
    /// </summary>
    public int[] DataOffsets { get; init; } = [];
    public int[] DataLengths { get; init; } = [];
    /// <summary>The last TRB, whose event ends the transfer.</summary>
    public ulong LastTrb { get; init; }
    /// <summary>
    /// Whether a short packet ends it, wherever it comes: a normal transfer's TD does (the
    /// controller moves on to the next TD), a control transfer's data stage doesn't (its status stage follows).
    /// </summary>
    public bool EndsOnShortPacket { get; init; }
    /// <summary>The memory it moves to or from: held until it's done, so it's not freed while the controller may use it.</summary>
    public object Data { get; } = data;
    /// <summary>The bytes of data that moved, once an event's said; -1 until then.</summary>
    public int Transferred { get; set; } = -1;
    public TaskCompletionSource<int> Completion { get; } = new();
}

/// <summary>
/// An xHCI host controller: USB of every speed, through rings in memory. The driver puts
/// commands (enable a slot for a device, address it, configure its endpoints) on the command
/// ring, and each endpoint's transfers on a transfer ring of its own, and rings a doorbell; the
/// controller writes what happened (commands and transfers completed, ports changed) on the
/// event ring, and interrupts. Each device it addresses goes to <see cref="UsbBus"/>, which
/// configures it and adds it to the device tree. Only the event loop touches it, but for the
/// interrupt handler, which only raises a signal.
/// </summary>
internal sealed unsafe partial class XhciController : UsbHostController, IDisposable
{
    // Capability registers.
    private const int CapLengthAndVersion = 0x00, HcsParams1 = 0x04, HcsParams2 = 0x08, HccParams1 = 0x10;
    private const int DoorbellOffset = 0x14, RuntimeOffset = 0x18;

    // Operational registers, and their bits.
    private const int UsbCommand = 0x00, UsbStatus = 0x04, PageSize = 0x08, CommandRingControl = 0x18;
    private const int DeviceContextBaseArray = 0x30, Configure = 0x38, PortRegisters = 0x400;
    private const uint RunStop = 1 << 0, HostControllerReset = 1 << 1, InterrupterEnable = 1 << 2;
    private const uint Halted = 1 << 0, HostSystemError = 1 << 2, EventInterrupt = 1 << 3, ControllerNotReady = 1 << 11;

    // Interrupter 0's registers (runtime), and their bits.
    private const int InterrupterManagement = 0x20, InterrupterModeration = 0x24;
    private const int EventRingTableSize = 0x28, EventRingTableBase = 0x30, EventRingDequeue = 0x38;
    private const uint InterruptPending = 1 << 0, InterruptEnable = 1 << 1, EventHandlerBusy = 1 << 3;
    // How many events ProcessEvents reads before it moves the dequeue pointer: well short of the event ring's size.
    private const int ReportEvery = 16;

    // PORTSC bits. Writing 1 to a change bit clears it, and to PED disables the port: a write
    // starts from the bits that are safe to write back (Neutral).
    private const uint CurrentConnect = 1 << 0, PortEnabled = 1 << 1, PortReset = 1 << 4, PortPower = 1 << 9;
    private const uint ConnectChange = 1 << 17, ResetChange = 1 << 21, ChangeBits = 0x00FE_0000;
    private const uint PreservedBits = 0x4E00_FFE9 & ~PortReset;

    // Extended capabilities.
    private const byte LegacySupport = 1, SupportedProtocol = 2;

    private readonly PciFunction _function;
    private readonly byte* _registers, _operational, _runtime;
    private readonly uint* _doorbells;
    private readonly int _maxSlots, _maxPorts, _contextSize;
    private readonly bool _addresses64;
    private readonly string _version;
    // Each port's USB major version (2 or 3), from the Supported Protocol capabilities; by port number, from 1.
    private readonly byte[] _portVersions;

    private ulong* _contextBaseArray;
    private DmaBuffer _contextBaseArrayBuffer, _scratchpadArray;
    private readonly List<DmaBuffer> _scratchpads = new();
    private XhciRing _commandRing;
    private XhciEventRing _eventRing;
    private InterruptSignal _eventsSignal;
    private IrqSubscription _interrupt;
    private bool _legacyInterrupt;
    private string _interruptDescription = "polled";

    // What's waiting on events: commands by their TRB, transfers by their data and last TRBs.
    private readonly Dictionary<ulong, TaskCompletionSource<XhciTrb>> _commands = new();
    private readonly Dictionary<ulong, XhciTransfer> _transfers = new();

    // By port number: the device on it, and whether one's being attached.
    private readonly UsbDevice[] _portDevices;
    private readonly bool[] _attaching;

    /// <summary>Maps the controller's registers, and reads what it can do.</summary>
    public XhciController(PciFunction function) : base(function)
    {
        _function = function;
        var bar = function.Bar(0) as MemoryResource
            ?? throw new InvalidOperationException("its BAR 0 isn't memory");
        function.Command = (ushort)(function.Command | PciFunction.MemorySpaceEnable | PciFunction.BusMasterEnable);
        _registers = (byte*)KernelAddressSpace.MapPhysical(bar.Start, bar.Length, CacheMode.Uncached);

        uint lengthAndVersion = Read32(_registers, CapLengthAndVersion);
        _operational = _registers + (lengthAndVersion & 0xFF);
        uint version = lengthAndVersion >> 16;
        _version = $"{version >> 8:x}.{(version >> 4) & 0xF:x}" + ((version & 0xF) != 0 ? $"{version & 0xF:x}" : "");
        uint hcs1 = Read32(_registers, HcsParams1);
        _maxSlots = (int)(hcs1 & 0xFF);
        _maxPorts = (int)(hcs1 >> 24);
        uint hcc1 = Read32(_registers, HccParams1);
        _addresses64 = (hcc1 & 1) != 0;
        _contextSize = (hcc1 & (1 << 2)) != 0 ? 64 : 32;
        _doorbells = (uint*)(_registers + (Read32(_registers, DoorbellOffset) & ~3u));
        _runtime = _registers + (Read32(_registers, RuntimeOffset) & ~0x1Fu);

        _portVersions = new byte[_maxPorts + 1];
        _portDevices = new UsbDevice[_maxPorts + 1];
        _attaching = new bool[_maxPorts + 1];
        ReadExtendedCapabilities(hcc1 >> 16);
    }

    public override string ToString() =>
        $"xHCI {_version}, {_maxPorts} ports, {_maxSlots} slots, {_contextSize}-byte contexts, {_interruptDescription}";

    /// <summary>Walks the extended capabilities: takes the controller from the firmware (which may be using it for a legacy keyboard), and learns each port's USB version.</summary>
    private void ReadExtendedCapabilities(uint pointer)
    {
        if (pointer == 0)
            return;
        uint* capability = (uint*)_registers + pointer;
        // At most 256 of them: a bound, in case the list loops.
        for (int n = 0; n < 256; n++)
        {
            uint header = Volatile.Read(ref capability[0]);
            switch ((byte)header)
            {
                case LegacySupport:
                    TakeOwnership(capability);
                    break;
                case SupportedProtocol:
                    byte major = (byte)(header >> 24);
                    uint ports = Volatile.Read(ref capability[2]);
                    int first = (int)(ports & 0xFF), count = (int)((ports >> 8) & 0xFF);
                    for (int port = first; port < first + count && port <= _maxPorts; port++)
                        _portVersions[port] = major;
                    break;
            }
            uint next = (header >> 8) & 0xFF;
            if (next == 0)
                break;
            capability += next;
        }
    }

    /// <summary>
    /// The legacy support capability's handoff: sets the OS-owned semaphore, and waits for the
    /// firmware to let go of the BIOS-owned one. Then no SMI the firmware set up comes.
    /// </summary>
    private void TakeOwnership(uint* capability)
    {
        const uint BiosOwned = 1 << 16, OsOwned = 1 << 24;
        uint value = Volatile.Read(ref capability[0]);
        if ((value & BiosOwned) != 0)
        {
            Volatile.Write(ref capability[0], value | OsOwned);
            // A second, at most; then the firmware's taken to be gone.
            for (int i = 0; i < 1000 && (Volatile.Read(ref capability[0]) & BiosOwned) != 0; i++)
                Clock.Stall(1000);
            if ((Volatile.Read(ref capability[0]) & BiosOwned) != 0)
            {
                Log.WriteLine($"csos: xhci: {_function.Address}: the firmware didn't hand the controller over; taking it anyway");
                Volatile.Write(ref capability[0], (Volatile.Read(ref capability[0]) & ~BiosOwned) | OsOwned);
            }
        }
        // No SMIs (their enables are bits 0, 4 and 13-15); and their status cleared (bits 29-31, by writing 1).
        uint control = Volatile.Read(ref capability[1]);
        Volatile.Write(ref capability[1], (control & ~0xE011u) | 0xE000_0000);
    }

    // Registers.
    private static uint Read32(byte* registers, int offset) => Volatile.Read(ref *(uint*)(registers + offset));
    private static void Write32(byte* registers, int offset, uint value) => Volatile.Write(ref *(uint*)(registers + offset), value);

    /// <summary>A 64-bit register, as two 32-bit writes, the low half first.</summary>
    private static void Write64(byte* registers, int offset, ulong value)
    {
        Write32(registers, offset, (uint)value);
        Write32(registers, offset + 4, (uint)(value >> 32));
    }

    private uint ReadOperational(int offset) => Read32(_operational, offset);
    private void WriteOperational(int offset, uint value) => Write32(_operational, offset, value);

    private uint ReadPort(int port) => Read32(_operational, PortRegisters + (port - 1) * 0x10);

    /// <summary>Writes to PORTSC the bits that are safe to write back, and the ones given (change bits to clear them, PR to reset).</summary>
    private void WritePort(int port, uint portStatus, uint bits) =>
        Write32(_operational, PortRegisters + (port - 1) * 0x10, (portStatus & PreservedBits) | bits);

    private void RingDoorbell(int slot, uint target) => Volatile.Write(ref _doorbells[slot], target);

    /// <summary>Sets the controller's memory up after a reset: the device context base array (with the scratchpad, if it wants one), the command ring, and the event ring for interrupter 0.</summary>
    private void SetUpMemory()
    {
        if ((ReadOperational(PageSize) & 1) == 0)
            throw new InvalidOperationException("it doesn't take 4 KiB pages");
        WriteOperational(Configure, (ReadOperational(Configure) & ~0xFFu) | (uint)_maxSlots);

        _contextBaseArrayBuffer = Allocate((ulong)(_maxSlots + 1) * 8);
        _contextBaseArray = (ulong*)_contextBaseArrayBuffer.Pointer;
        uint hcs2 = Read32(_registers, HcsParams2);
        int scratchpads = (int)(((hcs2 >> 21) & 0x1F) << 5 | (hcs2 >> 27));
        if (scratchpads > 0)
        {
            _scratchpadArray = Allocate((ulong)scratchpads * 8);
            for (int i = 0; i < scratchpads; i++)
            {
                var page = Allocate(PhysicalMemory.FrameSize);
                _scratchpads.Add(page);
                _scratchpadArray.WriteUInt64((ulong)i * 8, page.Physical);
            }
            _contextBaseArray[0] = _scratchpadArray.Physical;
        }
        Write64(_operational, DeviceContextBaseArray, _contextBaseArrayBuffer.Physical);

        _commandRing = new XhciRing();
        Check(_commandRing.Physical);
        Write64(_operational, CommandRingControl, _commandRing.Physical | 1);

        _eventRing = new XhciEventRing();
        Check(_eventRing.TablePhysical);
        Check(_eventRing.DequeuePhysical);
        _eventsSignal = new InterruptSignal(EventLoop.Main, ProcessEvents);
        Write32(_runtime, EventRingTableSize, XhciEventRing.TableSize);
        Write64(_runtime, EventRingDequeue, _eventRing.DequeuePhysical);
        Write64(_runtime, EventRingTableBase, _eventRing.TablePhysical);
        Write32(_runtime, InterrupterModeration, 0);
    }

    /// <summary>
    /// The controller's interrupts: an MSI-X or MSI message if there's an interrupt controller
    /// that takes them, otherwise its legacy interrupt if it's routed, otherwise none (and the
    /// event ring is polled). Interrupter 0 is enabled either way: polling reads the same ring.
    /// </summary>
    private bool SetUpInterrupts()
    {
        var vectors = MessageSignaledInterrupts.Enable(_function, 1, out var kind);
        IrqPin pin = null;
        if (vectors.Length > 0)
        {
            pin = vectors[0];
            pin.Configure(new IrqConfiguration(TriggerMode.Edge, Polarity.High));
            _interruptDescription = kind == MessageSignaledKind.MsiX ? "MSI-X" : "MSI";
        }
        else if (_function.LegacyInterrupt != null)
        {
            _legacyInterrupt = true;
            _function.Command = (ushort)(_function.Command & ~PciFunction.InterruptDisable);
            pin = _function.LegacyInterrupt.Pin;
            pin.Configure(_function.LegacyInterrupt.Configuration);
            _interruptDescription = $"INTx, {_function.LegacyInterrupt}";
        }
        _interrupt = pin?.Subscribe($"xhci:{_function.Address}", OnInterrupt);
        Write32(_runtime, InterrupterManagement, InterruptPending | InterruptEnable);
        return pin != null;
    }

    /// <summary>
    /// In the interrupt: acknowledges it (with a legacy interrupt, only if it was the
    /// controller's: IP says), and has the event loop read the event ring. A message clears IP
    /// itself; the line is cleared by writing IP back.
    /// </summary>
    private IrqResult OnInterrupt()
    {
        uint management = Read32(_runtime, InterrupterManagement);
        if (_legacyInterrupt && (management & InterruptPending) == 0)
            return IrqResult.NotMine;
        Write32(_runtime, InterrupterManagement, management | InterruptPending);
        WriteOperational(UsbStatus, EventInterrupt);
        _eventsSignal.Raise();
        return IrqResult.Handled;
    }

    /// <summary>
    /// On the event loop: handles every new event, telling the controller how far it's read every
    /// ReportEvery events, and once it's read them all (clearing Event Handler Busy, too).
    /// </summary>
    /// <remarks>
    /// Handling an event can make more while the ring is still being read: a transfer completed
    /// runs what awaited it, which may queue the next transfer, which the controller may finish
    /// before the ring is read again. If the dequeue pointer only moved at the end, the controller
    /// would see the ring fill up, and drop events.
    /// </remarks>
    private void ProcessEvents()
    {
        bool any = false;
        int unreported = 0;
        while (_eventRing.TryDequeue(out var e))
        {
            any = true;
            if (++unreported == ReportEvery)
            {
                Write64(_runtime, EventRingDequeue, _eventRing.DequeuePhysical);
                unreported = 0;
            }
            switch (e.Type)
            {
                case XhciTrbType.CommandCompletionEvent:
                    _commandRing.Complete(1);
                    if (_commands.Remove(e.Parameter, out var command))
                        command.TrySetResult(e);
                    break;
                case XhciTrbType.TransferEvent:
                    OnTransferEvent(e);
                    break;
                case XhciTrbType.PortStatusChangeEvent:
                    _ = PortChangedAsync((int)(e.Parameter >> 24) & 0xFF);
                    break;
                case XhciTrbType.HostControllerEvent:
                    Log.WriteLine($"csos: xhci: {_function.Address}: host controller event: {XhciTrb.CompletionName(e.CompletionCode)}");
                    break;
            }
        }
        if (any)
            Write64(_runtime, EventRingDequeue, _eventRing.DequeuePhysical | EventHandlerBusy);
    }

    /// <summary>
    /// A transfer's TRB is done. A short data stage says how much moved; the last TRB ends the
    /// transfer. An error halts the endpoint: the transfer fails, as does whatever else was on
    /// its ring, once the endpoint's been reset and moved past them.
    /// </summary>
    private void OnTransferEvent(XhciTrb e)
    {
        if (!_transfers.TryGetValue(e.Parameter, out var transfer))
            return;
        byte code = e.CompletionCode;
        if (code is XhciTrb.Success or XhciTrb.ShortPacket)
        {
            int trb = transfer.Trbs.Length - 1;
            while (trb >= 0 && transfer.Trbs[trb] != e.Parameter)
                trb--;
            if (trb >= 0 && trb < transfer.DataOffsets.Length && transfer.DataOffsets[trb] >= 0)
                transfer.Transferred = transfer.DataOffsets[trb] + transfer.DataLengths[trb] - e.Residual;
            if (e.Parameter != transfer.LastTrb && !(code == XhciTrb.ShortPacket && transfer.EndsOnShortPacket))
                return;
            if (transfer.Transferred < 0)
                transfer.Transferred = transfer.Length;
            Finish(transfer);
            transfer.Completion.TrySetResult(transfer.Transferred);
            return;
        }
        Finish(transfer);
        string message = $"endpoint {transfer.Endpoint} of slot {transfer.Slot.Id}: {XhciTrb.CompletionName(code)}";
        Exception failure = code == XhciTrb.Stall ? new UsbStallException(message) : new UsbException(message);
        _ = RecoverAsync(transfer, failure);
    }

    /// <summary>Takes the transfer's TRBs off the books: the controller is done with them.</summary>
    private void Finish(XhciTransfer transfer)
    {
        foreach (ulong trb in transfer.Trbs)
            _transfers.Remove(trb);
        transfer.Ring.Complete(transfer.Trbs.Length);
    }

    /// <summary>The transfers on the ring (or, with none given, every one of the slot's); taken off the books.</summary>
    private List<XhciTransfer> TakeTransfers(XhciSlot slot, XhciRing ring)
    {
        var taken = new List<XhciTransfer>();
        foreach (var transfer in _transfers.Values)
        {
            if (transfer.Slot == slot && (ring == null || transfer.Ring == ring) && !taken.Contains(transfer))
                taken.Add(transfer);
        }
        foreach (var transfer in taken)
            Finish(transfer);
        return taken;
    }

    // Contexts: the input context is the input control context, then a device context (slot, then endpoints by index).
    private uint* InputControl(XhciSlot slot) => (uint*)slot.InputContext.Pointer;
    private uint* InputSlot(XhciSlot slot) => (uint*)(slot.InputContext.Pointer + _contextSize);
    private uint* InputEndpoint(XhciSlot slot, int index) => (uint*)(slot.InputContext.Pointer + (index + 1) * _contextSize);
    private uint* OutputSlot(XhciSlot slot) => (uint*)slot.DeviceContext.Pointer;

    // Endpoint states, in its output context's first word.
    private const uint EndpointRunning = 1, EndpointHalted = 2;

    private uint EndpointState(XhciSlot slot, int index) => ((uint*)(slot.DeviceContext.Pointer + index * _contextSize))[0] & 7;

    private void ClearInputContext(XhciSlot slot)
    {
        ulong* words = (ulong*)slot.InputContext.Pointer;
        for (int i = 0; i < 33 * _contextSize / 8; i++)
            words[i] = 0;
    }

    /// <summary>Gives the controller the slot's device context, and prepares the input context to address the device: its slot (speed, root port) and endpoint 0.</summary>
    private void PrepareAddressDevice(XhciSlot slot, int maxPacketSize0)
    {
        Check(slot.DeviceContext.Physical);
        Check(slot.InputContext.Physical);
        _contextBaseArray[slot.Id] = slot.DeviceContext.Physical;
        ClearInputContext(slot);
        InputControl(slot)[1] = 1 << 0 | 1 << 1;
        uint* slotContext = InputSlot(slot);
        slotContext[0] = slot.SpeedId << 20 | 1u << 27; // one context entry: endpoint 0
        slotContext[1] = (uint)slot.Port << 16;
        slot.Rings[1] = new XhciRing();
        Check(slot.Rings[1].Physical);
        WriteEndpoint(slot, 1, 4, maxPacketSize0, 0, 0, 0, 8);
    }

    /// <summary>Prepares the input context to tell the controller endpoint 0's packets are bigger (or smaller).</summary>
    private void PrepareMaxPacketSize0(XhciSlot slot, int maxPacketSize0)
    {
        ClearInputContext(slot);
        InputControl(slot)[1] = 1 << 1;
        WriteEndpoint(slot, 1, 4, maxPacketSize0, 0, 0, 0, 8, keepDequeue: true);
    }

    /// <summary>Prepares the input context to add the endpoints (each with a new transfer ring) to the slot; dropping them first, if they're there already, which starts them over.</summary>
    private void PrepareConfigureEndpoints(XhciSlot slot, List<UsbEndpointDescriptor> endpoints, UsbSpeed speed, bool drop = false)
    {
        ClearInputContext(slot);
        uint add = 1 << 0;
        int last = 1;
        foreach (var endpoint in endpoints)
        {
            int index = EndpointIndex(endpoint.Number, endpoint.IsIn);
            add |= 1u << index;
            last = Math.Max(last, index);
            slot.Rings[index]?.Dispose();
            slot.Rings[index] = new XhciRing();
            Check(slot.Rings[index].Physical);
            int type = endpoint.TransferType == UsbTransferType.Control ? 4 : (int)endpoint.TransferType + (endpoint.IsIn ? 4 : 0);
            int burst = speed == UsbSpeed.High ? endpoint.ExtraTransactions : 0;
            bool periodic = endpoint.TransferType is UsbTransferType.Interrupt or UsbTransferType.Isochronous;
            int maxEsitPayload = periodic ? endpoint.MaxPacketSize * (burst + 1) : 0;
            WriteEndpoint(slot, index, type, endpoint.MaxPacketSize, IntervalOf(endpoint, speed), burst, maxEsitPayload,
                periodic ? endpoint.MaxPacketSize : 1024);
        }
        InputControl(slot)[1] = add;
        if (drop)
            InputControl(slot)[0] = add & ~1u;
        // The slot as it is, but with as many context entries as the last endpoint's index.
        uint* input = InputSlot(slot), output = OutputSlot(slot);
        for (int i = 0; i < 4; i++)
            input[i] = output[i];
        int entries = (int)((input[0] >> 27) & 0x1F);
        input[0] = (input[0] & ~(0x1Fu << 27)) | (uint)(last > entries ? last : entries) << 27;
        input[3] = 0;
    }

    private void WriteEndpoint(XhciSlot slot, int index, int type, int maxPacketSize, int interval, int burst, int maxEsitPayload, int averageTrbLength, bool keepDequeue = false)
    {
        uint* context = InputEndpoint(slot, index);
        context[0] = (uint)interval << 16 | (uint)(maxEsitPayload >> 16) << 24;
        // Three retries on errors (CErr), the type, max burst and packet size.
        context[1] = 3u << 1 | (uint)type << 3 | (uint)burst << 8 | (uint)maxPacketSize << 16;
        if (!keepDequeue)
        {
            ulong dequeue = slot.Rings[index].Physical | 1; // DCS: the ring's cycle state
            context[2] = (uint)dequeue;
            context[3] = (uint)(dequeue >> 32);
        }
        context[4] = (uint)averageTrbLength | (uint)(maxEsitPayload & 0xFFFF) << 16;
    }

    /// <summary>An endpoint's device context index: 1 for endpoint 0, and 2n (OUT) or 2n + 1 (IN) for endpoint n.</summary>
    private static int EndpointIndex(int number, bool isIn) => number == 0 ? 1 : number * 2 + (isIn ? 1 : 0);

    /// <summary>
    /// The endpoint context's Interval: how often the controller services it, as 2 to its power
    /// in 125 µs units. A low or full speed interrupt endpoint's bInterval is in milliseconds; a
    /// high or super speed one's, and isochronous ones', is already a power (less one).
    /// </summary>
    private static int IntervalOf(UsbEndpointDescriptor endpoint, UsbSpeed speed)
    {
        int interval = Math.Max((int)endpoint.Interval, 1);
        switch (endpoint.TransferType)
        {
            case UsbTransferType.Interrupt when speed is UsbSpeed.Low or UsbSpeed.Full:
                int exponent = 3;
                while (exponent < 10 && 1 << (exponent + 1) <= interval * 8)
                    exponent++;
                return exponent;
            case UsbTransferType.Isochronous when speed == UsbSpeed.Full:
                return interval + 2 < 18 ? interval + 2 : 18;
            case UsbTransferType.Interrupt or UsbTransferType.Isochronous:
                return interval - 1 < 15 ? interval - 1 : 15;
            default:
                return 0;
        }
    }

    /// <summary>
    /// Halts the controller, and frees what it was given: for a controller that couldn't be
    /// started. (One that's running is never stopped: the devices on it are in use.)
    /// </summary>
    public void Dispose()
    {
        WriteOperational(UsbCommand, ReadOperational(UsbCommand) & ~(RunStop | InterrupterEnable));
        for (int i = 0; i < 100 && (ReadOperational(UsbStatus) & Halted) == 0; i++)
            Clock.Stall(1000);
        _interrupt?.Dispose();
        _interrupt = null;
        if ((ReadOperational(UsbStatus) & Halted) == 0)
        {
            // It may still be using its memory: that's left to it.
            Log.WriteLine($"csos: xhci: {_function.Address}: it didn't halt");
            return;
        }
        _commandRing?.Dispose();
        _eventRing?.Dispose();
        _contextBaseArrayBuffer?.Dispose();
        _scratchpadArray?.Dispose();
        foreach (var page in _scratchpads)
            page.Dispose();
        _scratchpads.Clear();
        _commandRing = null;
        _eventRing = null;
        _contextBaseArrayBuffer = _scratchpadArray = null;
    }

    /// <summary>The slot's disabled: the controller's done with its contexts.</summary>
    private void ReleaseSlot(XhciSlot slot) => _contextBaseArray[slot.Id] = 0;

    /// <summary>DMA memory the controller can reach: below 4 GiB, if it only takes 32-bit addresses.</summary>
    private DmaBuffer Allocate(ulong length)
    {
        var buffer = new DmaBuffer(length);
        Check(buffer.Physical);
        return buffer;
    }

    private void Check(ulong physical)
    {
        if (!_addresses64 && physical >> 32 != 0)
            throw new InvalidOperationException($"it takes 32-bit addresses, and memory for it is at 0x{physical:x}");
    }
}
