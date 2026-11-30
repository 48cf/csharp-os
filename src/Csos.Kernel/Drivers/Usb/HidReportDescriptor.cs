using System;
using System.Collections.Generic;
using Csos.Kernel.Usb;

namespace Csos.Kernel.Drivers.Usb;

/// <summary>
/// A value in a HID input report: where its bits are (in the report with its ID, after the ID
/// byte if reports have IDs), what it is (a usage: its page in the high 16 bits), and its range.
/// A variable is one value of one usage (a button, an axis); an array is Count slots, each
/// holding which of its usages are on (the keys down), or none.
/// </summary>
internal sealed class HidField
{
    public byte ReportId { get; init; }
    public int BitOffset { get; init; }
    public int BitSize { get; init; }
    /// <summary>For an array, its slots; 1 for a variable.</summary>
    public int Count { get; init; } = 1;
    public bool IsArray { get; init; }
    /// <summary>Whether it's a change (a mouse's motion), rather than a state (a tablet's position).</summary>
    public bool IsRelative { get; init; }
    public int LogicalMinimum { get; init; }
    public int LogicalMaximum { get; init; }

    /// <summary>A variable's usage.</summary>
    public uint Usage { get; init; }

    /// <summary>An array's usages: listed one by one, or a range.</summary>
    public uint[] Usages { get; init; } = [];
    public uint UsageMinimum { get; init; }
    public uint UsageMaximum { get; init; }

    /// <summary>The value (of an array's slot), from a report's bytes after its ID: sign-extended if its range has negatives.</summary>
    public int Read(byte[] report, int start, int slot = 0)
    {
        int offset = BitOffset + slot * BitSize;
        uint value = 0;
        for (int bit = 0; bit < BitSize; bit++)
        {
            int at = offset + bit;
            int index = start + at / 8;
            if (index < report.Length && (report[index] & (1 << (at % 8))) != 0)
                value |= 1u << bit;
        }
        if (LogicalMinimum < 0 && BitSize < 32 && (value & (1u << (BitSize - 1))) != 0)
            value |= ~0u << BitSize;
        return (int)value;
    }

    /// <summary>The usage an array slot's value says is on; 0 if none.</summary>
    public uint UsageOfValue(int value)
    {
        int index = value - LogicalMinimum;
        if (index < 0 || value > LogicalMaximum)
            return 0;
        if (Usages.Length > 0)
            return index < Usages.Length ? Usages[index] : 0;
        ulong usage = UsageMinimum + (ulong)index;
        return usage <= UsageMaximum ? (uint)usage : 0;
    }
}

/// <summary>
/// A HID report descriptor, parsed down to its input reports' fields: the items describe the
/// reports' layout, global items (the usage page, sizes, ranges, the report ID) holding until
/// changed, local ones (usages) only up to the next main item (an Input, which lays out
/// fields). Outputs (LEDs) and features aren't kept.
/// </summary>
internal sealed class HidReportDescriptor
{
    // Item types, and the tags used of each.
    private const int Main = 0, Global = 1, Local = 2;
    private const int InputTag = 0x8;
    private const int UsagePageTag = 0x0, LogicalMinimumTag = 0x1, LogicalMaximumTag = 0x2, ReportSizeTag = 0x7;
    private const int ReportIdTag = 0x8, ReportCountTag = 0x9, PushTag = 0xA, PopTag = 0xB;
    private const int UsageTag = 0x0, UsageMinimumTag = 0x1, UsageMaximumTag = 0x2;

    // Input item flags.
    private const uint Constant = 1 << 0, Variable = 1 << 1, Relative = 1 << 2;

    private struct GlobalState
    {
        public uint UsagePage;
        public int LogicalMinimum, LogicalMaximum;
        public int ReportSize, ReportCount;
        public byte ReportId;
    }

    private readonly List<HidField> _fields = new();
    // Each report's size so far in bits (after its ID), by ID.
    private readonly int[] _reportBits = new int[256];

