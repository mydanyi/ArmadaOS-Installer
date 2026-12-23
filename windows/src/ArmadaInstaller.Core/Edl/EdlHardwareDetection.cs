// Ported from ArmadaOS-Freedom/armadaos-freedom-installer @
// 8742b1b2ad5cf46c033f1c0f0dc391fedf18bb7c (src/FreedomInstaller.Core/GlobalEdlDetection.cs, GPL-3.0-or-later).
using System;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using ArmadaInstaller.Core.Edl;

namespace ArmadaInstaller.Core;

/// <summary>A live Sahara identity, before loading Firehose or reading any partition.</summary>
public sealed class EdlHardwareIdentity
{
    internal EdlHardwareIdentity(DeviceProfile profile, string serial, string instanceId)
    {
        Profile = profile;
        BusSerialHex = serial;
        DeviceInstanceId = instanceId;
    }

    public DeviceProfile Profile { get; }
    public string BusSerialHex { get; }
    public string DeviceInstanceId { get; }
}

/// <summary>The selected 9008 endpoint replied in Firehose instead of returning a Sahara identity.</summary>
public sealed class FirehoseActiveException(string serial) : InvalidOperationException(
    CoreLocalization.T("Edl.FirehoseActive", serial)) { }

/// <summary>A raw, endpoint-consistent Sahara identity, independent of any profile catalog.</summary>
public sealed record EdlRawIdentity(
    string BusSerialHex,
    string DeviceInstanceId,
    string FullHardwareId);

/// <summary>
/// Identifies the sole 9008 endpoint through Sahara without uploading a loader.
/// A matching hardware ID does not establish official Armada support or Firehose readiness.
/// </summary>
public static class EdlHardwareDetection
{
    /// <summary>The reviewed identity marker; only a line starting with it is considered at all.</summary>
    private const string IdentityMarker = "ARMADA_EDL_IDENTITY_V1";

    private const string ZeroSerial = "00000000";
    private const string BroadcastSerial = "FFFFFFFF";
    private const string ZeroHardwareId = "0000000000000000";
    private const string BroadcastHardwareId = "FFFFFFFFFFFFFFFF";

