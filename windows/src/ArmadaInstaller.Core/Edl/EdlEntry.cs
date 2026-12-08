// Adapted from ArmadaOS-Freedom/armadaos-freedom-installer @
// 8742b1b2ad5cf46c033f1c0f0dc391fedf18bb7c (src/FreedomInstaller.Core/EdlEntry.cs and the offline
// route of GlobalEdlBinding.cs, GPL-3.0-or-later). The Android maintenance identity was replaced
// by the leaner ArmadaInstaller AndroidEntryIdentity; the strict endpoint and serial proofs are
// carried over unchanged.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ArmadaInstaller.Core.Edl;

/// <summary>
/// Android identity proven over ADB, reduced to what an EDL entry needs: the decimal SoC serial and
/// the model string Android reported. The installer never invents either value.
/// </summary>
public sealed record AndroidEntryIdentity(string SocSerial, string? Model);

/// <summary>
/// Proof that the device reached EDL mode. This says only that a matching endpoint exists; it says
/// nothing about Firehose readiness, a loaded loader or boot validity.
/// </summary>
public sealed record EdlEntryResult(
    AndroidEntryIdentity? AndroidIdentity,
    EdlEndpoint Endpoint,
    string BusSerialHex);

/// <summary>
/// Enters or observes EDL mode. Two routes exist and are kept strictly apart:
/// <list type="bullet">
/// <item><description>
/// The Android route: exactly one <c>adb reboot edl</c> (or no command at all, for the wait-only
/// variant), then polling for the sole matching <c>VID_05C6/PID_9008</c> endpoint that proves the
/// SoC serial Android reported.
/// </description></item>
/// <item><description>
/// The manual route: the user has already put the device into 9008 and this class only observes the
/// present endpoints, requiring exactly one EDL instance with one unambiguous, usable bus serial.
/// No Android identity is invented.
/// </description></item>
/// </list>
/// </summary>
public sealed class EdlEntry
{
    /// <summary>Timeout of the single <c>adb reboot edl</c> command.</summary>
    public static readonly TimeSpan RebootTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Upper bound for the endpoint discovery window.</summary>
    public static readonly TimeSpan DiscoveryTimeout = TimeSpan.FromSeconds(90);

    /// <summary>Delay between two endpoint queries.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

    private string AdbPath { get; }

    private ICommandRunner Runner { get; }

    private IEdlEndpointDiscovery EndpointDiscovery { get; }

    private TimeProvider Clock { get; }

