namespace Csosc;

/// <summary>An error in the program being compiled (not a bug in csosc), reported to the user as is.</summary>
internal sealed class CompilationException(string message) : Exception(message);