    private static readonly TimeSpan IdentifyTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The complete identity line: the marker, one space, <c>serial=</c> followed by exactly eight hex digits,
    /// one space, <c>hwid=</c> followed by exactly sixteen hex digits, and nothing else on the line.
    /// </summary>
    private static readonly Regex IdentityLineRegex = new(
        @"\AARMADA_EDL_IDENTITY_V1 serial=(?<sn>[0-9A-Fa-f]{8}) hwid=(?<hwid>[0-9A-Fa-f]{16})\z",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// Returns the unique complete profile matching the full hardware ID. The PnP instance and bus
    /// serial must remain unchanged across the single identify command; the reported Sahara serial
    /// must match the bus serial. Zero and broadcast identifiers are rejected.
    /// </summary>
    /// <param name="clientPath">
    /// Fully qualified path of the staged EDL client. The file must exist; its content is not read or pinned
    /// here because the caller already loaded it through <see cref="EdlToolchain.LoadAsync"/>.
    /// </param>
    /// <param name="runner">Runner for the staged EDL client.</param>
    /// <param name="discovery">Endpoint source for the before and after identity checks.</param>
    /// <param name="expectedBusSerialHex">
    /// Optional caller expectation: exactly eight hex digits, never trimmed, enforced at the first endpoint
    /// read before any command exists.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels identification.
    /// </param>
    /// <returns>The single complete built-in profile whose full hardware id was reported.</returns>
    /// <exception cref="ArgumentException"><paramref name="clientPath"/> is blank or not fully qualified.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="runner"/> or <paramref name="discovery"/> is null.</exception>
    /// <exception cref="FileNotFoundException">The client file does not exist.</exception>
    /// <exception cref="InvalidOperationException">The endpoint, command result or identity is not accepted.</exception>
    public static async Task<DeviceProfile> DetectAsync(
        string clientPath,
        ICommandRunner runner,
        IEdlEndpointDiscovery discovery,
        string? expectedBusSerialHex = null,
        CancellationToken cancellationToken = default) =>
        (await DetectIdentityAsync(clientPath, runner, discovery, expectedBusSerialHex, cancellationToken)
            .ConfigureAwait(false)).Profile;

    public static async Task<EdlHardwareIdentity> DetectIdentityAsync(
        string clientPath,
        ICommandRunner runner,
        IEdlEndpointDiscovery discovery,
        string? expectedBusSerialHex = null,
        CancellationToken cancellationToken = default)
    {
        EdlRawIdentity raw = await DetectRawIdentityAsync(
            clientPath, runner, discovery, expectedBusSerialHex, cancellationToken).ConfigureAwait(false);
        return new EdlHardwareIdentity(
            ResolveProfile(raw.FullHardwareId), raw.BusSerialHex, raw.DeviceInstanceId);
    }

    /// <summary>
    /// Reads the present endpoint's serial and full Sahara hardware id without requiring a pre-existing
    /// profile. The caller may bind a model-matched loader template to this identity before upload.
    /// </summary>
    public static async Task<EdlRawIdentity> DetectRawIdentityAsync(
        string clientPath,
        ICommandRunner runner,
        IEdlEndpointDiscovery discovery,
        string? expectedBusSerialHex = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(clientPath))
        {
            throw new ArgumentException("A non-blank EDL client path is required.", nameof(clientPath));
        }

        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(discovery);

        if (!Path.IsPathFullyQualified(clientPath))
        {
            throw new ArgumentException(
                $"The EDL client path '{clientPath}' must be fully qualified.", nameof(clientPath));
        }

        if (!File.Exists(clientPath))
        {
            throw new FileNotFoundException(
                $"The EDL client '{clientPath}' does not exist; a staged client file is required.",
                clientPath);
        }

        cancellationToken.ThrowIfCancellationRequested();

        // The endpoint comes first: an absent, ambiguous or serial-less device never starts a process.
        (EdlEndpoint before, string busSerial) = EdlEndpointReader.ReadEndpoint(discovery, expectedBusSerialHex);

        cancellationToken.ThrowIfCancellationRequested();

        ProcessCommand command = new(
            clientPath,
            new[] { "--pid", "9008", "--loglevel", "Debug", "identify" },
            IdentifyTimeout)
        {
            WorkingDirectory = Path.GetDirectoryName(clientPath),
        };

        ProcessResult result = await runner.RunAsync(command, cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        if (result.ExitCode != 0)
        {
            string[] lines = (result.StandardOutput + "\n" + result.StandardError).Split('\n');
            if (lines.Any(line => line.TrimEnd().EndsWith(
                "[DEBUG] Device returned Firehose XML while probing Sahara command mode.", StringComparison.Ordinal)))
            {
                EdlSession.ReadSelectedBusSerial(lines, busSerial);
                RequireSameEndpoint(discovery, busSerial, before.DeviceInstanceId);
                throw new FirehoseActiveException(busSerial);
            }

            throw new InvalidOperationException(
                $"The EDL identify command exited with code {result.ExitCode}: {Describe(result)}");
        }

        (string serialHex, string hardwareIdHex) = ReadIdentity(result.StandardOutput);

        // The transport must not have changed under the command, otherwise the identity belongs to nothing.
        (EdlEndpoint after, string afterSerial) = EdlEndpointReader.ReadEndpoint(discovery);

        if (!string.Equals(after.DeviceInstanceId, before.DeviceInstanceId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"The present EDL instance changed from '{before.DeviceInstanceId}' to " +
                $"'{after.DeviceInstanceId}' while the identify command ran.");
        }

        if (!string.Equals(afterSerial, busSerial, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"The present EDL bus serial changed from {busSerial} to {afterSerial} while the identify " +
                "command ran.");
        }

        if (!string.Equals(serialHex, afterSerial, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"The identify command reported serial {serialHex}, but the present EDL endpoint reports " +
                $"{afterSerial}.");
        }

        return new EdlRawIdentity(serialHex, after.DeviceInstanceId, hardwareIdHex);
    }

    /// <summary>
    /// Exactly one stdout line may contain the marker and it must match the complete identity format.
    /// Returns the serial and hardware ID in uppercase.
    /// </summary>
    private static (string SerialHex, string HardwareIdHex) ReadIdentity(string? standardOutput)
    {
        string? serial = null;
        string? hardwareId = null;
        int identities = 0;

        foreach (string rawLine in (standardOutput ?? string.Empty).Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');

            if (line.IndexOf(IdentityMarker, StringComparison.Ordinal) < 0)
            {
                continue;
            }

            identities++;

            Match match = IdentityLineRegex.Match(line);
            if (!match.Success)
            {
                throw new InvalidOperationException(
                    $"The EDL identify output carries a malformed identity line: '{line}'.");
            }

            if (identities > 1)
            {
                throw new InvalidOperationException(
                    "The EDL identify output reports more than one identity line; exactly one is required.");
            }

            serial = match.Groups["sn"].Value.ToUpperInvariant();
            hardwareId = match.Groups["hwid"].Value.ToUpperInvariant();
        }

        if (identities == 0)
        {
            throw new InvalidOperationException(
                $"The EDL identify command did not report a {IdentityMarker} identity line on standard output.");
        }

        if (string.Equals(serial, ZeroSerial, StringComparison.Ordinal) ||
            string.Equals(serial, BroadcastSerial, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"The identify command reported an unusable serial {serial} (zero or broadcast).");
        }

        if (string.Equals(hardwareId, ZeroHardwareId, StringComparison.Ordinal) ||
            string.Equals(hardwareId, BroadcastHardwareId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"The identify command reported an unusable hardware id {hardwareId} (zero or broadcast).");
        }

        return (serial!, hardwareId!);
    }

    /// <summary>Never select the first profile for a shared HWID on the hardware-only path.</summary>
    public static DeviceProfile? ResolveKnownProfile(string hardwareIdHex) =>
        ResolveKnownProfile(hardwareIdHex, null);

    /// <summary>Only use the Android model from the entry that proved this same 9008 endpoint.</summary>
    public static DeviceProfile? ResolveKnownProfile(EdlRawIdentity identity, EdlEntryResult entry)
    {
        if (!string.Equals(identity.DeviceInstanceId, entry.Endpoint.DeviceInstanceId, StringComparison.OrdinalIgnoreCase) ||
            EdlSerial.NormalizeBusSerial(identity.BusSerialHex, "Sahara serial") !=
                EdlSerial.NormalizeBusSerial(entry.BusSerialHex, "entry serial") ||
            !string.Equals(EdlSerial.ParseEndpointBusSerial(entry.Endpoint.BusReportedDeviceDescription),
                identity.BusSerialHex, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(CoreLocalization.T("RecoveryProfile.EndpointChanged"));
        }

        return ResolveKnownProfile(identity.FullHardwareId, entry.AndroidIdentity?.Model);
    }

    private static DeviceProfile? ResolveKnownProfile(string hardwareIdHex, string? androidModel)
    {
        DeviceProfile[] matches = DeviceProfileCatalog.GetProfiles()
            .Where(profile => profile.IsComplete &&
                string.Equals(profile.FullHardwareId, hardwareIdHex, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (matches.Length == 0)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(androidModel))
        {
            return matches.Length == 1 ? matches[0] : throw new InvalidOperationException(
                CoreLocalization.T("RecoveryProfile.SharedHardwareId", hardwareIdHex));
        }

        ArmadaSupportedDevice? device = ArmadaDeviceCatalog.FindByAndroidModel(androidModel);
        DeviceProfile[] exact = matches.Where(profile => device is not null &&
            device.MatchesAndroidModel(profile.Model) &&
            string.Equals(device.Soc, profile.Soc, StringComparison.OrdinalIgnoreCase)).ToArray();
        return exact.Length == 1 ? exact[0] : throw new InvalidOperationException(
            CoreLocalization.T("RecoveryProfile.ModelNotUnique", androidModel, hardwareIdHex));
    }

    private static void RequireSameEndpoint(IEdlEndpointDiscovery discovery, string serial, string instance)
    {
        var (endpoint, _) = EdlEndpointReader.ReadEndpoint(discovery, serial);
        if (!string.Equals(instance, endpoint.DeviceInstanceId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(CoreLocalization.T("RecoveryProfile.EndpointChanged"));
        }
    }

    /// <summary>Only an acknowledged EDL re-entry followed by a fresh Sahara identity can resume setup.</summary>
    public static async Task<(EdlRawIdentity Identity, EdlEntryResult Entry)> DetectManualIdentityAsync(
        string clientPath, ICommandRunner runner, IEdlEndpointDiscovery discovery, EdlEntryResult entry,
        Func<string, bool> confirmReentry, CancellationToken token)
    {
        string serial = entry.BusSerialHex;
        RequireSameEndpoint(discovery, serial, entry.Endpoint.DeviceInstanceId);
        try
        {
            var identity = await DetectRawIdentityAsync(clientPath, runner, discovery, serial, token);
            return (identity, entry);
        }
        catch (FirehoseActiveException)
        {
            if (!confirmReentry(serial))
            {
                throw;
            }
        }

        token.ThrowIfCancellationRequested();
        RequireSameEndpoint(discovery, serial, entry.Endpoint.DeviceInstanceId);
        var command = new ProcessCommand(clientPath,
            new[] { "reset", "--mode", "Edl", "--delay", "0", "--vid", "05C6", "--pid", "9008", "--loglevel", "Debug" },
            TimeSpan.FromSeconds(30)) { WorkingDirectory = Path.GetDirectoryName(clientPath) };
        ProcessResult reset = await runner.RunAsync(command, token);
        try
        {
            EdlSession.ValidateResetResult(reset, serial, "Edl");
        }
        catch (InvalidOperationException failure)
        {
            throw new IOException(CoreLocalization.T("Edl.ReentryUnconfirmed"), failure);
        }

        var waiter = new EdlEntry(clientPath, runner, discovery);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), token);
            // A deliberate re-enumeration may assign a new PnP instance. Bind to the unique
            // endpoint with the original bus serial, then verify it was stable during identify.
            EdlEntryResult reconnect = await waiter.WaitForManualEntryAsync(serial, token);
            try
            {
                var identity = await DetectRawIdentityAsync(clientPath, runner, discovery, serial, token);
                if (!string.Equals(reconnect.Endpoint.DeviceInstanceId, identity.DeviceInstanceId,
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(CoreLocalization.T("RecoveryProfile.EndpointChanged"));
                }

                return (identity, reconnect);
            }
            catch (FirehoseActiveException)
            {
                // Windows can still expose the previous interface briefly after the power acknowledgement.
            }
        }

        throw new IOException(CoreLocalization.T("Edl.ReentryUnconfirmed"));
    }

    private static DeviceProfile ResolveProfile(string hardwareIdHex) =>
        ResolveKnownProfile(hardwareIdHex) ?? throw new InvalidOperationException(
            $"The reported hardware id {hardwareIdHex} matches no complete built-in EDL profile.");

    /// <summary>The captured error text if there is any, otherwise whatever the command printed.</summary>
    private static string Describe(ProcessResult result)
    {
        string error = (result.StandardError ?? string.Empty).Trim();
        if (error.Length > 0)
        {
            return error;
        }

        string output = (result.StandardOutput ?? string.Empty).Trim();
        return output.Length > 0 ? output : "the command produced no diagnostic output";
    }
}