    public HidReportDescriptor(byte[] bytes)
    {
        var state = new GlobalState();
        var stack = new List<GlobalState>();
        var usages = new List<uint>();
        uint usageMinimum = 0, usageMaximum = 0;
        bool hasRange = false;

        for (int i = 0; i < bytes.Length;)
        {
            byte prefix = bytes[i++];
            if (prefix == 0xFE)
            {
                // A long item: its size, its tag, its data; none are defined.
                i += 2 + (i < bytes.Length ? bytes[i] : 0);
                continue;
            }
            int size = (prefix & 3) == 3 ? 4 : prefix & 3;
            int type = (prefix >> 2) & 3, tag = prefix >> 4;
            if (i + size > bytes.Length)
                throw new UsbException($"its report descriptor ends in the middle of an item, at byte {i - 1}");
            uint data = 0;
            for (int b = 0; b < size; b++)
                data |= (uint)bytes[i + b] << (8 * b);
            int signed = size switch
            {
                1 => (sbyte)data,
                2 => (short)data,
                _ => (int)data,
            };
            i += size;

            switch (type)
            {
                case Main:
                    // Outputs and features are laid out in reports of their own, apart from inputs'.
                    if (tag == InputTag)
                        AddInput(state, data, usages, hasRange, usageMinimum, usageMaximum);
                    usages.Clear();
                    hasRange = false;
                    break;
                case Global:
                    switch (tag)
                    {
                        case UsagePageTag: state.UsagePage = data; break;
                        case LogicalMinimumTag: state.LogicalMinimum = signed; break;
                        // A maximum that's negative as a signed number, over a minimum that isn't, was meant unsigned.
                        case LogicalMaximumTag: state.LogicalMaximum = state.LogicalMinimum >= 0 && signed < 0 ? (int)data : signed; break;
                        case ReportSizeTag: state.ReportSize = (int)data; break;
                        case ReportIdTag: state.ReportId = (byte)data; UsesReportIds = true; break;
                        case ReportCountTag: state.ReportCount = (int)data; break;
                        case PushTag: stack.Add(state); break;
                        case PopTag:
                            if (stack.Count > 0)
                            {
                                state = stack[stack.Count - 1];
                                stack.RemoveAt(stack.Count - 1);
                            }
                            break;
                    }
                    break;
                case Local:
                    // A usage of 4 bytes says its page; a shorter one's is the usage page's.
                    uint usage = size == 4 ? data : state.UsagePage << 16 | data;
                    switch (tag)
                    {
                        case UsageTag: usages.Add(usage); break;
                        case UsageMinimumTag: usageMinimum = usage; hasRange = true; break;
                        case UsageMaximumTag: usageMaximum = usage; hasRange = true; break;
                    }
                    break;
            }
        }
    }

    /// <summary>Whether input reports start with a report ID byte.</summary>
    public bool UsesReportIds { get; private set; }

    public IReadOnlyList<HidField> Fields => _fields;

    /// <summary>The longest input report, in bytes, with its ID byte.</summary>
    public int MaxInputLength
    {
        get
        {
            int bits = 0;
            foreach (int reportBits in _reportBits)
                bits = Math.Max(bits, reportBits);
            return (bits + 7) / 8 + (UsesReportIds ? 1 : 0);
        }
    }

    /// <summary>An Input item: its fields (a variable per value, or one array), at the end of its report so far. A constant one is padding.</summary>
    private void AddInput(GlobalState state, uint flags, List<uint> usages, bool hasRange, uint usageMinimum, uint usageMaximum)
    {
        int offset = _reportBits[state.ReportId];
        _reportBits[state.ReportId] += state.ReportSize * state.ReportCount;
        if ((flags & Constant) != 0 || state.ReportSize == 0 || state.ReportSize > 32)
            return;
        if ((flags & Variable) == 0)
        {
            _fields.Add(new HidField
            {
                ReportId = state.ReportId,
                BitOffset = offset,
                BitSize = state.ReportSize,
                Count = state.ReportCount,
                IsArray = true,
                LogicalMinimum = state.LogicalMinimum,
                LogicalMaximum = state.LogicalMaximum,
                Usages = hasRange ? [] : usages.ToArray(),
                UsageMinimum = usageMinimum,
                UsageMaximum = usageMaximum,
            });
            return;
        }
        for (int i = 0; i < state.ReportCount; i++)
        {
            // The i-th usage listed (the last repeats), or the i-th of the range.
            uint usage;
            if (i < usages.Count)
                usage = usages[i];
            else if (hasRange)
                usage = usageMinimum + (uint)i <= usageMaximum ? usageMinimum + (uint)i : usageMaximum;
            else if (usages.Count > 0)
                usage = usages[usages.Count - 1];
            else
                continue;
            _fields.Add(new HidField
            {
                ReportId = state.ReportId,
                BitOffset = offset + i * state.ReportSize,
                BitSize = state.ReportSize,
                IsRelative = (flags & Relative) != 0,
                LogicalMinimum = state.LogicalMinimum,
                LogicalMaximum = state.LogicalMaximum,
                Usage = usage,
            });
        }
    }
}
