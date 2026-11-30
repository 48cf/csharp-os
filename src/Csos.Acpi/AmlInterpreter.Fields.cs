namespace Csos.Acpi;

public sealed partial class AmlInterpreter
{
    // Field flags: the update rule (bits 5-6) says what's written to a datum's bits outside the field.
    private const int UpdatePreserve = 0, UpdateWriteAsOnes = 1, UpdateWriteAsZeros = 2;

    /// <summary>A field's value: an integer if it fits in one, otherwise a buffer.</summary>
    private AmlObject ReadField(AmlFieldUnit field)
    {
        byte[] bits = new byte[(int)((field.BitLength + 7) / 8)];
        int width = AccessWidth(field);
        ulong datumBits = (ulong)width * 8;
        ulong end = field.BitOffset + field.BitLength;
        for (ulong datum = field.BitOffset / datumBits * datumBits; datum < end; datum += datumBits)
        {
            ulong value = ReadDatum(field, datum / 8, width);
            // The part of the datum that's in the field.
            ulong low = datum > field.BitOffset ? datum : field.BitOffset;
            ulong high = datum + datumBits < end ? datum + datumBits : end;
            SetBits(bits, low - field.BitOffset, high - low, value >> (int)(low - datum));
        }
        return FieldValue(bits, field.BitLength);
    }

    private void WriteField(AmlFieldUnit field, AmlObject value)
    {
        byte[] data = FieldData(value);
        int width = AccessWidth(field);
        ulong datumBits = (ulong)width * 8;
        ulong end = field.BitOffset + field.BitLength;
        int rule = (field.Flags >> 5) & 3;
        for (ulong datum = field.BitOffset / datumBits * datumBits; datum < end; datum += datumBits)
        {
            ulong low = datum > field.BitOffset ? datum : field.BitOffset;
            ulong high = datum + datumBits < end ? datum + datumBits : end;
            int shift = (int)(low - datum);
            ulong count = high - low;
            ulong mask = (count >= 64 ? ulong.MaxValue : (1UL << (int)count) - 1) << shift;
            ulong datumMask = datumBits >= 64 ? ulong.MaxValue : (1UL << (int)datumBits) - 1;
            ulong bits = (GetBits(data, low - field.BitOffset, count) << shift) & mask;
            ulong others;
            if ((mask & datumMask) == datumMask)
                others = 0;
            else if (rule == UpdateWriteAsOnes)
                others = ~mask & datumMask;
            else if (rule == UpdateWriteAsZeros)
                others = 0;
            else
                others = ReadDatum(field, datum / 8, width) & ~mask & datumMask;
            WriteDatum(field, datum / 8, width, bits | others);
        }
    }

    /// <summary>
    /// How many bytes each access is: the field's access type, or for AnyAcc the narrowest
    /// that reaches all of it in one aligned access (bytes, if none does).
    /// </summary>
    private static int AccessWidth(AmlFieldUnit field)
    {
        int width = (field.Flags & 0xF) switch { 1 => 1, 2 => 2, 3 => 4, 4 => 8, 5 => 1, _ => 0 };
        if (width == 0)
        {
            width = 1;
            for (int w = 1; w <= 8; w *= 2)
            {
                ulong bits = (ulong)w * 8;
                if (field.BitOffset / bits == (field.BitOffset + field.BitLength - 1) / bits)
                {
                    width = w;
                    break;
                }
            }
        }
        // I/O ports are at most 32 bits wide.
        var region = field.Kind == FieldKind.Index ? null : field.Region;
        if (region != null && region.Space == RegionSpace.SystemIO && width > 4)
            width = 4;
        return width;
    }

    private ulong ReadDatum(AmlFieldUnit field, ulong offset, int width)
    {
        switch (field.Kind)
        {
            case FieldKind.Index:
                // The index register takes the byte offset; the data register then holds the datum.
                WriteField(field.IndexRegister, Integer(offset));
                return ConvertToInteger(ReadField(field.DataRegister));
            case FieldKind.Bank:
                WriteField(field.BankRegister, Integer(field.BankValue));
                return ReadRegion(field.Region, offset, width);
            default:
                return ReadRegion(field.Region, offset, width);
        }
    }

