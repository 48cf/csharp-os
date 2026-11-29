using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Csosc.IL;
using Csosc.Metadata;

namespace Csosc;

/// <summary>
/// Prints everything csosc reads from an assembly: its types, their fields and methods, and each
/// method's decoded IL.
/// </summary>
internal sealed class AssemblyDumper
{
    private readonly PEReader _pe;
    private readonly MetadataReader _md;
    private readonly MetadataNames _names;
    private readonly TextWriter _out;

    private AssemblyDumper(PEReader pe, TextWriter output)
    {
        _pe = pe;
        _md = pe.GetMetadataReader();
        _names = new MetadataNames(_md);
        _out = output;
    }

    public static void Dump(string path, TextWriter output)
    {
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        if (!pe.HasMetadata || !pe.GetMetadataReader().IsAssembly)
            throw new BadImageFormatException("not a .NET assembly");
        new AssemblyDumper(pe, output).Assembly();
    }

    private void Assembly()
    {
        var assembly = _md.GetAssemblyDefinition();
        _out.WriteLine($"assembly {_md.GetString(assembly.Name)} {assembly.Version}");
        foreach (var handle in _md.AssemblyReferences)
            _out.WriteLine($"  reference {_md.GetString(_md.GetAssemblyReference(handle).Name)}");

        var cor = _pe.PEHeaders.CorHeader!;
        if ((cor.Flags & CorFlags.NativeEntryPoint) == 0 && cor.EntryPointTokenOrRelativeVirtualAddress != 0)
        {
            var entry = (MethodDefinitionHandle)MetadataTokens.EntityHandle(cor.EntryPointTokenOrRelativeVirtualAddress);
            _out.WriteLine($"  entry point {_names.MethodDef(entry)}");
        }

        foreach (var handle in _md.TypeDefinitions)
        {
            var type = _md.GetTypeDefinition(handle);
            // <Module> holds global functions and fields; C# never puts anything there.
            if (_md.GetString(type.Name) == "<Module>" && type.GetMethods().Count == 0 && type.GetFields().Count == 0)
                continue;
            _out.WriteLine();
            Type(handle, type);
        }
        _out.WriteLine();
    }

    private void Type(TypeDefinitionHandle handle, TypeDefinition type)
    {
        string name = _names.TypeDef(handle);
        string? baseType = type.BaseType.IsNil ? null : _names.Type(type.BaseType);
        string kind = TypeKind(type, name, baseType);

        Attributes(type.GetCustomAttributes(), "  ");
        var words = new List<string> { TypeVisibility(type.Attributes) };
        bool isAbstract = (type.Attributes & TypeAttributes.Abstract) != 0;
        bool isSealed = (type.Attributes & TypeAttributes.Sealed) != 0;
        if (isAbstract && isSealed) words.Add("static");
        else if (isAbstract && kind != "interface") words.Add("abstract");
        else if (isSealed && kind == "class") words.Add("sealed");
        words.Add(kind);
        words.Add(name + GenericParameters(type.GetGenericParameters()));

        var bases = new List<string>();
        if (kind == "class" && baseType != null) bases.Add(baseType);
        foreach (var impl in type.GetInterfaceImplementations())
            bases.Add(_names.Type(_md.GetInterfaceImplementation(impl).Interface));
        string inheritance = bases.Count > 0 ? " : " + string.Join(", ", bases) : "";

        var layout = type.GetLayout();
        string layoutText = (type.Attributes & TypeAttributes.LayoutMask) switch
        {
            TypeAttributes.ExplicitLayout => " explicit",
            TypeAttributes.SequentialLayout when kind == "class" => " sequential",
            _ => "",
        };
        if (!layout.IsDefault)
            layoutText += $" (pack {layout.PackingSize}, size {layout.Size})";

        _out.WriteLine($"  {string.Join(' ', words)}{inheritance}{layoutText}");

        foreach (var field in type.GetFields())
            Field(_md.GetFieldDefinition(field));
        foreach (var method in type.GetMethods())
            Method(_md.GetMethodDefinition(method));
    }

