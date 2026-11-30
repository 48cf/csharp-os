using System;
using Csos.Acpi;
using Csos.Kernel.Drivers;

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

        int objects = 0, devices = 0, present = 0, failed = 0;
        AcpiNamespace.Walk(interpreter.Namespace.Root, node =>
        {
            objects++;
            if (node.Object is not AmlDevice)
                return;
            devices++;
            // _STA: bit 0 says it's present; without one, it is.
            var status = node.Child("_STA");
            try
            {
                if (status == null || (interpreter.EvaluateInteger(status) & 1) != 0)
                    present++;
            }
            catch (AmlException e)
            {
                failed++;
                Serial.WriteLine($"csos: aml: {node.Path}._STA failed: {e.Message}");
            }
        });
        Serial.WriteLine($"csos: aml: DSDT and {ssdts} SSDTs, {interpreter.IntegerBits}-bit integers: {objects} objects, {devices} devices ({present} present)");
        if (failed > 0)
            Panic.Halt("aml: evaluating _STA failed");
    }
}