    private void WriteDatum(AmlFieldUnit field, ulong offset, int width, ulong value)
    {
        switch (field.Kind)
        {
            case FieldKind.Index:
                WriteField(field.IndexRegister, Integer(offset));
                WriteField(field.DataRegister, Integer(value));
                return;
            case FieldKind.Bank:
                WriteField(field.BankRegister, Integer(field.BankValue));
                WriteRegion(field.Region, offset, width, value);
                return;
            default:
                WriteRegion(field.Region, offset, width, value);
                return;
        }
    }

    private ulong ReadRegion(AmlOperationRegion region, ulong offset, int width)
    {
        CheckRegionAccess(region, offset, width);
        ulong address = region.Offset + offset;
        return region.Space switch
        {
            RegionSpace.SystemMemory => _host.ReadMemory(address, width),
            RegionSpace.SystemIO => _host.ReadIo((ushort)address, width),
            RegionSpace.PciConfig => _host.ReadPciConfig(PciAddressOf(region), (ushort)address, width),
            _ => throw new AmlException($"reading from {region.Space}, which isn't supported"),
        };
    }

    private void WriteRegion(AmlOperationRegion region, ulong offset, int width, ulong value)
    {
        CheckRegionAccess(region, offset, width);
        ulong address = region.Offset + offset;
        switch (region.Space)
        {
            case RegionSpace.SystemMemory:
                _host.WriteMemory(address, width, value);
                return;
            case RegionSpace.SystemIO:
                _host.WriteIo((ushort)address, width, value);
                return;
            case RegionSpace.PciConfig:
                _host.WritePciConfig(PciAddressOf(region), (ushort)address, width, value);
                return;
            default:
                throw new AmlException($"writing to {region.Space}, which isn't supported");
        }
    }

    private static void CheckRegionAccess(AmlOperationRegion region, ulong offset, int width)
    {
        if (offset + (ulong)width > region.Length)
            throw new AmlException($"an access at 0x{offset:x} ({width} bytes) past the end of {region.Node.Path} (0x{region.Length:x} bytes)");
    }

    /// <summary>
    /// The PCI function a PCI_Config region is in: the device it's declared in (its _ADR), on
    /// the bus its host bridge's _BBN says (in the segment its _SEG says), through the
    /// PCI-to-PCI bridges between them (their secondary bus numbers).
    /// </summary>
    private PciLocation PciAddressOf(AmlOperationRegion region)
    {
        if (region.PciAddressKnown)
            return region.PciAddress;
        // The devices from the region's up to its host bridge.
        var path = new System.Collections.Generic.List<AcpiNode>();
        AcpiNode root = null;
        for (var node = region.Node.Parent; node != null; node = node.Parent)
        {
            if (node.Object is not AmlDevice)
                continue;
            if (IsPciRootBridge(node))
            {
                root = node;
                break;
            }
            path.Add(node);
        }
        ushort segment = 0;
        byte bus = 0;
        if (root != null)
        {
            segment = (ushort)OptionalInteger(root, "_SEG", 0);
            bus = (byte)OptionalInteger(root, "_BBN", 0);
        }
        // The device the region is in: its own, or (in the host bridge itself) the bridge's.
        var device = path.Count > 0 ? path[0] : root;
        ulong address = device != null ? OptionalInteger(device, "_ADR", 0) : 0;
        for (int i = path.Count - 1; i >= 1; i--)
        {
            ulong bridge = OptionalInteger(path[i], "_ADR", 0);
            var location = new PciLocation(segment, bus, (byte)(bridge >> 16), (byte)bridge);
            // A PCI-to-PCI bridge (header type 1): the bus behind it.
            if ((_host.ReadPciConfig(location, 0x0E, 1) & 0x7F) == 1)
                bus = (byte)_host.ReadPciConfig(location, 0x19, 1);
        }
        region.PciAddress = new PciLocation(segment, bus, (byte)(address >> 16), (byte)address);
        region.PciAddressKnown = true;
        return region.PciAddress;
    }

