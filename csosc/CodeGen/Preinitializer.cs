using System.Buffers.Binary;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Csosc.IL;
using Csosc.TypeSystem;

namespace Csosc.CodeGen;

/// <summary>
/// Runs static constructors at compile time, by interpreting their IL, so their results become
/// the initial values of the static fields: no static constructor to compile, and no check
/// before each use of the type's statics.
/// </summary>
/// <remarks>
/// That's only correct when nothing could tell the constructor ran early: it may only write its
/// own type's statics, and only read things that can't change before it would have run at run
/// time (its own statics, and readonly statics of types that are preinitialized too). Anything
/// else, or anything the interpreter can't do (allocating, dividing by zero, running too long),
/// leaves the type with its static constructor run lazily at run time.
/// </remarks>
internal sealed class Preinitializer(TypeSystemContext context, TypeLowering types)
{
    private TypeSystemContext Context { get; } = context;
    private TypeLowering Types { get; } = types;

    private const int InstructionBudget = 1_000_000;
    private const int MaxCallDepth = 64;

    private readonly Dictionary<MetadataType, Result> _results = [];
    private readonly HashSet<MetadataType> _inProgress = [];

    /// <summary>The statics' values after the static constructor ran (no constructor: their initial values), or why it can't run at compile time.</summary>
    private sealed record Result(IReadOnlyDictionary<FieldDesc, byte[]>? Statics, string? Failure);

    /// <summary>Whether the type's static constructor runs at compile time (or there is none).</summary>
    public bool IsPreinitialized(MetadataType type) => Get(type).Statics != null;

    /// <summary>Why the type's static constructor has to run at run time, or null if it doesn't.</summary>
    public string? GetFailure(MetadataType type) => Get(type).Failure;

    /// <summary>A static field's bytes at program start.</summary>
    public byte[] InitialValue(FieldDesc field) =>
        Get(field.OwningType).Statics is { } statics ? statics[field] : InitialStorage(field);

    private Result Get(MetadataType type)
    {
        if (_results.TryGetValue(type, out var cached))
            return cached;
        if (!_inProgress.Add(type))
            return new Result(null, $"its static constructor needs its own statics, through another type's static constructor");

        Result result;
        try
        {
            var statics = type.Fields.Where(f => f.IsStatic && !f.IsLiteral).ToDictionary(f => f, f => new Storage(InitialStorage(f), f.ToString()));
            if (type.StaticConstructor is { } constructor)
                new Interpreter(this, type, statics).Run(constructor);
            result = new Result(statics.ToDictionary(s => s.Key, s => s.Value.Bytes), null);
        }
        catch (PreinitializationFailure e)
        {
            result = new Result(null, e.Message);
        }
        catch (NotSupportedException e)
        {
            result = new Result(null, $"it uses something csosc doesn't support yet ({e.Message})");
        }
        finally
        {
            _inProgress.Remove(type);
        }
        return _results[type] = result;
    }

    /// <summary>A static field's bytes before its static constructor runs: zero, or its data in the assembly.</summary>
    private byte[] InitialStorage(FieldDesc field)
    {
        int size = Types.SizeOf(field.FieldType);
        return field.RelativeVirtualAddress != 0 ? field.Module.GetData(field.RelativeVirtualAddress, size) : new byte[size];
    }

    private sealed class PreinitializationFailure(string message) : Exception(message);

    /// <summary>Bytes the interpreted code can point into: a static field, a local, an argument, a struct temporary.</summary>
    private sealed class Storage(byte[] bytes, string description)
    {
        public byte[] Bytes { get; } = bytes;
        public string Description { get; } = description;
    }

    // Values on the interpreter's evaluation stack.
    private abstract record V;
    /// <summary>An integer; Int32 ones are kept sign-extended.</summary>
    private sealed record IntV(long Value, StackKind Kind) : V;
    private sealed record FloatV(double Value, bool IsSingle) : V;
    private sealed record NullV : V;
    /// <summary>A pointer into interpreter memory.</summary>
    private sealed record RefV(Storage Storage, int Offset) : V;
    private sealed record StructV(byte[] Bytes, TypeDesc Type) : V;

    /// <summary>Interprets the static constructor of one type, and whatever it calls.</summary>
    private sealed class Interpreter(Preinitializer owner, MetadataType type, Dictionary<FieldDesc, Storage> statics)
    {
        private readonly TypeLowering _types = owner.Types;
        private readonly TypeSystemContext _context = owner.Context;
        private int _instructions;

