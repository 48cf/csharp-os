using System;
using System.Collections.Generic;

namespace Csos.Acpi;

/// <summary>
/// ACPI's AML interpreter. Loading a definition block (the DSDT, an SSDT) runs its top-level
/// code, which makes the namespace's objects; a method's code is kept, and parsed only as it
/// runs, when every name it uses can be looked up (which AML needs: how many arguments a
/// method call has depends on the method). Hardware goes through the host.
/// </summary>
public sealed partial class AmlInterpreter
{
    private const int MaxCallDepth = 64;
    private const int MaxLoopIterations = 1_000_000;

    private readonly IAcpiHost _host;
    private int _callDepth;
    private bool _integerWidthSet;

    public AmlInterpreter(IAcpiHost host)
    {
        _host = host;
        Namespace = new AcpiNamespace();
        IntegerBits = 64;
        AddPredefinedObjects();
    }

    public AcpiNamespace Namespace { get; }

    /// <summary>How wide integers are: 32 bits if the DSDT's revision is below 2 (ACPI 1.0), otherwise 64.</summary>
    public int IntegerBits { get; private set; }

    private int IntegerBytes => IntegerBits / 8;
    private ulong Ones => IntegerBits == 64 ? ulong.MaxValue : 0xFFFF_FFFF;

    /// <summary>
    /// Loads a definition block (header included): runs its top-level code. The first one
    /// loaded should be the DSDT, whose revision says how wide integers are. Code that fails
    /// is skipped (the host is told), as far as the innermost scope, method or block around
    /// it, so the rest of the table still loads.
    /// </summary>
    public void Load(byte[] table)
    {
        if (table.Length < 36)
            throw new AmlException("the table is shorter than its header");
        uint length = (uint)(table[4] | table[5] << 8 | table[6] << 16 | table[7] << 24);
        if (length > table.Length || length < 36)
            throw new AmlException("the table's length is wrong");
        if (!_integerWidthSet)
        {
            IntegerBits = table[8] < 2 ? 32 : 64;
            _integerWidthSet = true;
        }
        var frame = new Frame(table, 36, Namespace.Root, null);
        ExecuteTermList(frame, (int)length);
    }

    /// <summary>
    /// Evaluates the node: calls it if it's a method (null if it returned nothing), or reads it
    /// if it's a field, or returns the object it names.
    /// </summary>
    public AmlObject Evaluate(AcpiNode node, params AmlObject[] args)
    {
        node = AcpiNamespace.Unalias(node);
        if (node.Object is AmlMethod method)
            return Invoke(node, method, args);
        return ReadNode(node);
    }

    /// <summary>Evaluates the node (see Evaluate) as an integer.</summary>
    public ulong EvaluateInteger(AcpiNode node, params AmlObject[] args)
    {
        var result = Evaluate(node, args);
        if (result == null)
            throw new AmlException($"{node.Path} returned nothing");
        return ToInteger(result);
    }

    /// <summary>The integer AML would see for the value (converting a buffer or string as Store does).</summary>
    public ulong ToInteger(AmlObject value) => ConvertToInteger(value);

    // ---- Frames and control flow ----

    /// <summary>Where code is running: its bytes, position and scope; a method's arguments and locals; and the objects it made.</summary>
    private sealed class Frame(byte[] code, int pc, AcpiNode scope, AcpiNode method)
    {
        public readonly byte[] Code = code;
        public int Pc = pc;
        public AcpiNode Scope = scope;
        /// <summary>The method running; null while a table loads.</summary>
        public readonly AcpiNode Method = method;
        public readonly AmlObject[] Args = new AmlObject[7];
        public readonly AmlObject[] Locals = new AmlObject[8];
        /// <summary>Objects the method made, removed when it returns.</summary>
        public List<AcpiNode> Created;
        public AmlObject ReturnValue;

        public bool Loading => Method == null;
    }

    private enum Flow { Normal, Break, Continue, Return }

    private Flow ExecuteTermList(Frame f, int end)
    {
        while (f.Pc < end)
        {
            int start = f.Pc;
            Flow flow;
            if (!f.Loading)
            {
                flow = ExecuteTerm(f, end);
            }
            else
            {
                try
                {
                    flow = ExecuteTerm(f, end);
                }
                catch (Exception e)
                {
                    // Skip the term, if it says how long it is; otherwise the scope around it fails.
                    int termEnd = TermEnd(f.Code, start);
                    if (termEnd < 0 || termEnd > end)
                        throw;
                    _host.Log($"acpi: skipping AML at 0x{start:x} in {f.Scope.Path}: {Describe(e)}");
                    f.Pc = termEnd;
                    continue;
                }
            }
            if (flow != Flow.Normal)
                return flow;
        }
        return Flow.Normal;
    }

