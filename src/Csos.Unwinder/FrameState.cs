using System.Runtime.InteropServices;
using Csos.Runtime;

namespace Csos.Unwinder;

/// <summary>How to find a register's value in the caller, from the frame's CFA.</summary>
internal enum RuleKind : byte
{
    /// <summary>Unchanged: the function doesn't touch it (the default).</summary>
    SameValue,
    /// <summary>Lost: the caller doesn't get it back (for the return address: the end of the stack).</summary>
    Undefined,
    /// <summary>Saved at CFA + Value.</summary>
    Offset,
    /// <summary>Is CFA + Value.</summary>
    ValueOffset,
    /// <summary>Is in register Value (a DWARF register number).</summary>
    Register,
}

[StructLayout(LayoutKind.Sequential)]
internal struct Rule
{
    public RuleKind Kind;
    public nint Value;
}

[StructLayout(LayoutKind.Sequential, Size = Registers.Count * 16)]
internal struct RuleArray
{
    private long _first;
}

/// <summary>A row of the CFI table: at some point in a function, how to find the CFA and each register (by slot).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct Row
{
    /// <summary>A Rule for each register.</summary>
    public RuleArray Rules;
    /// <summary>The CFA is CfaRegister's value (a DWARF register number) plus CfaOffset.</summary>
    public int CfaRegister;
    public nint CfaOffset;
}

