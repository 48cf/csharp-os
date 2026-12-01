using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Csos.Kernel.Devices;
using Csos.Kernel.Memory;
using Csos.Kernel.Pci;
using Csos.Kernel.Tasks;
using Csos.Kernel.Usb;

namespace Csos.Kernel.Drivers.Xhci;

// The controller's async code: apart from the rest, which is unsafe, since await isn't allowed in unsafe code.
internal sealed partial class XhciController
{
    /// <summary>How long a command, or a control transfer, may take before the controller's taken to be stuck.</summary>
    private const int CommandTimeout = 1000, ControlTimeout = 5000;

    /// <summary>
    /// Resets the controller and sets it up (its memory, its interrupts), runs it, and attaches
    /// the devices on its ports, one at a time. Devices plugged in later are attached as their
    /// ports say they've changed.
    /// </summary>
    public async Task StartAsync()
    {
        // Stopped, then reset: until it's ready, nothing else may be written.
        WriteOperational(UsbCommand, ReadOperational(UsbCommand) & ~RunStop);
        await WaitAsync(() => (ReadOperational(UsbStatus) & Halted) != 0, 100, "halt");
        WriteOperational(UsbCommand, HostControllerReset);
        await WaitAsync(() => (ReadOperational(UsbCommand) & HostControllerReset) == 0 && (ReadOperational(UsbStatus) & ControllerNotReady) == 0, 1000, "reset");

        SetUpMemory();
        bool interrupts = SetUpInterrupts();
        WriteOperational(UsbCommand, RunStop | InterrupterEnable);
        await WaitAsync(() => (ReadOperational(UsbStatus) & Halted) == 0, 100, "run");
        if (!interrupts)
            _ = PollAsync();
        Log.WriteLine($"csos: xhci: {_function.Address}: {this}");

        for (int port = 1; port <= _maxPorts; port++)
        {
            uint status = ReadPort(port);
            if ((status & PortPower) == 0)
                WritePort(port, status, PortPower);
            if ((ReadPort(port) & CurrentConnect) != 0)
                await AttachAsync(port);
        }
    }

    /// <summary>Without an interrupt: reads the event ring every tick, for as long as the controller runs.</summary>
    private async Task PollAsync()
    {
        while (true)
        {
            await Clock.Delay(1);
            ProcessEvents();
        }
    }

    /// <summary>A port's status changed (as an event says): attaches the device plugged into it, or detaches the one unplugged.</summary>
    private async Task PortChangedAsync(int port)
    {
        // A port being attached is the attaching's to look after: its reset changes it too.
        if (port < 1 || port > _maxPorts || _attaching[port])
            return;
        uint status = ReadPort(port);
        WritePort(port, status, status & ChangeBits);
        if ((status & ConnectChange) == 0)
            return;
        bool connected = (status & CurrentConnect) != 0;
        if (_portDevices[port] != null)
            await DetachAsync(port);
        if (connected)
            await AttachAsync(port);
    }

    /// <summary>
    /// Resets the port (a USB 2 one: a USB 3 port enables itself), enables a slot for the device
    /// on it, addresses it, and hands it to the bus to configure. A device that fails is
    /// reported, and left as far as it got.
    /// </summary>
    private async Task AttachAsync(int port)
    {
        // The port's change event may come while the ports are first being looked at.
        if (_attaching[port] || _portDevices[port] != null)
            return;
        _attaching[port] = true;
        try
        {
            uint status = ReadPort(port);
            WritePort(port, status, status & ChangeBits);
            if (_portVersions[port] != 3)
            {
                WritePort(port, ReadPort(port), PortReset);
                await WaitAsync(() => (ReadPort(port) & ResetChange) != 0, 500, $"port {port} to reset");
                WritePort(port, ReadPort(port), ResetChange);
            }
            await WaitAsync(() => (ReadPort(port) & PortEnabled) != 0, 1000, $"port {port} to be enabled");
            // The reset recovery time: 10 ms before the device need answer.
            await Clock.Delay(10);

            status = ReadPort(port);
            uint speedId = (status >> 10) & 0xF;
            var speed = speedId switch
            {
                1 => UsbSpeed.Full,
                2 => UsbSpeed.Low,
                3 => UsbSpeed.High,
                _ => UsbSpeed.Super,
            };
            var slotEvent = await CommandAsync(XhciTrb.Of(XhciTrbType.EnableSlot), "enabling a slot");
            var slot = new XhciSlot(slotEvent.SlotId, port, speedId);
            var device = new UsbDevice(this, $"usb{BusNumber}-{port}", speed, port) { HostControllerState = slot };
            slot.Device = device;
            _portDevices[port] = device;
            PrepareAddressDevice(slot, device.MaxPacketSize0);
            await CommandAsync(XhciTrb.Of(XhciTrbType.AddressDevice, slot.InputContext.Physical, 0, (uint)slot.Id << 24), $"addressing the device on port {port}");
            await UsbBus.AttachAsync(Device, device);
        }
        catch (Exception e)
        {
            Log.WriteLine($"csos: xhci: {_function.Address}: port {port}: couldn't attach the device: {e.Message}");
        }
        finally
        {
            _attaching[port] = false;
        }
        // Whatever changed meanwhile (it's been unplugged already, say).
        if ((ReadPort(port) & ConnectChange) != 0)
            _ = PortChangedAsync(port);
    }

