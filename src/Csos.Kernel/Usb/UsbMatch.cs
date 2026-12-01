using Csos.Kernel.Devices;

namespace Csos.Kernel.Usb;

/// <summary>
/// Matches USB interfaces of a class (and maybe subclass and protocol), or the interfaces of
/// one product. Each part left out matches anything.
/// </summary>
internal sealed class UsbMatch : DeviceMatch<UsbInterface>
{
    private readonly int _vendorId, _productId, _class, _subclass, _protocol;

    private UsbMatch(int vendorId, int productId, int @class, int subclass, int protocol)
    {
        _vendorId = vendorId;
        _productId = productId;
        _class = @class;
        _subclass = subclass;
        _protocol = protocol;
    }

    /// <summary>Interfaces of the class, and of the subclass and protocol if they're given.</summary>
    public static UsbMatch Class(byte @class, int subclass = -1, int protocol = -1) => new(-1, -1, @class, subclass, protocol);

    /// <summary>Every interface of the product (of the class, if it's given).</summary>
    public static UsbMatch Product(ushort vendorId, ushort productId, int @class = -1) => new(vendorId, productId, @class, -1, -1);

    protected override bool Accepts(UsbInterface usbInterface) =>
        (_vendorId < 0 || _vendorId == usbInterface.UsbDevice.VendorId) &&
        (_productId < 0 || _productId == usbInterface.UsbDevice.ProductId) &&
        (_class < 0 || _class == usbInterface.Class) &&
        (_subclass < 0 || _subclass == usbInterface.Subclass) &&
        (_protocol < 0 || _protocol == usbInterface.Protocol);
}
