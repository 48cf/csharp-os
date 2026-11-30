using System;

namespace Csos.Acpi;

public sealed partial class AmlInterpreter
{
    /// <summary>Where a value can be stored: nowhere, the Debug object, a named object, a local or argument, or what a reference refers to.</summary>
    private readonly struct Target
    {
        public readonly TargetKind Kind;
        public readonly AcpiNode Node;
        public readonly AmlObject[] Slots;
        public readonly int Slot;
        public readonly AmlReference Reference;

        public Target(TargetKind kind, AcpiNode node = null, AmlObject[] slots = null, int slot = 0, AmlReference reference = null)
        {
            Kind = kind;
            Node = node;
            Slots = slots;
            Slot = slot;
            Reference = reference;
        }
    }

    private enum TargetKind { None, Debug, Node, Local, Arg, Reference }

    /// <summary>Evaluates a TermArg: data, a local or argument, a name (calling it, if it's a method), or an expression.</summary>
    private AmlObject EvaluateTermArg(Frame f)
    {
        byte[] code = f.Code;
        byte op = code[f.Pc];
        if (IsNameStart(op))
            return EvaluateName(f);
        if (op >= Op.Local0 && op <= Op.Local7)
        {
            f.Pc++;
            return f.Locals[op - Op.Local0] ?? throw new AmlException($"Local{op - Op.Local0} is used before it's set");
        }
        if (op >= Op.Arg0 && op <= Op.Arg6)
        {
            f.Pc++;
            return f.Args[op - Op.Arg0] ?? throw new AmlException($"Arg{op - Op.Arg0} is used, but wasn't passed");
        }
        f.Pc++;
        switch (op)
        {
            case Op.Zero: return Integer(0);
            case Op.One: return Integer(1);
            case Op.Ones: return Integer(Ones);
            case Op.BytePrefix: return Integer(code[f.Pc++]);
            case Op.WordPrefix: return Integer(ReadWord(f));
            case Op.DWordPrefix: return Integer(ReadDWord(f));
            case Op.QWordPrefix: return Integer(ReadQWord(f));
            case Op.StringPrefix:
            {
                int start = f.Pc;
                while (code[f.Pc] != 0)
                    f.Pc++;
                var chars = new char[f.Pc - start];
                for (int i = 0; i < chars.Length; i++)
                    chars[i] = (char)code[start + i];
                f.Pc++;
                return new AmlString(new string(chars));
            }
            case Op.Buffer:
            {
                int end = PkgEnd(f);
                ulong size = EvaluateInteger(f);
                if (size > 1 << 24)
                    throw new AmlException($"a {size}-byte buffer");
                var data = new byte[(int)size];
                for (int i = 0; f.Pc + i < end && i < data.Length; i++)
                    data[i] = code[f.Pc + i];
                f.Pc = end;
                return new AmlBuffer(data);
            }
            case Op.Package:
            {
                int end = PkgEnd(f);
                return ParsePackageElements(f, end, code[f.Pc++]);
            }
            case Op.VarPackage:
            {
                int end = PkgEnd(f);
                ulong count = EvaluateInteger(f);
                if (count > 1 << 20)
                    throw new AmlException($"a package of {count} elements");
                return ParsePackageElements(f, end, (int)count);
            }
            case Op.Store:
            {
                var value = EvaluateTermArg(f);
                var target = ParseSuperName(f);
                Store(target, value);
                return value;
            }
            case Op.CopyObject:
            {
                var value = EvaluateTermArg(f);
                var target = ParseSuperName(f);
                CopyObjectTo(target, value);
                return value;
            }
            case Op.RefOf:
                return ReferenceTo(ParseSuperName(f));
            case Op.DerefOf:
                return Dereference(EvaluateTermArg(f));
            case Op.Add: return Binary(f, (a, b) => a + b);
            case Op.Subtract: return Binary(f, (a, b) => a - b);
            case Op.Multiply: return Binary(f, (a, b) => a * b);
            case Op.And: return Binary(f, (a, b) => a & b);
            case Op.NAnd: return Binary(f, (a, b) => ~(a & b));
            case Op.Or: return Binary(f, (a, b) => a | b);
            case Op.NOr: return Binary(f, (a, b) => ~(a | b));
            case Op.XOr: return Binary(f, (a, b) => a ^ b);
            case Op.ShiftLeft: return Binary(f, (a, b) => b >= (ulong)IntegerBits ? 0 : a << (int)b);
            case Op.ShiftRight: return Binary(f, (a, b) => b >= (ulong)IntegerBits ? 0 : a >> (int)b);
            case Op.Mod: return Binary(f, (a, b) => b == 0 ? throw new AmlException("Mod by zero") : a % b);
            case Op.Not: return Unary(f, a => ~a);
            case Op.FindSetLeftBit: return Unary(f, a =>
            {
                for (int bit = IntegerBits - 1; bit >= 0; bit--)
                {
                    if ((a >> bit & 1) != 0)
                        return (ulong)bit + 1;
                }
                return 0;
            });
            case Op.FindSetRightBit: return Unary(f, a =>
            {
                for (int bit = 0; bit < IntegerBits; bit++)
                {
                    if ((a >> bit & 1) != 0)
                        return (ulong)bit + 1;
                }
                return 0;
            });
            case Op.Increment:
            case Op.Decrement:
            {
                var target = ParseSuperName(f);
                ulong value = ConvertToInteger(Read(target));
                var result = Integer(op == Op.Increment ? value + 1 : value - 1);
                Store(target, result);
                return result;
            }
            case Op.Divide:
            {
                ulong dividend = EvaluateInteger(f);
                ulong divisor = EvaluateInteger(f);
                var remainderTarget = ParseTarget(f);
                var quotientTarget = ParseTarget(f);
                if (divisor == 0)
                    throw new AmlException("Divide by zero");
                var quotient = Integer(dividend / divisor);
                Store(remainderTarget, Integer(dividend % divisor));
                Store(quotientTarget, quotient);
                return quotient;
            }
            case Op.LAnd:
            {
                bool a = EvaluateInteger(f) != 0;
                bool b = EvaluateInteger(f) != 0;
                return Boolean(a && b);
            }
            case Op.LOr:
            {
                bool a = EvaluateInteger(f) != 0;
                bool b = EvaluateInteger(f) != 0;
                return Boolean(a || b);
            }
            case Op.LNot: return Boolean(EvaluateInteger(f) == 0);
            case Op.LEqual: return Comparison(f, c => c == 0);
            case Op.LGreater: return Comparison(f, c => c > 0);
            case Op.LLess: return Comparison(f, c => c < 0);
            case Op.Concat:
            {
                var a = EvaluateTermArg(f);
                var b = EvaluateTermArg(f);
                return StoreResult(f, Concatenate(a, b));
            }
            case Op.ConcatRes:
            {
                var a = ConvertToBuffer(EvaluateTermArg(f));
                var b = ConvertToBuffer(EvaluateTermArg(f));
                return StoreResult(f, ConcatenateResources(a, b));
            }
            case Op.SizeOf:
            {
                var value = Read(ParseSuperName(f));
                return Integer(value switch
                {
                    AmlString s => (ulong)s.Value.Length,
                    AmlBuffer b => (ulong)b.Data.Length,
                    AmlPackage p => (ulong)p.Elements.Length,
                    _ => throw new AmlException($"SizeOf a {value.Type}"),
                });
            }
            case Op.Index:
            {
                var container = EvaluateTermArg(f);
                ulong index = EvaluateInteger(f);
                ulong length = container switch
                {
                    AmlPackage p => (ulong)p.Elements.Length,
                    AmlBuffer b => (ulong)b.Data.Length,
                    AmlString s => (ulong)s.Value.Length,
                    _ => throw new AmlException($"Index into a {container.Type}"),
                };
                if (index >= length)
                    throw new AmlException($"Index {index} past the end of a {container.Type} of {length}");
                var reference = new AmlReference { Kind = ReferenceKind.Index, Container = container, Index = (int)index };
                Store(ParseTarget(f), reference);
                return reference;
            }
            case Op.Match:
                return Match(f);
            case Op.ObjectType:
                return Integer((ulong)ObjectTypeOf(ParseSuperName(f)));
            case Op.ToBuffer:
                return StoreResult(f, new AmlBuffer(CopyBytes(ConvertToBuffer(EvaluateTermArg(f)))));
            case Op.ToInteger:
                return StoreResult(f, Integer(ExplicitToInteger(EvaluateTermArg(f))));
            case Op.ToDecimalString:
                return StoreResult(f, new AmlString(ToDecimalString(EvaluateTermArg(f))));
            case Op.ToHexString:
                return StoreResult(f, new AmlString(ToHexString(EvaluateTermArg(f))));
            case Op.ToStringOp:
            {
                byte[] bytes = ConvertToBuffer(EvaluateTermArg(f));
                ulong length = EvaluateInteger(f);
                int count = 0;
                while (count < bytes.Length && (ulong)count < length && bytes[count] != 0)
                    count++;
                var chars = new char[count];
                for (int i = 0; i < count; i++)
                    chars[i] = (char)bytes[i];
                return StoreResult(f, new AmlString(new string(chars)));
            }
            case Op.Mid:
            {
                var source = EvaluateTermArg(f);
                ulong index = EvaluateInteger(f);
                ulong length = EvaluateInteger(f);
                return StoreResult(f, Mid(source, index, length));
            }
            case Op.ExtPrefix:
                return EvaluateExtended(f);
            default:
                throw new AmlException($"unknown opcode 0x{op:x2} at 0x{f.Pc - 1:x}");
        }
    }