    /// <summary>The device on the port is gone: its transfers fail, it leaves the device tree, and its slot is disabled.</summary>
    private async Task DetachAsync(int port)
    {
        var device = _portDevices[port];
        _portDevices[port] = null;
        UsbBus.Detach(device);
        var slot = (XhciSlot)device.HostControllerState;
        foreach (var transfer in TakeTransfers(slot, null))
            transfer.Completion.TrySetException(new UsbException($"{device.Name} was disconnected"));
        try
        {
            await CommandAsync(XhciTrb.Of(XhciTrbType.DisableSlot, 0, 0, (uint)slot.Id << 24), "disabling a slot");
            ReleaseSlot(slot);
            slot.Dispose();
        }
        catch (Exception e)
        {
            // Its memory is left to it: the controller may still be using it.
            Log.WriteLine($"csos: xhci: {_function.Address}: {e.Message}");
        }
    }

    /// <summary>Puts the command on the command ring, and rings the controller's doorbell; completes with its completion event, or throws if it failed.</summary>
    private async Task<XhciTrb> CommandAsync(XhciTrb command, string what)
    {
        ulong address = _commandRing.Enqueue(command)[0];
        var completion = new TaskCompletionSource<XhciTrb>();
        _commands[address] = completion;
        RingDoorbell(0, 0);
        if (!await CompletesWithinAsync(completion.Task, CommandTimeout))
        {
            _commands.Remove(address);
            throw new UsbException($"{what} timed out");
        }
        var e = completion.Task.Result;
        if (e.CompletionCode != XhciTrb.Success)
            throw new UsbException($"{what} failed: {XhciTrb.CompletionName(e.CompletionCode)}");
        return e;
    }

    protected internal override async Task<int> ControlTransferAsync(UsbDevice device, UsbSetupPacket setup, DmaBuffer data)
    {
        var slot = SlotOf(device);
        var ring = slot.Rings[1];
        int length = data == null ? 0 : setup.Length;
        if (data != null)
            CheckBuffer(data, length);
        // Transfer type: no data stage, OUT data, IN data. The status stage goes the other way from the data (IN if there's none).
        uint transferType = length == 0 ? 0u : setup.IsIn ? 3u : 2u;
        var trbs = new List<XhciTrb>
        {
            XhciTrb.Of(XhciTrbType.SetupStage, setup.ToUInt64(), 8, XhciTrb.ImmediateData | transferType << 16),
        };
        if (length > 0)
            trbs.Add(XhciTrb.Of(XhciTrbType.DataStage, data.Physical, (uint)length, XhciTrb.InterruptOnShortPacket | (setup.IsIn ? XhciTrb.DirectionIn : 0)));
        bool statusIn = length == 0 || !setup.IsIn;
        trbs.Add(XhciTrb.Of(XhciTrbType.StatusStage, 0, 0, XhciTrb.InterruptOnCompletion | (statusIn ? XhciTrb.DirectionIn : 0)));

        var addresses = ring.Enqueue(trbs.ToArray());
        var transfer = new XhciTransfer(slot, 1, ring, length, addresses, data)
        {
            DataOffsets = length > 0 ? [-1, 0, -1] : [-1, -1],
            DataLengths = length > 0 ? [0, length, 0] : [0, 0],
            LastTrb = addresses[addresses.Length - 1],
        };
        return await SubmitAsync(transfer, ControlTimeout, setup.ToString());
    }