        public void Run(MethodDesc constructor) => Call(constructor, [], depth: 0);

        private static PreinitializationFailure Fail(string message) => new(message);

        /// <summary>A local's or argument's home: bytes for values, a V for pointers and references (which can point into interpreter memory).</summary>
        private sealed class Slot
        {
            public Storage? Storage { get; init; }
            public V Value { get; set; } = new NullV();
        }

        private V? Call(MethodDesc method, V[] arguments, int depth)
        {
            if (depth > MaxCallDepth)
                throw Fail($"its calls nest more than {MaxCallDepth} deep");
            if (!method.HasBody)
                throw Fail($"it calls {method}, which has no IL body");
            var body = method.GetBody();
            if (body.ExceptionRegions.Length > 0)
                throw Fail($"{method} handles exceptions");

            var argumentTypes = method.ArgumentTypes;
            var argumentSlots = new Slot[argumentTypes.Length];
            for (int i = 0; i < argumentSlots.Length; i++)
            {
                argumentSlots[i] = NewSlot(argumentTypes[i], $"argument {i} of {method}");
                Store(argumentSlots[i], argumentTypes[i], arguments[i]);
            }
            var localTypes = method.GetLocalTypes();
            var localSlots = new Slot[localTypes.Length];
            for (int i = 0; i < localSlots.Length; i++)
                localSlots[i] = NewSlot(localTypes[i], $"local {i} of {method}");

            var il = ILDecoder.Decode(body);
            var indexByOffset = new Dictionary<int, int>();
            for (int i = 0; i < il.Count; i++)
                indexByOffset[il[i].Offset] = i;

            var stack = new Stack<V>();
            int index = 0;
            while (true)
            {
                if (++_instructions > InstructionBudget)
                    throw Fail($"it runs more than {InstructionBudget} IL instructions");
                var instruction = il[index];
                int? jump = Execute(method, instruction, stack, argumentTypes, argumentSlots, localTypes, localSlots, depth, out bool returned);
                if (returned)
                {
                    var returnType = method.Signature.ReturnType;
                    return _context.GetPrimitiveTypeCode(returnType) == PrimitiveTypeCode.Void ? null : Normalize(stack.Pop(), returnType);
                }
                index = jump is { } target ? indexByOffset[target] : index + 1;
            }
        }

        private Slot NewSlot(TypeDesc slotType, string description) =>
            IsReference(slotType) ? new Slot() : new Slot { Storage = new Storage(new byte[_types.SizeOf(slotType)], description) };

        /// <summary>Pointers, references and object references: what can hold a RefV.</summary>
        private bool IsReference(TypeDesc t) => _types.Kind(t) == StackKind.Ref;

        private V Load(Slot slot, TypeDesc slotType) => slot.Storage is { } storage ? Read(storage, 0, slotType) : slot.Value;

        private void Store(Slot slot, TypeDesc slotType, V value)
        {
            if (slot.Storage is { } storage)
                Write(storage, 0, slotType, value);
            else
                slot.Value = value;
        }

