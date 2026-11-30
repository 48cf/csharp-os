namespace Csos.Kernel.Usb;

/// <summary>Names of USB's class codes and speeds, for people.</summary>
internal static class UsbClasses
{
    public const byte Hid = 0x03, MassStorage = 0x08, Hub = 0x09;

    public static string Name(byte @class, byte subclass, byte protocol) => (@class, subclass, protocol) switch
    {
        (0x01, _, _) => "audio",
        (0x02, _, _) => "communications",
        (Hid, 1, 1) => "HID (boot keyboard)",
        (Hid, 1, 2) => "HID (boot mouse)",
        (Hid, _, _) => "HID",
        (0x06, _, _) => "imaging",
        (0x07, _, _) => "printer",
        (MassStorage, 0x06, 0x50) => "mass storage (SCSI, bulk-only)",
        (MassStorage, 0x06, 0x62) => "mass storage (SCSI, UAS)",
        (MassStorage, _, _) => "mass storage",
        (Hub, _, _) => "hub",
        (0x0A, _, _) => "CDC data",
        (0x0B, _, _) => "smart card",
        (0x0E, _, _) => "video",
        (0xE0, _, _) => "wireless controller",
        (0xEF, _, _) => "miscellaneous",
        (0xFE, _, _) => "application-specific",
        (0xFF, _, _) => "vendor-specific",
        _ => $"class {@class:x2}:{subclass:x2}:{protocol:x2}",
    };

    public static string SpeedName(UsbSpeed speed) => speed switch
    {
        UsbSpeed.Low => "low speed",
        UsbSpeed.Full => "full speed",
        UsbSpeed.High => "high speed",
        _ => "super speed",
    };
}
