namespace System;

/// <summary>A field, as ldtoken names it. csos only uses it for RuntimeHelpers.InitializeArray.</summary>
public struct RuntimeFieldHandle
{
#pragma warning disable CS0169
    private nint _value;
#pragma warning restore CS0169
}
