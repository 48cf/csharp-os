using System;
using System.Threading;
using System.Threading.Tasks;
using Csos.Hardware;
using Csos.Kernel.Drivers;
using Csos.Kernel.Storage;
using Csos.Kernel.Tasks;

namespace Csos.Kernel;

// The kernel's async code: apart from the rest of Program, which is unsafe, since await isn't allowed in unsafe code.
internal static partial class Program
{
    /// <summary>Writes how each disk starts to the serial port: its first line, if it starts with one of text (the test disk does).</summary>
    private static async Task ShowDisksAsync()
    {
        foreach (var device in BlockDevices.All)
        {
            if (device is Partition)
                continue;
            byte[] block = await device.ReadAsync(0, 1);
            int length = 0;
            while (length < 80 && block[length] >= 0x20 && block[length] < 0x7F)
                length++;
            if (length > 0 && block[length] == '\n')
            {
                var line = new char[length];
                for (int i = 0; i < length; i++)
                    line[i] = (char)block[i];
                Log.WriteLine($"csos: {device.Name}: starts with \"{new string(line)}\"");
            }
        }
    }

    /// <summary>
    /// Follows the mouse, forever, from (0, 0): writes where it is to the serial port whenever
    /// its buttons change or its wheel turns.
    /// </summary>
    private static async Task EchoMouseAsync()
    {
        long x = 0, y = 0;
        var buttons = MouseButtons.None;
        while (true)
        {
            var e = await Mouse.ReadAsync();
            x += e.DeltaX;
            y += e.DeltaY;
            if (e.Buttons != buttons || e.Wheel != 0)
            {
                buttons = e.Buttons;
                string wheel = e.Wheel != 0 ? $", wheel {e.Wheel}" : "";
                Log.WriteLine($"csos: mouse: at {x},{y}, buttons {(buttons == MouseButtons.None ? "up" : buttons.ToString())}{wheel}");
            }
        }
    }

    /// <summary>Writes what's typed to the serial port, forever.</summary>
    private static async Task EchoKeysAsync()
    {
        while (true)
            Log.Write(await Keyboard.ReadAsync());
    }
}
