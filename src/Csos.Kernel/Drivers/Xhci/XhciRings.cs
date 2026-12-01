using System;
using System.Threading;
using Csos.Kernel.Memory;

namespace Csos.Kernel.Drivers.Xhci;

/// <summary>A TRB's type: bits 10-15 of its last word.</summary>
internal enum XhciTrbType : uint
{
    Normal = 1,
    SetupStage = 2,
    DataStage = 3,
    StatusStage = 4,
    Link = 6,
    EnableSlot = 9,
    DisableSlot = 10,
    AddressDevice = 11,
    ConfigureEndpoint = 12,
    EvaluateContext = 13,
    ResetEndpoint = 14,
    StopEndpoint = 15,
    SetTrDequeuePointer = 16,
    NoOp = 23,
    TransferEvent = 32,
    CommandCompletionEvent = 33,
    PortStatusChangeEvent = 34,
    HostControllerEvent = 37,
}

/// <summary>
/// A transfer request block: 16 bytes, which every ring holds. The parameter (a pointer, or a
/// setup packet), a status word (a length, or an event's completion code), and a control word
/// (its type, flags, and the cycle bit that says whose it is).
/// </summary>
internal readonly struct XhciTrb(ulong parameter, uint status, uint control)
{
    // Control word flags.
    public const uint Cycle = 1 << 0, ToggleCycle = 1 << 1, InterruptOnShortPacket = 1 << 2, Chain = 1 << 4;
    public const uint InterruptOnCompletion = 1 << 5, ImmediateData = 1 << 6;
    /// <summary>A Data or Status stage's direction (and a transfer event's ED flag is bit 2).</summary>
    public const uint DirectionIn = 1 << 16;

    // Completion codes.
    public const byte Success = 1, DataBufferError = 2, BabbleDetected = 3, TransactionError = 4, TrbError = 5;
    public const byte Stall = 6, ShortPacket = 13, ContextStateError = 19;

    public ulong Parameter { get; } = parameter;
    public uint Status { get; } = status;
    public uint Control { get; } = control;

    public XhciTrbType Type => (XhciTrbType)((Control >> 10) & 0x3F);

    /// <summary>An event's completion code.</summary>
    public byte CompletionCode => (byte)(Status >> 24);

    /// <summary>A transfer event's bytes not transferred (of the TRB it points at).</summary>
    public int Residual => (int)(Status & 0xFF_FFFF);

    /// <summary>An event's (or a command's) slot.</summary>
    public int SlotId => (int)(Control >> 24);

    /// <summary>A transfer event's endpoint: its device context index.</summary>
    public int EndpointId => (int)((Control >> 16) & 0x1F);

    public static XhciTrb Of(XhciTrbType type, ulong parameter = 0, uint status = 0, uint flags = 0) =>
        new(parameter, status, (uint)type << 10 | flags);

    public static string CompletionName(byte code) => code switch
    {
        Success => "success",
        DataBufferError => "data buffer error",
        BabbleDetected => "babble",
        TransactionError => "USB transaction error",
        TrbError => "TRB error",
        Stall => "stall",
        ShortPacket => "short packet",
        ContextStateError => "context state error",
        9 => "no slots available",
        11 => "slot not enabled",
        12 => "endpoint not enabled",
        17 => "parameter error",
        _ => $"completion code {code}",
    };
}

/// <summary>
/// A ring the driver produces TRBs on and the controller consumes them from: the command ring,
/// or an endpoint's transfer ring. One page of TRBs, the last a link back to the first that
/// toggles the cycle bit: TRBs whose cycle bit matches the controller's cycle state are its to
/// run. Only the event loop touches it.
/// </summary>
internal sealed unsafe class XhciRing : IDisposable
{
    private const int Size = 256;

    private readonly DmaBuffer _buffer;
    private readonly XhciTrb* _trbs;
    private int _enqueue;
    private uint _cycle = XhciTrb.Cycle;

    public XhciRing()
    {
        _buffer = new DmaBuffer((ulong)(Size * sizeof(XhciTrb)));
        _trbs = (XhciTrb*)_buffer.Pointer;
        _trbs[Size - 1] = XhciTrb.Of(XhciTrbType.Link, _buffer.Physical, 0, XhciTrb.ToggleCycle);
    }

    /// <summary>Where it starts: the dequeue pointer the controller is first given (with the cycle state, 1).</summary>
    public ulong Physical => _buffer.Physical;

    /// <summary>Where the next TRB goes, and the cycle state there: where to move the controller's dequeue pointer to skip what's on the ring.</summary>
    public ulong EnqueuePhysical => _buffer.Physical + (ulong)(_enqueue * sizeof(XhciTrb));
    public bool CycleState => _cycle != 0;

