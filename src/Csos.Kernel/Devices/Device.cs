using System;
using System.Collections.Generic;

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

    /// <summary>What the firmware describes it with, for a device its bus found (a PCI function's companion in the ACPI namespace, matched by _ADR; a host bridge's); null if there's nothing.</summary>
    public FirmwareNode FirmwareNode { get; internal set; }

    /// <summary>
    /// Whether the firmware that describes it identifies it by the ID: an ACPI hardware or
    /// compatible ID ("PNP0303"), or a device tree compatible string ("virtio,mmio"). A driver
    /// names the IDs of each firmware its devices may be described by.
    /// </summary>
    public virtual bool HasId(string id) => false;

    /// <summary>Whether it has any of the IDs.</summary>
    public bool HasAnyId(string[] ids)
    {
        foreach (string id in ids)
        {
            if (HasId(id))
                return true;
        }
        return false;
    }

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

    /// <summary>It's been taken out of the device tree, with what it's under: it's gone. For what keeps lists of devices of its kind.</summary>
    protected internal virtual void OnRemoved()
    {
    }

    internal void RemoveChild(Device child)
    {
        _children.Remove(child);
        child.Parent = null;
    }

    public override string ToString() => Path;
}

/// <summary>
/// A device's description in the firmware (its node in the ACPI namespace, say): what drivers
/// and buses that know that firmware look for, beyond what the device's own bus says.
/// </summary>
internal abstract class FirmwareNode
{
    /// <summary>Where it is, for people: "ACPI \_SB_.PCI0.S18_".</summary>
    public abstract override string ToString();
}

/// <summary>The device tree's root: the machine.</summary>
internal sealed class MachineDevice : Device
{
    public override string Name => "machine";
}