        /// <summary>
        /// Executes one instruction: returns the offset to jump to, or null to go on to the next
        /// one. Sets returned for ret.
        /// </summary>
        private int? Execute(MethodDesc method, Csosc.IL.Instruction instruction, Stack<V> stack, IReadOnlyList<TypeDesc> argumentTypes,
            Slot[] arguments, IReadOnlyList<TypeDesc> localTypes, Slot[] locals, int depth, out bool returned)
        {
            returned = false;
            object? operand = instruction.Operand;
            string name = instruction.OpCode.Name!;
            switch (name)
            {
                case "nop" or "volatile." or "unaligned." or "tail." or "readonly.":
                    return null;

                case "ldarg.0" or "ldarg.1" or "ldarg.2" or "ldarg.3":
                    stack.Push(Load(arguments[name[^1] - '0'], argumentTypes[name[^1] - '0']));
                    return null;
                case "ldarg.s" or "ldarg":
                    stack.Push(Load(arguments[(int)operand!], argumentTypes[(int)operand!]));
                    return null;
                case "starg.s" or "starg":
                    Store(arguments[(int)operand!], argumentTypes[(int)operand!], stack.Pop());
                    return null;
                case "ldarga.s" or "ldarga":
                    stack.Push(AddressOf(arguments[(int)operand!]));
                    return null;
                case "ldloc.0" or "ldloc.1" or "ldloc.2" or "ldloc.3":
                    stack.Push(Load(locals[name[^1] - '0'], localTypes[name[^1] - '0']));
                    return null;
                case "ldloc.s" or "ldloc":
                    stack.Push(Load(locals[(int)operand!], localTypes[(int)operand!]));
                    return null;
                case "stloc.0" or "stloc.1" or "stloc.2" or "stloc.3":
                    Store(locals[name[^1] - '0'], localTypes[name[^1] - '0'], stack.Pop());
                    return null;
                case "stloc.s" or "stloc":
                    Store(locals[(int)operand!], localTypes[(int)operand!], stack.Pop());
                    return null;
                case "ldloca.s" or "ldloca":
                    stack.Push(AddressOf(locals[(int)operand!]));
                    return null;

                case "ldnull":
                    stack.Push(new NullV());
                    return null;
                case "ldc.i4.m1":
                    stack.Push(new IntV(-1, StackKind.Int32));
                    return null;
                case "ldc.i4.0" or "ldc.i4.1" or "ldc.i4.2" or "ldc.i4.3" or "ldc.i4.4" or "ldc.i4.5" or "ldc.i4.6" or "ldc.i4.7" or "ldc.i4.8":
                    stack.Push(new IntV(name[^1] - '0', StackKind.Int32));
                    return null;
                case "ldc.i4.s" or "ldc.i4":
                    stack.Push(new IntV(Convert.ToInt64(operand), StackKind.Int32));
                    return null;
                case "ldc.i8":
                    stack.Push(new IntV((long)operand!, StackKind.Int64));
                    return null;
                case "ldc.r4":
                    stack.Push(new FloatV((float)operand!, IsSingle: true));
                    return null;
                case "ldc.r8":
                    stack.Push(new FloatV((double)operand!, IsSingle: false));
                    return null;
                case "dup":
                    stack.Push(stack.Peek());
                    return null;
                case "pop":
                    stack.Pop();
                    return null;

                case "add" or "sub" or "mul" or "div" or "div.un" or "rem" or "rem.un" or "and" or "or" or "xor":
                {
                    var right = stack.Pop();
                    stack.Push(Binary(name, stack.Pop(), right));
                    return null;
                }
                case "shl" or "shr" or "shr.un":
                {
                    var amount = Integer(stack.Pop());
                    var value = Integer(stack.Pop());
                    int bits = Bits(value.Kind);
                    int shift = (int)(amount.Value & (bits - 1));
                    long result = name switch
                    {
                        "shl" => value.Value << shift,
                        "shr" => value.Value >> shift,
                        _ => bits == 32 ? (long)((uint)value.Value >> shift) : (long)((ulong)value.Value >> shift),
                    };
                    stack.Push(new IntV(Wrap(result, value.Kind), value.Kind));
                    return null;
                }
                case "neg":
                {
                    var value = stack.Pop();
                    if (value is FloatV f)
                    {
                        stack.Push(f with { Value = -f.Value });
                    }
                    else
                    {
                        var i = Integer(value);
                        stack.Push(new IntV(Wrap(-i.Value, i.Kind), i.Kind));
                    }
                    return null;
                }
                case "not":
                {
                    var i = Integer(stack.Pop());
                    stack.Push(new IntV(Wrap(~i.Value, i.Kind), i.Kind));
                    return null;
                }

                case "conv.i1" or "conv.u1" or "conv.i2" or "conv.u2" or "conv.i4" or "conv.u4" or "conv.i8" or "conv.u8" or "conv.i" or "conv.u":
                    stack.Push(ConvertToInteger(stack.Pop(), name[5..]));
                    return null;
                case "conv.r4" or "conv.r8" or "conv.r.un":
                    stack.Push(ConvertToFloat(stack.Pop(), name[5..]));
                    return null;

                case "ceq" or "cgt" or "cgt.un" or "clt" or "clt.un":
                {
                    var right = stack.Pop();
                    bool result = Compare(name[1..3], name.EndsWith(".un"), stack.Pop(), right);
                    stack.Push(new IntV(result ? 1 : 0, StackKind.Int32));
                    return null;
                }

                case "br" or "br.s":
                    return (int)operand!;
                case "brtrue" or "brtrue.s" or "brfalse" or "brfalse.s":
                {
                    bool isTrue = stack.Pop() switch
                    {
                        IntV i => i.Value != 0,
                        NullV => false,
                        RefV => true,
                        var v => throw Fail($"{method} branches on a {v}"),
                    };
                    return isTrue == name.StartsWith("brtrue") ? (int)operand! : null;
                }
                case "beq" or "beq.s" or "bne.un" or "bne.un.s" or "bge" or "bge.s" or "bge.un" or "bge.un.s" or "bgt" or "bgt.s"
                    or "bgt.un" or "bgt.un.s" or "ble" or "ble.s" or "ble.un" or "ble.un.s" or "blt" or "blt.s" or "blt.un" or "blt.un.s":
                {
                    var right = stack.Pop();
                    string comparison = name.Split('.')[0][1..]; // beq -> eq, bne.un -> ne, ...
                    bool taken = Compare(comparison, name.Contains(".un"), stack.Pop(), right);
                    return taken ? (int)operand! : null;
                }
                case "switch":
                {
                    var targets = (int[])operand!;
                    var value = Integer(stack.Pop());
                    uint index = (uint)value.Value;
                    return index < targets.Length ? targets[index] : null;
                }
                case "ret":
                    returned = true;
                    return null;

                case "call" or "callvirt":
                {
                    var target = method.Module.ResolveMethod(Token(operand), method.GenericContext);
                    if (target.IsVirtual && !target.IsFinal && !target.OwningType.IsSealed)
                        throw Fail($"{method} makes a virtual call to {target}");
                    var result = Invoke(target, stack, self: null, depth);
                    if (result != null)
                        stack.Push(result);
                    return null;
                }
                case "newobj":
                {
                    var constructor = method.Module.ResolveMethod(Token(operand), method.GenericContext);
                    var newType = constructor.OwningType;
                    if (!_types.IsStruct(newType))
                        throw Fail($"{method} allocates a {newType}");
                    var temporary = new Storage(new byte[_types.SizeOf(newType)], $"a new {newType}");
                    Invoke(constructor, stack, new RefV(temporary, 0), depth);
                    stack.Push(new StructV(temporary.Bytes, newType));
                    return null;
                }

                case "ldfld":
                {
                    var field = method.Module.ResolveField(Token(operand), method.GenericContext);
                    var (storage, offset) = FieldLocation(stack.Pop(), field);
                    stack.Push(Read(storage, offset, field.FieldType));
                    return null;
                }
                case "ldflda":
                {
                    var field = method.Module.ResolveField(Token(operand), method.GenericContext);
                    var (storage, offset) = FieldLocation(stack.Pop(), field);
                    stack.Push(new RefV(storage, offset));
                    return null;
                }
                case "stfld":
                {
                    var field = method.Module.ResolveField(Token(operand), method.GenericContext);
                    var value = stack.Pop();
                    var (storage, offset) = FieldLocation(stack.Pop(), field);
                    Write(storage, offset, field.FieldType, value);
                    return null;
                }
                case "ldsfld":
                {
                    var field = method.Module.ResolveField(Token(operand), method.GenericContext);
                    stack.Push(Read(StaticStorage(field, write: false), 0, field.FieldType));
                    return null;
                }
                case "ldsflda":
                {
                    var field = method.Module.ResolveField(Token(operand), method.GenericContext);
                    if (field.OwningType != type)
                        throw Fail($"it takes the address of {field}, another type's static field");
                    stack.Push(new RefV(StaticStorage(field, write: true), 0));
                    return null;
                }
                case "stsfld":
                {
                    var field = method.Module.ResolveField(Token(operand), method.GenericContext);
                    Write(StaticStorage(field, write: true), 0, field.FieldType, stack.Pop());
                    return null;
                }

                case "ldind.i1" or "ldind.u1" or "ldind.i2" or "ldind.u2" or "ldind.i4" or "ldind.u4" or "ldind.i8" or "ldind.i" or "ldind.r4" or "ldind.r8" or "ldind.ref":
                {
                    var (storage, offset) = Dereference(stack.Pop());
                    stack.Push(Read(storage, offset, IndirectType(name[6..])));
                    return null;
                }
                case "stind.i1" or "stind.i2" or "stind.i4" or "stind.i8" or "stind.i" or "stind.r4" or "stind.r8" or "stind.ref":
                {
                    var value = stack.Pop();
                    var (storage, offset) = Dereference(stack.Pop());
                    Write(storage, offset, IndirectType(name[6..]), value);
                    return null;
                }
                case "ldobj":
                {
                    var objectType = method.Module.ResolveType(Token(operand), method.GenericContext);
                    var (storage, offset) = Dereference(stack.Pop());
                    stack.Push(Read(storage, offset, objectType));
                    return null;
                }
                case "stobj":
                {
                    var objectType = method.Module.ResolveType(Token(operand), method.GenericContext);
                    var value = stack.Pop();
                    var (storage, offset) = Dereference(stack.Pop());
                    Write(storage, offset, objectType, value);
                    return null;
                }
                case "initobj":
                {
                    var objectType = method.Module.ResolveType(Token(operand), method.GenericContext);
                    var (storage, offset) = Dereference(stack.Pop());
                    CheckBounds(storage, offset, _types.SizeOf(objectType));
                    Array.Clear(storage.Bytes, offset, _types.SizeOf(objectType));
                    return null;
                }
                case "sizeof":
                    stack.Push(new IntV(_types.SizeOf(method.Module.ResolveType(Token(operand), method.GenericContext)), StackKind.Int32));
                    return null;

                default:
                    throw Fail($"{method} uses the {name} instruction");
            }
        }

