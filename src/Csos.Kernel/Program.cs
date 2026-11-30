using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Csos.Hardware;
using Csos.Kernel.Acpi;
using Csos.Kernel.Boot;
using Csos.Kernel.Devices;
using Csos.Kernel.Drivers;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Memory;
using Csos.Kernel.Tasks;
using Csos.Runtime;

namespace Csos.Kernel;

internal static unsafe partial class Program
{
    /// <summary>The kernel's entry point, called by platform/*/entry.S on the kernel's own stack, with floating point on.</summary>
    [UnmanagedCallersOnly]
    private static void Main(KernelImage* image)
    {
        Serial.Initialize();
        Serial.WriteLine("csos: hello from C#");
        if (Arch.IsAArch64)
            ExceptionVectors.Initialize(image);
        Exceptions.UnhandledExceptionHandler = &OnUnhandledException;

        if (!Limine.BaseRevisionSupported)
            Panic.Halt("the bootloader doesn't support Limine base revision 6");

        // Nothing may allocate until the heap is up.
        PhysicalMemory.Initialize();
        KernelAddressSpace.Initialize(image);
        KernelHeap.Initialize();
        InterruptState.Initialize();
        GC.SetStackTop((void*)image->StackTop);
        FdtDevices.Load();
        if (!Arch.IsX86_64)
        {
            // Where the console is the device tree's to say, there's been none until now.
            FdtDevices.StartConsole();
            Serial.WriteLine("csos: hello from C#");
            Serial.WriteLine($"csos: device tree: {FdtDevices.Tree?.Root.Property("model")?.AsString() ?? "none"}");
        }
        CheckHeap();
        CheckGarbageCollection();
        CheckExceptions();
        CheckLibrary();
        if (Arch.IsX86_64)
        {
            StartMachine();
        }
        else
        {
            // Devices aren't there yet on AArch64.
            CheckBreakpoint();
            EventLoop.Initialize();
            StartArmInterrupts();
            CheckAsync();
            RunFaultTests();
            Serial.WriteLine("csos: boot ok");
            EventLoop.Run(new TaskCompletionSource().Task);
        }
    }

    /// <summary>Starts the GIC and the timer, and checks they work: the timer ticks, and IRQ pins do what they should.</summary>
    private static void StartArmInterrupts()
    {
        if (FdtDevices.Tree == null || GicV3.Start(FdtDevices.Tree) == null)
            Panic.Halt("interrupts: no GICv3 in the device tree");
        Timer.Initialize();
        ulong start = Timer.Ticks;
        Timer.Sleep(10);
        Serial.WriteLine($"csos: interrupts: the generic timer ({Timer.CounterFrequency / 1000} kHz counter) at {Timer.Frequency} Hz, {Timer.Ticks - start} ticks in a 10-tick sleep");
        CheckIrqPins();
    }

    /// <summary>Checks that a breakpoint (an exception the kernel handles) returns, past the brk.</summary>
    private static void CheckBreakpoint()
    {
        ulong breakpoints = 0;
        ExceptionVectors.BreakpointHandler = frame => breakpoints++;
        Cpu.Breakpoint();
        Cpu.Breakpoint();
        ExceptionVectors.BreakpointHandler = null;
        Serial.WriteLine($"csos: exceptions: {breakpoints} breakpoints, at EL{Csos.Hardware.Arm64.SystemRegisters.ReadCurrentEl()}");
        if (breakpoints != 2)
            Panic.Halt("exceptions: the breakpoint handler didn't run twice");
    }

    /// <summary>For make fault-test: faults on purpose, if the command line says to.</summary>
    private static void RunFaultTests()
    {
        string commandLine = Limine.CommandLine ?? "";
        if (commandLine.Contains("test=page-fault"))
            CauseAPageFault(3);
        if (commandLine.Contains("test=stack-overflow"))
            OverflowTheStack(0);
    }

    /// <summary>Interrupts, the event loop and devices, then what the kernel does once it's up: echo the keyboard and mouse.</summary>
    private static void StartMachine()
    {
        EventLoop.Initialize();
        StartInterrupts();
        CheckAsync();
        string commandLine = Limine.CommandLine ?? "";
        if (commandLine.Contains("acpi-dump"))
            Acpi.Acpi.Dump();
        StartDevices();
        RunFaultTests();

        var framebuffers = Limine.Framebuffers;
        if (framebuffers != null && framebuffers->FramebufferCount > 0)
            Draw(framebuffers->Framebuffers[0]);
        else
            Serial.WriteLine("csos: no framebuffer");

        Serial.WriteLine("csos: boot ok");
        EventLoop.Run(Task.WhenAll(EchoKeysAsync(), EchoMouseAsync()));
    }

