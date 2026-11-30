namespace System.Runtime.CompilerServices;

#pragma warning disable CS0626 // extern without DllImport: csosc implements these
public static unsafe class RuntimeHelpers
{
    /// <summary>The object's type, as the runtime describes it (its Csos.Runtime.TypeInfo): the pointer every object starts with.</summary>
    [Intrinsic]
    public static extern void* GetMethodTable(object obj);
}
