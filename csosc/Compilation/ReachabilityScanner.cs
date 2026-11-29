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
                    if (op == OpCodes.Newobj)
                    {
                        _constructedTypes.Add(target.OwningType);
                        if (!target.OwningType.IsValueType)
                            Allocates(method, target.OwningType);
                    }
                    else if ((op == OpCodes.Callvirt || op == OpCodes.Ldvirtftn) && IsOverridable(target))
                    {
                        throw new NotSupportedException($"virtual calls ({method} calls {target} through callvirt)");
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
                    else if (op == OpCodes.Box && type is MetadataType { IsValueType: true })
                        Allocates(method, type);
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
