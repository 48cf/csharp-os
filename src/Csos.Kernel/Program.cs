using System.Runtime.InteropServices;
using Csos.Hardware.X64;
using Csos.Kernel.Boot;
using Csos.Kernel.Drivers;

namespace Csos.Kernel;

internal static unsafe class Program
{
    /// <summary>The kernel's entry point, called by platform/x86_64/entry.S once SSE is on.</summary>
    [UnmanagedCallersOnly]
    private static void Main()
    {
        Serial.Initialize();
        Serial.WriteLine("csos: hello from C#");

        if (!Limine.BaseRevisionSupported)
        {
            Serial.WriteLine("csos: the bootloader doesn't support Limine base revision 3");
            Halt();
        }

        ReportMemory();

        var framebuffers = Limine.Framebuffers;
        if (framebuffers != null && framebuffers->FramebufferCount > 0)
            Draw(framebuffers->Framebuffers[0]);
        else
            Serial.WriteLine("csos: no framebuffer");

        Serial.WriteLine("csos: boot ok");
        Halt();
    }

    /// <summary>Logs how much usable memory the bootloader found.</summary>
    private static void ReportMemory()
    {
        var map = Limine.MemoryMap;
        if (map == null)
        {
            Serial.WriteLine("csos: no memory map");
            return;
        }
        ulong usable = 0;
        for (ulong i = 0; i < map->EntryCount; i++)
        {
            var entry = map->Entries[i];
            if (entry->Type == MemoryType.Usable)
                usable += entry->Length;
        }
        Serial.Write("csos: ");
        Serial.WriteDecimal(usable / (1024 * 1024));
        Serial.Write(" MiB usable in ");
        Serial.WriteDecimal(map->EntryCount);
        Serial.WriteLine(" memory map entries");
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

    private static void Halt()
    {
        while (true)
        {
            Cpu.DisableInterrupts();
            Cpu.Halt();
        }
    }
}