    private AmlObject EvaluateExtended(Frame f)
    {
        byte op = f.Code[f.Pc++];
        switch (op)
        {
            case Op.CondRefOf:
            {
                var target = ParseSuperName(f, mustExist: false);
                var result = ParseTarget(f);
                if (target.Kind == TargetKind.Node && target.Node == null)
                    return Integer(0);
                Store(result, ReferenceTo(target));
                return Integer(Ones);
            }
            case Op.Acquire:
            {
                var mutex = ParseSuperName(f).Node?.Object as AmlMutex ?? throw new AmlException("Acquire of something that isn't a mutex");
                ReadWord(f); // the timeout: there's one thread, so it's always free
                mutex.Depth++;
                return Integer(0);
            }
            case Op.Wait:
            {
                var e = ParseSuperName(f).Node?.Object as AmlEvent ?? throw new AmlException("Wait on something that isn't an event");
                EvaluateInteger(f);
                if (e.Count == 0)
                    return Integer(Ones); // nothing else runs to signal it: timed out
                e.Count--;
                return Integer(0);
            }
            case Op.FromBcd:
                return StoreResult(f, Integer(FromBcd(EvaluateInteger(f))));
            case Op.ToBcd:
                return StoreResult(f, Integer(ToBcd(EvaluateInteger(f))));
            case Op.Revision:
                return Integer(1);
            case Op.Timer:
                return Integer(_host.Timer);
            case Op.LoadTable:
                throw new AmlException("LoadTable isn't supported");
            default:
                // A named object's definition, or a statement, where a value is wanted.
                throw new AmlException($"unknown or misplaced opcode 0x5b 0x{op:x2} at 0x{f.Pc - 2:x}");
        }
    }

