using System.Threading.Tasks;
using Csos.Kernel.Devices;
using Csos.Kernel.Memory;

namespace Csos.Kernel.Usb;

/// <summary>
/// A USB host controller, as the bus sees it: what moves a device's transfers, however it does
/// it (an xHCI's rings). Its driver finds devices on the controller's ports, addresses each, and
/// hands it to <see cref="UsbBus.AttachAsync"/>, which asks the controller to set up endpoints as it configures it.
/// </summary>
internal abstract class UsbHostController
{
    private static int s_buses;

    /// <summary>Gives the controller the next bus number.</summary>
    protected UsbHostController(Device device)
    {
        Device = device;
        BusNumber = s_buses++;
    }

    /// <summary>The controller in the device tree (its PCI function): its root ports' devices go under it.</summary>
    public Device Device { get; }

    /// <summary>The bus's number, which its devices' names start with: "usb0-3".</summary>
    public int BusNumber { get; }

    /// <summary>
    /// A control transfer on the device's endpoint 0: the setup, then the setup's length of data
    /// from or to the buffer (none if it's null), then the status stage. Completes with how many
    /// bytes of data moved; throws a <see cref="UsbStallException"/> if the device refused.
    /// </summary>
    protected internal abstract Task<int> ControlTransferAsync(UsbDevice device, UsbSetupPacket setup, DmaBuffer data);

    /// <summary>Endpoint 0 takes packets of a different size than was assumed: the device descriptor said so.</summary>
    protected internal abstract Task SetMaxPacketSize0Async(UsbDevice device, int size);

    /// <summary>Sets up the endpoints of the configuration's interfaces (their first alternate settings), before it's chosen with SET_CONFIGURATION.</summary>
    protected internal abstract Task ConfigureEndpointsAsync(UsbDevice device, UsbConfigurationDescriptor configuration);

    /// <summary>
    /// Starts the endpoint over on the controller's side, as the device's was by clearing its
    /// halt: not halted, its data toggle at DATA0, nothing on it (what was fails).
    /// </summary>
    protected internal abstract Task ResetEndpointAsync(UsbEndpoint endpoint);

    /// <summary>A transfer on one of a configured device's endpoints: see <see cref="UsbEndpoint.TransferAsync"/>.</summary>
    protected internal abstract Task<int> TransferAsync(UsbEndpoint endpoint, DmaBuffer buffer, int length);
}
