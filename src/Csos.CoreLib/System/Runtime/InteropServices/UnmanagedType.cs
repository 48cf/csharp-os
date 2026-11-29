namespace System.Runtime.InteropServices;

/// <summary>
/// In .NET, how a value is marshalled to native code. Roslyn marks the `unmanaged` generic
/// constraint with a modreq of this type, so it has to exist; csosc doesn't marshal anything.
/// </summary>
public enum UnmanagedType
{
}