/// <summary>Running a function's CFI instructions: the row they've got to, and what they remember.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct FrameState
{
    public const int MaxRemembered = 4;

    public Row Row;
    /// <summary>The row after the CIE's instructions, which DW_CFA_restore goes back to.</summary>
    public Row Initial;
    public nuint ArgsSize;
    public int RememberedCount;
    // DW_CFA_remember_state's stack, indexed from Remembered0's address.
    public Row Remembered0;
#pragma warning disable CS0169 // only used through Remembered0's address
    private Row _remembered1;
    private Row _remembered2;
    private Row _remembered3;
#pragma warning restore CS0169

    public static Rule* RulesOf(Row* row) => (Rule*)&row->Rules;

    /// <summary>
    /// Runs CFI instructions, starting at the location, until the row for pc. False if they use
    /// something csos doesn't support (DWARF expressions, mostly).
    /// </summary>
    public static bool Execute(FrameState* state, byte* p, byte* end, nuint location, nuint pc, FrameInfo* info)
    {
        Row* row = &state->Row;
        Rule* rules = RulesOf(row);
        while (p < end)
        {
            byte op = *p++;
            int operand = op & 0x3F;
            switch (op & 0xC0)
            {
                case 0x40: // DW_CFA_advance_loc
                    location += (nuint)operand * info->CodeAlignment;
                    if (location > pc)
                        return true;
                    continue;
                case 0x80: // DW_CFA_offset
                    Set(rules, operand, RuleKind.Offset, (nint)Dwarf.ReadULeb128(&p) * info->DataAlignment);
                    continue;
                case 0xC0: // DW_CFA_restore
                    Restore(state, operand);
                    continue;
            }

            int register;
            switch (op)
            {
                case 0x00: // DW_CFA_nop
                    break;
                case 0x01: // DW_CFA_set_loc
                    location = Dwarf.ReadEncoded(&p, info->AddressEncoding, 0);
                    if (location > pc)
                        return true;
                    break;
                case 0x02: // DW_CFA_advance_loc1
                case 0x03: // DW_CFA_advance_loc2
                case 0x04: // DW_CFA_advance_loc4
                    location += (nuint)Dwarf.ReadBytes(&p, op == 0x02 ? 1 : op == 0x03 ? 2 : 4) * info->CodeAlignment;
                    if (location > pc)
                        return true;
                    break;
                case 0x05: // DW_CFA_offset_extended
                    register = (int)Dwarf.ReadULeb128(&p);
                    Set(rules, register, RuleKind.Offset, (nint)Dwarf.ReadULeb128(&p) * info->DataAlignment);
                    break;
                case 0x06: // DW_CFA_restore_extended
                    Restore(state, (int)Dwarf.ReadULeb128(&p));
                    break;
                case 0x07: // DW_CFA_undefined
                    Set(rules, (int)Dwarf.ReadULeb128(&p), RuleKind.Undefined, 0);
                    break;
                case 0x08: // DW_CFA_same_value
                    Set(rules, (int)Dwarf.ReadULeb128(&p), RuleKind.SameValue, 0);
                    break;
                case 0x09: // DW_CFA_register
                    register = (int)Dwarf.ReadULeb128(&p);
                    Set(rules, register, RuleKind.Register, (nint)Dwarf.ReadULeb128(&p));
                    break;
                case 0x0A: // DW_CFA_remember_state
                    if (state->RememberedCount == MaxRemembered)
                        return false;
                    (&state->Remembered0)[state->RememberedCount++] = *row;
                    break;
                case 0x0B: // DW_CFA_restore_state
                    if (state->RememberedCount == 0)
                        return false;
                    *row = (&state->Remembered0)[--state->RememberedCount];
                    break;
                case 0x0C: // DW_CFA_def_cfa
                    row->CfaRegister = (int)Dwarf.ReadULeb128(&p);
                    row->CfaOffset = (nint)Dwarf.ReadULeb128(&p);
                    break;
                case 0x0D: // DW_CFA_def_cfa_register
                    row->CfaRegister = (int)Dwarf.ReadULeb128(&p);
                    break;
                case 0x0E: // DW_CFA_def_cfa_offset
                    row->CfaOffset = (nint)Dwarf.ReadULeb128(&p);
                    break;
                case 0x11: // DW_CFA_offset_extended_sf
                    register = (int)Dwarf.ReadULeb128(&p);
                    Set(rules, register, RuleKind.Offset, Dwarf.ReadSLeb128(&p) * info->DataAlignment);
                    break;
                case 0x12: // DW_CFA_def_cfa_sf
                    row->CfaRegister = (int)Dwarf.ReadULeb128(&p);
                    row->CfaOffset = Dwarf.ReadSLeb128(&p) * info->DataAlignment;
                    break;
                case 0x13: // DW_CFA_def_cfa_offset_sf
                    row->CfaOffset = Dwarf.ReadSLeb128(&p) * info->DataAlignment;
                    break;
                case 0x14: // DW_CFA_val_offset
                    register = (int)Dwarf.ReadULeb128(&p);
                    Set(rules, register, RuleKind.ValueOffset, (nint)Dwarf.ReadULeb128(&p) * info->DataAlignment);
                    break;
                case 0x15: // DW_CFA_val_offset_sf
                    register = (int)Dwarf.ReadULeb128(&p);
                    Set(rules, register, RuleKind.ValueOffset, Dwarf.ReadSLeb128(&p) * info->DataAlignment);
                    break;
                case 0x2E: // DW_CFA_GNU_args_size
                    state->ArgsSize = Dwarf.ReadULeb128(&p);
                    break;
                case 0x2F: // DW_CFA_GNU_negative_offset_extended
                    register = (int)Dwarf.ReadULeb128(&p);
                    Set(rules, register, RuleKind.Offset, -(nint)Dwarf.ReadULeb128(&p) * info->DataAlignment);
                    break;
                default:
                    // DW_CFA_def_cfa_expression, DW_CFA_expression and DW_CFA_val_expression
                    // (a DWARF expression computes the CFA or a register), and others.
                    return false;
            }
        }
        return true;
    }

    /// <summary>Sets a register's rule; registers the unwinder doesn't track (none that calls preserve) are left out.</summary>
    private static void Set(Rule* rules, int register, RuleKind kind, nint value)
    {
        int slot = Registers.Slot(register);
        if (slot < 0)
            return;
        rules[slot].Kind = kind;
        rules[slot].Value = value;
    }

    private static void Restore(FrameState* state, int register)
    {
        int slot = Registers.Slot(register);
        if (slot < 0)
            return;
        RulesOf(&state->Row)[slot] = RulesOf(&state->Initial)[slot];
    }
}
