using Csos.Kernel.Processors;
using Csos.Kernel.Threading;
using System;
using System.Collections.Generic;

namespace Csos.Kernel.Interrupts;

/// <summary>How an interrupt line signals. None: the controller doesn't let it be chosen.</summary>
internal enum TriggerMode { None, Edge, Level }

/// <summary>Which level of an interrupt line is active. None: the controller doesn't let it be chosen.</summary>
internal enum Polarity { None, High, Low }

/// <summary>How an interrupt line is to be programmed.</summary>
internal readonly struct IrqConfiguration(TriggerMode trigger, Polarity polarity)
{
    public TriggerMode Trigger { get; } = trigger;
    public Polarity Polarity { get; } = polarity;

    public bool IsCompatible(IrqConfiguration other) => Trigger == other.Trigger && Polarity == other.Polarity;

    public override string ToString() => $"{Trigger}, active {Polarity}";
}

/// <summary>What an interrupt handler says about an interrupt.</summary>
internal enum IrqResult
{
    /// <summary>It was its device's interrupt, and it's handled.</summary>
    Handled,
    /// <summary>It wasn't its device's (on a shared line).</summary>
    NotMine,
}

/// <summary>A handler of an IRQ pin's interrupts, from IrqPin.Subscribe. Dispose to unsubscribe.</summary>
internal sealed class IrqSubscription : IDisposable
{
    internal IrqSubscription(IrqPin pin, string name, Func<IrqResult> handler)
    {
        Pin = pin;
        Name = name;
        Handler = handler;
    }

    public string Name { get; }

    /// <summary>The pin it's subscribed to; null once disposed.</summary>
    public IrqPin Pin { get; internal set; }

    internal Func<IrqResult> Handler { get; }

    /// <summary>
    /// Unmasks the line if it was masked for interrupting with nobody handling it: for a driver
    /// that has dealt with whatever its device was doing.
    /// </summary>
    public void Kick() => Pin?.Kick();

    public void Dispose() => Pin?.Unsubscribe(this);
}

/// <summary>
/// An interrupt controller's input line (not necessarily a physical pin): an I/O APIC input, a
/// GIC's interrupt, a PLIC source. The controller's subclass programs, masks and acknowledges it; this class calls the
/// handlers subscribed to it when its interrupt comes in.
/// </summary>
/// <remarks>
/// <para>
/// Handlers run in the interrupt, with interrupts disabled, and say before they return whether
/// it was their device's: several can share a line. Then the controller gets its end of
/// interrupt. A level-triggered line whose device is still asserting it interrupts again at once.
/// </para>
/// <para>
/// An interrupt nobody handles is just over. But a line that keeps interrupting with nobody
/// handling it (a device nobody drives, holding a level-triggered line) would keep the processor
/// busy: after RunawayLimit of them in a row, the line is masked, until a new subscriber comes
/// or one kicks it.
/// </para>
/// <para>
/// A pin's interrupts go to one processor, its target: the boot processor, unless it's routed to
/// another. A processor's own interrupts (its timer's, say) aren't routed: each processor takes its own.
/// </para>
/// <para>
/// The pin's lock guards it, taken with interrupts disabled: by the methods that change it, and
/// while the handlers run (so a handler mustn't subscribe to or kick its own pin).
/// </para>
/// </remarks>
internal abstract class IrqPin(string name)
{
    /// <summary>How many interrupts in a row nobody handles before the line is masked.</summary>
    public const int RunawayLimit = 100;

    // Why the line is masked, if it is.
    [Flags]
    private enum MaskReasons
    {
        None = 0,
        NotConfigured = 1,
        NoSubscribers = 2,
        Runaway = 4,
    }

    private readonly List<IrqSubscription> _subscriptions = new();
    private readonly SpinLock _lock = new($"irq pin {name}");
    private IrqConfiguration _configuration;
    private Processor _target;
    private MaskReasons _masked = MaskReasons.NotConfigured | MaskReasons.NoSubscribers;
    // Interrupts in a row nobody handled.
    private int _unhandledRun;

    public string Name { get; } = name;

    public bool IsConfigured => (_masked & MaskReasons.NotConfigured) == 0;

    /// <summary>Whether the line is masked, for whatever reason (not configured, nobody subscribed, runaway).</summary>
    public bool IsMasked => _masked != MaskReasons.None;

    /// <summary>
    /// The processor its interrupts go to: the boot processor, once it's configured, unless it's
    /// been routed to another. Null for a processor's own interrupts, which aren't routed.
    /// </summary>
    public Processor Target => _target;

    // ---- What the controller implements ----

    /// <summary>Programs the line's trigger mode and polarity, leaving it masked. Then it's routed, if it can be.</summary>
    protected abstract void Program(TriggerMode trigger, Polarity polarity);

    /// <summary>Whether its interrupts can be sent to a processor of its choosing: not a processor's own (local) ones.</summary>
    protected virtual bool IsRoutable => true;