        private static EntityHandle Token(object? operand) => MetadataTokens.EntityHandle((int)operand!);

        private V? Invoke(MethodDesc target, Stack<V> stack, RefV? self, int depth)
        {
            var owningType = target.OwningType;
            // Calling into another type whose static constructor would run first at run time.
            if (owningType != type && owningType.StaticConstructor != null && !owner.IsPreinitialized(owningType))
                throw Fail($"it calls {target}, and {owningType}'s static constructor can't run at compile time: {owner.GetFailure(owningType)}");
            var argumentTypes = target.ArgumentTypes;
            var arguments = new V[argumentTypes.Length];
            int first = self != null ? 1 : 0;
            for (int i = arguments.Length - 1; i >= first; i--)
                arguments[i] = stack.Pop();
            if (self != null)
                arguments[0] = self;
            return Call(target, arguments, depth + 1);
        }

        /// <summary>
        /// A static field's storage. The type's own statics can be read and written; another
        /// type's only read, and only if they're readonly and that type is preinitialized too.
        /// </summary>
        private Storage StaticStorage(FieldDesc field, bool write)
        {
            // Which processor's? Whichever runs the constructor, which only run time can tell.
            if (field.IsProcessorStatic)
                throw Fail($"it uses {field}, which each processor has its own of");
            if (field.OwningType == type)
                return statics[field];
            if (write)
                throw Fail($"it writes {field}, another type's static field");
            if ((field.Attributes & System.Reflection.FieldAttributes.InitOnly) == 0)
                throw Fail($"it reads {field}, which can change before the static constructor would run");
            if (owner.Get(field.OwningType) is not { Statics: { } others })
                throw Fail($"it reads {field}, and {field.OwningType}'s static constructor can't run at compile time: {owner.GetFailure(field.OwningType)}");
            // A copy: nothing may change it.
            return new Storage((byte[])others[field].Clone(), field.ToString());
        }

