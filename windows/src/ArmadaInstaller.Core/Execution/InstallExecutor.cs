using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ArmadaInstaller.Core.Edl;
using ArmadaInstaller.Core.Gpt;
using ArmadaInstaller.Core.Install;
using ArmadaInstaller.Core.OpenAbl;
using ArmadaInstaller.Core.Snapshot;

namespace ArmadaInstaller.Core.Execution;

/// <summary>
/// Executes one frozen install plan against the live session. Before the first write the executor
/// re-probes every configured LUN and requires the current GPT fingerprints to equal the frozen
/// snapshot's; any drift aborts with zero writes. Every payload write goes through the session's
/// independent readback verification, the new GPT is committed last (with both fragments read back
/// and decoded), and only then is the userdata head zeroed, mirroring the upstream order.
/// </summary>
public static class InstallExecutor
{
    public static async Task<InstallExecutionResult> ExecuteAsync(
        InstallPlan plan,
        EdlSession session,
        string scratchDirectory,
        bool confirmed,
        IProgress<string>? report = null,
        CancellationToken cancellationToken = default,
        bool resetAfterVerified = false)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(session);

        if (!confirmed)
        {
            throw new InvalidOperationException(CoreLocalization.T("Execute.ConfirmationRequired"));
        }

        if (!string.Equals(session.Binding.BusSerialHex, plan.Snapshot.SerialHex, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(session.Toolchain.Profile.ProfileId, plan.Snapshot.Profile.ProfileId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(CoreLocalization.T("Execute.SessionChanged"));
        }

        // The UI freezes plan.WorkDirectory but does not create its internal scratch child.
        // Creating it here is local-only and happens before any device command or write.
        Directory.CreateDirectory(scratchDirectory);

        DateTimeOffset started = DateTimeOffset.UtcNow;
        string journalPath = Path.Combine(
            scratchDirectory, $"install-journal-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.jsonl");
        var items = new List<InstallExecutionItem>();
        string? currentWriteId = null;
        string currentStage = "startup";
        bool writeCallInvoked = false;

        await using var journal = new StreamWriter(journalPath, append: false);

        async Task JournalAsync(string stage, object payload)
        {
            await journal.WriteLineAsync(JsonSerializer.Serialize(new
            {
                at = DateTimeOffset.UtcNow,
                stage,
                payload,
            })).ConfigureAwait(false);
            await journal.FlushAsync().ConfigureAwait(false);
        }

        try
        {
            currentStage = "local-payload-preflight";
            InstallWriteItem[] allWrites = AllWrites(plan).ToArray();
            foreach (InstallWriteItem write in allWrites)
            {
                await VerifyLocalPayloadAsync(write, cancellationToken).ConfigureAwait(false);
            }

            await JournalAsync("local-preflight-ok", new
            {
                writeCount = allWrites.Length,
                files = allWrites.Select(write => new
                {
                    id = write.Id,
                    bytes = write.LengthBytes,
                    sha256 = write.Sha256,
                }).ToList(),
            }).ConfigureAwait(false);

            // ---- pre-write re-check: the device must still match the frozen snapshot --------------
            currentStage = "device-preflight";
            report?.Report(CoreLocalization.T("Execute.DevicePreflight"));
            DeviceSnapshot snapshot = plan.Snapshot;
            int targetLun = snapshot.UserdataLun.Lun;

            if (!session.HasInitialSaharaProof)
            {
                await session.ProbeAsync(targetLun, initialLoader: true, cancellationToken).ConfigureAwait(false);
            }

            foreach (LunSnapshot expected in snapshot.Luns)
            {
                cancellationToken.ThrowIfCancellationRequested();

                EdlGeometry live = session.GeometryOf(expected.Lun)
                    ?? (await session.ProbeAsync(expected.Lun, initialLoader: false, cancellationToken).ConfigureAwait(false)).Geometry;

                if (live.SectorSize != expected.Geometry.SectorSize ||
                    live.TotalSectors != expected.Geometry.TotalSectors)
                {
                    throw new InvalidOperationException(CoreLocalization.T(
                        "Execute.GeometryChanged", expected.Lun));
                }

                GptTable current;
                try
                {
                    current = await DeviceSnapshotProbe.RereadGptAsync(
                        session, expected.Lun, scratchDirectory, cancellationToken).ConfigureAwait(false);
                }
                catch (InvalidDataException exception)
                {
                    throw new InvalidOperationException(CoreLocalization.T(
                        "Execute.GptUnreadable", expected.Lun), exception);
                }

                if (!string.Equals(current.SourceFingerprint, expected.Table.SourceFingerprint, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(CoreLocalization.T(
                        "Execute.GptChanged", expected.Lun));
                }
            }

            await VerifyOpenAblOriginalsAsync(plan, session, scratchDirectory, cancellationToken)
                .ConfigureAwait(false);

            await JournalAsync("preflight-ok", new
            {
                serial = session.Binding.BusSerialHex,
                luns = snapshot.Luns.Select(lun => lun.Lun).ToList(),
                openAbl = plan.OpenAblPreparation is null ? null : new
                {
                    plan.OpenAblPreparation.Model,
                    plan.OpenAblPreparation.Language,
                    plan.OpenAblPreparation.Rotation,
                    plan.OpenAblPreparation.OriginalAblASha256,
                    plan.OpenAblPreparation.OriginalAblBSha256,
                    plan.OpenAblPreparation.OriginalSettingsSha256,
                    plan.OpenAblPreparation.TargetSettingsSha256,
                },
            }).ConfigureAwait(false);

            // ---- OpenABL A/B + settings, then ESP, /boot and root -----------------------------------
            // Replacing ABL and setting its model/language happens before the destructive GPT/userdata
            // phase, matching the official installer's bootloader-first order.
            foreach (InstallWriteItem write in plan.OpenAblWrites.Concat(plan.PayloadWrites))
            {
                cancellationToken.ThrowIfCancellationRequested();
                currentStage = "openabl-or-payload-write";
                currentWriteId = write.Id;
                writeCallInvoked = false;
                report?.Report($"{write.Description}…");
                await JournalAsync("intent", new
                {
                    id = write.Id,
                    lun = write.Lun,
                    start = write.StartSector,
                    count = write.SectorCount,
                }).ConfigureAwait(false);

                InstallExecutionItem item = await WriteAndVerifyAsync(
                    session,
                    scratchDirectory,
                    write,
                    () => writeCallInvoked = true,
                    cancellationToken).ConfigureAwait(false);
                items.Add(item);
                await JournalAsync("verified", new
                {
                    id = write.Id,
                    sha256 = item.ReadbackSha256,
                }).ConfigureAwait(false);
                currentWriteId = null;
                currentStage = "between-writes";
                writeCallInvoked = false;
            }

            // ---- GPT commit: primary then backup, each independently verified ----------------------
            foreach (InstallWriteItem write in new[] { plan.GptPrimaryWrite, plan.GptBackupWrite })
            {
                cancellationToken.ThrowIfCancellationRequested();
                currentStage = "gpt-commit";
                currentWriteId = write.Id;
                writeCallInvoked = false;
                report?.Report($"{write.Description}…");
                await JournalAsync("intent", new
                {
                    id = write.Id,
                    lun = write.Lun,
                    start = write.StartSector,
                    count = write.SectorCount,
                }).ConfigureAwait(false);

                InstallExecutionItem item = await WriteAndVerifyAsync(
                    session,
                    scratchDirectory,
                    write,
                    () => writeCallInvoked = true,
                    cancellationToken).ConfigureAwait(false);
                items.Add(item);
                await JournalAsync("verified", new
                {
                    id = write.Id,
                    sha256 = item.ReadbackSha256,
                }).ConfigureAwait(false);
                currentWriteId = null;
                currentStage = "between-writes";
                writeCallInvoked = false;
            }

            // ---- read back and decode the new table ------------------------------------------------
            currentStage = "gpt-decode";
            report?.Report(CoreLocalization.T("Execute.NewGptReadback"));
            GptTable committed = await DeviceSnapshotProbe.RereadGptAsync(
                session, targetLun, scratchDirectory, cancellationToken).ConfigureAwait(false);
            VerifyNewTable(committed, plan, targetLun);

            await JournalAsync("gpt-decoded", new
            {
                fingerprint = committed.SourceFingerprint,
                partitions = committed.Partitions.Select(partition => new
                {
                    partition.Number,
                    partition.Name,
                    partition.StartSector,
                    partition.SectorCount,
                }).ToList(),
            }).ConfigureAwait(false);

            // ---- the fresh-mode reset: zero the userdata head --------------------------------------
            currentStage = "userdata-zero";
            currentWriteId = plan.UserdataZeroWrite.Id;
            writeCallInvoked = false;
            report?.Report($"{plan.UserdataZeroWrite.Description}…");
            await JournalAsync("intent", new
            {
                id = plan.UserdataZeroWrite.Id,
                lun = plan.UserdataZeroWrite.Lun,
                start = plan.UserdataZeroWrite.StartSector,
            }).ConfigureAwait(false);

            InstallExecutionItem zeroItem = await WriteAndVerifyAsync(
                session,
                scratchDirectory,
                plan.UserdataZeroWrite,
                () => writeCallInvoked = true,
                cancellationToken).ConfigureAwait(false);
            items.Add(zeroItem);
            await JournalAsync("verified", new
            {
                id = zeroItem.Id,
                sha256 = zeroItem.ReadbackSha256,
            }).ConfigureAwait(false);
            currentWriteId = null;
            currentStage = "writes-verified";
            writeCallInvoked = false;

            bool resetAccepted = false;
            string? resetFailure = null;
            if (resetAfterVerified)
            {
                report?.Report(CoreLocalization.T("Execute.Resetting"));
                try
                {
                    EdlResetEvidence reset = await session.ResetAsync(cancellationToken).ConfigureAwait(false);
                    resetAccepted = reset.CommandAccepted;
                    if (!resetAccepted)
                    {
                        throw new IOException(CoreLocalization.T("Execute.ResetRefused"));
                    }

                    await JournalAsync("reset-accepted", new
                    {
                        mode = "Reset",
                        delaySeconds = 1,
                    }).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    // All writes are already verified. A reset failure must not turn that result into
                    // an ambiguous installation failure; return it separately so the UI can direct
                    // the user to power the device on manually when needed.
                    resetFailure = exception.Message;
                    await JournalAsync("reset-failed", new
                    {
                        writesVerified = true,
                        message = exception.Message,
                    }).ConfigureAwait(false);
                }
            }

            report?.Report(resetAccepted
                ? CoreLocalization.T("Execute.CompleteReset")
                : CoreLocalization.T("Execute.Complete"));
            return new InstallExecutionResult(
                started,
                DateTimeOffset.UtcNow,
                items,
                GptVerified: true,
                ResetAccepted: resetAccepted,
                ResetFailure: resetFailure);
        }
        catch (Exception exception)
        {
            await JournalAsync("failed", new
            {
                stage = currentStage,
                currentWriteId,
                writeCallInvoked,
                outcomeUnknown = writeCallInvoked,
                verifiedWrites = items.Select(item => item.Id).ToList(),
                errorType = exception.GetType().FullName,
                message = exception.Message,
            }).ConfigureAwait(false);
            throw;
        }
    }

    private static IEnumerable<InstallWriteItem> AllWrites(InstallPlan plan)
    {
        foreach (InstallWriteItem write in plan.OpenAblWrites.Concat(plan.PayloadWrites))
        {
            yield return write;
        }

        yield return plan.GptPrimaryWrite;
        yield return plan.GptBackupWrite;
        yield return plan.UserdataZeroWrite;
    }

    private static async Task VerifyLocalPayloadAsync(
        InstallWriteItem write,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(write.SourcePath))
        {
            throw new IOException(CoreLocalization.T("Execute.PayloadMissing", write.Id, write.SourcePath));
        }

        await using FileStream stream = new(
            write.SourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length != write.LengthBytes)
        {
            throw new IOException(CoreLocalization.T(
                "Execute.PayloadLengthMismatch", write.Id, stream.Length, write.LengthBytes));
        }

        byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        string actual = Convert.ToHexStringLower(hash);
        if (!string.Equals(actual, write.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException(CoreLocalization.T(
                "Execute.PayloadHashMismatch", write.Id, actual, write.Sha256));
        }
    }

    private static async Task VerifyOpenAblOriginalsAsync(
        InstallPlan plan,
        EdlSession session,
        string scratchDirectory,
        CancellationToken cancellationToken)
    {
        OpenAblInstallPreparation? preparation = plan.OpenAblPreparation;
        if (preparation is null)
        {
            if (plan.OpenAblWrites.Count != 0)
            {
                throw new InvalidDataException(CoreLocalization.T("Execute.OpenAblPreparationMissing"));
            }

            return;
        }

        (string Id, string ExpectedSha256)[] originals =
        {
            ("openabl-abl-a", preparation.OriginalAblASha256),
            ("openabl-abl-b", preparation.OriginalAblBSha256),
            ("openabl-settings", preparation.OriginalSettingsSha256),
        };
        foreach ((string id, string expectedHash) in originals)
        {
            InstallWriteItem? write = plan.OpenAblWrites.SingleOrDefault(item => item.Id == id);
            if (write is null && id == "openabl-settings" &&
                string.Equals(
                    preparation.OriginalSettingsSha256,
                    preparation.TargetSettingsSha256,
                    StringComparison.Ordinal))
            {
                // A semantic no-op deliberately has no device write item.
                continue;
            }

            if (write is null)
            {
                throw new InvalidDataException(CoreLocalization.T("Execute.OpenAblWriteMissing", id));
            }

            string path = Path.Combine(scratchDirectory, $"preflight-{id}.bin");
            await session.ReadAsync(
                write.Lun,
                write.StartSector,
                write.SectorCount,
                path,
                progress: null,
                logPrefix: null,
                cancellationToken).ConfigureAwait(false);
            await using FileStream stream = new(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                1024 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            string actual = Convert.ToHexStringLower(
                await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
            if (!string.Equals(actual, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(CoreLocalization.T(
                    "Execute.OpenAblOriginalChanged", id));
            }
        }
    }

    private static async Task<InstallExecutionItem> WriteAndVerifyAsync(
        EdlSession session,
        string scratchDirectory,
        InstallWriteItem write,
        Action beforeDeviceCall,
        CancellationToken cancellationToken)
    {
        FileInfo file = new(write.SourcePath);
        if (file.Length != write.LengthBytes)
        {
            throw new IOException(CoreLocalization.T(
                "Execute.PayloadLengthMismatch", write.Id, file.Length, write.LengthBytes));
        }

        var claim = new VerifiedEdlFile(write.SourcePath, write.LengthBytes, write.Sha256);
        beforeDeviceCall();
        EdlReadbackEvidence evidence = await session.WriteAndVerifyAsync(
            write.Lun,
            write.StartSector,
            claim,
            scratchDirectory,
            null,
            null,
            cancellationToken).ConfigureAwait(false);

        if (!evidence.Verified)
        {
            throw new IOException(CoreLocalization.T("Execute.WriteVerificationFailed", write.Description));
        }

        return new InstallExecutionItem(
            write.Id,
            write.Description,
            write.StartSector,
            evidence.SectorCount,
            evidence.Write.Sha256,
            evidence.Readback.Sha256,
            evidence.Verified);
    }

    private static void VerifyNewTable(GptTable committed, InstallPlan plan, int targetLun)
    {
        var expectedByNumber = plan.NewTable.ToDictionary(spec => spec.Number, spec => spec);

        if (committed.Partitions.Count != expectedByNumber.Count)
        {
            throw new IOException(CoreLocalization.T(
                "Execute.GptCountMismatch", committed.Partitions.Count, expectedByNumber.Count));
        }

        foreach (GptPartition partition in committed.Partitions)
        {
            if (!expectedByNumber.TryGetValue(partition.Number, out GptPartitionSpec? expected))
            {
                throw new IOException(CoreLocalization.T("Execute.GptUnexpectedPartition", partition.Number));
            }

            bool matches =
                string.Equals(partition.Name, expected.Name, StringComparison.Ordinal) &&
                string.Equals(partition.TypeGuid, expected.TypeGuid, StringComparison.OrdinalIgnoreCase) &&
                partition.StartSector == expected.StartSector &&
                partition.SectorCount == expected.SectorCount &&
                string.Equals(partition.PartUuid, expected.PartUuid.ToString("D"), StringComparison.OrdinalIgnoreCase);

            if (!matches)
            {
                throw new IOException(CoreLocalization.T(
                    "Execute.GptPartitionMismatch", partition.Number, partition.Name));
            }
        }
    }
}
