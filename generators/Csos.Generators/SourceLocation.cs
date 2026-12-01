using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Csos.Generators;

/// <summary>Where something is in the source: a Location, which compares by value (Roslyn's holds its syntax tree).</summary>
internal sealed record SourceLocation(string FilePath, TextSpan Span, LinePositionSpan LineSpan)
{
    public Location ToLocation() => Location.Create(FilePath, Span, LineSpan);

    public static SourceLocation? From(Location? location) =>
        location is { IsInSource: true, SourceTree: { } tree }
            ? new SourceLocation(tree.FilePath, location.SourceSpan, location.GetLineSpan().Span)
            : null;
}
