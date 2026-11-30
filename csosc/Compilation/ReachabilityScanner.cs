using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Csosc.CodeGen;
using Csosc.IL;
using Csosc.TypeSystem;

namespace Csosc.Compilation;

/// <summary>A reachable method, and the method that first reached it (null for a root).</summary>
internal sealed record ReachedMethod(MethodDesc Method, MethodDesc? ReachedFrom);

/// <summary>Everything the program can reach from its roots: what csosc has to compile.</summary>
internal sealed class Reachability
{
    public required IReadOnlyList<ReachedMethod> Methods { get; init; }
    /// <summary>Types whose instances are created (newobj), so whose objects can exist at run time.</summary>
    public required IReadOnlyCollection<MetadataType> ConstructedTypes { get; init; }
    public required IReadOnlyCollection<FieldDesc> Fields { get; init; }
    /// <summary>Types the IL names directly: newarr, box, castclass, sizeof, ldtoken, ...</summary>
    public required IReadOnlyCollection<TypeDesc> Types { get; init; }
    /// <summary>Types whose static fields, static methods or constructors are used.</summary>
    public required IReadOnlyCollection<MetadataType> StaticsUsed { get; init; }
}

/// <summary>
/// Finds what's reachable from the roots by scanning each reached method's IL for the methods,
/// fields and types it uses, until nothing new turns up.
/// </summary>
internal sealed class ReachabilityScanner
{
    private readonly RuntimeMethods _runtime;
    private readonly Queue<MethodDesc> _queue = new();
    private readonly Dictionary<MethodDesc, ReachedMethod> _methods = [];
    private readonly List<ReachedMethod> _methodOrder = [];
    private readonly HashSet<MetadataType> _constructedTypes = [];
    // Vtable slots (by the method introducing them) that are called virtually somewhere.
    private readonly HashSet<MethodDesc> _virtualSlotsCalled = [];
    private readonly HashSet<MetadataType> _staticsUsed = [];
    private readonly HashSet<FieldDesc> _fields = [];
    private readonly HashSet<TypeDesc> _types = [];

    private readonly Func<MetadataType, bool> _isPreinitialized;
    private readonly Architecture? _architecture;

    private ReachabilityScanner(TypeSystemContext context, Func<MetadataType, bool> isPreinitialized, Architecture? architecture)
    {
        _runtime = new RuntimeMethods(context);
        _isPreinitialized = isPreinitialized;
        _architecture = architecture;
    }

    /// <summary>
    /// Scans from the roots. isPreinitialized tells which types' static constructors run at
    /// compile time, so aren't reachable (by default, none). Given the architecture, branches on
    /// Arch.IsX86_64 and the like only follow the side taken on it.
    /// </summary>
    public static Reachability Scan(TypeSystemContext context, IEnumerable<MethodDesc> roots,
        Func<MetadataType, bool>? isPreinitialized = null, Architecture? architecture = null)
    {
        var scanner = new ReachabilityScanner(context, isPreinitialized ?? (_ => false), architecture);
        foreach (var root in roots)
            scanner.Reach(root, from: null);
        while (scanner._queue.TryDequeue(out var method))
            scanner.ScanMethod(method);
        return new Reachability
        {
            Methods = scanner._methodOrder,
            ConstructedTypes = scanner._constructedTypes,
            Fields = scanner._fields,
            Types = scanner._types,
            StaticsUsed = scanner._staticsUsed,
        };
    }

    private void Reach(MethodDesc method, MethodDesc? from)
    {
        if (_methods.ContainsKey(method))
            return;
        // Only instantiations get compiled: List<int>.Add, not List<T>.Add.
        if (method.ContainsGenericParameters)
            throw new InvalidOperationException($"{method} has generic parameters, yet {from?.ToString() ?? "a root"} reaches it");
        // M<T> calling M<Box<T>> would have csosc compile instantiations forever.
        if (method.OwningType.Instantiation.Concat(method.Instantiation).Select(NestingDepth).DefaultIfEmpty(0).Max() > MaxNestingDepth)
            throw new CompilationException($"{from} reaches {method}, whose type arguments nest more than {MaxNestingDepth} deep (generic code that instantiates itself with ever bigger types?)");
        var reached = new ReachedMethod(method, from);
        _methods[method] = reached;
        _methodOrder.Add(reached);
        if (method.IsStatic || method.Name == ".ctor")
            UseStatics(method.OwningType, method);
        _queue.Enqueue(method);
    }

    private const int MaxNestingDepth = 32;

