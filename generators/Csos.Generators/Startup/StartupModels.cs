using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Csos.Generators.Startup;

/// <summary>Where something is in the source: a Location, which compares by value (Roslyn's holds its syntax tree).</summary>
internal sealed record SourceLocation(string FilePath, TextSpan Span, LinePositionSpan LineSpan)
{
    public Location ToLocation() => Location.Create(FilePath, Span, LineSpan);

    public static SourceLocation? From(Location? location) =>
        location is { IsInSource: true, SourceTree: { } tree }
            ? new SourceLocation(tree.FilePath, location.SourceSpan, location.GetLineSpan().Span)
            : null;
}

/// <summary>A stage a method requires or provides: the stage type's full name, its own, and where the attribute is.</summary>
internal sealed record StageReference(string FullName, string Name, SourceLocation? Location);

/// <summary>
/// A method with startup attributes: a task ([StartupTask]), or one with Requires or Provides
/// but not [StartupTask], which is an error.
/// </summary>
/// <param name="FullName">Namespace.Type.Method: what tasks are ordered by where nothing else orders them.</param>
/// <param name="Name">Type.Method: what the log shows.</param>
/// <param name="CallTarget">global::Namespace.Type.Method: what the generated code calls.</param>
/// <param name="Problem">Why it can't be a task (it isn't static, ...), or null.</param>
/// <param name="Architectures">The architectures it runs on (Architecture's members' names); empty for each.</param>
internal sealed record StartupMethod(
    string FullName,
    string Name,
    string CallTarget,
    bool IsTask,
    string? Problem,
    EquatableArray<string> Architectures,
    EquatableArray<StageReference> Requires,
    EquatableArray<StageReference> Provides,
    SourceLocation? Location)
{
    public bool RunsOn(string architecture) => Architectures.Count == 0 || Architectures.Contains(architecture);
}

/// <summary>
/// What the compilation has: whether it defines the startup attributes (if not, there's nothing
/// to generate), and the architectures csos is compiled for, in Architecture's order.
/// </summary>
internal sealed record StartupContext(bool HasAttributes, EquatableArray<string> Architectures);
