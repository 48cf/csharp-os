using System;
using System.Runtime.InteropServices;
using Csos.Hardware.X64;
using Csos.Kernel.Boot;
using Csos.Kernel.Drivers;
using Csos.Kernel.Memory;
using Csos.Runtime;

namespace Csos.Kernel;

internal static unsafe class Program
{
    /// <summary>The kernel's entry point, called by platform/x86_64/entry.S once SSE is on.</summary>
    [UnmanagedCallersOnly]
    private static void Main()
    {
        Serial.Initialize();
        Serial.WriteLine("csos: hello from C#");
        Exceptions.UnhandledExceptionHandler = &OnUnhandledException;

        if (!Limine.BaseRevisionSupported)
        {
            Serial.WriteLine("csos: the bootloader doesn't support Limine base revision 3");
            Halt();
        }

        ReportMemory();
        if (!KernelHeap.Initialize())
            Halt();
        CheckHeap();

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
        {
            Serial.WriteLine("csos: heap: wrong, expected 1000 objects summing to 500500");
            Halt();
        }
    }

    private sealed class Node<T>(T value, Node<T> next)
    {
        public T Value { get; } = value;
        public Node<T> Next { get; } = next;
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
        Serial.WriteLine(exception.Message);
        Halt();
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