    /// <summary>How deeply types nest in the type: 0 for int, 1 for int[] or List&lt;int&gt;, 2 for List&lt;int[]&gt;, ...</summary>
    private static int NestingDepth(TypeDesc type) => type switch
    {
        MetadataType instantiated => instantiated.Instantiation.Select(NestingDepth).DefaultIfEmpty(-1).Max() + 1,
        PointerType pointer => NestingDepth(pointer.ElementType) + 1,
        ByRefType byRef => NestingDepth(byRef.ElementType) + 1,
        TypeSystem.ArrayType array => NestingDepth(array.ElementType) + 1,
        _ => 0,
    };

    /// <summary>The type's static members are in use, so its static constructor may run (unless it ran at compile time).</summary>
    private void UseStatics(MetadataType type, MethodDesc from)
    {
        if (_staticsUsed.Add(type) && type.StaticConstructor is { } constructor && !_isPreinitialized(type))
        {
            Reach(constructor, from);
            Reach(_runtime.RunStaticConstructor($"the static constructor of {type}"), from);
        }
    }

    private void Allocates(MethodDesc method, TypeDesc what) => Reach(_runtime.Allocate($"allocating {what} in {method}"), method);

    /// <summary>
    /// Objects of the type can exist from now on: for each slot called virtually, its method for
    /// this type is reachable. Unless allocates is false (string literals are constants), they're
    /// created with the runtime's Objects.New.
    /// </summary>
    private void Construct(MetadataType type, MethodDesc from, bool allocates = true)
    {
        if (allocates)
            Reach(_runtime.NewObject($"creating a {type} in {from}"), from);
        if (!_constructedTypes.Add(type))
            return;
        foreach (var slot in _virtualSlotsCalled.ToList())
            ReachImplementation(type, slot, from);
    }

    /// <summary>The slot is called virtually: its method for each type whose objects exist is reachable.</summary>
    private void CallVirtually(MethodDesc slot, MethodDesc from)
    {
        if (!_virtualSlotsCalled.Add(slot))
            return;
        foreach (var type in _constructedTypes.ToList())
            ReachImplementation(type, slot, from);
    }

    private void ReachImplementation(MetadataType type, MethodDesc slot, MethodDesc from)
    {
        if (slot.OwningType.IsInterface)
        {
            if (VirtualMethods.AllInterfaces(type).Contains(slot.OwningType)
                && VirtualMethods.FindInterfaceImplementation(type, slot) is { IsAbstract: false } interfaceImplementation)
                Reach(interfaceImplementation, from);
            return;
        }
        if (VirtualMethods.DerivesFrom(type, slot.OwningType)
            && VirtualMethods.FindImplementation(type, slot) is { IsAbstract: false } implementation)
            Reach(implementation, from);
    }

    /// <summary>Scans the instructions control can reach in the method.</summary>
    private void ScanMethod(MethodDesc method)
    {
        // Abstract methods, and methods implemented outside IL, have nothing to scan.
        if (!method.HasBody)
            return;

        var body = method.GetBody();
        var il = ILDecoder.Decode(body);
        var indexByOffset = new Dictionary<int, int>();
        for (int i = 0; i < il.Count; i++)
            indexByOffset[il[i].Offset] = i;
        var branchTargets = new HashSet<int>(il.SelectMany(BranchTargets));

        var pending = new Stack<int>();
        pending.Push(0);
        foreach (var region in body.ExceptionRegions)
        {
            pending.Push(indexByOffset[region.HandlerOffset]);
            // The landing pads' personality routine, and what their dispatch calls: the catch
            // clauses' types are checked against, and an exception a filter rejects is thrown on.
            Reach(_runtime.Personality($"exception handling in {method}"), method);
            if (region.Kind == ExceptionRegionKind.Catch)
            {
                var catchType = method.Module.ResolveType(region.CatchType, method.GenericContext);
                _types.Add(catchType);
                if (catchType != method.Module.Context.GetWellKnownType("System", "Object"))
                    Reach(_runtime.IsInstanceOf($"catching {catchType} in {method}"), method);
            }
            else if (region.Kind == ExceptionRegionKind.Filter)
            {
                pending.Push(indexByOffset[region.FilterOffset]);
                Reach(_runtime.Throw($"the filter in {method}"), method);
            }
        }
        var visited = new HashSet<int>();
        while (pending.TryPop(out int index))
        {
            if (index >= il.Count || !visited.Add(index))
                continue;
            ScanInstruction(method, il[index], index > 0 ? il[index - 1] : null);
            foreach (int target in Successors(method, il, index, branchTargets))
                pending.Push(target == -1 ? index + 1 : indexByOffset[target]);
        }
    }

    private static IEnumerable<int> BranchTargets(Instruction instruction) => instruction.Operand switch
    {
        int[] targets => targets,
        int target when instruction.OpCode.OperandType is OperandType.InlineBrTarget or OperandType.ShortInlineBrTarget => [target],
        _ => [],
    };

