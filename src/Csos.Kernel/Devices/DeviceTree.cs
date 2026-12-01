using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Csos.Kernel.Devices;

/// <summary>
/// The machine's devices, as their buses find them, and the drivers they're bound to. A device
/// added gets the first registered driver that matches it; a driver registered gets every
/// device already in the tree that it matches and that has none. A device keeps the driver it
/// got: another that matches it too is only logged. Drivers start their devices on the event
/// loop (only the event loop touches the tree).
/// </summary>
internal static class DeviceTree
{
    private static List<Driver> s_drivers;
    // Drivers starting since the last WhenStarted.
    private static List<Task> s_starting;

    public static Device Root { get; private set; }

    public static void Initialize()
    {
        Root = new MachineDevice();
        s_drivers = new List<Driver>();
        s_starting = new List<Task>();
    }

    /// <summary>Adds the device under its bus's device (in the tree or not), and binds it to a driver if one matches.</summary>
    public static void Add(Device parent, Device device)
    {
        parent.AddChild(device);
        foreach (var driver in s_drivers)
        {
            if (!driver.Accepts(device))
                continue;
            if (device.Driver == null)
                Bind(device, driver);
            else
                LogOverlap(device, driver);
        }
    }

    /// <summary>Has the driver offered every device, from now on, and binds it to those in the tree that it matches and that have none.</summary>
    public static void Register(Driver driver)
    {
        s_drivers.Add(driver);
        BindUnbound(Root, driver);
    }

    /// <summary>
    /// Completes when every driver bound so far has started its device (or failed to), and every
    /// driver bound meanwhile has too: a bus's driver starting binds drivers to what's on it.
    /// </summary>
    public static async Task WhenStarted()
    {
        while (s_starting.Count > 0)
        {
            var starting = s_starting.ToArray();
            s_starting.Clear();
            await Task.WhenAll(starting);
        }
    }

    /// <summary>
    /// Takes the device, and everything under it, out of the tree: it's gone (unplugged). Each
    /// is told (OnRemoved), those under it first; their drivers find out as they stop answering.
    /// </summary>
    public static void Remove(Device device)
    {
        if (device.Parent == null)
            throw new InvalidOperationException($"{device.Name} isn't in the device tree");
        device.Parent.RemoveChild(device);
        NotifyRemoved(device);
    }

    private static void NotifyRemoved(Device device)
    {
        foreach (var child in device.Children)
            NotifyRemoved(child);
        device.OnRemoved();
    }

    /// <summary>Writes the tree to the serial port: each device, its driver, and its resources.</summary>
    public static void Print()
    {
        Log.WriteLine("csos: devices:");
        foreach (var child in Root.Children)
            Print(child, 1);
    }

    private static void Print(Device device, int depth)
    {
        string indent = new string(' ', depth * 2);
        string driver = device.State switch
        {
            DeviceState.Unbound => "",
            DeviceState.Failed => $" [{device.Driver}: failed]",
            DeviceState.Starting => $" [{device.Driver}: starting]",
            _ => $" [{device.Driver}]",
        };
        string description = device.Description.Length > 0 ? " " + device.Description : "";
        if (device.FirmwareNode != null)
            description += $", {device.FirmwareNode}";
        Log.WriteLine($"csos: {indent}{device.Name}{description}{driver}");
        foreach (var resource in device.Resources)
            Log.WriteLine($"csos: {indent}    {resource}");
        foreach (var child in device.Children)
            Print(child, depth + 1);
    }

    private static void BindUnbound(Device device, Driver driver)
    {
        if (device != Root && driver.Accepts(device))
        {
            if (device.Driver == null)
                Bind(device, driver);
            else
                LogOverlap(device, driver);
        }
        // By index: a driver starting may add devices (a bus's driver finds what's on it).
        for (int i = 0; i < device.Children.Count; i++)
            BindUnbound(device.Children[i], driver);
    }

    private static void LogOverlap(Device device, Driver driver) =>
        Log.WriteLine($"csos: devices: {driver} matches {device.Path} too, but it's {device.Driver}'s");

    private static void Bind(Device device, Driver driver)
    {
        device.Driver = driver;
        device.State = DeviceState.Starting;
        s_starting.Add(StartAsync(device, driver));
    }

    private static async Task StartAsync(Device device, Driver driver)
    {
        try
        {
            await driver.StartAsync(device);
            device.State = DeviceState.Started;
        }
        catch (Exception e)
        {
            device.State = DeviceState.Failed;
            device.Failure = e;
            Log.WriteLine($"csos: devices: {driver} failed to start {device.Path}: {e.Message}");
        }
    }
}