    /// <summary>Where the term at the position ends, if its opcode has a PkgLength; -1 otherwise.</summary>
    private static int TermEnd(byte[] code, int start)
    {
        int pc = start;
        byte op = code[pc++];
        if (op == Op.ExtPrefix)
        {
            byte ext = code[pc++];
            if (ext is not (Op.Field or Op.Device or Op.Processor or Op.PowerRes or Op.ThermalZone or Op.IndexField or Op.BankField))
                return -1;
        }
        else if (op is not (Op.Scope or Op.Method or Op.Buffer or Op.Package or Op.VarPackage or Op.If or Op.Else or Op.While))
        {
            return -1;
        }
        return PkgEnd(code, ref pc);
    }

    private static string Describe(Exception e) => e.Message;

    /// <summary>Runs one term: a statement, a named object's definition, or an expression whose value is dropped.</summary>
    private Flow ExecuteTerm(Frame f, int listEnd)
    {
        byte[] code = f.Code;
        byte op = code[f.Pc];
        switch (op)
        {
            case Op.Alias:
            {
                f.Pc++;
                var source = ParseName(f);
                var alias = ParseName(f);
                var target = AcpiNamespace.Resolve(f.Scope, source) ?? throw new AmlException($"Alias of {source}, which doesn't exist");
                var node = CreateNode(f, alias, null);
                if (node != null)
                    node.AliasOf = target;
                return Flow.Normal;
            }
            case Op.Name:
            {
                f.Pc++;
                var name = ParseName(f);
                var value = Copy(EvaluateTermArg(f));
                CreateNode(f, name, value);
                return Flow.Normal;
            }
            case Op.Scope:
            {
                f.Pc++;
                int end = PkgEnd(f);
                var name = ParseName(f);
                var node = AcpiNamespace.Resolve(f.Scope, name) ?? throw new AmlException($"Scope ({name}), which doesn't exist");
                return ExecuteBody(f, node, end);
            }
            case Op.Method:
            {
                f.Pc++;
                int end = PkgEnd(f);
                var name = ParseName(f);
                byte flags = code[f.Pc++];
                CreateNode(f, name, new AmlMethod(flags & 7, (flags & 8) != 0, flags >> 4, code, f.Pc, end));
                f.Pc = end;
                return Flow.Normal;
            }
            case Op.External:
                f.Pc++;
                ParseName(f);
                f.Pc += 2; // object type, argument count
                return Flow.Normal;
            case Op.If:
                return ExecuteIf(f, listEnd);
            case Op.Else:
            {
                // An Else without its If (the If ran it, or skipped it, already).
                f.Pc++;
                f.Pc = PkgEnd(f);
                return Flow.Normal;
            }
            case Op.While:
                return ExecuteWhile(f);
            case Op.Noop:
            case Op.BreakPoint:
                f.Pc++;
                return Flow.Normal;
            case Op.Return:
                f.Pc++;
                f.ReturnValue = Copy(EvaluateTermArg(f));
                return Flow.Return;
            case Op.Break:
                f.Pc++;
                return Flow.Break;
            case Op.Continue:
                f.Pc++;
                return Flow.Continue;
            case Op.Notify:
            {
                f.Pc++;
                var target = ParseSuperName(f);
                ulong value = EvaluateInteger(f);
                if (target.Node == null)
                    throw new AmlException("Notify of something that isn't a named object");
                _host.Notify(target.Node, value);
                return Flow.Normal;
            }
            case Op.CreateBitField:
            case Op.CreateByteField:
            case Op.CreateWordField:
            case Op.CreateDWordField:
            case Op.CreateQWordField:
            {
                f.Pc++;
                var buffer = EvaluateTermArg(f);
                ulong index = EvaluateInteger(f);
                var name = ParseName(f);
                ulong bits = op switch { Op.CreateBitField => 1, Op.CreateByteField => 8, Op.CreateWordField => 16, Op.CreateDWordField => 32, _ => 64 };
                ulong bitIndex = op == Op.CreateBitField ? index : index * 8;
                CreateNode(f, name, NewBufferField(buffer, bitIndex, bits));
                return Flow.Normal;
            }
            case Op.ExtPrefix:
                return ExecuteExtendedTerm(f);
            default:
                EvaluateTermArg(f);
                return Flow.Normal;
        }
    }

