using System.Runtime.CompilerServices;

namespace System;

public static class Activator
{
    /// <summary>
    /// A new T, made with its parameterless constructor (a value type without one is zero): what
    /// C#'s new T() compiles to. csosc expands it for each T it's instantiated with.
    /// </summary>
    [Intrinsic]
    public static extern T CreateInstance<T>();
}