    /// <summary>Sets up interrupts, and checks they work: a breakpoint returns, and the timer ticks.</summary>
    private static void StartInterrupts()
    {
        Acpi.Acpi.Initialize();
        Madt.Initialize();
        Idt.Initialize();
        InterruptControllers.Initialize(allowApic: !(Limine.CommandLine ?? "").Contains("noapic"));
        ulong breakpoints = 0;
        Idt.Register(3, frame => breakpoints++);
        Cpu.Breakpoint();
        Idt.Register(3, null);

        Timer.Initialize();
        Keyboard.Initialize();
        Mouse.Initialize();
        ulong start = Timer.Ticks;
        Timer.Sleep(10);
        string clock = InterruptControllers.UsingApic ? $"the local APIC timer ({Timer.ApicTimerRate / 1000} kHz)" : "the PIT";
        Serial.WriteLine($"csos: interrupts: {breakpoints} breakpoint, {clock} at {Timer.Frequency} Hz, {Timer.Ticks - start} ticks in a 10-tick sleep");
        if (breakpoints != 1)
            Panic.Halt("interrupts: the breakpoint handler didn't run once");
        CheckIrqPins();
    }

    /// <summary>An IRQ pin no hardware is behind, raised by hand: to check what pins do.</summary>
    private sealed class SoftwarePin() : IrqPin("software")
    {
        protected override void Program(TriggerMode trigger, Polarity polarity) { }
        protected override void Mask() { }
        protected override void Unmask() { }
        protected override void EndOfInterrupt() { }

        public void RaiseNow()
        {
            using (InterruptState.Disable())
                Raise();
        }
    }

    /// <summary>Takes a software IRQ pin through what interrupts and handlers can do.</summary>
    private static void CheckIrqPins()
    {
        var pin = new SoftwarePin();
        bool maskedUntilConfigured = pin.IsMasked;
        pin.Configure(new IrqConfiguration(TriggerMode.Edge, Polarity.High));
        int firstCalls = 0, secondCalls = 0;
        var firstAnswer = IrqResult.Handled;
        using var first = pin.Subscribe("first", () =>
        {
            firstCalls++;
            return firstAnswer;
        });
        bool unmasked = !pin.IsMasked;

        // A line shared with another handler, whose interrupt it isn't.
        using (pin.Subscribe("second", () =>
        {
            secondCalls++;
            return IrqResult.NotMine;
        }))
        {
            pin.RaiseNow();
        }
        bool shared = firstCalls == 1 && secondCalls == 1;

        // Nobody's: just over, until it keeps happening. Then masked, until kicked.
        firstAnswer = IrqResult.NotMine;
        pin.RaiseNow();
        bool unhandled = !pin.IsMasked;
        for (int i = 1; i < IrqPin.RunawayLimit; i++)
            pin.RaiseNow();
        bool runaway = pin.IsMasked;
        first.Kick();
        bool kicked = !pin.IsMasked;

        Serial.WriteLine($"csos: irq pins: masked until configured {maskedUntilConfigured}, unmasked {unmasked}, shared {shared}, unhandled {unhandled}, runaway masked {runaway}, kicked {kicked}");
        if (!(maskedUntilConfigured && unmasked && shared && unhandled && runaway && kicked))
            Panic.Halt("irq pins: wrong");
    }

    /// <summary>For make fault-test: a page fault some calls deep, which stops the kernel with a backtrace.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void CauseAPageFault(int depth)
    {
        if (depth > 0)
        {
            CauseAPageFault(depth - 1);
            Serial.WriteLine("not reached");
            return;
        }
        *(int*)0xDEAD_0000 = 1;
    }