    private Flow ExecuteExtendedTerm(Frame f)
    {
        byte[] code = f.Code;
        byte op = code[f.Pc + 1];
        switch (op)
        {
            case Op.Mutex:
            {
                f.Pc += 2;
                var name = ParseName(f);
                byte flags = code[f.Pc++];
                CreateNode(f, name, new AmlMutex(flags & 0xF));
                return Flow.Normal;
            }
            case Op.Event:
            {
                f.Pc += 2;
                CreateNode(f, ParseName(f), new AmlEvent());
                return Flow.Normal;
            }
            case Op.CreateField:
            {
                f.Pc += 2;
                var buffer = EvaluateTermArg(f);
                ulong bitIndex = EvaluateInteger(f);
                ulong bits = EvaluateInteger(f);
                var name = ParseName(f);
                CreateNode(f, name, NewBufferField(buffer, bitIndex, bits));
                return Flow.Normal;
            }
            case Op.Stall:
                f.Pc += 2;
                _host.Stall((uint)EvaluateInteger(f));
                return Flow.Normal;
            case Op.Sleep:
                f.Pc += 2;
                _host.Sleep((uint)EvaluateInteger(f));
                return Flow.Normal;
            case Op.Signal:
            {
                f.Pc += 2;
                var e = ParseSuperName(f).Node?.Object as AmlEvent ?? throw new AmlException("Signal of something that isn't an event");
                e.Count++;
                return Flow.Normal;
            }
            case Op.Reset:
            {
                f.Pc += 2;
                var e = ParseSuperName(f).Node?.Object as AmlEvent ?? throw new AmlException("Reset of something that isn't an event");
                e.Count = 0;
                return Flow.Normal;
            }
            case Op.Release:
            {
                f.Pc += 2;
                var mutex = ParseSuperName(f).Node?.Object as AmlMutex ?? throw new AmlException("Release of something that isn't a mutex");
                if (mutex.Depth > 0)
                    mutex.Depth--;
                return Flow.Normal;
            }
            case Op.Fatal:
            {
                f.Pc += 2;
                byte type = code[f.Pc++];
                uint fatalCode = ReadDWord(f);
                ulong argument = EvaluateInteger(f);
                throw new AmlException($"Fatal (type 0x{type:x}, code 0x{fatalCode:x}, argument 0x{argument:x})");
            }
            case Op.Load:
            case Op.Unload:
                throw new AmlException("Load and Unload aren't supported");
            case Op.OpRegion:
            {
                f.Pc += 2;
                var name = ParseName(f);
                var space = (RegionSpace)code[f.Pc++];
                ulong offset = EvaluateInteger(f);
                ulong length = EvaluateInteger(f);
                var node = CreateNode(f, name, null);
                if (node != null)
                    node.Object = new AmlOperationRegion(space, offset, length, node);
                return Flow.Normal;
            }
            case Op.DataRegion:
                throw new AmlException("DataRegion isn't supported");
            case Op.Field:
            {
                f.Pc += 2;
                int end = PkgEnd(f);
                var regionName = ParseName(f);
                var region = ResolveObject<AmlOperationRegion>(f, regionName, "Field");
                byte flags = code[f.Pc++];
                ParseFieldList(f, end, flags, (offset, length, unitFlags) => new AmlFieldUnit
                {
                    Kind = FieldKind.Region, Region = region, BitOffset = offset, BitLength = length, Flags = unitFlags,
                });
                return Flow.Normal;
            }
            case Op.IndexField:
            {
                f.Pc += 2;
                int end = PkgEnd(f);
                var index = ResolveObject<AmlFieldUnit>(f, ParseName(f), "IndexField");
                var data = ResolveObject<AmlFieldUnit>(f, ParseName(f), "IndexField");
                byte flags = code[f.Pc++];
                ParseFieldList(f, end, flags, (offset, length, unitFlags) => new AmlFieldUnit
                {
                    Kind = FieldKind.Index, IndexRegister = index, DataRegister = data, BitOffset = offset, BitLength = length, Flags = unitFlags,
                });
                return Flow.Normal;
            }
            case Op.BankField:
            {
                f.Pc += 2;
                int end = PkgEnd(f);
                var region = ResolveObject<AmlOperationRegion>(f, ParseName(f), "BankField");
                var bank = ResolveObject<AmlFieldUnit>(f, ParseName(f), "BankField");
                ulong bankValue = EvaluateInteger(f);
                byte flags = code[f.Pc++];
                ParseFieldList(f, end, flags, (offset, length, unitFlags) => new AmlFieldUnit
                {
                    Kind = FieldKind.Bank, Region = region, BankRegister = bank, BankValue = bankValue,
                    BitOffset = offset, BitLength = length, Flags = unitFlags,
                });
                return Flow.Normal;
            }
            case Op.Device:
            {
                f.Pc += 2;
                int end = PkgEnd(f);
                var node = CreateScopeNode(f, ParseName(f), AmlType.Device, () => new AmlDevice());
                return ExecuteBody(f, node, end);
            }
            case Op.Processor:
            {
                f.Pc += 2;
                int end = PkgEnd(f);
                var name = ParseName(f);
                byte id = code[f.Pc++];
                uint blockAddress = ReadDWord(f);
                byte blockLength = code[f.Pc++];
                var node = CreateScopeNode(f, name, AmlType.Processor, () => new AmlProcessor(id, blockAddress, blockLength));
                return ExecuteBody(f, node, end);
            }
            case Op.PowerRes:
            {
                f.Pc += 2;
                int end = PkgEnd(f);
                var name = ParseName(f);
                byte systemLevel = code[f.Pc++];
                ushort resourceOrder = ReadWord(f);
                var node = CreateScopeNode(f, name, AmlType.PowerResource, () => new AmlPowerResource(systemLevel, resourceOrder));
                return ExecuteBody(f, node, end);
            }
            case Op.ThermalZone:
            {
                f.Pc += 2;
                int end = PkgEnd(f);
                var node = CreateScopeNode(f, ParseName(f), AmlType.ThermalZone, () => new AmlThermalZone());
                return ExecuteBody(f, node, end);
            }
            default:
                EvaluateTermArg(f);
                return Flow.Normal;
        }
    }

