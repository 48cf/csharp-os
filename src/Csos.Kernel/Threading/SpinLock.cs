using System.Threading;
using Csos.Hardware;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Processors;

namespace Csos.Kernel.Threading;

/// <summary>
/// A lock for short stretches of code, which spins until it's free rather than blocking: what
/// guards what processors share where blocking isn't an option (in the scheduler, the heap, an
/// interrupt handler). <c>using (spinLock.Lock()) { ... }</c>.
/// </summary>
/// <remarks>
/// <para>
/// While it's held, the holder isn't preempted (so it holds it as briefly as it can, and others
/// spin for little). If an interrupt handler takes the lock too, everyone else must take it with
/// <see cref="LockDisablingInterrupts"/>: otherwise the handler, interrupting the holder, would
/// spin forever for a lock that only its own processor could release.
/// </para>
/// <para>
/// It isn't recursive: a processor taking a lock it holds (taking it again, or a handler taking it
/// from under the code it interrupted) stops the kernel, rather than spin forever.
/// </para>
/// </remarks>
internal sealed class SpinLock(string name)
{
    private int _held;
    // Which processor holds it, to tell taking it twice from waiting for another processor.
    private Processor _holder;

    public string Name { get; } = name;

    /// <summary>Whether this processor holds it.</summary>
    public bool IsHeldByThisProcessor => Volatile.Read(ref _held) != 0 && _holder != null && _holder == Processor.Current;

    /// <summary>Takes the lock, disabling preemption until the guard releases it.</summary>
    public Scope Lock()
    {
        var preemption = Preemption.Disable();
        Acquire();
        return new Scope(this, preemption, disabledInterrupts: false, interruptsWereEnabled: false);
    }

    /// <summary>
    /// Takes the lock with interrupts disabled until the guard releases it (enabled again then, if
    /// they were before): for a lock an interrupt handler takes too.
    /// </summary>
    public Scope LockDisablingInterrupts()
    {
        bool enabled = Cpu.InterruptsEnabled;
        Cpu.DisableInterrupts();
        Acquire();
        return new Scope(this, default, disabledInterrupts: true, interruptsWereEnabled: enabled);
    }

    private void Acquire()
    {
        var processor = Processor.Current;
        if (processor != null && Volatile.Read(ref _held) != 0 && _holder == processor)
        {
            // No allocating: this may be the heap's lock.
            Log.Write("csos: panic: processor ");
            Log.WriteDecimal((ulong)processor.Id);
            Log.Write(" took spin lock ");
            Log.Write(Name);
            Log.Write(" while it held it (again, or from an interrupt handler: take it with interrupts disabled)\n");
            Panic.Stop();
        }
        while (Interlocked.CompareExchange(ref _held, 1, 0) != 0)
        {
            // Only read while it's held, so waiting doesn't keep taking the cache line from the holder.
            // A collection may want this processor stopped meanwhile, which it can't be
            // interrupted for if interrupts are off (and the collector may hold this lock).
            while (Volatile.Read(ref _held) != 0)
            {
                Cpu.Pause();
                CollectionPause.StopIfAsked();
            }
        }
        _holder = processor;
    }

    /// <summary>Takes the lock with interrupts disabled, without a guard (for a hook, such as the heap's); returns whether they were enabled, for <see cref="ExitRestoringInterrupts"/>.</summary>
    internal bool EnterDisablingInterrupts()
    {
        bool enabled = Cpu.InterruptsEnabled;
        Cpu.DisableInterrupts();
        Acquire();
        return enabled;
    }

    /// <summary>Releases the lock EnterDisablingInterrupts took, enabling interrupts again if they were before.</summary>
    internal void ExitRestoringInterrupts(bool interruptsWereEnabled)
    {
        Release();
        InterruptState.Restore(interruptsWereEnabled);
    }

    /// <summary>
    /// Releases the lock without a guard: for the scheduler, whose lock is held across a thread
    /// switch, and released by the thread switched to.
    /// </summary>
    internal void Release()
    {
        _holder = null;
        Volatile.Write(ref _held, 0);
    }

    /// <summary>From SpinLock.Lock or LockDisablingInterrupts: disposing it releases the lock.</summary>
    public readonly ref struct Scope
    {
        private readonly SpinLock _lock;
        private readonly PreemptionDisabled _preemption;
        private readonly bool _disabledInterrupts;
        private readonly bool _interruptsWereEnabled;

        internal Scope(SpinLock spinLock, PreemptionDisabled preemption, bool disabledInterrupts, bool interruptsWereEnabled)
        {
            _lock = spinLock;
            _preemption = preemption;
            _disabledInterrupts = disabledInterrupts;
            _interruptsWereEnabled = interruptsWereEnabled;
        }

        public void Dispose()
        {
            if (_lock == null)
                return;
            _lock.Release();
            if (_disabledInterrupts)
                InterruptState.Restore(_interruptsWereEnabled);
            else
                _preemption.Dispose();
        }
    }
}