    private void Field(FieldDefinition field)
    {
        Attributes(field.GetCustomAttributes(), "    ");
        var attrs = field.Attributes;
        var words = new List<string> { FieldVisibility(attrs) };
        if ((attrs & FieldAttributes.Literal) != 0) words.Add("const");
        else if ((attrs & FieldAttributes.Static) != 0) words.Add("static");
        if ((attrs & FieldAttributes.InitOnly) != 0) words.Add("readonly");
        words.Add(field.DecodeSignature(_names, null));
        words.Add(_md.GetString(field.Name));

        var constant = field.GetDefaultValue();
        if (!constant.IsNil) words.Add("= " + _names.Constant(constant));
        int offset = field.GetOffset();
        if (offset >= 0) words.Add($"[offset {offset}]");
        int rva = field.GetRelativeVirtualAddress();
        if (rva != 0) words.Add($"[data at rva 0x{rva:x}]");

        _out.WriteLine($"    field {string.Join(' ', words)}");
    }

    private void Method(MethodDefinition method)
    {
        _out.WriteLine();
        Attributes(method.GetCustomAttributes(), "    ");
        var attrs = method.Attributes;
        var words = new List<string> { MethodVisibility(attrs) };
        if ((attrs & MethodAttributes.Static) != 0) words.Add("static");
        if ((attrs & MethodAttributes.Abstract) != 0) words.Add("abstract");
        else if ((attrs & MethodAttributes.Virtual) != 0)
        {
            words.Add((attrs & MethodAttributes.NewSlot) != 0 ? "virtual" : "override");
            if ((attrs & MethodAttributes.Final) != 0) words.Add("sealed");
        }
        if ((method.ImplAttributes & MethodImplAttributes.InternalCall) != 0) words.Add("internalcall");
        if ((attrs & MethodAttributes.PinvokeImpl) != 0)
        {
            var import = method.GetImport();
            string module = _md.GetString(_md.GetModuleReference(import.Module).Name);
            words.Add($"pinvoke({MetadataNames.Quote(module)}, {MetadataNames.Quote(_md.GetString(import.Name))})");
        }

        var sig = method.DecodeSignature(_names, null);
        var paramNames = new string[sig.ParameterTypes.Length];
        foreach (var handle in method.GetParameters())
        {
            var p = _md.GetParameter(handle);
            if (p.SequenceNumber > 0 && p.SequenceNumber <= paramNames.Length) // 0 is the return value
                paramNames[p.SequenceNumber - 1] = _md.GetString(p.Name);
        }
        var parameters = sig.ParameterTypes.Select((t, i) => $"{t} {paramNames[i] ?? "arg" + i}");
        words.Add($"{sig.ReturnType} {_md.GetString(method.Name)}{GenericParameters(method.GetGenericParameters())}({string.Join(", ", parameters)})");

        _out.WriteLine($"    method {string.Join(' ', words)}");
        if (method.RelativeVirtualAddress != 0)
            Body(_pe.GetMethodBody(method.RelativeVirtualAddress));
    }

    private void Body(MethodBodyBlock body)
    {
        string locals = "";
        if (!body.LocalSignature.IsNil)
        {
            var types = _names.Locals(body.LocalSignature);
            locals = $", locals{(body.LocalVariablesInitialized ? " init" : "")} ({string.Join(", ", types.Select((t, i) => $"{t} V_{i}"))})";
        }
        _out.WriteLine($"      maxstack {body.MaxStack}{locals}");

        foreach (var region in body.ExceptionRegions)
        {
            string handler = region.Kind switch
            {
                ExceptionRegionKind.Catch => $"catch {_names.Type(region.CatchType)}",
                ExceptionRegionKind.Filter => $"filter {Label(region.FilterOffset)}",
                _ => region.Kind.ToString().ToLowerInvariant(), // finally, fault
            };
            _out.WriteLine($"      try {Label(region.TryOffset)} to {Label(region.TryOffset + region.TryLength)} " +
                $"{handler} {Label(region.HandlerOffset)} to {Label(region.HandlerOffset + region.HandlerLength)}");
        }

        foreach (var instruction in ILDecoder.Decode(body))
        {
            string operand = Operand(instruction);
            _out.WriteLine($"      {Label(instruction.Offset)}: {instruction.OpCode.Name}{(operand.Length > 0 ? " " + operand : "")}");
        }
    }

