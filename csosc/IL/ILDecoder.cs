using System.Reflection.Emit;
using System.Reflection.Metadata;

namespace Csosc.IL;

/// <summary>
/// One IL instruction. What Operand holds depends on OpCode.OperandType:
/// <list type="bullet">
/// <item>InlineNone: null</item>
/// <item>InlineBrTarget, ShortInlineBrTarget: the target's IL offset (int)</item>
/// <item>InlineSwitch: the targets' IL offsets (int[])</item>
/// <item>InlineMethod, InlineField, InlineType, InlineTok, InlineString, InlineSig: the metadata token (int)</item>
/// <item>InlineVar, ShortInlineVar: the argument or local index (int)</item>
/// <item>InlineI, ShortInlineI: int; InlineI8: long; ShortInlineR: float; InlineR: double</item>
/// </list>
/// </summary>
internal readonly record struct Instruction(int Offset, OpCode OpCode, object? Operand);

internal static class ILDecoder
{
    // Indexed by the opcode's last byte; two-byte opcodes all start with 0xFE.
    private static readonly OpCode?[] s_oneByte = new OpCode?[256];
    private static readonly OpCode?[] s_twoByte = new OpCode?[256];

    static ILDecoder()
    {
        foreach (var field in typeof(OpCodes).GetFields())
        {
            var op = (OpCode)field.GetValue(null)!;
            var value = (ushort)op.Value;
            if (op.Size == 1)
                s_oneByte[value] = op;
            else
                s_twoByte[value & 0xFF] = op;
        }
    }

    public static List<Instruction> Decode(MethodBodyBlock body)
    {
        var reader = body.GetILReader();
        var instructions = new List<Instruction>();
        while (reader.RemainingBytes > 0)
        {
            int offset = reader.Offset;
            byte first = reader.ReadByte();
            OpCode? maybeOp = first == 0xFE ? s_twoByte[reader.ReadByte()] : s_oneByte[first];
            if (maybeOp is not OpCode op)
                throw new BadImageFormatException($"unknown IL opcode at IL_{offset:x4}");
            instructions.Add(new Instruction(offset, op, ReadOperand(ref reader, op)));
        }
        return instructions;
    }

    private static object? ReadOperand(ref BlobReader reader, OpCode op)
    {
        switch (op.OperandType)
        {
            case OperandType.InlineNone:
                return null;
            case OperandType.ShortInlineBrTarget:
            {
                int delta = reader.ReadSByte();
                return reader.Offset + delta;
            }
            case OperandType.InlineBrTarget:
            {
                int delta = reader.ReadInt32();
                return reader.Offset + delta;
            }
            case OperandType.InlineSwitch:
            {
                var deltas = new int[reader.ReadUInt32()];
                for (int i = 0; i < deltas.Length; i++)
                    deltas[i] = reader.ReadInt32();
                int end = reader.Offset; // targets are relative to the next instruction
                return Array.ConvertAll(deltas, d => end + d);
            }
            case OperandType.ShortInlineI:
                // ldc.i4.s takes a signed byte; unaligned. takes an unsigned one.
                return op == OpCodes.Ldc_I4_S ? reader.ReadSByte() : reader.ReadByte();
            case OperandType.ShortInlineVar:
                return (int)reader.ReadByte();
            case OperandType.InlineVar:
                return (int)reader.ReadUInt16();
            case OperandType.InlineI:
            case OperandType.InlineMethod:
            case OperandType.InlineField:
            case OperandType.InlineType:
            case OperandType.InlineTok:
            case OperandType.InlineString:
            case OperandType.InlineSig:
                return reader.ReadInt32();
            case OperandType.InlineI8:
                return reader.ReadInt64();
            case OperandType.ShortInlineR:
                return reader.ReadSingle();
            case OperandType.InlineR:
                return reader.ReadDouble();
            default:
                throw new BadImageFormatException($"{op.Name} has an unsupported operand type {op.OperandType}");
        }
    }
}