        private static RefV AddressOf(Slot slot) =>
            slot.Storage is { } storage ? new RefV(storage, 0) : throw Fail("it takes the address of a pointer variable");

        private (Storage Storage, int Offset) FieldLocation(V instance, FieldDesc field)
        {
            if (field.IsStatic)
                throw Fail($"it uses static field {field} through ldfld or stfld");
            int fieldOffset = _types.GetLayout(field.OwningType).Fields[field].Offset;
            return instance switch
            {
                RefV r => (r.Storage, r.Offset + fieldOffset),
                StructV s => (new Storage(s.Bytes, s.Type.ToString()), fieldOffset),
                var other => throw Fail($"it uses a field of a {other}"),
            };
        }

        private static (Storage Storage, int Offset) Dereference(V address) => address switch
        {
            RefV r => (r.Storage, r.Offset),
            NullV => throw Fail("it dereferences null"),
            _ => throw Fail("it dereferences an address outside its own memory"),
        };

        private TypeDesc IndirectType(string suffix) => _context.GetPrimitiveType(suffix switch
        {
            "i1" => PrimitiveTypeCode.SByte,
            "u1" => PrimitiveTypeCode.Byte,
            "i2" => PrimitiveTypeCode.Int16,
            "u2" => PrimitiveTypeCode.UInt16,
            "i4" => PrimitiveTypeCode.Int32,
            "u4" => PrimitiveTypeCode.UInt32,
            "i8" => PrimitiveTypeCode.Int64,
            "i" => PrimitiveTypeCode.IntPtr,
            "r4" => PrimitiveTypeCode.Single,
            "r8" => PrimitiveTypeCode.Double,
            _ => PrimitiveTypeCode.Object,
        });