    /// <summary>
    /// The transfer is one TD: a Normal TRB for each of the list's segments (cut so none is
    /// longer than 64 KiB or crosses a 64 KiB boundary), chained, the last interrupting on
    /// completion; each interrupts on a short packet, which ends the TD wherever it comes. Each
    /// TRB's TD Size is how many packets are left after it.
    /// </summary>
    protected internal override Task<int> TransferAsync(UsbEndpoint endpoint, ScatterGatherList data)
    {
        var slot = SlotOf(endpoint.Device);
        int index = EndpointIndex(endpoint.Descriptor.Number, endpoint.Descriptor.IsIn);
        var ring = slot.Rings[index] ?? throw new InvalidOperationException($"{endpoint} isn't configured");
        // A zero-length transfer is one TRB, of no data.
        DmaSegment[] pieces = data.Length == 0 ? [new DmaSegment(0, 0)] : data.Split(MaxTrbLength, MaxTrbLength);
        ulong maxPacket = endpoint.Descriptor.MaxPacketSize == 0 ? 1UL : endpoint.Descriptor.MaxPacketSize;
        ulong packets = (data.Length + maxPacket - 1) / maxPacket;
        var trbs = new XhciTrb[pieces.Length];
        var offsets = new int[pieces.Length];
        var lengths = new int[pieces.Length];
        ulong offset = 0;
        for (int i = 0; i < pieces.Length; i++)
        {
            var piece = pieces[i];
            if (piece.Length > 0)
                Check(piece.Physical);
            bool last = i == pieces.Length - 1;
            ulong after = (offset + piece.Length + maxPacket - 1) / maxPacket;
            uint tdSize = last ? 0 : (uint)Math.Min(31UL, packets - after);
            trbs[i] = XhciTrb.Of(XhciTrbType.Normal, piece.Physical, (uint)piece.Length | tdSize << 17,
                XhciTrb.InterruptOnShortPacket | (last ? XhciTrb.InterruptOnCompletion : XhciTrb.Chain));
            offsets[i] = (int)offset;
            lengths[i] = (int)piece.Length;
            offset += piece.Length;
        }
        var addresses = ring.Enqueue(trbs);
        var transfer = new XhciTransfer(slot, index, ring, (int)data.Length, addresses, data)
        {
            DataOffsets = offsets,
            DataLengths = lengths,
            LastTrb = addresses[addresses.Length - 1],
            EndsOnShortPacket = true,
        };
        // An interrupt endpoint's transfer waits as long as the device has nothing to say.
        return SubmitAsync(transfer, 0, endpoint.ToString());
    }

    /// <summary>The most a TRB's buffer has, and the boundary it mustn't cross: 64 KiB.</summary>
    private const ulong MaxTrbLength = 0x10000;

    /// <summary>Has the transfer's events awaited, and rings the endpoint's doorbell; completes with how many bytes moved.</summary>
    private async Task<int> SubmitAsync(XhciTransfer transfer, int timeout, string what)
    {
        foreach (ulong trb in transfer.Trbs)
            _transfers[trb] = transfer;
        RingDoorbell(transfer.Slot.Id, (uint)transfer.Endpoint);
        if (timeout > 0 && !await CompletesWithinAsync(transfer.Completion.Task, timeout))
        {
            // Stopped, and moved past, so it's not done later into memory that's been freed.
            Finish(transfer);
            await RecoverAsync(transfer, new UsbException($"{what} timed out"));
        }
        return await transfer.Completion.Task;
    }

    /// <summary>
    /// The transfer failed, halting its endpoint (or it's stuck, and the endpoint's to be
    /// stopped): resets the halted endpoint (or stops the running one), moves its dequeue
    /// pointer past everything on its ring, and fails the transfer and whatever else was on the ring.
    /// </summary>
    private async Task RecoverAsync(XhciTransfer transfer, Exception failure)
    {
        var skipped = TakeTransfers(transfer.Slot, transfer.Ring);
        try
        {
            uint target = (uint)transfer.Slot.Id << 24 | (uint)transfer.Endpoint << 16;
            uint state = EndpointState(transfer.Slot, transfer.Endpoint);
            if (state == EndpointHalted)
                await CommandAsync(XhciTrb.Of(XhciTrbType.ResetEndpoint, 0, 0, target), "resetting an endpoint");
            else if (state == EndpointRunning)
                await CommandAsync(XhciTrb.Of(XhciTrbType.StopEndpoint, 0, 0, target), "stopping an endpoint");
            var ring = transfer.Ring;
            await CommandAsync(XhciTrb.Of(XhciTrbType.SetTrDequeuePointer, ring.EnqueuePhysical | (ring.CycleState ? 1UL : 0), 0, target), "moving an endpoint's dequeue pointer");
            ring.Skipped();
        }
        catch (Exception e)
        {
            Log.WriteLine($"csos: xhci: {_function.Address}: couldn't recover endpoint {transfer.Endpoint} of slot {transfer.Slot.Id}: {e.Message}");
        }
        transfer.Completion.TrySetException(failure);
        foreach (var other in skipped)
            other.Completion.TrySetException(new UsbException($"a transfer before it on endpoint {transfer.Endpoint} failed: {failure.Message}"));
    }

    protected internal override Task SetMaxPacketSize0Async(UsbDevice device, int size)
    {
        var slot = SlotOf(device);
        PrepareMaxPacketSize0(slot, size);
        return CommandAsync(XhciTrb.Of(XhciTrbType.EvaluateContext, slot.InputContext.Physical, 0, (uint)slot.Id << 24), "evaluating endpoint 0's context");
    }