    /// <summary>A name as a TermArg: its object's value, or what it returns if it's a method (called with as many TermArgs as it takes).</summary>
    private AmlObject EvaluateName(Frame f)
    {
        var name = ParseName(f);
        var node = AcpiNamespace.Resolve(f.Scope, name) ?? throw new AmlException($"{name} doesn't exist (in {f.Scope.Path})");
        if (node.Object is AmlMethod method)
        {
            var args = new AmlObject[method.ArgCount];
            for (int i = 0; i < args.Length; i++)
                args[i] = EvaluateTermArg(f);
            // A method that returns nothing gives 0, where its value is used.
            return Invoke(node, method, args) ?? Integer(0);
        }
        return ReadNode(node);
    }

    private ulong EvaluateInteger(Frame f) => ConvertToInteger(EvaluateTermArg(f));

    /// <summary>A package's elements: data, or names (references, resolved when used: they may not exist yet).</summary>
    private AmlPackage ParsePackageElements(Frame f, int end, int count)
    {
        var elements = new AmlObject[count];
        for (int i = 0; f.Pc < end; i++)
        {
            AmlObject element;
            if (IsNameStart(f.Code[f.Pc]))
            {
                var name = ParseName(f);
                element = new AmlReference { Kind = ReferenceKind.Name, Node = AcpiNamespace.Resolve(f.Scope, name), Name = name, Scope = f.Scope };
            }
            else
            {
                element = EvaluateTermArg(f);
            }
            if (i < count)
                elements[i] = element;
        }
        f.Pc = end;
        return new AmlPackage(elements);
    }

