using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Text;

namespace Csosc.Metadata;

/// <summary>
/// Turns one assembly's metadata handles and signatures into readable names, roughly in ildasm's
/// style: types defined elsewhere are prefixed with their assembly ([Csos.CoreLib]System.Object),
/// nested types are joined with '/', generic parameters are !0 (type) and !!0 (method).
/// </summary>
internal sealed class MetadataNames(MetadataReader md) : ISignatureTypeProvider<string, object?>
{
    public string Type(EntityHandle handle) => handle.Kind switch
    {
        HandleKind.TypeDefinition => TypeDef((TypeDefinitionHandle)handle),
        HandleKind.TypeReference => TypeRef((TypeReferenceHandle)handle),
        HandleKind.TypeSpecification => md.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(this, null),
        _ => throw new BadImageFormatException($"a {handle.Kind} is not a type"),
    };

    public string TypeDef(TypeDefinitionHandle handle)
    {
        var type = md.GetTypeDefinition(handle);
        string name = md.GetString(type.Name);
        var outer = type.GetDeclaringType();
        if (!outer.IsNil)
            return TypeDef(outer) + "/" + name;
        return Qualify(md.GetString(type.Namespace), name);
    }

    public string TypeRef(TypeReferenceHandle handle)
    {
        var type = md.GetTypeReference(handle);
        string name = md.GetString(type.Name);
        var scope = type.ResolutionScope;
        return scope.Kind switch
        {
            HandleKind.TypeReference => TypeRef((TypeReferenceHandle)scope) + "/" + name,
            HandleKind.AssemblyReference =>
                $"[{md.GetString(md.GetAssemblyReference((AssemblyReferenceHandle)scope).Name)}]{Qualify(md.GetString(type.Namespace), name)}",
            _ => Qualify(md.GetString(type.Namespace), name),
        };
    }

    /// <summary>A token operand: a method, field or type, defined here or referenced.</summary>
    public string Member(EntityHandle handle) => handle.Kind switch
    {
        HandleKind.MethodDefinition => MethodDef((MethodDefinitionHandle)handle),
        HandleKind.FieldDefinition => FieldDef((FieldDefinitionHandle)handle),
        HandleKind.MemberReference => MemberRef((MemberReferenceHandle)handle),
        HandleKind.MethodSpecification => MethodSpec((MethodSpecificationHandle)handle),
        _ => Type(handle),
    };

    public string MethodDef(MethodDefinitionHandle handle, string? instantiation = null)
    {
        var method = md.GetMethodDefinition(handle);
        string name = $"{TypeDef(method.GetDeclaringType())}::{md.GetString(method.Name)}{instantiation}";
        return Method(method.DecodeSignature(this, null), name);
    }

    public string FieldDef(FieldDefinitionHandle handle)
    {
        var field = md.GetFieldDefinition(handle);
        return $"{field.DecodeSignature(this, null)} {TypeDef(field.GetDeclaringType())}::{md.GetString(field.Name)}";
    }

    public string MemberRef(MemberReferenceHandle handle, string? instantiation = null)
    {
        var member = md.GetMemberReference(handle);
        var parent = member.Parent;
        string owner = parent.Kind switch
        {
            HandleKind.ModuleReference => md.GetString(md.GetModuleReference((ModuleReferenceHandle)parent).Name),
            // A vararg call site: the parent is the method definition being called.
            HandleKind.MethodDefinition => TypeDef(md.GetMethodDefinition((MethodDefinitionHandle)parent).GetDeclaringType()),
            _ => Type(parent),
        };
        string name = $"{owner}::{md.GetString(member.Name)}{instantiation}";
        return member.GetKind() == MemberReferenceKind.Field
            ? $"{member.DecodeFieldSignature(this, null)} {name}"
            : Method(member.DecodeMethodSignature(this, null), name);
    }

    public string MethodSpec(MethodSpecificationHandle handle)
    {
        var spec = md.GetMethodSpecification(handle);
        string instantiation = $"<{string.Join(", ", spec.DecodeSignature(this, null))}>";
        return spec.Method.Kind == HandleKind.MethodDefinition
            ? MethodDef((MethodDefinitionHandle)spec.Method, instantiation)
            : MemberRef((MemberReferenceHandle)spec.Method, instantiation);
    }

    /// <summary>The signature of a calli.</summary>
    public string StandaloneMethodSignature(StandaloneSignatureHandle handle) =>
        Method(md.GetStandaloneSignature(handle).DecodeMethodSignature(this, null), "*");

    public ImmutableArray<string> Locals(StandaloneSignatureHandle handle) =>
        md.GetStandaloneSignature(handle).DecodeLocalSignature(this, null);

    public string AttributeType(CustomAttributeHandle handle)
    {
        var ctor = md.GetCustomAttribute(handle).Constructor;
        return ctor.Kind == HandleKind.MethodDefinition
            ? TypeDef(md.GetMethodDefinition((MethodDefinitionHandle)ctor).GetDeclaringType())
            : Type(md.GetMemberReference((MemberReferenceHandle)ctor).Parent);
    }

