using Csos.Kernel.Threading;
using System.Threading;
using System.Threading.Tasks;
using Csos.Hardware;
using Csos.Kernel.Devices;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Tasks;

namespace Csos.Kernel.Drivers;

/// <summary>
/// A 16550 driven by its interrupts. What's written waits in a ring, which the interrupt feeds
/// the transmitter from whenever it's empty; what's received is taken in the interrupt, and
/// handed on to ReadAsync on the event loop.
/// </summary>
/// <remarks>
/// Writing never waits for the interrupt: it may be the log, written to from anywhere (an
/// interrupt handler, with interrupts off). When the ring's full, the writer polls the
/// transmitter until there's room; Flush polls it until the ring's empty, for a panic, which
/// halts with interrupts off. The port's lock guards the rings, taken with interrupts disabled
/// (the handler takes it too); Flush goes on without it if its processor holds it already (a
/// panic in the middle of writing).
/// </remarks>
internal sealed class Ns16550Port
{
    private const int TransmitCapacity = 4096, ReceiveCapacity = 256;

    private readonly Ns16550Uart _uart;
    private readonly int _fifoSize;
    // What's written and not yet handed to the transmitter: _transmitCount bytes from _transmitHead.
    private readonly byte[] _transmit = new byte[TransmitCapacity];
    private int _transmitHead, _transmitCount;
    // Whether the transmitter-empty interrupt is enabled: while there's something to send.
    private bool _transmitInterrupt;
    // What's received, and not yet handed on by the event loop: the interrupt's side of it.
    private readonly byte[] _receive = new byte[ReceiveCapacity];
    private int _receiveHead, _receiveCount;
    private readonly InterruptSignal _received;
    private readonly AsyncQueue<byte> _receivedQueue = new(1024);
    private readonly IrqSubscription _subscription;
    private readonly SpinLock _lock = new("ns16550");

    /// <summary>Takes the UART (set up) over, interrupting on the IRQ.</summary>
    public Ns16550Port(Ns16550Uart uart, IrqResource irq)
    {
        _uart = uart;
        _fifoSize = uart.HasFifos ? Ns16550Uart.FifoSize : 1;
        _received = new InterruptSignal(EventLoop.Main, HandOnReceived);
        // Drop what came in before there was anyone to take it.
        while (uart.TryReceive(out _))
        {
        }
        irq.Pin.Configure(irq.Configuration);
        _subscription = irq.Pin.Subscribe("ns16550", OnInterrupt);
        using (_lock.LockDisablingInterrupts())
            uart.EnableInterrupts(transmit: false);
    }

    /// <summary>The next byte received: now if one's waiting, or when one comes. (At most 1024 wait: more are dropped.)</summary>
    public Task<byte> ReadAsync(CancellationToken cancellationToken = default) => _receivedQueue.TakeAsync(cancellationToken);

    /// <summary>Queues the byte to be sent (polling the transmitter until there's room, if the ring's full).</summary>
    public void Write(byte value)
    {
        using var _ = _lock.LockDisablingInterrupts();
        while (_transmitCount == TransmitCapacity)
            FeedTransmitterWhenEmpty();
        _transmit[(_transmitHead + _transmitCount) % TransmitCapacity] = value;
        _transmitCount++;
        if (!_transmitInterrupt)
            FeedTransmitter();
    }

    /// <summary>Sends everything queued, polling the transmitter: for a panic, about to halt with interrupts off.</summary>
    public void Flush()
    {
        if (_lock.IsHeldByThisProcessor)
        {
            FlushLocked();
            return;
        }
        using var _ = _lock.LockDisablingInterrupts();
        FlushLocked();
    }

    private void FlushLocked()
    {
        while (_transmitCount > 0)
            FeedTransmitterWhenEmpty();
    }

    // ---- With the lock held ----

    private void FeedTransmitterWhenEmpty()
    {
        while (!_uart.CanTransmit)
            Cpu.Pause();
        FeedTransmitter();
    }

    /// <summary>
    /// If the transmitter's empty, hands it what it takes from the ring; then has it interrupt
    /// when it's empty again if there's more to send, and not if there isn't.
    /// </summary>
    private void FeedTransmitter()
    {
        if (_uart.CanTransmit)
        {
            for (int i = 0; i < _fifoSize && _transmitCount > 0; i++)
            {
                _uart.Send(_transmit[_transmitHead]);
                _transmitHead = (_transmitHead + 1) % TransmitCapacity;
                _transmitCount--;
            }
        }
        bool wanted = _transmitCount > 0;
        if (wanted != _transmitInterrupt)
        {
            _transmitInterrupt = wanted;
            _uart.EnableInterrupts(transmit: wanted);
        }
    }

    /// <summary>In the interrupt (no allocating): takes what's received, and feeds the transmitter, until nothing's pending.</summary>
    private IrqResult OnInterrupt()
    {
        using var _ = _lock.LockDisablingInterrupts();
        bool mine = false;
        // Bounded, should the UART never say it's done.
        for (int i = 0; i < 64 && _uart.TakeInterrupt(); i++)
        {
            mine = true;
            while (_uart.TryReceive(out byte value))
            {
                if (_receiveCount < ReceiveCapacity)
                {
                    _receive[(_receiveHead + _receiveCount) % ReceiveCapacity] = value;
                    _receiveCount++;
                }
            }
            FeedTransmitter();
        }
        if (_receiveCount > 0)
            _received.Raise();
        return mine ? IrqResult.Handled : IrqResult.NotMine;
    }

    /// <summary>On the event loop: hands on what the interrupt received.</summary>
    private void HandOnReceived()
    {
        while (true)
        {
            byte value;
            using (_lock.LockDisablingInterrupts())
            {
                if (_receiveCount == 0)
                    return;
                value = _receive[_receiveHead];
                _receiveHead = (_receiveHead + 1) % ReceiveCapacity;
                _receiveCount--;
            }
            _receivedQueue.TryAdd(value);
        }
    }

    public override string ToString() => _uart.ToString();
}