    private AmlObject Binary(Frame f, Func<ulong, ulong, ulong> operation)
    {
        ulong a = EvaluateInteger(f);
        ulong b = EvaluateInteger(f);
        return StoreResult(f, Integer(operation(a, b)));
    }

    private AmlObject Unary(Frame f, Func<ulong, ulong> operation) => StoreResult(f, Integer(operation(EvaluateInteger(f))));

    private AmlObject Comparison(Frame f, Func<int, bool> test)
    {
        var a = EvaluateTermArg(f);
        var b = EvaluateTermArg(f);
        return Boolean(test(Compare(a, b)));
    }

    /// <summary>Parses the operation's Target and stores the result there; returns the result.</summary>
    private AmlObject StoreResult(Frame f, AmlObject result)
    {
        Store(ParseTarget(f), result);
        return result;
    }

    private AmlInteger Integer(ulong value) => new AmlInteger(value & Ones);

    private AmlInteger Boolean(bool value) => Integer(value ? Ones : 0);

    // ---- Targets ----

    /// <summary>A Target: nothing (NullName), or a SuperName.</summary>
    private Target ParseTarget(Frame f)
    {
        if (f.Code[f.Pc] == 0x00)
        {
            f.Pc++;
            return new Target(TargetKind.None);
        }
        return ParseSuperName(f);
    }

    /// <summary>
    /// A SuperName: a name (not called, if it's a method), a local, an argument, Debug, or what
    /// a reference refers to (Index (...), DerefOf (...)). With mustExist false, a name that
    /// doesn't resolve gives a node target with a null node (for CondRefOf).
    /// </summary>
    private Target ParseSuperName(Frame f, bool mustExist = true)
    {
        byte[] code = f.Code;
        byte op = code[f.Pc];
        if (IsNameStart(op))
        {
            var name = ParseName(f);
            var node = AcpiNamespace.Resolve(f.Scope, name);
            if (node == null && mustExist)
                throw new AmlException($"{name} doesn't exist (in {f.Scope.Path})");
            return new Target(TargetKind.Node, node);
        }
        if (op >= Op.Local0 && op <= Op.Local7)
        {
            f.Pc++;
            return new Target(TargetKind.Local, slots: f.Locals, slot: op - Op.Local0);
        }
        if (op >= Op.Arg0 && op <= Op.Arg6)
        {
            f.Pc++;
            return new Target(TargetKind.Arg, slots: f.Args, slot: op - Op.Arg0);
        }
        if (op == Op.ExtPrefix && code[f.Pc + 1] == Op.Debug)
        {
            f.Pc += 2;
            return new Target(TargetKind.Debug);
        }
        if (op == Op.DerefOf)
        {
            f.Pc++;
            var referenced = EvaluateTermArg(f);
            if (referenced is AmlString path)
            {
                var node = AcpiNamespace.Find(f.Scope, path.Value) ?? throw new AmlException($"DerefOf (\"{path.Value}\"), which doesn't exist");
                return new Target(TargetKind.Node, node);
            }
            return ReferenceTarget(referenced as AmlReference ?? throw new AmlException($"DerefOf a {referenced.Type}"));
        }
        // Index (...), or a method that returns a reference.
        var value = EvaluateTermArg(f);
        return ReferenceTarget(value as AmlReference ?? throw new AmlException($"storing to a {value.Type}"));
    }

    private static Target ReferenceTarget(AmlReference reference) =>
        reference.Kind == ReferenceKind.Name
            ? new Target(TargetKind.Node, reference.Target ?? throw new AmlException($"{reference.Name} doesn't exist"))
            : new Target(TargetKind.Reference, reference: reference);