    public string Constant(ConstantHandle handle)
    {
        var constant = md.GetConstant(handle);
        var blob = md.GetBlobReader(constant.Value);
        return constant.TypeCode switch
        {
            ConstantTypeCode.Boolean => blob.ReadBoolean() ? "true" : "false",
            ConstantTypeCode.Char => Quote(((char)blob.ReadUInt16()).ToString(), '\''),
            ConstantTypeCode.SByte => blob.ReadSByte().ToString(),
            ConstantTypeCode.Byte => blob.ReadByte().ToString(),
            ConstantTypeCode.Int16 => blob.ReadInt16().ToString(),
            ConstantTypeCode.UInt16 => blob.ReadUInt16().ToString(),
            ConstantTypeCode.Int32 => blob.ReadInt32().ToString(),
            ConstantTypeCode.UInt32 => blob.ReadUInt32().ToString(),
            ConstantTypeCode.Int64 => blob.ReadInt64().ToString(),
            ConstantTypeCode.UInt64 => blob.ReadUInt64().ToString(),
            ConstantTypeCode.Single => blob.ReadSingle().ToString("R"),
            ConstantTypeCode.Double => blob.ReadDouble().ToString("R"),
            ConstantTypeCode.String => Quote(blob.ReadUTF16(blob.Length)),
            ConstantTypeCode.NullReference => "null",
            _ => throw new BadImageFormatException($"invalid constant type {constant.TypeCode}"),
        };
    }

    public static string Method(MethodSignature<string> sig, string name)
    {
        string instance = sig.Header.IsInstance ? "instance " : "";
        return $"{instance}{sig.ReturnType} {name}({string.Join(", ", sig.ParameterTypes)})";
    }

    public static string Quote(string s, char quote = '"')
    {
        var sb = new StringBuilder().Append(quote);
        foreach (char c in s)
        {
            switch (c)
            {
                case '\\': sb.Append(@"\\"); break;
                case '\n': sb.Append(@"\n"); break;
                case '\r': sb.Append(@"\r"); break;
                case '\t': sb.Append(@"\t"); break;
                case '\0': sb.Append(@"\0"); break;
                default:
                    if (c == quote) sb.Append('\\').Append(c);
                    else if (char.IsControl(c) || char.IsSurrogate(c)) sb.Append($"\\u{(int)c:x4}");
                    else sb.Append(c);
                    break;
            }
        }
        return sb.Append(quote).ToString();
    }

    private static string Qualify(string ns, string name) => ns.Length == 0 ? name : ns + "." + name;

    // ISignatureTypeProvider: how each part of a signature blob is spelled.

    public string GetPrimitiveType(PrimitiveTypeCode code) => code switch
    {
        PrimitiveTypeCode.Void => "void",
        PrimitiveTypeCode.Boolean => "bool",
        PrimitiveTypeCode.Char => "char",
        PrimitiveTypeCode.SByte => "sbyte",
        PrimitiveTypeCode.Byte => "byte",
        PrimitiveTypeCode.Int16 => "short",
        PrimitiveTypeCode.UInt16 => "ushort",
        PrimitiveTypeCode.Int32 => "int",
        PrimitiveTypeCode.UInt32 => "uint",
        PrimitiveTypeCode.Int64 => "long",
        PrimitiveTypeCode.UInt64 => "ulong",
        PrimitiveTypeCode.Single => "float",
        PrimitiveTypeCode.Double => "double",
        PrimitiveTypeCode.IntPtr => "nint",
        PrimitiveTypeCode.UIntPtr => "nuint",
        PrimitiveTypeCode.String => "string",
        PrimitiveTypeCode.Object => "object",
        PrimitiveTypeCode.TypedReference => "typedref",
        _ => throw new BadImageFormatException($"invalid primitive type {code}"),
    };

    public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => TypeDef(handle);
    public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => TypeRef(handle);
    public string GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
        md.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
    public string GetSZArrayType(string elementType) => elementType + "[]";
    public string GetArrayType(string elementType, ArrayShape shape) => $"{elementType}[{new string(',', shape.Rank - 1)}]";
    public string GetByReferenceType(string elementType) => elementType + "&";
    public string GetPointerType(string elementType) => elementType + "*";
    public string GetPinnedType(string elementType) => elementType + " pinned";
    public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) =>
        $"{genericType}<{string.Join(", ", typeArguments)}>";
    public string GetGenericTypeParameter(object? genericContext, int index) => "!" + index;
    public string GetGenericMethodParameter(object? genericContext, int index) => "!!" + index;
    public string GetFunctionPointerType(MethodSignature<string> signature) =>
        $"delegate*<{string.Join(", ", signature.ParameterTypes.Append(signature.ReturnType))}>";
    public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) =>
        $"{unmodifiedType} {(isRequired ? "modreq" : "modopt")}({modifier})";
}
