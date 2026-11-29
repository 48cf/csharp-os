using Csosc.Compilation;
using Csosc.LLVM;
using MethodDesc = Csosc.TypeSystem.MethodDesc;
using TypeDesc = Csosc.TypeSystem.TypeDesc;
using TypeSystemContext = Csosc.TypeSystem.TypeSystemContext;

namespace Csosc.CodeGen;

/// <summary>Turns the reachable part of a program into one LLVM module.</summary>
internal sealed class CodeGenerator
{
    private readonly Dictionary<MethodDesc, Function> _functions = [];

    private CodeGenerator(TypeSystemContext context, Target target)
    {
        Context = context;
        Target = target;
        Types = new TypeLowering(context, target);
        Module = new Module { TargetTriple = target.Triple, DataLayout = target.DataLayout };
    }

    public TypeSystemContext Context { get; }
    public Target Target { get; }
    public TypeLowering Types { get; }
    public Module Module { get; }

    public static Module Generate(TypeSystemContext context, Target target, IReadOnlyList<ExportedMethod> exports, Reachability reachability)
    {
        var generator = new CodeGenerator(context, target);
        var symbols = exports.ToDictionary(e => e.Method, e => e.Symbol);
        // Declare every function first, so calls can refer to functions not compiled yet.
        foreach (var reached in reachability.Methods)
            generator.Declare(reached.Method, symbols.GetValueOrDefault(reached.Method));
        foreach (var reached in reachability.Methods)
            new MethodCompiler(generator, reached.Method, generator._functions[reached.Method]).Compile();
        return generator.Module;
    }

    public Function GetFunction(MethodDesc method) =>
        _functions.TryGetValue(method, out var function)
            ? function
            : throw new InvalidOperationException($"{method} is called, but the reachability scan didn't find it");

    /// <summary>An LLVM intrinsic (llvm.trap, llvm.fptosi.sat.i32.f64, ...), declared on first use.</summary>
    public Function GetIntrinsic(string name, FunctionType type) =>
        Module.GetGlobal(name) as Function ?? Module.AddFunction(name, type);

    private void Declare(MethodDesc method, string? exportedAs)
    {
        if (!method.HasBody)
            throw new NotSupportedException($"methods without an IL body ({method})");

        var argumentTypes = method.ArgumentTypes;
        var returnType = method.Signature.ReturnType;
        var type = new FunctionType(Types.Storage(returnType), [.. argumentTypes.Select(Types.Storage)]);
        // Exported methods get their symbol; the rest a name that's unique among overloads.
        string name = exportedAs ?? $"{method.OwningType}.{method.Name}({string.Join(", ", method.Signature.ParameterTypes)})";
        if (Module.GetGlobal(name) != null)
            throw new CompilationException($"{method} would be the function {LLVMNames.Format('@', name)}, but another method already is");

        var function = Module.AddFunction(name, type);
        // Everything is in this one module, so only the exports need to be visible outside it.
        function.Linkage = exportedAs == null ? Linkage.Internal : Linkage.External;
        AddExtension(function.ReturnAttributes, returnType);
        for (int i = 0; i < argumentTypes.Length; i++)
            AddExtension(function.Arguments[i].Attributes, argumentTypes[i]);
        _functions[method] = function;
    }

    /// <summary>
    /// Marks i8 and i16 arguments and returns with how the C ABI expects them widened, so exports
    /// interoperate with C.
    /// </summary>
    private void AddExtension(List<string> attributes, TypeDesc type)
    {
        switch (Types.Extension(type))
        {
            case Extension.Sign: attributes.Add("signext"); break;
            case Extension.Zero: attributes.Add("zeroext"); break;
        }
    }
}