    /// <summary>A reference to the target (RefOf).</summary>
    private static AmlObject ReferenceTo(Target target) => target.Kind switch
    {
        TargetKind.Node => new AmlReference { Kind = ReferenceKind.Name, Node = target.Node },
        TargetKind.Local or TargetKind.Arg => target.Slots[target.Slot] is AmlReference r && target.Kind == TargetKind.Arg
            ? r
            : new AmlReference { Kind = ReferenceKind.Slot, Slots = target.Slots, Index = target.Slot },
        TargetKind.Reference => target.Reference,
        _ => throw new AmlException("RefOf something that can't be referred to"),
    };

    /// <summary>The target's value (for Increment, SizeOf).</summary>
    private AmlObject Read(Target target)
    {
        switch (target.Kind)
        {
            case TargetKind.Node:
                return ReadNode(target.Node);
            case TargetKind.Local:
            case TargetKind.Arg:
            {
                var value = target.Slots[target.Slot] ?? throw new AmlException("a local or argument used before it's set");
                // An argument holding a reference (RefOf passed in) stands for what it refers to.
                if (target.Kind == TargetKind.Arg && value is AmlReference reference)
                    return Dereference(reference);
                return value;
            }
            case TargetKind.Reference:
                return Dereference(target.Reference);
            default:
                throw new AmlException("reading from Debug or nothing");
        }
    }

    /// <summary>
    /// Stores the value, as Store does: converted to a named integer's, string's or buffer's
    /// type (a buffer keeps its length), written to a field, copied to a local; through an
    /// argument that holds a reference.
    /// </summary>
    private void Store(Target target, AmlObject value)
    {
        switch (target.Kind)
        {
            case TargetKind.None:
                return;
            case TargetKind.Debug:
                _host.Log($"acpi: debug: {value}");
                return;
            case TargetKind.Node:
                StoreToNode(target.Node, value);
                return;
            case TargetKind.Local:
                target.Slots[target.Slot] = Copy(value);
                return;
            case TargetKind.Arg:
                // An argument holding a reference (RefOf, Index passed in) is stored through.
                if (target.Slots[target.Slot] is AmlReference reference)
                    StoreThrough(reference, value);
                else
                    target.Slots[target.Slot] = Copy(value);
                return;
            case TargetKind.Reference:
                StoreThrough(target.Reference, value);
                return;
        }
    }

    private void StoreThrough(AmlReference reference, AmlObject value)
    {
        switch (reference.Kind)
        {
            case ReferenceKind.Name:
                StoreToNode(reference.Target ?? throw new AmlException($"{reference.Name} doesn't exist"), value);
                return;
            case ReferenceKind.Slot:
                reference.Slots[reference.Index] = Copy(value);
                return;
            default:
                switch (reference.Container)
                {
                    case AmlPackage package:
                        // An element that's a field (a reference to one) is written; anything else is replaced.
                        package.Elements[reference.Index] = Copy(value);
                        return;
                    case AmlBuffer buffer:
                        buffer.Data[reference.Index] = (byte)ConvertToInteger(value);
                        return;
                    case AmlString s:
                    {
                        var chars = s.Value.ToCharArray();
                        chars[reference.Index] = (char)(byte)ConvertToInteger(value);
                        s.Value = new string(chars);
                        return;
                    }
                }
                throw new AmlException("storing through a reference to nothing");
        }
    }

    private void StoreToNode(AcpiNode node, AmlObject value)
    {
        switch (node.Object)
        {
            case AmlInteger:
                node.Object = Integer(ConvertToInteger(value));
                return;
            case AmlString:
                node.Object = new AmlString(ConvertToString(value));
                return;
            case AmlBuffer buffer:
            {
                // The buffer keeps its length: what's stored is truncated, or padded with zeros.
                byte[] bytes = ConvertToBuffer(value);
                var data = new byte[buffer.Data.Length];
                for (int i = 0; i < data.Length && i < bytes.Length; i++)
                    data[i] = bytes[i];
                buffer.Data = data;
                return;
            }
            case AmlFieldUnit field:
                WriteField(field, value);
                return;
            case AmlBufferField field:
                WriteBufferField(field, value);
                return;
            case AmlPackage:
                node.Object = Copy(value);
                return;
            default:
                throw new AmlException($"storing to {node.Path}, a {node.Object?.Type}");
        }
    }

