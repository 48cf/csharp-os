using System.Runtime.InteropServices;
using System.Threading;
using Csos.Hardware;

namespace Csos.Kernel.Boot;

/// <summary>
/// The Limine boot protocol (https://github.com/limine-bootloader/limine-protocol). The kernel
/// asks the bootloader for things with requests: structs with magic IDs anywhere in its image,
/// which the bootloader finds by scanning it, and answers by pointing their Response at a
/// response before entering the kernel.
/// </summary>
/// <remarks>
/// The requests are static fields whose static constructor csosc runs at compile time, so they
/// are initialized data in the kernel image, as the bootloader needs. The bootloader writes
/// them behind the compiler's back, so they're only read volatile.
/// </remarks>
internal static unsafe class Limine
{
    /// <summary>The base revision of the protocol the kernel follows.</summary>
    public const ulong Revision = 6;

    private static BaseRevisionTag s_baseRevision = new(Revision);
    private static Request s_framebuffer = new(0x9d5827dcd881dd75, 0xa3148604f6fab11b);
    private static Request s_hhdm = new(0x48dcf1cb8ad2b852, 0x63984e959a98244b);
    private static Request s_memoryMap = new(0x67cf3d9d378a806f, 0xe304acdfc50c3c62);
    private static Request s_executableAddress = new(0x71ba76863cc55f63, 0xb2644a48c516a487);
    private static Request s_executableCmdline = new(0x4b161536e598651e, 0xb390ad4a2f1f303a);
    private static Request s_rsdp = new(0xc5e77b6b397e7b43, 0x27637845accdcf3c);
    private static Request s_deviceTree = new(0xb40ddb48fb54bac7, 0x545081493f81ffb7);
    private static Request s_riscVBootHart = new(0x1369359f025525f9, 0x2ff2a56178391bb6);
    private static MpRequest s_mp = new();

    /// <summary>Whether the bootloader follows the base revision the kernel asked for (it then zeroes the tag's last field).</summary>
    public static bool BaseRevisionSupported => Volatile.Read(ref s_baseRevision.Revision) == 0;

    public static FramebufferResponse* Framebuffers => (FramebufferResponse*)s_framebuffer.Response;

    /// <summary>The higher half direct map: all physical memory, mapped at Offset.</summary>
    public static HhdmResponse* Hhdm => (HhdmResponse*)s_hhdm.Response;

    public static MemoryMapResponse* MemoryMap => (MemoryMapResponse*)s_memoryMap.Response;

    /// <summary>Where the kernel was loaded: its physical address, and the virtual one it was linked at.</summary>
    public static ExecutableAddressResponse* ExecutableAddress => (ExecutableAddressResponse*)s_executableAddress.Response;

    /// <summary>Where ACPI's root system description pointer is, or null if there's no ACPI.</summary>
    public static RsdpResponse* Rsdp => (RsdpResponse*)s_rsdp.Response;

    /// <summary>On RISC-V, the boot hart's ID (its mhartid, its cpu node's reg); 0 if the bootloader doesn't say.</summary>
    public static ulong RiscVBootHartId => s_riscVBootHart.Response != null ? ((ulong*)s_riscVBootHart.Response)[1] : 0;

    /// <summary>
    /// The processors, if the bootloader started them: all but the boot processor wait, parked,
    /// until told where to go (<see cref="MpResponse.Start"/>). Null if it didn't.
    /// </summary>
    public static MpResponse* Mp => (MpResponse*)s_mp.Response;

    /// <summary>The device tree blob the firmware gave, or null if there's none.</summary>
    public static DeviceTreeResponse* DeviceTree => (DeviceTreeResponse*)s_deviceTree.Response;