        private static void CheckBounds(Storage storage, int offset, int size)
        {
            if (offset < 0 || offset + size > storage.Bytes.Length)
                throw Fail($"it accesses bytes {offset} to {offset + size} of {storage.Description}, which has {storage.Bytes.Length}");
        }

        /// <summary>Reads a value of the type from interpreter memory, as it would be on the stack.</summary>
        private V Read(Storage storage, int offset, TypeDesc valueType)
        {
            int size = _types.SizeOf(valueType);
            CheckBounds(storage, offset, size);
            var bytes = storage.Bytes.AsSpan(offset, size);
            if (_types.IsStruct(valueType))
                return new StructV(bytes.ToArray(), valueType);
            if (IsReference(valueType))
            {
                long address = BinaryPrimitives.ReadInt64LittleEndian(bytes);
                return address == 0 ? new NullV() : new IntV(address, StackKind.NativeInt);
            }
            return _context.GetPrimitiveTypeCode(Underlying(valueType)) switch
            {
                PrimitiveTypeCode.Boolean or PrimitiveTypeCode.Byte => new IntV(bytes[0], StackKind.Int32),
                PrimitiveTypeCode.SByte => new IntV((sbyte)bytes[0], StackKind.Int32),
                PrimitiveTypeCode.Char or PrimitiveTypeCode.UInt16 => new IntV(BinaryPrimitives.ReadUInt16LittleEndian(bytes), StackKind.Int32),
                PrimitiveTypeCode.Int16 => new IntV(BinaryPrimitives.ReadInt16LittleEndian(bytes), StackKind.Int32),
                PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32 => new IntV(BinaryPrimitives.ReadInt32LittleEndian(bytes), StackKind.Int32),
                PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64 => new IntV(BinaryPrimitives.ReadInt64LittleEndian(bytes), StackKind.Int64),
                PrimitiveTypeCode.IntPtr or PrimitiveTypeCode.UIntPtr => new IntV(BinaryPrimitives.ReadInt64LittleEndian(bytes), StackKind.NativeInt),
                PrimitiveTypeCode.Single => new FloatV(BinaryPrimitives.ReadSingleLittleEndian(bytes), IsSingle: true),
                PrimitiveTypeCode.Double => new FloatV(BinaryPrimitives.ReadDoubleLittleEndian(bytes), IsSingle: false),
                _ => throw Fail($"it reads a {valueType}"),
            };
        }

        /// <summary>
        /// Writes a stack value as the type into interpreter memory. A pointer into interpreter
        /// memory can't be written there: it has no address at run time.
        /// </summary>
        private void Write(Storage storage, int offset, TypeDesc valueType, V value)
        {
            int size = _types.SizeOf(valueType);
            CheckBounds(storage, offset, size);
            var bytes = storage.Bytes.AsSpan(offset, size);
            if (_types.IsStruct(valueType))
            {
                if (value is not StructV s || s.Bytes.Length != size)
                    throw Fail($"it stores a {value} as a {valueType}");
                s.Bytes.CopyTo(bytes);
                return;
            }
            if (IsReference(valueType))
            {
                long address = value switch
                {
                    NullV => 0,
                    IntV i when valueType is PointerType or FunctionPointerType || i.Value == 0 => i.Value,
                    RefV r => throw Fail($"it stores the address of {r.Storage.Description} in memory"),
                    _ => throw Fail($"it stores a {value} as a {valueType}"),
                };
                BinaryPrimitives.WriteInt64LittleEndian(bytes, address);
                return;
            }
            switch (_context.GetPrimitiveTypeCode(Underlying(valueType)))
            {
                case PrimitiveTypeCode.Single:
                    BinaryPrimitives.WriteSingleLittleEndian(bytes, (float)Float(value));
                    return;
                case PrimitiveTypeCode.Double:
                    BinaryPrimitives.WriteDoubleLittleEndian(bytes, Float(value));
                    return;
            }
            long integer = value switch
            {
                IntV i => i.Value,
                NullV => 0,
                _ => throw Fail($"it stores a {value} as a {valueType}"),
            };
            // Little-endian: the low bytes of the value.
            Span<byte> all = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(all, integer);
            all[..size].CopyTo(bytes);
        }