    /// <summary>CopyObject: replaces what the target holds with a copy of the value, whatever its type (a field is written).</summary>
    private void CopyObjectTo(Target target, AmlObject value)
    {
        switch (target.Kind)
        {
            case TargetKind.Node when target.Node.Object is AmlFieldUnit or AmlBufferField:
                StoreToNode(target.Node, value);
                return;
            case TargetKind.Node:
                target.Node.Object = Copy(value);
                return;
            case TargetKind.Local:
            case TargetKind.Arg:
                target.Slots[target.Slot] = Copy(value);
                return;
            default:
                Store(target, value);
                return;
        }
    }

    /// <summary>What a reference refers to (DerefOf): a named object's value, a local, or an element (a buffer's byte as an integer).</summary>
    private AmlObject Dereference(AmlObject value)
    {
        if (value is AmlString path)
            return ReadNode(Namespace.Find(path.Value) ?? throw new AmlException($"DerefOf (\"{path.Value}\"), which doesn't exist"));
        if (value is not AmlReference reference)
            throw new AmlException($"DerefOf a {value.Type}");
        switch (reference.Kind)
        {
            case ReferenceKind.Name:
                return ReadNode(reference.Target ?? throw new AmlException($"{reference.Name} doesn't exist"));
            case ReferenceKind.Slot:
                return reference.Slots[reference.Index] ?? throw new AmlException("DerefOf a local or argument that isn't set");
            default:
                return reference.Container switch
                {
                    AmlPackage p => p.Elements[reference.Index] ?? throw new AmlException("DerefOf an uninitialized package element"),
                    AmlBuffer b => Integer(b.Data[reference.Index]),
                    AmlString s => Integer(s.Value[reference.Index]),
                    _ => throw new AmlException("DerefOf a reference to nothing"),
                };
        }
    }

    /// <summary>A named object's value: a field's is read; anything else is the object itself.</summary>
    private AmlObject ReadNode(AcpiNode node) => node.Object switch
    {
        AmlFieldUnit field => ReadField(field),
        AmlBufferField field => ReadBufferField(field),
        null => throw new AmlException($"{node.Path} has no value"),
        var value => value,
    };

    private static int ObjectTypeOf(Target target)
    {
        AmlObject value = target.Kind switch
        {
            TargetKind.Node => target.Node.Object,
            TargetKind.Local or TargetKind.Arg => target.Slots[target.Slot],
            TargetKind.Debug => null,
            _ => target.Reference.Kind == ReferenceKind.Index && target.Reference.Container is AmlPackage p ? p.Elements[target.Reference.Index] : null,
        };
        if (target.Kind == TargetKind.Debug)
            return (int)AmlType.Debug;
        if (value is AmlReference reference && reference.Kind == ReferenceKind.Name && target.Kind != TargetKind.Node)
            value = reference.Target?.Object;
        if (value == null || value.Type is AmlType.Scope or AmlType.Reference)
            return 0;
        return (int)value.Type;
    }

    private AmlObject Match(Frame f)
    {
        var package = EvaluateTermArg(f) as AmlPackage ?? throw new AmlException("Match in something that isn't a package");
        byte op1 = f.Code[f.Pc++];
        var operand1 = EvaluateTermArg(f);
        byte op2 = f.Code[f.Pc++];
        var operand2 = EvaluateTermArg(f);
        ulong start = EvaluateInteger(f);
        for (int i = start < (ulong)package.Elements.Length ? (int)start : package.Elements.Length; i < package.Elements.Length; i++)
        {
            var element = package.Elements[i];
            if (element is not (AmlInteger or AmlString or AmlBuffer))
                continue;
            if (Matches(element, op1, operand1) && Matches(element, op2, operand2))
                return Integer((ulong)i);
        }
        return Integer(Ones);
    }

    private bool Matches(AmlObject element, byte op, AmlObject operand)
    {
        if (op == 0) // MTR: always
            return true;
        int c = Compare(element, operand);
        return op switch
        {
            1 => c == 0, // MEQ
            2 => c <= 0, // MLE
            3 => c < 0,  // MLT
            4 => c >= 0, // MGE
            5 => c > 0,  // MGT
            _ => throw new AmlException($"Match with operator {op}"),
        };
    }
}