    /// <summary>The offsets control can go to after the instruction; -1 is the next instruction.</summary>
    private IEnumerable<int> Successors(MethodDesc method, List<Instruction> il, int index, HashSet<int> branchTargets)
    {
        var instruction = il[index];
        var op = instruction.OpCode;
        if (op.FlowControl is FlowControl.Return or FlowControl.Throw || op == OpCodes.Jmp)
            return [];
        if (op.FlowControl == FlowControl.Branch)
            return BranchTargets(instruction);
        if (op.FlowControl != FlowControl.Cond_Branch)
            return [-1];

        // if (Arch.IsX86_64): only the side taken on this architecture. (Only when nothing else
        // jumps to the branch, which could bring another value.)
        bool isBrTrue = op == OpCodes.Brtrue || op == OpCodes.Brtrue_S;
        if ((isBrTrue || op == OpCodes.Brfalse || op == OpCodes.Brfalse_S) && index > 0 && !branchTargets.Contains(instruction.Offset)
            && _architecture is { } architecture && il[index - 1].OpCode == OpCodes.Call
            && Intrinsics.ArchitectureConstant(method.Module.ResolveMethod(Token(il[index - 1]), method.GenericContext), architecture) is { } value)
            return value == isBrTrue ? BranchTargets(instruction) : [-1];

        return BranchTargets(instruction).Append(-1);
    }

    private void ScanInstruction(MethodDesc method, Instruction instruction, Instruction? previous)
    {
        var module = method.Module;
        var context = method.GenericContext;
        var op = instruction.OpCode;
        if (op == OpCodes.Stelem_Ref)
        {
            Reach(_runtime.CanStore($"stelem.ref in {method}"), method);
            Throws(ThrowKind.ArrayTypeMismatch, op, method);
        }
        switch (op.Name!)
        {
            case "throw" or "rethrow":
                Reach(_runtime.Throw($"{op.Name} in {method}"), method);
                break;
            case "div" or "rem":
                Throws(ThrowKind.DivideByZero, op, method);
                Throws(ThrowKind.Overflow, op, method);
                break;
            case "div.un" or "rem.un":
                Throws(ThrowKind.DivideByZero, op, method);
                break;
            case "newarr":
                Throws(ThrowKind.Overflow, op, method);
                break;
            case "ldlen":
                Throws(ThrowKind.NullReference, op, method);
                break;
            case { } name when name.StartsWith("ldelem", StringComparison.Ordinal) || name.StartsWith("stelem", StringComparison.Ordinal):
                Throws(ThrowKind.NullReference, op, method);
                Throws(ThrowKind.IndexOutOfRange, op, method);
                break;
        }
        switch (op.OperandType)
        {
            case OperandType.InlineMethod:
                var target = module.ResolveMethod(Token(instruction), context);
                // callvirt checks `this` for null (C# relies on it for every call on an object).
                if ((op == OpCodes.Callvirt || op == OpCodes.Ldvirtftn) && !target.IsStatic && !target.OwningType.IsValueType)
                    Throws(ThrowKind.NullReference, op, method);
                if (op == OpCodes.Newobj && StringConstructors.Replacement(target) is { } stringConstructor)
                {
                    // A static method makes the string (see StringConstructors).
                    Reach(stringConstructor, method);
                    break;
                }
                if (op == OpCodes.Newobj && !target.OwningType.IsValueType)
                {
                    Construct(target.OwningType, method);
                }
                else if (previous?.OpCode == OpCodes.Constrained)
                {
                    // constrained. T callvirt: on a T that's a value type, the call goes to T's own
                    // implementation, or else to the boxed value's.
                    var constrained = module.ResolveType(Token(previous.Value), context);
                    if (op == OpCodes.Call)
                        throw new NotSupportedException($"static virtual interface methods ({target}, in {method})");
                    if (constrained is MetadataType { IsValueType: true } valueType)
                    {
                        if (VirtualMethods.FindValueTypeImplementation(valueType, target) is { } implementation)
                        {
                            Reach(implementation, method);
                            break;
                        }
                        Construct(valueType, method); // boxed for the call
                    }
                }
                CallMethod(target, op, method);
                break;

            case OperandType.InlineField:
                var field = module.ResolveField(Token(instruction), context);
                _fields.Add(field);
                if (field.IsStatic)
                    UseStatics(field.OwningType, method);
                else if (!field.OwningType.IsValueType)
                    Throws(ThrowKind.NullReference, op, method);
                break;

            case OperandType.InlineType:
                var type = module.ResolveType(Token(instruction), context);
                _types.Add(type);
                if (op == OpCodes.Newarr)
                {
                    Reach(_runtime.NewArray($"newarr {type} in {method}"), method);
                    // Arrays get System.Array's virtual methods.
                    Construct(module.Context.GetWellKnownType("System", "Array"), method, allocates: false);
                }
                else if (op == OpCodes.Stelem && type is not MetadataType { IsValueType: true })
                {
                    Reach(_runtime.CanStore($"stelem {type} in {method}"), method);
                    Throws(ThrowKind.ArrayTypeMismatch, op, method);
                }
                else if (op == OpCodes.Box && Nullables.BoxedType(type) is MetadataType { IsValueType: true } boxed)
                {
                    Construct(boxed, method);
                }
                else if (op == OpCodes.Isinst || op == OpCodes.Castclass || op == OpCodes.Unbox_Any || op == OpCodes.Unbox)
                {
                    Reach(_runtime.IsInstanceOf($"{op.Name} {type} in {method}"), method);
                    if (op != OpCodes.Isinst)
                        Throws(ThrowKind.InvalidCast, op, method);
                    // Unboxing null to a value type.
                    if ((op == OpCodes.Unbox || op == OpCodes.Unbox_Any) && type is MetadataType { IsValueType: true })
                        Throws(ThrowKind.NullReference, op, method);
                }
                break;

            case OperandType.InlineString: // ldstr: a string object exists
                Construct(module.Context.GetWellKnownType("System", "String"), method, allocates: false);
                break;

            case OperandType.InlineTok: // ldtoken
                var handle = Token(instruction);
                if (handle.Kind == HandleKind.FieldDefinition || (handle.Kind == HandleKind.MemberReference
                    && module.Metadata.GetMemberReference((MemberReferenceHandle)handle).GetKind() == MemberReferenceKind.Field))
                    _fields.Add(module.ResolveField(handle, context));
                else if (handle.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification)
                    _types.Add(module.ResolveType(handle, context));
                else
                    throw new NotSupportedException($"ldtoken of a method (in {method})");
                break;
        }
    }

