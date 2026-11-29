namespace System.Runtime.InteropServices;

/// <summary>
/// Makes a method callable from native code: the boot code, assembly stubs, the hardware (an
/// interrupt handler) or C. csosc compiles every such method, and everything it reaches, and
/// exports it under a native symbol name.
/// </summary>
/// <remarks>
/// Roslyn knows this attribute by its full name and enforces its rules: the method must be
/// static and non-generic, take and return only unmanaged types, and can't be called from C#.
/// </remarks>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class UnmanagedCallersOnlyAttribute : Attribute
{
    public UnmanagedCallersOnlyAttribute()
    {
    }

    /// <summary>
    /// The exported symbol's name. Without one, csosc names it after the method:
    /// Namespace.Type.Method, with nested types joined by dots too (Namespace.Outer.Inner.Method).
    /// </summary>
    public string EntryPoint;
}