    /// <summary>TRBs given to the controller and not yet completed.</summary>
    public int InFlight { get; private set; }

    /// <summary>
    /// Puts the TRBs on the ring (with its cycle bit), and returns where each went. The first TRB
    /// is handed over last, so the controller doesn't start on them until they're all there.
    /// </summary>
    public ulong[] Enqueue(params XhciTrb[] trbs)
    {
        // A link TRB per lap may be passed: always leave it, and one more, free.
        if (InFlight + trbs.Length > Size - 2)
            throw new InvalidOperationException($"a transfer ring with {InFlight} TRBs in flight has no room for {trbs.Length}");
        var addresses = new ulong[trbs.Length];
        int first = _enqueue;
        uint firstCycle = _cycle;
        for (int i = 0; i < trbs.Length; i++)
        {
            addresses[i] = EnqueuePhysical;
            var trb = trbs[i];
            uint control = (trb.Control & ~XhciTrb.Cycle) | (i == 0 ? firstCycle ^ XhciTrb.Cycle : _cycle);
            _trbs[_enqueue] = new XhciTrb(trb.Parameter, trb.Status, control);
            Advance(control & XhciTrb.Chain);
        }
        // Now the first TRB, by its control word, whose cycle bit was left wrong.
        uint* firstWords = (uint*)(_trbs + first);
        Volatile.Write(ref firstWords[3], firstWords[3] ^ XhciTrb.Cycle);
        InFlight += trbs.Length;
        return addresses;
    }

    /// <summary>The controller is done with TRBs it was given.</summary>
    public void Complete(int count) => InFlight = count > InFlight ? 0 : InFlight - count;

    /// <summary>The controller's been moved past everything on the ring (to <see cref="EnqueuePhysical"/>).</summary>
    public void Skipped() => InFlight = 0;

    /// <summary>
    /// Moves past the TRB just written, whose chain bit's given: a TD the link is in the middle of
    /// goes on past it, so the link has the bit too.
    /// </summary>
    private void Advance(uint chain)
    {
        _enqueue++;
        if (_enqueue == Size - 1)
        {
            // Hand the link over too, with the cycle state of the lap it ends, and start the next.
            uint* link = (uint*)(_trbs + _enqueue);
            Volatile.Write(ref link[3], (link[3] & ~(XhciTrb.Cycle | XhciTrb.Chain)) | chain | _cycle);
            _cycle ^= XhciTrb.Cycle;
            _enqueue = 0;
        }
    }

    /// <summary>Frees it: only once the controller no longer uses it (its slot is disabled).</summary>
    public void Dispose() => _buffer.Dispose();
}

/// <summary>
/// The ring the controller produces events on, and the driver consumes: one segment, in the
/// table interrupter 0 is given. Events whose cycle bit matches the consumer's cycle state are
/// new; the dequeue pointer, written back, tells the controller how far the driver has read.
/// </summary>
internal sealed unsafe class XhciEventRing : IDisposable
{
    private const int Size = 256;

    private readonly DmaBuffer _segment, _table;
    private readonly XhciTrb* _trbs;
    private int _dequeue;
    private uint _cycle = XhciTrb.Cycle;

    public XhciEventRing()
    {
        _segment = new DmaBuffer((ulong)(Size * sizeof(XhciTrb)));
        _trbs = (XhciTrb*)_segment.Pointer;
        // The segment table: one entry, the segment's address and its size in TRBs.
        _table = new DmaBuffer(16);
        _table.WriteUInt64(0, _segment.Physical);
        _table.WriteUInt32(8, Size);
    }

    /// <summary>The segment table's address (ERSTBA), and its size in entries (ERSTSZ).</summary>
    public ulong TablePhysical => _table.Physical;
    public const int TableSize = 1;

    /// <summary>Where the driver has read up to (ERDP).</summary>
    public ulong DequeuePhysical => _segment.Physical + (ulong)(_dequeue * sizeof(XhciTrb));

    /// <summary>The next event, if the controller has written one; moves past it.</summary>
    public bool TryDequeue(out XhciTrb trb)
    {
        uint* words = (uint*)(_trbs + _dequeue);
        if ((Volatile.Read(ref words[3]) & XhciTrb.Cycle) != _cycle)
        {
            trb = default;
            return false;
        }
        trb = new XhciTrb(Volatile.Read(ref *(ulong*)words), Volatile.Read(ref words[2]), Volatile.Read(ref words[3]));
        _dequeue++;
        if (_dequeue == Size)
        {
            _dequeue = 0;
            _cycle ^= XhciTrb.Cycle;
        }
        return true;
    }

    public void Dispose()
    {
        _segment.Dispose();
        _table.Dispose();
    }
}