    private Flow ExecuteIf(Frame f, int listEnd)
    {
        f.Pc++;
        int end = PkgEnd(f);
        bool taken = EvaluateInteger(f) != 0;
        Flow flow = Flow.Normal;
        if (taken)
            flow = ExecuteTermList(f, end);
        f.Pc = end;
        // The Else, if there's one, follows directly (inside the same list: past its end, an
        // Else is an outer If's).
        if (end < listEnd && f.Code[end] == Op.Else)
        {
            f.Pc++;
            int elseEnd = PkgEnd(f);
            if (!taken)
                flow = ExecuteTermList(f, elseEnd);
            f.Pc = elseEnd;
        }
        return flow;
    }

    private Flow ExecuteWhile(Frame f)
    {
        f.Pc++;
        int end = PkgEnd(f);
        int predicate = f.Pc;
        for (int iterations = 0; ; iterations++)
        {
            if (iterations >= MaxLoopIterations)
                throw new AmlException($"a While loop ran {MaxLoopIterations} times");
            f.Pc = predicate;
            if (EvaluateInteger(f) == 0)
                break;
            var flow = ExecuteTermList(f, end);
            if (flow == Flow.Break)
                break;
            if (flow == Flow.Return)
                return flow;
        }
        f.Pc = end;
        return Flow.Normal;
    }

    /// <summary>Runs a scope's body (a Scope's, a Device's, ...) with the scope as the current one.</summary>
    private Flow ExecuteBody(Frame f, AcpiNode scope, int end)
    {
        var outer = f.Scope;
        f.Scope = scope;
        try
        {
            ExecuteTermList(f, end);
        }
        finally
        {
            f.Scope = outer;
        }
        f.Pc = end;
        return Flow.Normal;
    }

