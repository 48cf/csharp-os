using System;
using Csos.Acpi;
using Csos.Kernel.Drivers;
using Csos.Kernel.Interrupts;

namespace Csos.Kernel.Acpi;

/// <summary>ACPI's namespace: the DSDT and the SSDTs, loaded into the AML interpreter.</summary>
internal static class Aml
{
    /// <summary>The interpreter, with the tables loaded; null if there's no ACPI (or no DSDT).</summary>
    public static AmlInterpreter Interpreter { get; private set; }

    public static void Initialize()
    {
        ulong dsdt = Acpi.DsdtAddress();
        byte[] table = dsdt != 0 ? Acpi.Copy(dsdt) : null;
        if (table == null)
        {
            Serial.WriteLine("csos: aml: no DSDT");
            return;
        }
        Mcfg.Initialize();
        var interpreter = new AmlInterpreter(new AmlHost());
        interpreter.Load(table);
        int ssdts = 0;
        foreach (ulong ssdt in Acpi.FindAll("SSDT"))
        {
            byte[] bytes = Acpi.Copy(ssdt);
            if (bytes == null)
                continue;
            try
            {
                interpreter.Load(bytes);
                ssdts++;
            }
            catch (AmlException e)
            {
                Serial.WriteLine($"csos: aml: an SSDT didn't load: {e.Message}");
            }
        }
        Interpreter = interpreter;

        // Tell the firmware which interrupt model is in use (its _PRT answers for it), then
        // initialize the devices.
        if (interpreter.Namespace.Root.Child("_PIC") is { } pic)
        {
            try
            {
                interpreter.Evaluate(pic, new AmlInteger(InterruptControllers.UsingApic ? 1UL : 0UL));
            }
            catch (AmlException e)
            {
                Serial.WriteLine($"csos: aml: \\_PIC failed: {e.Message}");
            }
        }
        interpreter.InitializeDevices();

        int objects = 0;
        AcpiNamespace.Walk(interpreter.Namespace.Root, node => objects++);
        Serial.WriteLine($"csos: aml: DSDT and {ssdts} SSDTs, {interpreter.IntegerBits}-bit integers: {objects} objects");
    }
}