    /// <summary>The kernel's command line (limine.conf's cmdline), or null.</summary>
    public static string CommandLine
    {
        get
        {
            var response = (ExecutableCmdlineResponse*)s_executableCmdline.Response;
            if (response == null || response->Cmdline == null)
                return null;
            // ASCII, '\0'-terminated.
            int length = 0;
            while (response->Cmdline[length] != 0)
                length++;
            var chars = new char[length];
            for (int i = 0; i < length; i++)
                chars[i] = (char)response->Cmdline[i];
            return new string(chars);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BaseRevisionTag(ulong revision)
    {
        public ulong Magic0 = 0xf9562b2d5c95a6c8;
        public ulong Magic1 = 0x6a7b384944536bdc;
        public ulong Revision = revision;
    }

    /// <summary>The MP request: a request, with flags (none: on x86-64, x2APIC isn't asked for).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct MpRequest()
    {
        public Request Request = new(0x95a67b819a1b857e, 0xa0b61b723b6a73e0);
        public ulong Flags = 0;

        public readonly void* Response => Request.Response;
    }

    /// <summary>A request: the common magic, then the request's own ID, its revision, and the bootloader's response.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Request(ulong id2, ulong id3)
    {
        public ulong Id0 = 0xc7b1dd30df4c8b88;
        public ulong Id1 = 0x0a82e883a194f07b;
        public ulong Id2 = id2;
        public ulong Id3 = id3;
        public ulong Revision = 0;
        public volatile void* Response = null;
    }
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct FramebufferResponse
{
    public ulong Revision;
    public ulong FramebufferCount;
    public Framebuffer** Framebuffers;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Framebuffer
{
    public void* Address;
    public ulong Width;
    public ulong Height;
    /// <summary>Bytes per row.</summary>
    public ulong Pitch;
    /// <summary>Bits per pixel.</summary>
    public ushort Bpp;
    public byte MemoryModel;
    public byte RedMaskSize;
    public byte RedMaskShift;
    public byte GreenMaskSize;
    public byte GreenMaskShift;
    public byte BlueMaskSize;
    public byte BlueMaskShift;
}

[StructLayout(LayoutKind.Sequential)]
internal struct HhdmResponse
{
    public ulong Revision;
    public ulong Offset;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct MemoryMapResponse
{
    public ulong Revision;
    public ulong EntryCount;
    public MemoryMapEntry** Entries;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MemoryMapEntry
{
    public ulong Base;
    public ulong Length;
    public MemoryType Type;
}

[StructLayout(LayoutKind.Sequential)]
internal struct ExecutableAddressResponse
{
    public ulong Revision;
    public ulong PhysicalBase;
    public ulong VirtualBase;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct ExecutableCmdlineResponse
{
    public ulong Revision;
    public byte* Cmdline;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RsdpResponse
{
    public ulong Revision;
    /// <summary>The RSDP's address, in the direct map (base revision 3 alone gave it physical).</summary>
    public ulong Address;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct DeviceTreeResponse
{
    public ulong Revision;
    /// <summary>The blob, in the direct map (in memory the bootloader may reclaim).</summary>
    public byte* Blob;
}

internal enum MemoryType : ulong
{
    Usable = 0,
    Reserved = 1,
    AcpiReclaimable = 2,
    AcpiNvs = 3,
    BadMemory = 4,
    BootloaderReclaimable = 5,
    ExecutableAndModules = 6,
    Framebuffer = 7,
    ReservedMapped = 8,
}

/// <summary>
/// The MP response: the processors, and the boot processor's hardware ID. Its layout, and each
/// processor's, is the architecture's own, so it's read through these.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct MpResponse
{
    private ulong _revision;
    private ulong _flagsAndBootId;
    private ulong _third, _fourth, _fifth;

    /// <summary>How many processors there are, the boot processor among them.</summary>
    public readonly ulong Count => Arch.IsX86_64 ? _third : _fourth;

    /// <summary>The boot processor's hardware ID: its local APIC ID, MPIDR (affinity fields) or hart ID.</summary>
    public readonly ulong BootHardwareId => Arch.IsX86_64 ? _flagsAndBootId >> 32 : _third;

    /// <summary>Each processor's information (Limine's struct limine_mp_info).</summary>
    public readonly void* Processor(ulong index) => ((void**)(Arch.IsX86_64 ? _fourth : _fifth))[index];

    /// <summary>A processor's hardware ID, as BootHardwareId gives the boot processor's.</summary>
    public static ulong HardwareId(void* processor) =>
        Arch.IsX86_64 ? ((uint*)processor)[1] : ((ulong*)processor)[1];

    /// <summary>
    /// Sends a parked processor to the entry point, which it calls with its information: the
    /// argument (its extra_argument) is there first, then the entry point is published, atomically.
    /// </summary>
    public static void Start(void* processor, void* entry, void* argument)
    {
        // goto_address, then extra_argument: the third and fourth words on x86-64, the fourth and fifth elsewhere.
        int gotoWord = Arch.IsX86_64 ? 2 : 3;
        ulong* words = (ulong*)processor;
        Volatile.Write(ref words[gotoWord + 1], (ulong)argument);
        Interlocked.Exchange(ref words[gotoWord], (ulong)entry);
    }

    /// <summary>A started processor's argument, as Start gave it.</summary>
    public static void* Argument(void* processor) => (void*)((ulong*)processor)[Arch.IsX86_64 ? 3 : 4];
}