    private string Operand(Instruction instruction)
    {
        object? operand = instruction.Operand;
        return instruction.OpCode.OperandType switch
        {
            OperandType.InlineNone => "",
            OperandType.InlineBrTarget or OperandType.ShortInlineBrTarget => Label((int)operand!),
            OperandType.InlineSwitch => $"({string.Join(", ", ((int[])operand!).Select(Label))})",
            OperandType.InlineString => MetadataNames.Quote(_md.GetUserString((UserStringHandle)MetadataTokens.Handle((int)operand!))),
            OperandType.InlineSig => _names.StandaloneMethodSignature((StandaloneSignatureHandle)MetadataTokens.EntityHandle((int)operand!)),
            OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineType or OperandType.InlineTok =>
                _names.Member(MetadataTokens.EntityHandle((int)operand!)),
            OperandType.ShortInlineR => ((float)operand!).ToString("R"),
            OperandType.InlineR => ((double)operand!).ToString("R"),
            _ => operand!.ToString()!,
        };
    }

    private void Attributes(CustomAttributeHandleCollection attributes, string indent)
    {
        foreach (var handle in attributes)
            _out.WriteLine($"{indent}[{_names.AttributeType(handle)}]");
    }

    private string GenericParameters(GenericParameterHandleCollection parameters) =>
        parameters.Count == 0 ? "" : $"<{string.Join(", ", parameters.Select(p => _md.GetString(_md.GetGenericParameter(p).Name)))}>";

    private string TypeKind(TypeDefinition type, string name, string? baseType)
    {
        if ((type.Attributes & TypeAttributes.Interface) != 0) return "interface";
        // The base is a TypeDef inside the core library and a TypeRef ([Csos.CoreLib]System.X) elsewhere.
        string? bare = baseType?[(baseType.IndexOf(']') + 1)..];
        if (bare == "System.Enum") return "enum";
        if (bare == "System.ValueType" && name != "System.Enum") return "struct";
        return "class";
    }

    private static string Label(int offset) => $"IL_{offset:x4}";

    private static string TypeVisibility(TypeAttributes attrs) => (attrs & TypeAttributes.VisibilityMask) switch
    {
        TypeAttributes.Public or TypeAttributes.NestedPublic => "public",
        TypeAttributes.NestedPrivate => "private",
        TypeAttributes.NestedFamily => "protected",
        TypeAttributes.NestedFamANDAssem => "private protected",
        TypeAttributes.NestedFamORAssem => "protected internal",
        _ => "internal", // NotPublic, NestedAssembly
    };

    private static string FieldVisibility(FieldAttributes attrs) => (attrs & FieldAttributes.FieldAccessMask) switch
    {
        FieldAttributes.Public => "public",
        FieldAttributes.Private => "private",
        FieldAttributes.Family => "protected",
        FieldAttributes.Assembly => "internal",
        FieldAttributes.FamANDAssem => "private protected",
        FieldAttributes.FamORAssem => "protected internal",
        _ => "privatescope",
    };

    private static string MethodVisibility(MethodAttributes attrs) => (attrs & MethodAttributes.MemberAccessMask) switch
    {
        MethodAttributes.Public => "public",
        MethodAttributes.Private => "private",
        MethodAttributes.Family => "protected",
        MethodAttributes.Assembly => "internal",
        MethodAttributes.FamANDAssem => "private protected",
        MethodAttributes.FamORAssem => "protected internal",
        _ => "privatescope",
    };
}
