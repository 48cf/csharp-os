using Csosc.CodeGen;
using Csosc.LLVM;
using Csosc.TypeSystem;

namespace Csosc.Compilation;

/// <summary>The whole pipeline: from loaded assemblies to an LLVM module.</summary>
internal static class Compiler
{
    public static Module Compile(TypeSystemContext context, Target target)
    {
        var exports = UnmanagedEntryPoints.Find(context);
        var reachability = ReachabilityScanner.Scan(context, exports.Select(e => e.Method));
        return CodeGenerator.Generate(context, target, exports, reachability);
    }
}