        /// <summary>A return value as the method's return type: small integers truncated and re-extended, floats rounded.</summary>
        private V Normalize(V value, TypeDesc valueType)
        {
            if (_types.IsStruct(valueType) || IsReference(valueType))
                return value;
            var temporary = new Storage(new byte[_types.SizeOf(valueType)], "a return value");
            Write(temporary, 0, valueType, value);
            return Read(temporary, 0, valueType);
        }

        private TypeDesc Underlying(TypeDesc t) =>
            t is MetadataType { IsEnum: true } e ? e.Fields.First(f => !f.IsStatic).FieldType : t;

        private static double Float(V value) => value is FloatV f ? f.Value : throw Fail($"it uses a {value} as a float");

        private static IntV Integer(V value) => value switch
        {
            IntV i => i,
            NullV => new IntV(0, StackKind.NativeInt),
            _ => throw Fail($"it does integer arithmetic on a {value}"),
        };

        private static int Bits(StackKind kind) => kind == StackKind.Int32 ? 32 : 64;

        private static long Wrap(long value, StackKind kind) => kind == StackKind.Int32 ? (int)value : value;

        private static StackKind Common(StackKind a, StackKind b) =>
            a == StackKind.NativeInt || b == StackKind.NativeInt ? StackKind.NativeInt
            : a == StackKind.Int64 || b == StackKind.Int64 ? StackKind.Int64 : StackKind.Int32;

        private static V Binary(string op, V left, V right)
        {
            if (left is FloatV || right is FloatV)
            {
                double a = Float(left), b = Float(right);
                bool single = left is FloatV { IsSingle: true } && right is FloatV { IsSingle: true };
                double result = op switch
                {
                    "add" => a + b,
                    "sub" => a - b,
                    "mul" => a * b,
                    "div" => a / b,
                    "rem" => a % b, // fmod, like IL's rem and LLVM's frem
                    _ => throw Fail($"it uses {op} on floats"),
                };
                return new FloatV(single ? (float)result : result, single);
            }

            // Pointer arithmetic within interpreter memory.
            if (left is RefV l && op is "add" or "sub" && right is IntV ri)
                return l with { Offset = l.Offset + (int)(op == "add" ? ri.Value : -ri.Value) };
            if (right is RefV r && op == "add" && left is IntV li)
                return r with { Offset = r.Offset + (int)li.Value };
            if (left is RefV a1 && right is RefV b1 && op == "sub" && a1.Storage == b1.Storage)
                return new IntV(a1.Offset - b1.Offset, StackKind.NativeInt);

            var x = Integer(left);
            var y = Integer(right);
            var kind = Common(x.Kind, y.Kind);
            long p = x.Value, q = y.Value;
            bool is32 = kind == StackKind.Int32;
            if (op is "div" or "div.un" or "rem" or "rem.un")
            {
                if (q == 0)
                    throw Fail("it divides by zero");
                if (op is "div" or "rem" && q == -1 && p == (is32 ? int.MinValue : long.MinValue))
                    throw Fail("it overflows dividing the minimum value by -1");
            }
            long value = op switch
            {
                "add" => p + q,
                "sub" => p - q,
                "mul" => p * q,
                "div" => p / q,
                "rem" => p % q,
                "div.un" => is32 ? (long)((uint)p / (uint)q) : (long)((ulong)p / (ulong)q),
                "rem.un" => is32 ? (long)((uint)p % (uint)q) : (long)((ulong)p % (ulong)q),
                "and" => p & q,
                "or" => p | q,
                "xor" => p ^ q,
                _ => throw new InvalidOperationException(op),
            };
            return new IntV(Wrap(value, kind), kind);
        }

