namespace System.Runtime.CompilerServices;

/// <summary>
/// Marks a method csosc implements itself, instead of compiling its IL: instructions such as
/// port I/O or hlt, or facts about the target such as its architecture. Calls to it become
/// inline code. Such methods are usually extern, without IL.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Property, Inherited = false)]
public sealed class IntrinsicAttribute : Attribute
{
}
