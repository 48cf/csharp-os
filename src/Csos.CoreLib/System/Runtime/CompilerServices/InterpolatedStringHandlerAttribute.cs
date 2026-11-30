namespace System.Runtime.CompilerServices;

/// <summary>Marks a type C# builds interpolated strings ($"...") with.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class InterpolatedStringHandlerAttribute : Attribute
{
}
