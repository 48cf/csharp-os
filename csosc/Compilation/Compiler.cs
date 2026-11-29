using Csosc.CodeGen;
using Csosc.LLVM;
using Csosc.TypeSystem;

namespace Csosc.Compilation;

/// <summary>What the program is, for one target: its exports, what's reachable from them, and how its types are laid out.</summary>
internal sealed record Analysis(List<ExportedMethod> Exports, Reachability Reachability, TypeLowering Types, Preinitializer Preinitializer);

/// <summary>The whole pipeline: from loaded assemblies to an LLVM module.</summary>
internal static class Compiler
{
    public static Analysis Analyze(TypeSystemContext context, Target target)
    {
        var types = new TypeLowering(context, target);
        var preinitializer = new Preinitializer(context, types);
        var exports = UnmanagedEntryPoints.Find(context);
        var reachability = ReachabilityScanner.Scan(context, exports.Select(e => e.Method), preinitializer.IsPreinitialized, target.Architecture);
        return new Analysis(exports, reachability, types, preinitializer);
    }

    public static Module Compile(TypeSystemContext context, Target target) =>
        CodeGenerator.Generate(context, target, Analyze(context, target));
}
