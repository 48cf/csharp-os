using System;
using System.Threading.Tasks;
using Csos.Kernel.Drivers;
using Csos.Kernel.Input;
using Csos.Kernel.Memory;
using Csos.Kernel.Network;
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
            var block = new IoBuffer(device.BlockSize);
            await device.ReadAsync(0, block.ScatterGather);
            if (FirstLine(block.Span) is { } line)
                Log.WriteLine($"csos: {device.Name}: starts with \"{line}\"");
        }
    }

    /// <summary>The line of text (up to 80 characters) the bytes start with; null if they don't start with one.</summary>
    private static string FirstLine(ReadOnlySpan<byte> bytes)
    {
        int length = 0;
        while (length < 80 && length < bytes.Length && bytes[length] >= 0x20 && bytes[length] < 0x7F)
            length++;
        if (length == 0 || length == bytes.Length || bytes[length] != '\n')
            return null;
        var line = new char[length];
        for (int i = 0; i < length; i++)
            line[i] = (char)bytes[i];
        return new string(line);
    }

    /// <summary>
    /// Waits (a few seconds, at most) for each network interface to be configured, pings its
    /// gateway, and resolves a name, writing what happened to the serial port.
    /// </summary>
    private static async Task ShowNetworkAsync()
    {
        foreach (var netif in NetworkInterfaces.All)
        {
            var configured = netif.WhenIPv4Configured();
            if (await Task.WhenAny(configured, Clock.Delay(10_000)) != configured)
            {
                Log.WriteLine($"csos: {netif.Name}: no IPv4 address yet");
                continue;
            }
            var gateway = netif.IPv4.Gateway;
            if (gateway.IsAny)
                continue;
            try
            {
                ulong milliseconds = await Icmp.PingAsync(gateway);
                Log.WriteLine($"csos: {netif.Name}: the gateway, {gateway}, answered a ping in {milliseconds} ms");
            }
            catch (Exception e)
            {
                Log.WriteLine($"csos: {netif.Name}: couldn't ping the gateway: {e.Message}");
            }
        }

        // Past the gateway, if the network goes anywhere (QEMU's user network goes where its host does).
        if (NetworkInterfaces.All.Count == 0)
            return;
        try
        {
            var addresses = await Dns.ResolveAsync("example.com");
            var text = new string[addresses.Length];
            for (int i = 0; i < text.Length; i++)
                text[i] = addresses[i].ToString();
            Log.WriteLine($"csos: dns: example.com is {string.Join(", ", text)}");
        }
        catch (Exception e)
        {
            Log.WriteLine($"csos: dns: couldn't resolve example.com: {e.Message}");
        }
    }

    /// <summary>
    /// Follows the pointer, forever: writes where it is to the serial port whenever its buttons
    /// change or its wheel turns.
    /// </summary>
    private static async Task EchoPointerAsync()
    {
        var buttons = PointerButtons.None;
        while (true)
        {
            var e = await Pointer.ReadAsync();
            if (e.Buttons != buttons || e.Wheel != 0)
            {
                buttons = e.Buttons;
                string wheel = e.Wheel != 0 ? $", wheel {e.Wheel}" : "";
                Log.WriteLine($"csos: pointer: at {e.X},{e.Y}, buttons {(buttons == PointerButtons.None ? "up" : buttons.ToString())}{wheel}");
            }
        }
    }

    /// <summary>Writes what's typed at the serial console back to it (a CR as a newline), forever; if there's one, driven.</summary>
    private static async Task EchoSerialAsync()
    {
        var port = Ns16550Console.Port;
        if (port == null)
            return;
        while (true)
        {
            byte value = await port.ReadAsync();
            Log.Write(value == '\r' ? '\n' : (char)value);
        }
    }

    /// <summary>Writes what's typed to the serial port, forever.</summary>
    private static async Task EchoKeysAsync()
    {
        while (true)
            Log.Write(await Keyboard.ReadCharAsync());
    }
}
