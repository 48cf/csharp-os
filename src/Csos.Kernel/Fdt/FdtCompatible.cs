using System;
using Csos.Kernel.Devices;

namespace Csos.Kernel.Fdt;

/// <summary>Matches the devices the firmware's device tree says are compatible with the string ("ns16550a", "virtio,mmio").</summary>
internal sealed class FdtCompatible : DeviceMatch<FdtDevice>
{
    public FdtCompatible(string compatible)
    {
        if (string.IsNullOrEmpty(compatible))
            throw new ArgumentException("a compatible string isn't empty", nameof(compatible));
        Value = compatible;
    }

    public string Value { get; }

    protected override bool Accepts(FdtDevice device) => device.Node.IsCompatible(Value);

    public override string ToString() => Value;
}