    /// <summary>For make fault-test: recurses until the stack overflows into its guard page (on x86-64, a double fault; on AArch64, a data abort, on the exception stack).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int OverflowTheStack(int depth)
    {
        Span<byte> frame = stackalloc byte[512];
        frame[depth % 512] = (byte)depth;
        return OverflowTheStack(depth + 1) + Use(frame);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int Use(Span<byte> bytes) => bytes[0];

    /// <summary>Uses the core library's strings, formatting and collections.</summary>
    private static void CheckLibrary()
    {
        var words = new System.Collections.Generic.Dictionary<string, int>();
        foreach (string word in "the quick brown fox jumps over the lazy dog the end".Split(' '))
        {
            words.TryGetValue(word, out int count);
            words[word] = count + 1;
        }
        var list = new System.Collections.Generic.List<string>();
        foreach (var (word, count) in words)
            list.Add($"{word}={count}");
        list.Sort((a, b) => string.CompareOrdinal(a, b));
        string text = string.Join(" ", list.ToArray());
        Serial.WriteLine($"csos: library: {words.Count} words, {text.Length} characters: {text.Substring(0, 27)}...");
        if (words["the"] != 3 || words.Count != 9)
            Panic.Halt("library: wrong word counts");
    }

    /// <summary>Creates some objects, to check that new works and they don't overlap.</summary>
    private static void CheckHeap()
    {
        Node<int> list = null;
        for (int i = 1; i <= 1000; i++)
            list = new Node<int>(i, list);

        long sum = 0;
        int count = 0;
        for (var node = list; node != null; node = node.Next)
        {
            sum += node.Value;
            count++;
        }

        Serial.Write("csos: heap: ");
        Serial.WriteDecimal((ulong)count);
        Serial.Write(" objects, values summing to ");
        Serial.WriteDecimal((ulong)sum);
        Serial.Write(", ");
        Serial.WriteDecimal(Heap.Used);
        Serial.WriteLine(" bytes used");
        if (count != 1000 || sum != 500500)
            Panic.Halt("heap: wrong, expected 1000 objects summing to 500500");

        // Enough to make the heap commit more memory a few times over.
        long total = 0;
        for (int i = 0; i < 64; i++)
        {
            var block = new long[16 * 1024];
            block[block.Length - 1] = i;
            total += block[block.Length - 1];
        }
        Serial.Write("csos: heap: ");
        Serial.WriteDecimal(Heap.Used / 1024);
        Serial.Write(" KiB used, ");
        Serial.WriteDecimal(Heap.Committed / 1024);
        Serial.WriteLine(" KiB committed");
        if (total != 63 * 64 / 2)
            Panic.Halt("heap: wrong values in big arrays");
    }

    /// <summary>Allocates several times the heap's size while keeping a list alive, to check that the collector frees garbage and nothing else.</summary>
    private static void CheckGarbageCollection()
    {
        Node<int> list = null;
        for (int i = 1; i <= 1000; i++)
            list = new Node<int>(i, list);

        // 1 GiB, in 64 KiB arrays, each dropped at once; and small objects held for a while by a delegate.
        long total = 0;
        for (int i = 0; i < 16 * 1024; i++)
        {
            var block = new byte[64 * 1024];
            block[i % block.Length] = 1;
            var node = new Node<int>(i, null);
            Func<int> value = () => node.Value;
            total += block[i % block.Length] + value() - i;
        }

        long sum = 0;
        for (var node = list; node != null; node = node.Next)
            sum += node.Value;
        Serial.Write("csos: gc: ");
        Serial.WriteDecimal(GC.CollectionCount);
        Serial.Write(" collections, ");
        Serial.WriteDecimal(Heap.Used / 1024);
        Serial.Write(" KiB used, ");
        Serial.WriteDecimal(Heap.Committed / (1024 * 1024));
        Serial.WriteLine(" MiB committed");
        if (sum != 500500 || total != 16 * 1024)
            Panic.Halt("gc: a live object was freed, or memory was reused while in use");
    }

    private sealed class Node<T>(T value, Node<T> next)
    {
        public T Value { get; } = value;
        public Node<T> Next { get; } = next;
    }

    /// <summary>Throws some exceptions and catches them, to check that they unwind.</summary>
    private static void CheckExceptions()
    {
        int caught = 0;
        int finallyRuns = 0;
        try
        {
            try { ThrowFrom(3); }
            finally { finallyRuns++; }
        }
        catch (InvalidOperationException) { caught++; }

        try { Serial.WriteDecimal((ulong)(100 / s_zero)); }
        catch (DivideByZeroException) { caught++; }

        try { Serial.WriteDecimal((ulong)s_noArray.Length); }
        catch (NullReferenceException) { caught++; }

        Serial.Write("csos: exceptions: caught ");
        Serial.WriteDecimal((ulong)caught);
        Serial.Write(", finally blocks run: ");
        Serial.WriteDecimal((ulong)finallyRuns);
        Serial.WriteLine("");
        if (caught != 3 || finallyRuns != 1)
            Panic.Halt("exceptions: wrong, expected 3 caught and 1 finally block run");
    }

    private static int s_zero;
    private static int[] s_noArray;

    /// <summary>Throws from depth frames down.</summary>
    private static void ThrowFrom(int depth)
    {
        if (depth == 0)
            throw new InvalidOperationException("thrown on purpose");
        ThrowFrom(depth - 1);
    }

    /// <summary>Fills the screen with a gradient.</summary>
    private static void Draw(Framebuffer* framebuffer)
    {
        Serial.Write("csos: framebuffer ");
        Serial.WriteDecimal(framebuffer->Width);
        Serial.Write("x");
        Serial.WriteDecimal(framebuffer->Height);
        Serial.Write(", ");
        Serial.WriteDecimal(framebuffer->Bpp);
        Serial.WriteLine(" bits per pixel");
        if (framebuffer->Bpp != 32)
            return;

        ulong width = framebuffer->Width;
        ulong height = framebuffer->Height;
        for (ulong y = 0; y < height; y++)
        {
            uint* row = (uint*)((byte*)framebuffer->Address + y * framebuffer->Pitch);
            for (ulong x = 0; x < width; x++)
            {
                uint red = (uint)(x * 255 / width);
                uint green = (uint)(y * 255 / height);
                uint blue = 0x80;
                row[x] = (red << framebuffer->RedMaskShift) | (green << framebuffer->GreenMaskShift) | (blue << framebuffer->BlueMaskShift);
            }
        }
    }

    /// <summary>What happens to an exception nothing catches: it's reported, and the kernel stops.</summary>
    private static void OnUnhandledException(Exception exception)
    {
        Serial.Write("csos: unhandled exception: ");
        Serial.WriteLine(exception.ToString());
        Panic.Stop();
    }
}
