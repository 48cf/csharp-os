namespace System.Runtime.CompilerServices;

/// <summary>Marks extension methods (and the types and assemblies that have them): C# needs it to compile them.</summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class | AttributeTargets.Assembly)]
public sealed class ExtensionAttribute : Attribute
{
}
