using System;
using System.Collections.Generic;
using Csos.Acpi;

namespace Csos.Kernel.Devices;

/// <summary>Where a device is with its driver.</summary>
internal enum DeviceState
{
    /// <summary>No driver has matched it (yet).</summary>
    Unbound,
    /// <summary>A driver matched it, and is starting it.</summary>
    Starting,
    Started,
    /// <summary>Its driver failed to start it: see <see cref="Device.Failure"/>.</summary>
    Failed,
}

/// <summary>
/// A node of the device tree: a piece of hardware, found by the bus it's on (whose device is
/// its parent), with the resources it decodes. Each bus adds what identifies devices on it
/// (PCI's vendor and device IDs, its address); <see cref="DeviceTree"/> binds each to a driver.
/// </summary>
internal abstract class Device
{
    private readonly List<Device> _children = new();
    private readonly List<DeviceResource> _resources = new();

    /// <summary>The device's name, unique among its siblings: what its bus calls it ("00:1f.2").</summary>
    public abstract string Name { get; }

    /// <summary>What it is, for people: "8086:2922 SATA controller".</summary>
    public virtual string Description => "";

    /// <summary>The device of the bus it's on; null for the root, or a device not in a tree yet.</summary>
    public Device Parent { get; private set; }

    public IReadOnlyList<Device> Children => _children;

    /// <summary>The address ranges and interrupts it decodes.</summary>
    public IReadOnlyList<DeviceResource> Resources => _resources;

    /// <summary>The driver that matched it; null while it's unbound.</summary>
    public Driver Driver { get; internal set; }

    public DeviceState State { get; internal set; }

    /// <summary>What its driver threw, if it failed to start it.</summary>
    public Exception Failure { get; internal set; }

    /// <summary>The ACPI namespace's device for a device found otherwise (a PCI function's, matched by _ADR; a host bridge's); null if there's none.</summary>
    public AcpiNode AcpiCompanion { get; internal set; }

    /// <summary>Its names from the root down: "PCI0/00:1f.2".</summary>
    public string Path => Parent == null || Parent.Parent == null ? Name : Parent.Path + "/" + Name;

    internal void AddResource(DeviceResource resource) => _resources.Add(resource);

    internal void AddChild(Device child)
    {
        if (child.Parent != null)
            throw new InvalidOperationException($"{child.Name} is already in the device tree, at {child.Path}");
        child.Parent = this;
        _children.Add(child);
    }

    public override string ToString() => Path;
}

/// <summary>The device tree's root: the machine.</summary>
internal sealed class MachineDevice : Device
{
    public override string Name => "machine";
}