    /// <summary>The instruction can throw one of the exceptions compiled code checks for: its throw helper is reachable.</summary>
    private void Throws(ThrowKind kind, OpCode op, MethodDesc method) =>
        Reach(_runtime.ThrowHelper(kind, $"{op.Name} in {method}"), method);

    /// <summary>call, callvirt, ldftn or ldvirtftn of the method, or newobj with it as the constructor.</summary>
    private void CallMethod(MethodDesc target, OpCode op, MethodDesc method)
    {
        if ((op == OpCodes.Callvirt || op == OpCodes.Ldvirtftn) && IsOverridable(target))
        {
            // TODO: a generic virtual method's override has to be found by instantiation at run time.
            if (!target.Instantiation.IsEmpty)
                throw new NotSupportedException($"generic virtual methods ({target}, in {method})");
            if (target.OwningType.IsInterface)
                Reach(_runtime.FindInterfaceMethod($"calling {target} in {method}"), method);
            // Whichever override (or interface implementation) the object's type has: found as types get constructed.
            CallVirtually(VirtualMethods.SlotDefinition(target), method);
            return;
        }
        // A delegate's constructor is compiled inline at the newobj; it checks for a null target.
        if (target.IsRuntimeImplemented && target.Name == ".ctor")
        {
            Throws(ThrowKind.NullReference, op, method);
            return;
        }
        // An intrinsic has no IL: csosc emits it inline wherever it's called.
        if (!target.IsImplementedByCompiler)
        {
            Reach(target, method);
        }
        else if (Intrinsics.IsMemberwiseClone(target))
        {
            Reach(_runtime.Clone($"MemberwiseClone in {method}"), method);
        }
        else if (LibraryIntrinsics.ChecksForNull(target))
        {
            Throws(ThrowKind.NullReference, op, method);
        }
        else if (LibraryIntrinsics.IsFastAllocateString(target))
        {
            Reach(_runtime.NewArray($"allocating a string in {method}"), method);
            Construct(target.Module.Context.GetWellKnownType("System", "String"), method, allocates: false);
        }
        else if (LibraryIntrinsics.IsCreateDefaultComparer(target))
        {
            var (type, constructor) = LibraryIntrinsics.DefaultComparer(target);
            Construct(type, method);
            Reach(constructor, method);
        }
        else if (Intrinsics.IsCreateInstance(target))
        {
            // new T(): as newobj of T's constructor (if it has one).
            var (type, constructor) = Intrinsics.CreatedInstance(target, method);
            if (!type.IsValueType)
                Construct(type, method);
            if (constructor != null)
                Reach(constructor, method);
        }
    }

    /// <summary>Whether a call to the method could end up in an override instead.</summary>
    private static bool IsOverridable(MethodDesc method) =>
        method.IsVirtual && !method.IsFinal && !method.OwningType.IsSealed;

    private static EntityHandle Token(Instruction instruction) => MetadataTokens.EntityHandle((int)instruction.Operand!);
}
