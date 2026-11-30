namespace System.Runtime.CompilerServices;

/// <summary>The names C# gives a tuple's items ((int Count, string Name)), which the tuple type itself doesn't have.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Event
    | AttributeTargets.Parameter | AttributeTargets.ReturnValue)]
public sealed class TupleElementNamesAttribute(string[] transformNames) : Attribute
{
    public string[] TransformNames { get; } = transformNames;
}