    /// <summary>Calls a method: its code in a new frame, which ends when it returns; the objects it made go then.</summary>
    private AmlObject Invoke(AcpiNode node, AmlMethod method, AmlObject[] args)
    {
        if (method.Native != null)
        {
            var padded = new AmlObject[method.ArgCount];
            for (int i = 0; i < padded.Length && i < args.Length; i++)
                padded[i] = args[i];
            return method.Native(padded);
        }
        if (_callDepth >= MaxCallDepth)
            throw new AmlException($"calls nested more than {MaxCallDepth} deep");
        var frame = new Frame(method.Code, method.Start, node, node);
        for (int i = 0; i < args.Length && i < frame.Args.Length; i++)
            frame.Args[i] = args[i];
        _callDepth++;
        try
        {
            var flow = ExecuteTermList(frame, method.End);
            return flow == Flow.Return ? frame.ReturnValue : null;
        }
        catch (AmlException e)
        {
            throw new AmlException($"{node.Path}+0x{frame.Pc - method.Start:x}: {e.Message}");
        }
        catch (Exception e)
        {
            throw new AmlException($"{node.Path}+0x{frame.Pc - method.Start:x}: {Describe(e)}");
        }
        finally
        {
            _callDepth--;
            if (frame.Created != null)
            {
                for (int i = frame.Created.Count - 1; i >= 0; i--)
                    frame.Created[i].Remove();
            }
        }
    }

    // ---- Making named objects ----

    /// <summary>
    /// Makes a named object. If the name is taken: while loading, the host is told and null
    /// returned (the definition is skipped); in a method, it's an error.
    /// </summary>
    private AcpiNode CreateNode(Frame f, AmlName name, AmlObject value)
    {
        var parent = ResolveParent(f.Scope, name, out uint last);
        var existing = parent.Child(last);
        if (existing != null)
        {
            if (!f.Loading)
                throw new AmlException($"{existing.Path} already exists");
            _host.Log($"acpi: {existing.Path} is defined again; keeping the first");
            return null;
        }
        var node = parent.AddChild(last, value);
        if (!f.Loading)
            (f.Created ??= new List<AcpiNode>()).Add(node);
        return node;
    }

    /// <summary>Makes a scope-like object (a Device, ...), or reuses one of the same type that's there (a table extending it).</summary>
    private AcpiNode CreateScopeNode(Frame f, AmlName name, AmlType type, Func<AmlObject> make)
    {
        var parent = ResolveParent(f.Scope, name, out uint last);
        var existing = parent.Child(last);
        if (existing != null)
        {
            if (existing.Object?.Type == type)
                return existing;
            throw new AmlException($"{existing.Path} already exists, as a {existing.Object?.Type}");
        }
        var node = parent.AddChild(last, make());
        if (!f.Loading)
            (f.Created ??= new List<AcpiNode>()).Add(node);
        return node;
    }

    /// <summary>The scope a new name goes in (exactly where the name says, which must exist: no searching up), and its last NameSeg.</summary>
    private static AcpiNode ResolveParent(AcpiNode scope, AmlName name, out uint last)
    {
        int count = name.Segments.Length;
        if (count == 0)
            throw new AmlException("an object with an empty name");
        last = name.Segments[count - 1];
        var parent = scope;
        if (name.Absolute)
        {
            while (parent.Parent != null)
                parent = parent.Parent;
        }
        parent = Up(parent, name.ParentPrefixes);
        for (int i = 0; parent != null && i < count - 1; i++)
        {
            var child = parent.Child(name.Segments[i]);
            parent = child == null ? null : AcpiNamespace.Unalias(child);
        }
        return parent ?? throw new AmlException($"the scope of {name} doesn't exist");
    }

    private static AcpiNode Up(AcpiNode scope, int levels)
    {
        for (int i = 0; i < levels && scope != null; i++)
            scope = scope.Parent;
        return scope;
    }

    private static T ResolveObject<T>(Frame f, AmlName name, string what) where T : AmlObject =>
        AcpiNamespace.Resolve(f.Scope, name)?.Object as T ?? throw new AmlException($"{what}: {name} doesn't exist, or isn't the right kind of object");