        private static bool Compare(string comparison, bool unordered, V left, V right)
        {
            if (left is FloatV || right is FloatV)
            {
                double a = Float(left), b = Float(right);
                bool nan = double.IsNaN(a) || double.IsNaN(b);
                if (nan)
                    return comparison == "ne" || (unordered && comparison != "eq");
                return comparison switch
                {
                    "eq" => a == b,
                    "ne" => a != b,
                    "gt" => a > b,
                    "ge" => a >= b,
                    "lt" => a < b,
                    _ => a <= b,
                };
            }
            if (left is RefV || right is RefV)
            {
                if (left is RefV a && right is RefV b && a.Storage == b.Storage)
                    return CompareIntegers(comparison, unordered, a.Offset, b.Offset, StackKind.NativeInt);
                bool same = left == right;
                return comparison switch
                {
                    "eq" => same,
                    "ne" => !same,
                    _ => throw Fail("it compares pointers into different memory"),
                };
            }
            var x = Integer(left);
            var y = Integer(right);
            return CompareIntegers(comparison, unordered, x.Value, y.Value, Common(x.Kind, y.Kind));
        }

        private static bool CompareIntegers(string comparison, bool unsigned, long a, long b, StackKind kind)
        {
            int order = unsigned
                ? (kind == StackKind.Int32 ? ((uint)a).CompareTo((uint)b) : ((ulong)a).CompareTo((ulong)b))
                : a.CompareTo(b);
            return comparison switch
            {
                "eq" => order == 0,
                "ne" => order != 0,
                "gt" => order > 0,
                "ge" => order >= 0,
                "lt" => order < 0,
                _ => order <= 0,
            };
        }

        /// <summary>conv.X to an integer: as MethodCompiler does, floats saturate (NaN is 0).</summary>
        private static V ConvertToInteger(V value, string target)
        {
            if (value is RefV)
                throw Fail("it converts a pointer into its own memory to an integer");
            (int bits, bool signed, StackKind kind) = target switch
            {
                "i1" => (8, true, StackKind.Int32),
                "u1" => (8, false, StackKind.Int32),
                "i2" => (16, true, StackKind.Int32),
                "u2" => (16, false, StackKind.Int32),
                "i4" => (32, true, StackKind.Int32),
                "u4" => (32, false, StackKind.Int32),
                "i8" => (64, true, StackKind.Int64),
                "u8" => (64, false, StackKind.Int64),
                "i" => (64, true, StackKind.NativeInt),
                _ => (64, false, StackKind.NativeInt),
            };

            long raw;
            if (value is FloatV f)
            {
                raw = signed ? SaturateSigned(f.Value, bits) : (long)SaturateUnsigned(f.Value, bits);
            }
            else
            {
                var i = Integer(value);
                // Widening from Int32: conv.i* sign-extends, conv.u* zero-extends.
                raw = i.Kind == StackKind.Int32 && bits == 64 && !signed ? (long)(uint)i.Value : i.Value;
            }

            long result = bits switch
            {
                8 => signed ? (sbyte)raw : (byte)raw,
                16 => signed ? (short)raw : (ushort)raw,
                32 => signed ? (int)raw : (uint)raw,
                _ => raw,
            };
            return new IntV(Wrap(result, kind), kind);
        }

        private static long SaturateSigned(double value, int bits)
        {
            if (double.IsNaN(value))
                return 0;
            double max = Math.Pow(2, bits - 1);
            if (value >= max)
                return bits == 64 ? long.MaxValue : (long)max - 1;
            if (value <= -max)
                return bits == 64 ? long.MinValue : -(long)max;
            return (long)value;
        }

        private static ulong SaturateUnsigned(double value, int bits)
        {
            if (double.IsNaN(value) || value <= 0)
                return 0;
            double max = Math.Pow(2, bits);
            if (value >= max)
                return bits == 64 ? ulong.MaxValue : (ulong)max - 1;
            return (ulong)value;
        }

        private static V ConvertToFloat(V value, string target)
        {
            if (value is FloatV f)
                return target == "r4" ? new FloatV((float)f.Value, IsSingle: true) : new FloatV(f.Value, IsSingle: false);
            var i = Integer(value);
            return target switch
            {
                "r4" => new FloatV((float)i.Value, true),
                "r8" => new FloatV(i.Value, false),
                _ => new FloatV(i.Kind == StackKind.Int32 ? (uint)i.Value : (double)(ulong)i.Value, false),
            };
        }
    }
}
