using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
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

    private ReachabilityScanner(TypeSystemContext context, Func<MetadataType, bool> isPreinitialized)
    {
        _runtime = new RuntimeMethods(context);
        _isPreinitialized = isPreinitialized;
    }

    /// <summary>
    /// Scans from the roots. isPreinitialized tells which types' static constructors run at
    /// compile time, so aren't reachable (by default, none).
    /// </summary>
    public static Reachability Scan(TypeSystemContext context, IEnumerable<MethodDesc> roots, Func<MetadataType, bool>? isPreinitialized = null)
    {
        var scanner = new ReachabilityScanner(context, isPreinitialized ?? (_ => false));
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
        var reached = new ReachedMethod(method, from);
        _methods[method] = reached;
        _methodOrder.Add(reached);
        if (method.IsStatic || method.Name == ".ctor")
            UseStatics(method.OwningType, method);
        _queue.Enqueue(method);
    }

    /// <summary>The type's static members are in use, so its static constructor may run (unless it ran at compile time).</summary>
    private void UseStatics(MetadataType type, MethodDesc from)
    {
        if (_staticsUsed.Add(type) && type.StaticConstructor is { } constructor && !_isPreinitialized(type))
            Reach(constructor, from);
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
        if (VirtualMethods.DerivesFrom(type, slot.OwningType)
            && VirtualMethods.FindImplementation(type, slot) is { IsAbstract: false } implementation)
            Reach(implementation, from);
    }

    private void ScanMethod(MethodDesc method)
    {
        // Abstract methods, and methods implemented outside IL, have nothing to scan.
        if (!method.HasBody)
            return;

        var module = method.Module;
        foreach (var instruction in ILDecoder.Decode(method.GetBody()))
        {
            var op = instruction.OpCode;
            switch (op.OperandType)
            {
                case OperandType.InlineMethod:
                    var target = module.ResolveMethod(Token(instruction));
                    if (op == OpCodes.Newobj && !target.OwningType.IsValueType)
                    {
                        Construct(target.OwningType, method);
                    }
                    else if ((op == OpCodes.Callvirt || op == OpCodes.Ldvirtftn) && IsOverridable(target))
                    {
                        if (target.OwningType.IsInterface)
                            throw new NotSupportedException($"interface calls ({method} calls {target})");
                        // Whichever override the object's type has: found as types get constructed.
                        CallVirtually(VirtualMethods.SlotDefinition(target), method);
                        break;
                    }
                    Reach(target, method);
                    break;

                case OperandType.InlineField:
                    var field = module.ResolveField(Token(instruction));
                    _fields.Add(field);
                    if (field.IsStatic)
                        UseStatics(field.OwningType, method);
                    break;

                case OperandType.InlineType:
                    var type = module.ResolveType(Token(instruction));
                    _types.Add(type);
                    if (op == OpCodes.Newarr)
                        Allocates(method, module.Context.GetArrayType(type, 1, isSzArray: true));
                    else if (op == OpCodes.Box && type is MetadataType { IsValueType: true } boxed)
                        Construct(boxed, method);
                    else if (op == OpCodes.Isinst || op == OpCodes.Castclass || op == OpCodes.Unbox_Any || op == OpCodes.Unbox)
                        Reach(_runtime.IsInstanceOf($"{op.Name} {type} in {method}"), method);
                    break;

                case OperandType.InlineString: // ldstr: a string object exists
                    Construct(module.Context.GetWellKnownType("System", "String"), method, allocates: false);
                    break;

                case OperandType.InlineTok: // ldtoken
                    var handle = Token(instruction);
                    if (handle.Kind == HandleKind.FieldDefinition || (handle.Kind == HandleKind.MemberReference
                        && module.Metadata.GetMemberReference((MemberReferenceHandle)handle).GetKind() == MemberReferenceKind.Field))
                        _fields.Add(module.ResolveField(handle));
                    else if (handle.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification)
                        _types.Add(module.ResolveType(handle));
                    else
                        throw new NotSupportedException($"ldtoken of a method (in {method})");
                    break;
            }
        }
    }

    /// <summary>Whether a call to the method could end up in an override instead.</summary>
    private static bool IsOverridable(MethodDesc method) =>
        method.IsVirtual && !method.IsFinal && !method.OwningType.IsSealed;

    private static EntityHandle Token(Instruction instruction) => MetadataTokens.EntityHandle((int)instruction.Operand!);
}
