namespace System.Runtime.InteropServices;

/// <summary>
/// Makes an extern method a function defined outside C#: csosc declares it, and the linker finds
/// it (in the C library under lli, in assembly, or exported by another csos assembly). Use "*"
/// as the library: everything is linked statically, so the name is ignored.
/// </summary>
/// <remarks>
/// Roslyn knows this attribute by its full name and records it as the method's import, not as
/// an attribute. Only EntryPoint is supported.
/// </remarks>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class DllImportAttribute : Attribute
{
    public DllImportAttribute(string dllName)
    {
        Value = dllName;
    }

    public string Value { get; }

    /// <summary>The function's symbol; without one, the method's name.</summary>
    public string EntryPoint;
}
