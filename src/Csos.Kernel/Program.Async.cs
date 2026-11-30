using System;
using System.Threading;
using System.Threading.Tasks;
using Csos.Hardware;
using Csos.Kernel.Drivers;
using Csos.Kernel.Tasks;

namespace Csos.Kernel;

// The kernel's async code: apart from the rest of Program, which is unsafe, since await isn't allowed in unsafe code.
internal static partial class Program
{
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
                Serial.WriteLine($"csos: mouse: at {x},{y}, buttons {(buttons == MouseButtons.None ? "up" : buttons.ToString())}{wheel}");
            }
        }
    }

    /// <summary>Writes what's typed to the serial port, forever.</summary>
    private static async Task EchoKeysAsync()
    {
        while (true)
            Serial.Write(await Keyboard.ReadAsync());
    }

    /// <summary>Runs async code on the event loop: delays on the timer, side by side, a yield, and a canceled delay and read.</summary>
    private static void CheckAsync()
    {
        ulong start = Timer.Ticks;
        var (order, canceled) = EventLoop.Run(AsyncChecks());
        ulong ticks = Timer.Ticks - start;
        Serial.WriteLine($"csos: async: finished in order {order}, {canceled} canceled, {ticks} ticks, {EventLoop.Halts} halts");
        // The longest delay is 50 ms: 5 ticks at 100 Hz, plus one for the tick that may be just about
        // to happen. (A keyboard read is canceled too, where there's a PS/2 keyboard.)
        int expectedCanceled = Arch.IsX86_64 ? 2 : 1;
        if (order != "yield,10ms,30ms,50ms" || canceled != expectedCanceled || ticks < 5 || ticks > 20)
            Panic.Halt("async: wrong");
    }

    private static async Task<(string Order, int Canceled)> AsyncChecks()
    {
        var finished = new System.Collections.Generic.List<string>();
        async Task After(int milliseconds)
        {
            await Timer.Delay(milliseconds);
            finished.Add($"{milliseconds}ms");
        }
        async Task Yielded()
        {
            await Task.Yield();
            finished.Add("yield");
        }
        await Task.WhenAll(After(50), After(10), After(30), Yielded());

        int canceled = 0;
        using var source = new CancellationTokenSource();
        Task forever = Timer.Delay(1_000_000, source.Token);
        Task<char> key = Arch.IsX86_64 ? Keyboard.ReadAsync(source.Token) : null;
        await Timer.Delay(10);
        source.Cancel();
        try { await forever; }
        catch (OperationCanceledException) { canceled++; }
        if (key != null)
        {
            try { await key; }
            catch (OperationCanceledException) { canceled++; }
        }
        return (string.Join(",", finished.ToArray()), canceled);
    }
}