    protected internal override Task ConfigureEndpointsAsync(UsbDevice device, UsbConfigurationDescriptor configuration)
    {
        var slot = SlotOf(device);
        var endpoints = new List<UsbEndpointDescriptor>();
        foreach (var usbInterface in configuration.Interfaces)
        {
            if (usbInterface.AlternateSetting != 0)
                continue;
            foreach (var endpoint in usbInterface.Endpoints)
                endpoints.Add(endpoint);
        }
        if (endpoints.Count == 0)
            return Task.CompletedTask;
        PrepareConfigureEndpoints(slot, endpoints, device.Speed);
        return CommandAsync(XhciTrb.Of(XhciTrbType.ConfigureEndpoint, slot.InputContext.Physical, 0, (uint)slot.Id << 24), "configuring endpoints");
    }

    /// <summary>
    /// A halted endpoint is reset (which clears its toggle) and moved past what's on its ring;
    /// one that isn't is stopped, then dropped and added again, with a new ring.
    /// </summary>
    protected internal override async Task ResetEndpointAsync(UsbEndpoint endpoint)
    {
        var slot = SlotOf(endpoint.Device);
        int index = EndpointIndex(endpoint.Descriptor.Number, endpoint.Descriptor.IsIn);
        var ring = slot.Rings[index] ?? throw new InvalidOperationException($"{endpoint} isn't configured");
        uint target = (uint)slot.Id << 24 | (uint)index << 16;
        var skipped = TakeTransfers(slot, ring);
        try
        {
            uint state = EndpointState(slot, index);
            if (state == EndpointHalted)
            {
                await CommandAsync(XhciTrb.Of(XhciTrbType.ResetEndpoint, 0, 0, target), "resetting an endpoint");
                await CommandAsync(XhciTrb.Of(XhciTrbType.SetTrDequeuePointer, ring.EnqueuePhysical | (ring.CycleState ? 1UL : 0), 0, target), "moving an endpoint's dequeue pointer");
                ring.Skipped();
                return;
            }
            if (state == EndpointRunning)
                await CommandAsync(XhciTrb.Of(XhciTrbType.StopEndpoint, 0, 0, target), "stopping an endpoint");
            PrepareConfigureEndpoints(slot, [endpoint.Descriptor], endpoint.Device.Speed, drop: true);
            await CommandAsync(XhciTrb.Of(XhciTrbType.ConfigureEndpoint, slot.InputContext.Physical, 0, (uint)slot.Id << 24), "reconfiguring an endpoint");
        }
        finally
        {
            foreach (var transfer in skipped)
                transfer.Completion.TrySetException(new UsbException($"{endpoint} was reset"));
        }
    }

    private static XhciSlot SlotOf(UsbDevice device)
    {
        if (device.Disconnected)
            throw new UsbException($"{device.Name} was disconnected");
        return (XhciSlot)device.HostControllerState;
    }

    /// <summary>A transfer's one TRB can't cross a 64 KiB boundary.</summary>
    private void CheckBuffer(DmaBuffer buffer, int length)
    {
        if (length < 0 || (ulong)length > buffer.Length)
            throw new ArgumentOutOfRangeException(nameof(length), $"{length} bytes of a {buffer.Length}-byte buffer");
        if ((buffer.Physical & 0xFFFF) + (ulong)length > 0x10000)
            throw new ArgumentException($"{length} bytes at 0x{buffer.Physical:x} cross a 64 KiB boundary");
        Check(buffer.Physical);
    }

    private static async Task<bool> CompletesWithinAsync(Task task, int milliseconds)
    {
        if (task.IsCompleted)
            return true;
        await Task.WhenAny(task, Clock.Delay(milliseconds));
        return task.IsCompleted;
    }

    /// <summary>Waits (asynchronously, a tick at a time) until the condition holds; throws if it doesn't within the milliseconds.</summary>
    private static async Task WaitAsync(Func<bool> condition, int milliseconds, string what)
    {
        ulong deadline = Clock.Milliseconds + (ulong)milliseconds;
        while (!condition())
        {
            if (Clock.Milliseconds > deadline)
                throw new UsbException($"timed out waiting for {what}");
            await Clock.Delay(1);
        }
    }
}

/// <summary>Drives xHCI controllers: PCI functions of class 0c:03, programming interface 30.</summary>
[Driver]
internal sealed class XhciDriver : Driver<PciFunction>
{
    private const byte SerialBusController = 0x0C, UsbController = 0x03, Xhci = 0x30;

    public override string Name => "xhci";

    public override DeviceMatch[] Matches { get; } = [PciMatch.Class(SerialBusController, UsbController, Xhci)];

    protected override async Task StartAsync(PciFunction device)
    {
        var controller = new XhciController(device);
        try
        {
            await controller.StartAsync();
        }
        catch
        {
            controller.Dispose();
            throw;
        }
    }
}
