using System.Collections.Immutable;
using System.Reflection.Metadata;

namespace Csosc.TypeSystem;

/// <summary>Builds TypeDescs from one module's signature blobs and custom attribute arguments.</summary>
internal sealed class SignatureProvider(ModuleDesc module) : ISignatureTypeProvider<TypeDesc, object?>, ICustomAttributeTypeProvider<TypeDesc>
{
    private TypeSystemContext Context => module.Context;

    public TypeDesc GetPrimitiveType(PrimitiveTypeCode typeCode) => Context.GetPrimitiveType(typeCode);
    public TypeDesc GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => module.GetType(handle);
    public TypeDesc GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => module.ResolveTypeReference(handle);
    public TypeDesc GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
        module.ResolveType(handle);

    public TypeDesc GetSZArrayType(TypeDesc elementType) => Context.GetArrayType(elementType, 1, isSzArray: true);
    public TypeDesc GetArrayType(TypeDesc elementType, ArrayShape shape) => Context.GetArrayType(elementType, shape.Rank, isSzArray: false);
    public TypeDesc GetByReferenceType(TypeDesc elementType) => Context.GetByRefType(elementType);
    public TypeDesc GetPointerType(TypeDesc elementType) => Context.GetPointerType(elementType);
    public TypeDesc GetGenericInstantiation(TypeDesc genericType, ImmutableArray<TypeDesc> typeArguments) =>
        Context.GetInstantiatedType((MetadataType)genericType, typeArguments);
    public TypeDesc GetGenericTypeParameter(object? genericContext, int index) => Context.GetGenericParameter(GenericParameterKind.Type, index);
    public TypeDesc GetGenericMethodParameter(object? genericContext, int index) => Context.GetGenericParameter(GenericParameterKind.Method, index);
    public TypeDesc GetFunctionPointerType(MethodSignature<TypeDesc> signature) => Context.GetFunctionPointerType(signature);

    // A pinned local only matters to a GC that moves objects.
    public TypeDesc GetPinnedType(TypeDesc elementType) => elementType;

    // Custom modifiers (modreq(IsVolatile), modreq(InAttribute), ...) annotate a type without
    // changing what it is. Volatile accesses are marked at the access itself (volatile.).
    public TypeDesc GetModifiedType(TypeDesc modifier, TypeDesc unmodifiedType, bool isRequired) => unmodifiedType;

    // ICustomAttributeTypeProvider: how attribute arguments refer to types.

    public TypeDesc GetSystemType() => Context.GetWellKnownType("System", "Type");
    public bool IsSystemType(TypeDesc type) => type is MetadataType { Namespace: "System", Name: "Type" } t && t.Module == Context.CoreLib;
    public TypeDesc GetTypeFromSerializedName(string name) => throw new NotSupportedException("typeof(...) in attribute arguments");

    public PrimitiveTypeCode GetUnderlyingEnumType(TypeDesc type)
    {
        var field = (type as MetadataType)?.Fields.FirstOrDefault(f => !f.IsStatic)
            ?? throw new CompilationException($"{type} is used as an enum in an attribute argument, but isn't one");
        return Context.GetPrimitiveTypeCode(field.FieldType)
            ?? throw new CompilationException($"enum {type} has underlying type {field.FieldType}");
    }
}
