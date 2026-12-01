namespace Csos.Kernel.Startup;

// The stages of the kernel's startup, which its tasks require and provide. Before any of them,
// Main has the boot processor's processor statics, the debug port, the trap vectors (on AArch64
// and RISC-V) and the stack's top for the collector, and nothing may allocate.

/// <summary>Physical memory is tracked: frames can be allocated.</summary>
internal abstract class PhysicalMemoryReady : StartupStage;

/// <summary>The kernel runs on its own page tables, and physical memory can be mapped into them.</summary>
internal abstract class AddressSpaceReady : StartupStage;

/// <summary>The heap is up: objects can be allocated, and locks created.</summary>
internal abstract class HeapReady : StartupStage;

/// <summary>The boot processor has its Processor.</summary>
internal abstract class BootProcessorReady : StartupStage;

/// <summary>What's running is the boot thread, and threads can be created and scheduled.</summary>
internal abstract class SchedulerReady : StartupStage;

/// <summary>The device tree the bootloader passed on, if any, is read (FdtDevices.Tree).</summary>
internal abstract class DeviceTreeLoaded : StartupStage;

/// <summary>The boot thread is the event loop's: drivers' work can be posted to it.</summary>
internal abstract class EventLoopReady : StartupStage;

/// <summary>On x86-64: the ACPI tables are found, if there are any.</summary>
internal abstract class AcpiTablesFound : StartupStage;

/// <summary>On x86-64: the MADT's processors, interrupt controllers and overrides are read.</summary>
internal abstract class MadtRead : StartupStage;

/// <summary>On x86-64: the GDT and the IDT are loaded, and handlers can be registered for vectors.</summary>
internal abstract class InterruptVectorsReady : StartupStage;

/// <summary>The boot processor's interrupt controllers are up, every line masked until a driver subscribes to it.</summary>
internal abstract class InterruptControllersReady : StartupStage;

/// <summary>Inter-processor interrupts come to their handler, on the boot processor (and each other as it starts).</summary>
internal abstract class InterProcessorInterruptsReady : StartupStage;

/// <summary>The clock counts, the timer interrupts, and interrupts are enabled.</summary>
internal abstract class ClockReady : StartupStage;

/// <summary>The other processors the bootloader parked are running, and answer inter-processor interrupts.</summary>
internal abstract class ProcessorsStarted : StartupStage;

/// <summary>The devices are found, and the drivers that match have started them.</summary>
internal abstract class DevicesStarted : StartupStage;