    /// <summary>
    /// Sends the line's interrupts to the processor (with a vector of its own there, if it needs
    /// one): it's programmed, and masked. An interrupt already on its way to the processor it was
    /// sent to before may still come in there.
    /// </summary>
    protected virtual void Route(Processor target) { }

    protected abstract void Mask();
    protected abstract void Unmask();

    /// <summary>Tells the controller the interrupt has been handled (an APIC's end of interrupt, say).</summary>
    protected abstract void EndOfInterrupt();

    // ---- Configuring, and subscribing ----

    /// <summary>
    /// Programs the line, the first time; later, checks the configuration is the same (drivers
    /// sharing a line must agree on it).
    /// </summary>
    public void Configure(IrqConfiguration configuration)
    {
        using var _ = _lock.LockDisablingInterrupts();
        if (!IsConfigured)
        {
            if (IsRoutable)
                _target ??= Processor.Boot;
            Log.WriteLine(_target != null ? $"csos: irq: configuring {Name}: {configuration}, to {_target}" : $"csos: irq: configuring {Name}: {configuration}");
            Program(configuration.Trigger, configuration.Polarity);
            if (_target != null)
                Route(_target);
            _configuration = configuration;
            Change(clear: MaskReasons.NotConfigured);
        }
        else if (!_configuration.IsCompatible(configuration))
        {
            Panic.Halt($"IRQ pin {Name} is configured {_configuration}, and now {configuration}");
        }
    }

    /// <summary>
    /// Sends its interrupts to the processor (one that's started), from now on: masked while it's
    /// rerouted, if it's configured; otherwise once it is. An interrupt already on its way to the
    /// processor it went to may still come in there.
    /// </summary>
    public void RouteTo(Processor target)
    {
        if (target == null)
            throw new ArgumentNullException(nameof(target));
        if (!IsRoutable)
            throw new InvalidOperationException($"{Name} is a processor's own interrupt, which isn't routed");
        if (!target.IsStarted)
            throw new InvalidOperationException($"{target} hasn't started, so it can't take {Name}'s interrupts");
        using var _ = _lock.LockDisablingInterrupts();
        if (target == _target)
            return;
        if (IsConfigured)
        {
            Log.WriteLine($"csos: irq: routing {Name} to {target}");
            bool masked = IsMasked;
            if (!masked)
                Mask();
            try
            {
                Route(target);
            }
            finally
            {
                if (!masked)
                    Unmask();
            }
        }
        _target = target;
    }

    /// <summary>
    /// Has the handler called (in the interrupt, so it mustn't allocate) whenever the pin's
    /// interrupt comes in, until the subscription is disposed. Configure the pin first.
    /// </summary>
    public IrqSubscription Subscribe(string name, Func<IrqResult> handler)
    {
        var subscription = new IrqSubscription(this, name, handler);
        using (_lock.LockDisablingInterrupts())
        {
            _subscriptions.Add(subscription);
            // Someone new may handle what nobody did.
            _unhandledRun = 0;
            Change(clear: MaskReasons.NoSubscribers | MaskReasons.Runaway);
        }
        return subscription;
    }

    internal void Unsubscribe(IrqSubscription subscription)
    {
        using var _ = _lock.LockDisablingInterrupts();
        _subscriptions.Remove(subscription);
        subscription.Pin = null;
        if (_subscriptions.Count == 0)
            Change(set: MaskReasons.NoSubscribers);
    }

    internal void Kick()
    {
        using var _ = _lock.LockDisablingInterrupts();
        _unhandledRun = 0;
        Change(clear: MaskReasons.Runaway);
    }

    // ---- Interrupts coming in (in the interrupt: no allocating) ----

    /// <summary>The pin's interrupt came in: calls the handlers, then acknowledges it. The controller's dispatch calls this.</summary>
    public void Raise()
    {
        using var _ = _lock.LockDisablingInterrupts();
        // Masked, yet it came in: one the controller had latched before it was masked. Dropped.
        if (_masked == MaskReasons.None)
        {
            bool handled = false;
            foreach (var subscription in _subscriptions)
                handled |= subscription.Handler() == IrqResult.Handled;

            if (handled)
            {
                _unhandledRun = 0;
            }
            else if (++_unhandledRun == RunawayLimit)
            {
                Log.Write("csos: irq: masking ");
                Log.Write(Name);
                Log.WriteLine(": it keeps interrupting, and nobody handles it");
                Change(set: MaskReasons.Runaway);
            }
        }
        EndOfInterrupt();
    }

    /// <summary>Adds and removes reasons for the line to be masked, masking or unmasking it if that changes whether there are any.</summary>
    private void Change(MaskReasons set = MaskReasons.None, MaskReasons clear = MaskReasons.None)
    {
        bool wasMasked = _masked != MaskReasons.None;
        _masked = (_masked | set) & ~clear;
        bool masked = _masked != MaskReasons.None;
        if (masked && !wasMasked)
            Mask();
        else if (!masked && wasMasked)
            Unmask();
    }
}
