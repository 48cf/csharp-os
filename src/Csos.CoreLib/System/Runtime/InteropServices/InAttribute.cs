namespace System.Runtime.InteropServices;

/// <summary>An in parameter; C# also marks ref readonly returns with it (as a required modifier).</summary>
[AttributeUsage(AttributeTargets.Parameter, Inherited = false)]
public sealed class InAttribute : Attribute
{
}