    /// <summary>Parses a field list, making a field unit for each named field.</summary>
    private void ParseFieldList(Frame f, int end, byte flags, Func<ulong, ulong, byte, AmlFieldUnit> make)
    {
        byte[] code = f.Code;
        ulong offset = 0;
        while (f.Pc < end)
        {
            switch (code[f.Pc])
            {
                case 0x00: // ReservedField: skip bits
                    f.Pc++;
                    offset += (ulong)PkgLengthValue(f);
                    break;
                case 0x01: // AccessField: the access type from here on
                    flags = (byte)((flags & 0xF0) | (code[f.Pc + 1] & 0x0F));
                    f.Pc += 3;
                    break;
                case 0x02: // ConnectField (GPIO, serial buses): ignored
                    f.Pc++;
                    if (IsNameStart(code[f.Pc]))
                        ParseName(f);
                    else
                        EvaluateTermArg(f);
                    break;
                case 0x03: // ExtendedAccessField
                    flags = (byte)((flags & 0xF0) | (code[f.Pc + 1] & 0x0F));
                    f.Pc += 4;
                    break;
                default:
                {
                    uint segment = ReadDWord(f);
                    ulong length = (ulong)PkgLengthValue(f);
                    var unit = make(offset, length, flags);
                    var parent = f.Scope;
                    if (parent.Child(segment) != null)
                    {
                        if (!f.Loading)
                            throw new AmlException($"{parent.Child(segment).Path} already exists");
                        _host.Log($"acpi: {parent.Child(segment).Path} is defined again; keeping the first");
                    }
                    else
                    {
                        var node = parent.AddChild(segment, unit);
                        if (!f.Loading)
                            (f.Created ??= new List<AcpiNode>()).Add(node);
                    }
                    offset += length;
                    break;
                }
            }
        }
        f.Pc = end;
    }

    private AmlBufferField NewBufferField(AmlObject source, ulong bitIndex, ulong bits)
    {
        if (source is not AmlBuffer buffer)
            throw new AmlException($"a buffer field in a {source?.Type}, which isn't a buffer");
        if (bits == 0 || bitIndex + bits > (ulong)buffer.Data.Length * 8)
            throw new AmlException($"a buffer field (bits {bitIndex} to {bitIndex + bits}) past the end of a {buffer.Data.Length}-byte buffer");
        return new AmlBufferField(buffer, bitIndex, bits);
    }

    // ---- Parsing ----

    /// <summary>Reads a PkgLength; returns where what it measures ends (it counts from its own first byte).</summary>
    private static int PkgEnd(Frame f) => PkgEnd(f.Code, ref f.Pc);

    private static int PkgEnd(byte[] code, ref int pc)
    {
        int start = pc;
        int length = PkgLengthValue(code, ref pc);
        return start + length;
    }

    /// <summary>Reads a PkgLength's value (a field's length in bits uses the same encoding).</summary>
    private static int PkgLengthValue(Frame f) => PkgLengthValue(f.Code, ref f.Pc);

    private static int PkgLengthValue(byte[] code, ref int pc)
    {
        byte lead = code[pc++];
        int extra = lead >> 6;
        if (extra == 0)
            return lead & 0x3F;
        int length = lead & 0x0F;
        for (int i = 0; i < extra; i++)
            length |= code[pc++] << (4 + 8 * i);
        return length;
    }

    private static bool IsNameStart(byte b) =>
        b is Op.RootChar or Op.ParentPrefix or Op.DualNamePrefix or Op.MultiNamePrefix or (byte)'_' || (b >= 'A' && b <= 'Z');

    private static AmlName ParseName(Frame f)
    {
        byte[] code = f.Code;
        bool absolute = false;
        int parents = 0;
        if (code[f.Pc] == Op.RootChar)
        {
            absolute = true;
            f.Pc++;
        }
        else
        {
            while (code[f.Pc] == Op.ParentPrefix)
            {
                parents++;
                f.Pc++;
            }
        }
        int count;
        switch (code[f.Pc])
        {
            case 0x00:
                f.Pc++;
                count = 0;
                break;
            case Op.DualNamePrefix:
                f.Pc++;
                count = 2;
                break;
            case Op.MultiNamePrefix:
                count = code[f.Pc + 1];
                f.Pc += 2;
                break;
            default:
                count = 1;
                break;
        }
        var segments = new uint[count];
        for (int i = 0; i < count; i++)
            segments[i] = ReadDWord(f);
        return new AmlName(absolute, parents, segments);
    }

    private static ushort ReadWord(Frame f)
    {
        ushort value = (ushort)(f.Code[f.Pc] | f.Code[f.Pc + 1] << 8);
        f.Pc += 2;
        return value;
    }

    private static uint ReadDWord(Frame f)
    {
        uint value = (uint)(f.Code[f.Pc] | f.Code[f.Pc + 1] << 8 | f.Code[f.Pc + 2] << 16 | f.Code[f.Pc + 3] << 24);
        f.Pc += 4;
        return value;
    }

    private static ulong ReadQWord(Frame f)
    {
        ulong low = ReadDWord(f);
        ulong high = ReadDWord(f);
        return low | high << 32;
    }
}
