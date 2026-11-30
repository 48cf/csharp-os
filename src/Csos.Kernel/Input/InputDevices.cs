using System.Collections.Generic;
using Csos.Kernel.Devices;

namespace Csos.Kernel.Input;

/// <summary>The input devices drivers have added, each in the device tree. Only the event loop touches them.</summary>
internal static class InputDevices
{
    private static readonly List<InputDevice> s_all = new();

    public static IReadOnlyList<InputDevice> All => s_all;

    /// <summary>Names the device ("input0"), and adds it to the device tree under the device it's on.</summary>
    public static void Add(Device parent, InputDevice device)
    {
        device.SetName($"input{s_all.Count}");
        s_all.Add(device);
        DeviceTree.Add(parent, device);
        Log.WriteLine($"csos: {device.Name}: {device.Description}, on {parent.Path}");
    }

    /// <summary>The device is gone (it's left the device tree): it reports no more.</summary>
    internal static void Remove(InputDevice device)
    {
        if (s_all.Remove(device))
            Log.WriteLine($"csos: {device.Name}: removed");
    }
}
