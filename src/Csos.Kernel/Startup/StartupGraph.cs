namespace Csos.Kernel.Startup;

/// <summary>
/// Runs the kernel's startup tasks (<see cref="StartupTaskAttribute"/>), in an order csos's
/// generator works out at build time: Run is generated, and calls RunTask for each.
/// </summary>
internal static unsafe partial class StartupGraph
{
    /// <summary>Runs one startup task: what Run calls for each, in order.</summary>
    private static void RunTask(string name, delegate*<void> task)
    {
        Log.Write("csos: startup: ");
        Log.WriteLine(name);
        task();
    }
}
