namespace Csos.Acpi;

public sealed partial class AmlInterpreter
{
    /// <summary>
    /// What _OSI answers yes to: the Windows versions (firmware tests for them, and is tested
    /// most with them), and the features ACPI defines strings for that are supported.
    /// </summary>
    private static readonly string[] s_osiSupported =
    {
        "Windows 2000", "Windows 2001", "Windows 2001 SP1", "Windows 2001.1", "Windows 2001 SP2",
        "Windows 2001.1 SP1", "Windows 2006", "Windows 2006.1", "Windows 2006 SP1", "Windows 2006 SP2",
        "Windows 2009", "Windows 2012", "Windows 2013", "Windows 2015", "Windows 2016", "Windows 2017",
        "Windows 2017.2", "Windows 2018", "Windows 2018.2", "Windows 2019", "Windows 2020", "Windows 2021",
        "Windows 2022", "Module Device", "Processor Device", "3.0 Thermal Model", "3.0 _SCP Extensions",
        "Processor Aggregator Device", "Extended Address Space Descriptor",
    };

    /// <summary>The objects the namespace starts with: the root scopes, _GL, _OS, _OSI and _REV.</summary>
    private void AddPredefinedObjects()
    {
        var root = Namespace.Root;
        root.AddChild(AcpiNamespace.Segment("_GPE"), new AmlScope());
        root.AddChild(AcpiNamespace.Segment("_PR_"), new AmlScope());
        root.AddChild(AcpiNamespace.Segment("_SB_"), new AmlDevice());
        root.AddChild(AcpiNamespace.Segment("_SI_"), new AmlScope());
        root.AddChild(AcpiNamespace.Segment("_TZ_"), new AmlScope());
        root.AddChild(AcpiNamespace.Segment("_GL_"), new AmlMutex(0));
        root.AddChild(AcpiNamespace.Segment("_OS_"), new AmlString("Microsoft Windows NT"));
        root.AddChild(AcpiNamespace.Segment("_REV"), new AmlInteger(2));
        root.AddChild(AcpiNamespace.Segment("_OSI"), new AmlMethod(1, OperatingSystemInterface));
    }

    private AmlObject OperatingSystemInterface(AmlObject[] args)
    {
        string feature = args[0] is AmlString s ? s.Value : null;
        bool supported = false;
        foreach (string name in s_osiSupported)
        {
            if (name == feature)
                supported = true;
        }
        if (!supported)
            _host.Log($"acpi: _OSI (\"{feature}\"): no");
        return Boolean(supported);
    }
}
