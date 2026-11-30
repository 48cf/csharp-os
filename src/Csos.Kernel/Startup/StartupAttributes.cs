using System;
using Csos.Hardware;

namespace Csos.Kernel.Startup;

/// <summary>
/// A point in the kernel's startup that tasks need or bring about. Each stage is a type derived
/// from this one, never instantiated: it's only a name for <see cref="RequiresAttribute{T}"/> and
/// <see cref="ProvidesAttribute{T}"/> to refer to.
/// </summary>
internal abstract class StartupStage
{
}

/// <summary>
/// Makes a method one of the kernel's startup tasks, which <see cref="StartupGraph.Run"/> calls,
/// once, after the tasks that provide each stage it requires. It must be static, parameterless
/// and return void, and the generated StartupGraph must be able to call it (it can't be private).
/// </summary>
/// <remarks>
/// With architectures, the task runs only on those; otherwise on each. The order is worked out
/// at build time, separately for each architecture: a cycle, or a stage required where nothing
/// provides it, is a build error.
/// </remarks>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class StartupTaskAttribute : Attribute
{
    public StartupTaskAttribute(params Architecture[] architectures)
    {
        Architectures = architectures;
    }

    public Architecture[] Architectures { get; }
}

/// <summary>The startup task runs only after every task that provides the stage (on the architecture) has.</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
internal sealed class RequiresAttribute<T> : Attribute
    where T : StartupStage
{
}

/// <summary>
/// The startup task helps bring the stage about: it's reached once every task that provides it
/// (on the architecture) has run.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
internal sealed class ProvidesAttribute<T> : Attribute
    where T : StartupStage
{
}
