using System;

namespace Csos.Hardware;

/// <summary>
/// Makes a static field one each processor has its own of: csosc keeps it in the processor
/// statics block (Csos.Runtime.ProcessorStatics) that the architecture's thread pointer register
/// points at: GS's base on x86-64, x18 on AArch64 (which csosc keeps compiled code from using for
/// anything else), tp on RISC-V. Whatever sets up the processors gives each its block, and points
/// its register at it.
/// </summary>
/// <remarks>
/// <para>
/// Each read or write of the field is one instruction, relative to the register (mov %gs:off, ldr
/// [x18, #off], ld off(tp)): so it reads or writes the copy of whichever processor runs it, all
/// at once, even if the code can move to another processor between instructions. So the field's
/// type must be one the processor can read and write in one instruction: an integer of at most
/// 64 bits, bool, char, an enum, float, double, a reference or a pointer. Anything more (reading
/// then writing it, taking its address) needs the code to stay on its processor meanwhile.
/// </para>
/// <para>
/// Every processor's copy starts zeroed, so the field can't have an initializer (which would only
/// run on one processor). Using it doesn't run its type's static constructor.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Field, Inherited = false)]
public sealed class ProcessorStaticAttribute : Attribute
{
}