    /// <summary>Whether the device's _HID or _CID says it's a PCI or PCI Express host bridge.</summary>
    private bool IsPciRootBridge(AcpiNode device)
    {
        foreach (string name in new[] { "_HID", "_CID" })
        {
            var node = device.Child(name);
            if (node == null)
                continue;
            var value = Evaluate(node);
            if (value is AmlPackage package)
            {
                foreach (var element in package.Elements)
                {
                    if (AcpiIds.Text(element) is "PNP0A03" or "PNP0A08")
                        return true;
                }
            }
            else if (AcpiIds.Text(value) is "PNP0A03" or "PNP0A08")
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>The value of the device's child object with the name, as an integer; the default if there's none.</summary>
    private ulong OptionalInteger(AcpiNode device, string name, ulong defaultValue)
    {
        var node = device.Child(name);
        return node == null ? defaultValue : EvaluateInteger(node);
    }

    // ---- Buffer fields ----

    private AmlObject ReadBufferField(AmlBufferField field)
    {
        var bits = new byte[(int)((field.BitLength + 7) / 8)];
        for (ulong i = 0; i < field.BitLength; i += 64)
        {
            ulong count = field.BitLength - i < 64 ? field.BitLength - i : 64;
            SetBits(bits, i, count, GetBits(field.Buffer.Data, field.BitOffset + i, count));
        }
        return FieldValue(bits, field.BitLength);
    }

    private void WriteBufferField(AmlBufferField field, AmlObject value)
    {
        byte[] data = FieldData(value);
        for (ulong i = 0; i < field.BitLength; i += 64)
        {
            ulong count = field.BitLength - i < 64 ? field.BitLength - i : 64;
            SetBits(field.Buffer.Data, field.BitOffset + i, count, GetBits(data, i, count));
        }
    }

    private AmlObject FieldValue(byte[] bits, ulong bitLength)
    {
        if (bitLength > (ulong)IntegerBits)
            return new AmlBuffer(bits);
        ulong value = 0;
        for (int i = 0; i < bits.Length; i++)
            value |= (ulong)bits[i] << (8 * i);
        return Integer(value);
    }

    /// <summary>What's written to a field: an integer's bytes, a buffer's, a string's characters (bits beyond them are zero).</summary>
    private byte[] FieldData(AmlObject value) => value switch
    {
        AmlInteger i => IntegerBytesOf(i.Value),
        AmlString s => ConvertToBuffer(s),
        _ => ConvertToBuffer(value),
    };

    /// <summary>Up to 64 bits from the bytes at a bit offset; bits past their end are zero.</summary>
    private static ulong GetBits(byte[] bytes, ulong offset, ulong count)
    {
        ulong result = 0;
        for (ulong i = 0; i < count; i++)
        {
            ulong bit = offset + i;
            if (bit / 8 < (ulong)bytes.Length && (bytes[(int)(bit / 8)] >> (int)(bit % 8) & 1) != 0)
                result |= 1UL << (int)i;
        }
        return result;
    }

    /// <summary>Writes up to 64 bits into the bytes at a bit offset.</summary>
    private static void SetBits(byte[] bytes, ulong offset, ulong count, ulong value)
    {
        for (ulong i = 0; i < count; i++)
        {
            ulong bit = offset + i;
            if (bit / 8 >= (ulong)bytes.Length)
                return;
            int index = (int)(bit / 8);
            byte mask = (byte)(1 << (int)(bit % 8));
            if ((value >> (int)i & 1) != 0)
                bytes[index] |= mask;
            else
                bytes[index] &= (byte)~mask;
        }
    }
}