    public EdlEntry(
        string adbPath,
        ICommandRunner runner,
        IEdlEndpointDiscovery endpointDiscovery,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(adbPath);
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(endpointDiscovery);

        AdbPath = adbPath;
        Runner = runner;
        EndpointDiscovery = endpointDiscovery;
        Clock = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Android route: issues exactly one <c>adb -s &lt;serial&gt; reboot edl</c> and polls until the
    /// matching 9008 gadget proves the expected SoC serial. The bootloader lock state is deliberately
    /// not inspected. No second reboot and no fallback route is ever attempted.
    /// </summary>
    public Task<EdlEntryResult> EnterAsync(
        AndroidEntryIdentity android,
        DeviceProfile profile,
        CancellationToken token = default) =>
        EnterCoreAsync(android, profile, knownBusSerialHex: null, token);

    /// <summary>
    /// Android route for devices whose ADB instance serial is not the decimal SoC serial. The caller
    /// supplies the serial read from the Android device's own Windows bus description before reboot.
    /// The subsequent 9008 endpoint must still report exactly that serial.
    /// </summary>
    public Task<EdlEntryResult> EnterWithKnownBusSerialAsync(
        AndroidEntryIdentity android,
        DeviceProfile profile,
        string knownBusSerialHex,
        CancellationToken token = default) =>
        EnterCoreAsync(android, profile, knownBusSerialHex, token);

    private async Task<EdlEntryResult> EnterCoreAsync(
        AndroidEntryIdentity android,
        DeviceProfile profile,
        string? knownBusSerialHex,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(android);
        ArgumentNullException.ThrowIfNull(profile);
        ValidateAndroidProfile(android, profile);

        string expectedBusSerial = knownBusSerialHex is null
            ? EdlSerial.ExpectedBusSerial(android.SocSerial)
            : EdlSerial.NormalizeBusSerial(knownBusSerialHex, "Android bus-reported serial");

        token.ThrowIfCancellationRequested();

        ProcessResult reboot = await Runner
            .RunAsync(
                new ProcessCommand(AdbPath, new[] { "reboot", "edl" }, RebootTimeout),
                token)
            .ConfigureAwait(false);

        if (reboot.ExitCode != 0)
        {
            throw new IOException(
                $"adb reboot edl failed with exit code {reboot.ExitCode}: {Describe(reboot)}");
        }

        return await WaitForEndpointAsync(android, expectedBusSerial, token).ConfigureAwait(false);
    }

    /// <summary>
    /// Android route, wait-only: observes the EDL endpoint that is already present, or that appears
    /// after some other component restarted the device into EDL, without issuing any command. The
    /// same identity guards and the same single-instance/bus-serial proof apply.
    /// </summary>
    public Task<EdlEntryResult> WaitForPresentAsync(
        AndroidEntryIdentity android,
        DeviceProfile profile,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(android);
        ArgumentNullException.ThrowIfNull(profile);
        ValidateAndroidProfile(android, profile);

        string expectedBusSerial = EdlSerial.ExpectedBusSerial(android.SocSerial);
        return WaitForEndpointAsync(android, expectedBusSerial, token);
    }

    /// <summary>
    /// Manual route: the device is expected to already be in 9008. Requires exactly one present EDL
    /// instance whose descriptions agree on exactly one usable bus serial. No Android identity or
    /// arbitrary placeholder profile is needed; hardware identification happens after this observation.
    /// </summary>
    public Task<EdlEntryResult> WaitForManualEntryAsync(
        string? expectedSerialHex = null,
        CancellationToken token = default) =>
        WaitForManualEntryCoreAsync(expectedSerialHex, token);

    /// <summary>Compatibility overload for callers that also want to require a complete profile.</summary>
    public Task<EdlEntryResult> WaitForManualEntryAsync(
        DeviceProfile profile,
        string? expectedSerialHex = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        profile.RequireComplete();
        return WaitForManualEntryCoreAsync(expectedSerialHex, token);
    }

    private async Task<EdlEntryResult> WaitForManualEntryCoreAsync(
        string? expectedSerialHex,
        CancellationToken token)
    {
        string? expected = expectedSerialHex is null
            ? null
            : EdlSerial.NormalizeBusSerial(expectedSerialHex, "expected serial");

        token.ThrowIfCancellationRequested();

        EdlEndpoint endpoint = await WaitAsync(
            present =>
            {
                List<EdlEndpoint> candidates = present
                    .Where(candidate => candidate is not null &&
                        EdlSerial.IsEdlInstance(candidate.DeviceInstanceId))
                    .ToList();

                if (candidates.Count == 0)
                {
                    return null;
                }

                List<IGrouping<string, EdlEndpoint>> groups = candidates
                    .GroupBy(candidate => candidate.DeviceInstanceId, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (groups.Count != 1)
                {
                    throw new InvalidOperationException(
                        $"Expected exactly one present EDL device instance, found {groups.Count}.");
                }

                string? serial = null;
                foreach (EdlEndpoint candidate in groups[0])
                {
                    string candidateSerial = EdlSerial.ParseEndpointBusSerial(
                        candidate.BusReportedDeviceDescription);
                    if (serial is null)
                    {
                        serial = candidateSerial;
                    }
                    else if (!string.Equals(serial, candidateSerial, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            "The present EDL device instance reports conflicting bus serials " +
                            $"'{serial}' and '{candidateSerial}'.");
                    }
                }

                if (expected is not null &&
                    !string.Equals(serial, expected, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"The present EDL device reports bus serial '{serial}', expected '{expected}'.");
                }

                return groups[0].First();
            },
            token).ConfigureAwait(false);

        return new EdlEntryResult(null, endpoint, EdlSerial.ParseEndpointBusSerial(
            endpoint.BusReportedDeviceDescription));
    }

    private static void ValidateAndroidProfile(AndroidEntryIdentity android, DeviceProfile profile)
    {
        profile.RequireLoaderTemplate();

        if (!ArmadaDeviceCatalog.IsSameDeviceModel(android.Model, profile.Model))
        {
            throw new InvalidOperationException(
                $"The Android model '{android.Model}' does not match the selected profile model " +
                $"'{profile.Model}'.");
        }

        ArmadaSupportedDevice? supported = ArmadaDeviceCatalog.FindByAndroidModel(android.Model);
        if (supported is not null &&
            !string.Equals(supported.Soc, profile.Soc, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"The Android model '{android.Model}' is {supported.DisplayName} with {supported.Soc}, " +
                $"but the selected profile '{profile.ProfileId}' declares {profile.Soc}.");
        }
    }

    // ------------------------------------------------------------------ internals

    private async Task<EdlEntryResult> WaitForEndpointAsync(
        AndroidEntryIdentity android,
        string expectedBusSerial,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        EdlEndpoint endpoint = await WaitAsync(
            present =>
            {
                List<EdlEndpoint> candidates = present
                    .Where(candidate => candidate is not null &&
                        EdlSerial.IsEdlInstance(candidate.DeviceInstanceId))
                    .ToList();

                if (candidates.Count == 0)
                {
                    return null;
                }

                List<IGrouping<string, EdlEndpoint>> groups = candidates
                    .GroupBy(candidate => candidate.DeviceInstanceId, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (groups.Count != 1)
                {
                    throw new InvalidOperationException(
                        $"Expected exactly one present EDL device instance, found {groups.Count}.");
                }

                string? serial = null;
                foreach (EdlEndpoint candidate in groups[0])
                {
                    string candidateSerial = EdlSerial.ParseEndpointBusSerial(
                        candidate.BusReportedDeviceDescription);
                    if (!string.Equals(candidateSerial, expectedBusSerial, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            $"EDL endpoint {candidate.DeviceInstanceId} reports bus serial " +
                            $"{candidateSerial}, expected {expectedBusSerial}.");
                    }

                    serial ??= candidateSerial;
                }

                return groups[0].First();
            },
            token).ConfigureAwait(false);

        return new EdlEntryResult(android, endpoint, expectedBusSerial.ToUpperInvariant());
    }

    private async Task<EdlEndpoint> WaitAsync(
        Func<IReadOnlyList<EdlEndpoint>, EdlEndpoint?> probe,
        CancellationToken token)
    {
        DateTimeOffset deadline = Clock.GetUtcNow() + DiscoveryTimeout;

        while (true)
        {
            token.ThrowIfCancellationRequested();

            IReadOnlyList<EdlEndpoint> present = EndpointDiscovery.ReadPresent()
                ?? throw new InvalidOperationException("The endpoint discovery returned no result.");

            EdlEndpoint? found = probe(present);
            if (found is not null)
            {
                return found;
            }

            if (Clock.GetUtcNow() + PollInterval > deadline)
            {
                throw new TimeoutException(
                    "No matching EDL device appeared within the discovery window.");
            }

            await Task.Delay(PollInterval, Clock, token).ConfigureAwait(false);
        }
    }

    private static string Describe(ProcessResult result) =>
        (result.StandardOutput + " " + result.StandardError).Trim();
}
