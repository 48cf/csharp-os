using System;
using Csos.Hardware;

namespace Csos.Kernel.Devices;

/// <summary>
/// Makes the class one of the kernel's drivers: <see cref="DriverRegistry.RegisterAll"/>, generated at
/// build time, has the device tree register an instance of it, on the architectures given (or on
/// each, if none are). It must be a non-abstract, non-generic <see cref="Driver"/> with a
/// parameterless constructor that isn't private.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
internal sealed class DriverAttribute(params Architecture[] architectures) : Attribute
{
    public Architecture[] Architectures { get; } = architectures;
}
