using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Csos.Hardware;
using Csos.Kernel.Acpi;
using Csos.Kernel.Boot;
using Csos.Kernel.Devices;
using Csos.Kernel.Drivers;
using Csos.Kernel.Fdt;
using Csos.Kernel.Input;
using Csos.Kernel.Interrupts;
using Csos.Kernel.Memory;
using Csos.Kernel.Processors;
using Csos.Kernel.Tasks;
using Csos.Kernel.Threading;
using Csos.Kernel.Traps;
using Csos.Runtime;

namespace Csos.Kernel;

internal static unsafe partial class Program
{
    // AArch64's interrupt controller, which the other processors set themselves up with.
    private static GicV3 s_gic;

    /// <summary>The GICv3, on AArch64 (null elsewhere).</summary>
    internal static GicV3 Gic => s_gic;

    /// <summary>The kernel's entry point, which Start jumps to on the kernel's own stack, with floating point on.</summary>
    [UnmanagedCallersOnly]
    private static void Main(KernelImage* image)
    {
        Processor.StartBoot();
        DebugPort.Start();
        Log.WriteLine("csos: hello from C#");
        if (Arch.IsAArch64)
            ExceptionVectors.Initialize(image);
        else if (Arch.IsRiscV64)
            TrapVectors.Initialize(image);
        Exceptions.UnhandledExceptionHandler = &OnUnhandledException;

        if (!Limine.BaseRevisionSupported)
            Panic.Halt("the bootloader doesn't support Limine base revision 6");

        // Nothing may allocate until the heap is up.
        PhysicalMemory.Initialize();
        KernelAddressSpace.Initialize(image);
        KernelHeap.Initialize();
        GC.SetStackTop((void*)image->StackTop);
        Processor.InitializeBoot();
        Scheduler.Initialize(image);

        // Where the firmware gives a device tree, it says where the console is (what's been
        // written so far waits for it).
        FdtDevices.Load();
        FdtDevices.StartConsole();

        EventLoop.Initialize();
        StartInterrupts();
        Processor.StartOthers();
        if (FdtDevices.Tree == null && (Limine.CommandLine ?? "").Contains("acpi-dump"))
            Acpi.Acpi.Dump();
        StartDevices();
        RunFaultTests();
        EventLoop.Run(CheckThreadsAsync());
        EventLoop.Run(ShowDisksAsync());
        EventLoop.Run(ShowNetworkAsync());

        var framebuffers = Limine.Framebuffers;
        if (framebuffers != null && framebuffers->FramebufferCount > 0)
        {
            var framebuffer = framebuffers->Framebuffers[0];
            Draw(framebuffer);
            Pointer.SetBounds((int)framebuffer->Width, (int)framebuffer->Height);
        }
        else
        {
            Log.WriteLine("csos: no framebuffer");
        }

        Log.WriteLine("csos: boot ok");
        EventLoop.Run(Task.WhenAll(EchoKeysAsync(), EchoPointerAsync(), EchoSerialAsync()));
    }

    /// <summary>
    /// Starts the interrupt controllers, then the clock, and enables interrupts. On x86-64, the
    /// local and I/O APICs the MADT describes, or else (or with noapic on the command line) the
    /// 8259s, and the PC's clock; on AArch64, the GICv3 the device tree describes and the generic
    /// timer; on RISC-V, the boot hart's local interrupts and the PLIC behind them, and the SBI's
    /// timer.
    /// </summary>
    private static void StartInterrupts()
    {
        if (Arch.IsX86_64)
        {
            Acpi.Acpi.Initialize();
            Madt.Initialize();
            Idt.Initialize();
            GlobalIrqs.Start(allowApic: !(Limine.CommandLine ?? "").Contains("noapic"));
        }
        else if (FdtDevices.Tree == null)
        {
            Panic.Halt("interrupts: there's no device tree to say where the interrupt controllers are");
        }
        else if (Arch.IsRiscV64)
        {
            if (FdtInterruptControllers.StartRiscV(FdtDevices.Tree, Limine.RiscVBootHartId) == null)
                Log.WriteLine("csos: interrupts: no PLIC, so devices' interrupts won't come");
        }
        else if (FdtInterruptControllers.StartGic(FdtDevices.Tree) is not { } gic)
        {
            Panic.Halt("interrupts: no GICv3 in the device tree");
        }
        else
        {
            s_gic = gic;
        }
        InterProcessorInterrupts.Initialize(s_gic);

        if (Arch.IsX86_64)
            PcClock.Start();
        else if (Arch.IsRiscV64)
            FdtClocks.StartRiscV(FdtDevices.Tree, RiscVLocalInterrupts.Boot);
        else
            FdtClocks.StartArm(FdtDevices.Tree);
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

    /// <summary>For make fault-test: a page fault some calls deep, which stops the kernel with a backtrace.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CauseAPageFault(int depth)
    {
        if (depth > 0)
        {
            CauseAPageFault(depth - 1);
            Log.WriteLine("not reached");
            return;
        }
        *(int*)0xDEAD_0000 = 1;
    }

    /// <summary>For make fault-test: recurses until the stack overflows into its guard page (on x86-64, a double fault; on AArch64, a data abort, on the exception stack).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int OverflowTheStack(int depth)
    {
        Span<byte> frame = stackalloc byte[512];
        frame[depth % 512] = (byte)depth;
        return OverflowTheStack(depth + 1) + Use(frame);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Use(Span<byte> bytes) => bytes[0];

    /// <summary>Fills the screen with a gradient.</summary>
    private static void Draw(Framebuffer* framebuffer)
    {
        Log.Write("csos: framebuffer ");
        Log.WriteDecimal(framebuffer->Width);
        Log.Write("x");
        Log.WriteDecimal(framebuffer->Height);
        Log.Write(", ");
        Log.WriteDecimal(framebuffer->Bpp);
        Log.WriteLine(" bits per pixel");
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
        Log.Write("csos: unhandled exception: ");
        Log.WriteLine(exception.ToString());
        Panic.Stop();
    }
}
