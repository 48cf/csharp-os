using System;
using System.Collections.Generic;

namespace Csos.Acpi;

/// <summary>What a device's _STA says.</summary>
[Flags]
public enum DeviceStatus : uint
{
    None = 0,
    Present = 1 << 0,
    Enabled = 1 << 1,
    ShownInUi = 1 << 2,
    /// <summary>Working: a device that isn't present may still be (a docking station's), with children that are.</summary>
    Functioning = 1 << 3,
    BatteryPresent = 1 << 4,
    /// <summary>A device without _STA: all but the battery bit.</summary>
    Default = Present | Enabled | ShownInUi | Functioning,
}

public sealed partial class AmlInterpreter
{
    /// <summary>The device's _STA; Default if it has none.</summary>
    public DeviceStatus Status(AcpiNode device)
    {
        var sta = device.Child("_STA");
        return sta == null ? DeviceStatus.Default : (DeviceStatus)(uint)EvaluateInteger(sta);
    }

    /// <summary>Its _HID, as text; null if it has none (or it isn't an ID).</summary>
    public string HardwareId(AcpiNode device)
    {
        var hid = device.Child("_HID");
        return hid == null ? null : AcpiIds.Text(Evaluate(hid));
    }

    /// <summary>Its _CID's IDs (one, or a package of them), as text; empty if it has none.</summary>
    public string[] CompatibleIds(AcpiNode device)
    {
        var cid = device.Child("_CID");
        if (cid == null)
            return new string[0];
        var value = Evaluate(cid);
        var ids = new List<string>();
        if (value is AmlPackage package)
        {
            foreach (var element in package.Elements)
            {
                if (AcpiIds.Text(element) is { } id)
                    ids.Add(id);
            }
        }
        else if (AcpiIds.Text(value) is { } id)
        {
            ids.Add(id);
        }
        return ids.ToArray();
    }

    /// <summary>Whether its _HID or one of its _CID's IDs is the ID.</summary>
    public bool HasId(AcpiNode device, string id)
    {
        if (HardwareId(device) == id)
            return true;
        foreach (string cid in CompatibleIds(device))
        {
            if (cid == id)
                return true;
        }
        return false;
    }

    /// <summary>Its current resources (_CRS, decoded); empty if it has none.</summary>
    public List<AcpiResource> CurrentResources(AcpiNode device)
    {
        var crs = device.Child("_CRS");
        if (crs == null)
            return new List<AcpiResource>();
        var value = Evaluate(crs) as AmlBuffer ?? throw new AmlException($"{crs.Path} isn't a buffer");
        return AcpiResources.Parse(value.Data);
    }

    /// <summary>
    /// Initializes the namespace's devices, as the OS must once the tables are loaded: runs the
    /// _REG methods for the address spaces that are always there (system memory, I/O, PCI
    /// configuration), then \_SB._INI, then each device's _INI, parents first, but for devices
    /// _STA says aren't there (and those below them, unless the device is functioning).
    /// Failures are reported to the host, and initialization carries on.
    /// </summary>
    public void InitializeDevices()
    {
        RunRegMethods(Namespace.Root);
        var sb = Namespace.Root.Child("_SB_");
        if (sb?.Child("_INI") is { } sbIni)
            TryRun(sbIni);
        InitializeChildren(Namespace.Root);
    }

    /// <summary>Calls each _REG whose scope has operation regions in the always-there spaces: _REG (space, 1), once per space.</summary>
    private void RunRegMethods(AcpiNode scope)
    {
        AcpiNamespace.Walk(scope, node =>
        {
            var reg = node.Child("_REG");
            if (reg == null)
                return;
            bool memory = false, io = false, pci = false;
            foreach (var child in node.Children)
            {
                if (child.Object is AmlOperationRegion region)
                {
                    memory |= region.Space == RegionSpace.SystemMemory;
                    io |= region.Space == RegionSpace.SystemIO;
                    pci |= region.Space == RegionSpace.PciConfig;
                }
            }
            if (memory)
                TryRun(reg, new AmlInteger((ulong)RegionSpace.SystemMemory), new AmlInteger(1));
            if (io)
                TryRun(reg, new AmlInteger((ulong)RegionSpace.SystemIO), new AmlInteger(1));
            if (pci)
                TryRun(reg, new AmlInteger((ulong)RegionSpace.PciConfig), new AmlInteger(1));
        });
    }

    private void InitializeChildren(AcpiNode scope)
    {
        for (int i = 0; i < scope.Children.Count; i++)
        {
            var child = scope.Children[i];
            if (child.Object is AmlDevice or AmlProcessor or AmlThermalZone && !(child.Parent == Namespace.Root && child.NameText == "_SB_"))
            {
                DeviceStatus status;
                try
                {
                    status = Status(child);
                }
                catch (AmlException e)
                {
                    _host.Log($"acpi: {child.Path}._STA failed: {e.Message}");
                    continue;
                }
                if ((status & DeviceStatus.Present) != 0)
                {
                    if (child.Child("_INI") is { } ini)
                        TryRun(ini);
                }
                else if ((status & DeviceStatus.Functioning) == 0)
                {
                    continue;
                }
            }
            if (child.Object is AmlDevice or AmlProcessor or AmlThermalZone or AmlScope)
                InitializeChildren(child);
        }
    }

    private void TryRun(AcpiNode method, params AmlObject[] args)
    {
        try
        {
            Evaluate(method, args);
        }
        catch (AmlException e)
        {
            _host.Log($"acpi: {method.Path} failed: {e.Message}");
        }
    }
}
