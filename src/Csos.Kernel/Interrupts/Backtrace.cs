using System.Runtime.InteropServices;
using Csos.Kernel.Drivers;

namespace Csos.Kernel.Interrupts;

/// <summary>Prints the return addresses of the stack's frames, with the unwinder; build/$ARCH/kernel.elf and llvm-symbolizer tell which functions they're in.</summary>
internal static unsafe class Backtrace
{
    [DllImport("*", EntryPoint = "_Unwind_Backtrace")]
    private static extern int UnwindBacktrace(delegate* unmanaged<void*, void*, int> trace, void* argument);

    [DllImport("*", EntryPoint = "_Unwind_GetIP")]
    private static extern ulong GetIP(void* context);

    public static void Write()
    {
        int frames = 0;
        Serial.Write("csos: backtrace:");
        UnwindBacktrace(&Frame, &frames);
        Serial.Write('\n');
    }

    [UnmanagedCallersOnly]
    private static int Frame(void* context, void* argument)
    {
        int* frames = (int*)argument;
        Serial.Write(' ');
        Serial.WriteHex(GetIP(context));
        // Stop eventually, whatever the stack looks like.
        return ++*frames < 64 ? 0 : 1;
    }
}
