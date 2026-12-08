using System;
using System.Collections.Generic;

namespace ArmadaInstaller.Core.Edl;

/// <summary>
/// One USB endpoint that Windows currently reports for the EDL gadget. The description is the raw
/// bus-reported string, which is the only place the EDL serial can appear.
/// </summary>
public sealed record EdlEndpoint(
    string DeviceInstanceId,
    string? PortName,
    string? BusReportedDeviceDescription);

/// <summary>
/// Read-only source of the EDL endpoints Windows sees. Implementations only enumerate; they never
/// open a device, send a command or touch a COM port.
/// </summary>
public interface IEdlEndpointDiscovery
{
    IReadOnlyList<EdlEndpoint> ReadPresent();
}
