// Ported from ArmadaOS-Freedom/armadaos-freedom-installer @
// 8742b1b2ad5cf46c033f1c0f0dc391fedf18bb7c (src/FreedomInstaller.Core/GlobalEdlBinding.cs,
// ReadEndpoint, GPL-3.0-or-later). The profile-identity part of GlobalEdlBinding lives in the
// ArmadaInstaller entry/backup layers; only the endpoint-only read is carried over here.

using System;
using System.Collections.Generic;
using System.Linq;

namespace ArmadaInstaller.Core.Edl;

/// <summary>
/// Returns the sole physical <c>VID_05C6/PID_9008</c> instance if all interfaces agree on one
/// usable bus serial (eight uppercase hex digits). This identifies an endpoint, not its hardware
/// profile or Firehose state.
/// </summary>
public static class EdlEndpointReader
{
    public static (EdlEndpoint Endpoint, string BusSerialHex) ReadEndpoint(
        IEdlEndpointDiscovery discovery,
        string? expectedBusSerialHex = null)
    {
        ArgumentNullException.ThrowIfNull(discovery);

        string? expected = expectedBusSerialHex is null
            ? null
            : EdlSerial.NormalizeBusSerial(expectedBusSerialHex, "expected bus serial");

        IReadOnlyList<EdlEndpoint> present = discovery.ReadPresent() ?? Array.Empty<EdlEndpoint>();

        List<EdlEndpoint> candidates = present
            .Where(endpoint => endpoint is not null && EdlSerial.IsEdlInstance(endpoint.DeviceInstanceId))
            .ToList();

        List<IGrouping<string, EdlEndpoint>> groups = candidates
            .GroupBy(endpoint => endpoint.DeviceInstanceId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (groups.Count != 1)
        {
            throw new InvalidOperationException(
                $"Expected exactly one present EDL device instance, found {groups.Count}.");
        }

        List<EdlEndpoint> endpoints = groups[0].ToList();

        string? observed = null;

        foreach (EdlEndpoint endpoint in endpoints)
        {
            string serial = EdlSerial.ParseEndpointBusSerial(endpoint.BusReportedDeviceDescription);

            if (observed is null)
            {
                observed = serial;
                continue;
            }

            if (!string.Equals(observed, serial, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"The EDL instance reports conflicting bus serials {observed} and {serial}.");
            }
        }

        // The group is built from candidates, so at least one description was parsed.
        string busSerial = observed!;

        if (expected is not null && !string.Equals(expected, busSerial, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"The present EDL endpoint reports bus serial {busSerial}, expected {expected}.");
        }

        return (endpoints[0], busSerial);
    }
}
