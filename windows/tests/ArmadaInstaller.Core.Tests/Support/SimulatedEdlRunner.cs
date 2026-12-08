using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ArmadaInstaller.Core.Edl;

namespace ArmadaInstaller.Core.Tests.Support;

/// <summary>Failure modes the simulated runner can inject; the default is the honest device.</summary>
public enum SimulatedFailure
{
    None,
    ExitNonZero,
    HardErrorLine,
    Nak,
    MissingFinalAck,
    WrongReadPlan,
    WrongSelectedSerial,
    NoStorageInfo,
    NoSelectedDevice,
    WrongWriteRange,
    FakeWriteAck,
    Hang,
    DeviceNotInEdl,
}

/// <summary>
/// A fake <see cref="ICommandRunner"/> that speaks the edl-ng CLI text contract against a
/// <see cref="SimulatedEdlDevice"/>. It parses the exact argv the session builds, mutates only the
/// simulated device, prints the marker lines the session validates, and keeps the Sahara/loader
/// session state honest (the loader uploads once per 9008 entry and is lost on reset).
/// </summary>
public sealed class SimulatedEdlRunner : ICommandRunner
{
    private readonly SimulatedEdlDevice _device;
    private readonly object _gate = new();
    private bool _loaderLoaded;

    public SimulatedEdlRunner(SimulatedEdlDevice device)
    {
        _device = device;
    }

    /// <summary>Active failure injection for every command.</summary>
    public SimulatedFailure Failure { get; set; } = SimulatedFailure.None;

    /// <summary>Rejects only the next reset, after all preceding install commands have succeeded.</summary>
    public bool FailNextReset { get; set; }

    /// <summary>Counts runner invocations, including refused ones.</summary>
    public int Invocations { get; private set; }

    /// <summary>True while the simulated Sahara loader is uploaded; a reset clears it.</summary>
    public bool LoaderLoaded => _loaderLoaded;

    public Task<ProcessResult> RunAsync(ProcessCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            Invocations++;

            if (Failure == SimulatedFailure.Hang)
            {
                throw new TimeoutException("The simulated device hung before producing output.");
            }

            // The identify command places its subcommand last (["--pid","9008",...,"identify"]);
            // every other command places it first. Support both layouts.
            string op = command.Arguments[0].StartsWith("--", StringComparison.Ordinal)
                ? command.Arguments[^1]
                : command.Arguments[0];
            var argv = new Argv(command.Arguments);
            var lines = new List<string>();

            if (op == "identify")
            {
                return Task.FromResult(RunIdentify(lines));
            }

            RequireLoaderArgv(argv);

            if (Failure == SimulatedFailure.DeviceNotInEdl)
            {
                return Task.FromResult(Result(1, new[] { "[ERROR] No EDL device is present." }));
            }

            if (!_device.InEdlMode)
            {
                return Task.FromResult(Result(1, new[] { "[ERROR] The device left 9008 mode." }));
            }

            switch (op)
            {
                case "printgpt":
                    return Task.FromResult(RunPrintGpt(argv, lines));
                case "read-sector":
                    return Task.FromResult(RunReadSector(argv, lines));
                case "write-sector":
                    return Task.FromResult(RunWriteSector(argv, lines));
                case "erase-sector":
                    return Task.FromResult(RunEraseSector(argv, lines));
                case "reset":
                    if (FailNextReset)
                    {
                        FailNextReset = false;
                        return Task.FromResult(Result(1, new[] { "[ERROR] The reset command failed." }));
                    }
                    return Task.FromResult(RunReset(lines));
                default:
                    return Task.FromResult(Result(
                        2,
                        new[] { "[ERROR] Unknown simulated command '" + op + "'." }));
            }
        }
    }

    // ------------------------------------------------------------------ identify

    private ProcessResult RunIdentify(List<string> lines)
    {
        if (!_device.InEdlMode)
        {
            return Result(1, new[] { "[ERROR] No EDL device is present." });
        }

        lines.Add("[INFO] Qualcomm EDL device selected: QUSB_BULK_CID:045A_SN:" + _device.SerialHex);
        // The identity line is printed bare: the detector rejects prefixed or decorated variants.
        lines.Add("ARMADA_EDL_IDENTITY_V1 serial=" + _device.SerialHex + " hwid=" + _device.HardwareIdHex);
        return Result(0, lines);
    }

    // ------------------------------------------------------------------ shared sections

    private void RequireLoaderArgv(Argv argv)
    {
        if (argv.Value("--loader") is null)
        {
            throw new InvalidOperationException("The simulated client requires a --loader argument.");
        }
    }

    private void AddSelection(List<string> lines, bool wrongSerial)
    {
        string serial = wrongSerial ? "DEADBEEF" : _device.SerialHex;
        lines.Add("[INFO] Found Qualcomm EDL device (not selected): SN:FFFF0000");
        lines.Add("[INFO] Qualcomm EDL device selected: QUSB_BULK_CID:045A_SN:" + serial);
        lines.Add("[INFO] Bus Name: \\??\\USB#VID_05C6&PID_9008#SN:" + serial);
    }

    private void AddSaharaIfFresh(List<string> lines)
    {
        if (_loaderLoaded)
        {
            return;
        }

        lines.Add("[INFO] Sahara: connecting ...");
        lines.Add("[INFO] Serial Number: " + _device.SerialHex);
        lines.Add("[INFO] HWID: " + _device.HardwareIdHex);
        lines.Add("[INFO] Loader uploaded and started successfully via Sahara.");
        _loaderLoaded = true;
    }

    private void AddStorageInfo(List<string> lines, int lun, bool include = true)
    {
        if (!include)
        {
            return;
        }

        var (sectorSize, totalSectors) = _device.Geometry(lun);
        lines.Add("[DEBUG] Getting Storage Info for LUN " + lun.ToString(CultureInfo.InvariantCulture));
        lines.Add(string.Format(
            CultureInfo.InvariantCulture,
            "[DEBUG] Using sector size: {0} bytes for LUN {1}.",
            sectorSize,
            lun));
        lines.Add(string.Format(
            CultureInfo.InvariantCulture,
            "[DEBUG] DEVPRG LOG: {{\"storage_info\": {{\"total_blocks\": {0}, \"block_size\": {1}, \"mem_type\": \"UFS\"}}}}",
            totalSectors,
            sectorSize));
    }

    // ------------------------------------------------------------------ operations

    private ProcessResult RunPrintGpt(Argv argv, List<string> lines)
    {
        int lun = int.Parse(argv.Value("--lun") ?? throw new InvalidOperationException("printgpt needs --lun"), CultureInfo.InvariantCulture);

        ApplyInjectedFailure(lines);

        AddSelection(lines, Failure == SimulatedFailure.WrongSelectedSerial);
        AddSaharaIfFresh(lines);

        bool readAcked = Failure != SimulatedFailure.HardErrorLine && Failure != SimulatedFailure.Nak;
        if (readAcked)
        {
            lines.Add("[DEBUG] Read command ACKed, raw mode enabled.");
            AddStorageInfo(lines, lun, include: Failure != SimulatedFailure.NoStorageInfo);
            lines.Add("--- GPT Header LUN " + lun.ToString(CultureInfo.InvariantCulture) + " ---");
            lines.Add("[DEBUG] Final ACK received for Read operation.");
        }

        if (Failure != SimulatedFailure.None)
        {
            return FailOrZero(lines);
        }

        return Result(0, lines);
    }

    private ProcessResult RunReadSector(Argv argv, List<string> lines)
    {
        long start = long.Parse(argv.Positional(0), CultureInfo.InvariantCulture);
        long count = long.Parse(argv.Positional(1), CultureInfo.InvariantCulture);
        string path = argv.Positional(2);
        int lun = int.Parse(argv.Value("--lun") ?? throw new InvalidOperationException("read-sector needs --lun"), CultureInfo.InvariantCulture);

        ApplyInjectedFailure(lines);

        AddSelection(lines, Failure == SimulatedFailure.WrongSelectedSerial);
        AddSaharaIfFresh(lines);

        bool readAcked = Failure != SimulatedFailure.HardErrorLine && Failure != SimulatedFailure.Nak;
        if (readAcked)
        {
            lines.Add("[DEBUG] Read command ACKed, raw mode enabled.");
            AddStorageInfo(lines, lun, include: Failure != SimulatedFailure.NoStorageInfo);

            var (sectorSize, _) = _device.Geometry(lun);
            long bytes = count * sectorSize;
            if (Failure == SimulatedFailure.WrongReadPlan)
            {
                lines.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    "[DEBUG] Preparing to read {0} sectors (LBA {1} to {2}, {3} bytes) from LUN {4} into '{5}'",
                    count + 1,
                    start,
                    start + count,
                    bytes,
                    lun,
                    path));
            }
            else
            {
                lines.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    "[DEBUG] Preparing to read {0} sectors (LBA {1} to {2}, {3} bytes) from LUN {4} into '{5}'",
                    count,
                    start,
                    start + count - 1,
                    bytes,
                    lun,
                    path));
            }

            byte[] payload;
            try
            {
                payload = _device.ReadSectors(lun, start, count);
            }
            catch (InvalidOperationException exception)
            {
                return Result(1, new[] { "[ERROR] " + exception.Message });
            }

            if (Failure != SimulatedFailure.MissingFinalAck)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, payload);
                lines.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    "[DEBUG] Successfully read and wrote {0} bytes in 1.0s.",
                    bytes));
                lines.Add("[DEBUG] Final ACK received for Read operation.");
            }
            else
            {
                lines.Add("[DEBUG] Successfully read and wrote " +
                    bytes.ToString(CultureInfo.InvariantCulture) + " bytes in 1.0s.");
                // The final ACK is deliberately omitted.
            }
        }

        return FailOrZero(lines);
    }

    private ProcessResult RunWriteSector(Argv argv, List<string> lines)
    {
        long start = long.Parse(argv.Positional(0), CultureInfo.InvariantCulture);
        string path = argv.Positional(1);
        int lun = int.Parse(argv.Value("--lun") ?? throw new InvalidOperationException("write-sector needs --lun"), CultureInfo.InvariantCulture);

        ApplyInjectedFailure(lines);

        var (sectorSize, _) = _device.Geometry(lun);
        byte[] payload = File.ReadAllBytes(path);
        long count = payload.Length / sectorSize;

        AddSelection(lines, Failure == SimulatedFailure.WrongSelectedSerial);
        AddSaharaIfFresh(lines);
        AddStorageInfo(lines, lun);

        long describedCount = Failure == SimulatedFailure.WrongWriteRange ? count + 1 : count;
        lines.Add(string.Format(
            CultureInfo.InvariantCulture,
            "[DEBUG] Writing {0} sectors ({1} bytes) to LUN {2}, starting at sector {3}",
            describedCount,
            payload.Length,
            lun,
            start));
        lines.Add("[DEBUG] Raw data stream (" + payload.Length.ToString(CultureInfo.InvariantCulture) + " bytes) sent");

        bool accepted = Failure != SimulatedFailure.HardErrorLine && Failure != SimulatedFailure.Nak;
        if (accepted && Failure == SimulatedFailure.FakeWriteAck)
        {
            // The tool reports success but nothing reached the device: the readback must expose this.
            lines.Add("[DEBUG] Program command ACKed, raw mode enabled.");
            lines.Add("[DEBUG] Program operation successful (final ACK received).");
            return Result(0, lines);
        }

        if (accepted)
        {
            _device.WriteSectors(lun, start, payload);
            _device.Commands.Add(new SimulatedDeviceCommand(
                "write-sector", lun, start, count, payload.Length, path, Accepted: true));
            lines.Add("[DEBUG] Program command ACKed, raw mode enabled.");
            lines.Add("[DEBUG] Program operation successful (final ACK received).");
        }
        else
        {
            lines.Add(Failure == SimulatedFailure.Nak
                ? "[ERROR] NAK from device; the program operation was not accepted."
                : "[ERROR] The program operation failed.");
        }

        return FailOrZero(lines);
    }

    private ProcessResult RunEraseSector(Argv argv, List<string> lines)
    {
        long start = long.Parse(argv.Positional(0), CultureInfo.InvariantCulture);
        long count = long.Parse(argv.Positional(1), CultureInfo.InvariantCulture);
        int lun = int.Parse(argv.Value("--lun") ?? throw new InvalidOperationException("erase-sector needs --lun"), CultureInfo.InvariantCulture);

        ApplyInjectedFailure(lines);

        var (sectorSize, _) = _device.Geometry(lun);
        AddSelection(lines, Failure == SimulatedFailure.WrongSelectedSerial);
        AddSaharaIfFresh(lines);
        AddStorageInfo(lines, lun);

        bool accepted = Failure != SimulatedFailure.HardErrorLine && Failure != SimulatedFailure.Nak;
        if (accepted)
        {
            _device.EraseSectors(lun, start, count);
            _device.Commands.Add(new SimulatedDeviceCommand(
                "erase-sector", lun, start, count, count * sectorSize, null, Accepted: true));
            lines.Add(string.Format(
                CultureInfo.InvariantCulture,
                "[DEBUG] Attempting to erase {0} sectors starting at LBA {1} on LUN {2}...",
                count,
                start,
                lun));
            lines.Add("[DEBUG] Erase command ACKed.");
            lines.Add(string.Format(
                CultureInfo.InvariantCulture,
                "[DEBUG] Successfully erased {0} sectors in 0.5s.",
                count));
        }
        else
        {
            lines.Add(Failure == SimulatedFailure.Nak
                ? "[ERROR] NAK from device; the erase was not accepted."
                : "[ERROR] The erase failed.");
        }

        return FailOrZero(lines);
    }

    private ProcessResult RunReset(List<string> lines)
    {
        ApplyInjectedFailure(lines);
        AddSelection(lines, Failure == SimulatedFailure.WrongSelectedSerial);

        bool accepted = Failure != SimulatedFailure.HardErrorLine && Failure != SimulatedFailure.Nak;
        if (accepted)
        {
            lines.Add("[DEBUG] Power command 'Reset' sent successfully.");
            lines.Add("[DEBUG] Device should now be resetting.");
            _device.InEdlMode = false;
            _loaderLoaded = false;
        }
        else
        {
            lines.Add("[ERROR] The reset command failed.");
        }

        return FailOrZero(lines);
    }

    private void ApplyInjectedFailure(List<string> lines)
    {
        switch (Failure)
        {
            case SimulatedFailure.HardErrorLine:
                lines.Add("[ERROR] Simulated hard error from the EDL tool.");
                break;
            case SimulatedFailure.Nak:
                lines.Add("[INFO] Transfer NAK; the device refused the operation.");
                break;
        }
    }

    private ProcessResult FailOrZero(List<string> lines) =>
        Failure switch
        {
            SimulatedFailure.ExitNonZero => Result(1, lines),
            SimulatedFailure.HardErrorLine => Result(1, lines),
            SimulatedFailure.Nak => Result(1, lines),
            SimulatedFailure.NoSelectedDevice => Result(0, lines),
            _ => Result(0, lines),
        };

    private static ProcessResult Result(int exitCode, IEnumerable<string> lines) =>
        new(exitCode, string.Join("\n", lines), string.Empty);

    // ------------------------------------------------------------------ argv helpers

    private sealed class Argv
    {
        private readonly IReadOnlyList<string> _arguments;

        public Argv(IReadOnlyList<string> arguments)
        {
            _arguments = arguments;
        }

        /// <summary>The Nth positional argument before the first option.</summary>
        public string Positional(int index)
        {
            int seen = 0;
            for (int i = 1; i < _arguments.Count; i++)
            {
                string current = _arguments[i];
                if (current.StartsWith("--", StringComparison.Ordinal))
                {
                    i++;
                    continue;
                }

                if (seen == index)
                {
                    return current;
                }

                seen++;
            }

            throw new InvalidOperationException(
                "The simulated client did not find positional argument #" + index + ".");
        }

        public string? Value(string name)
        {
            for (int i = 1; i < _arguments.Count; i++)
            {
                if (string.Equals(_arguments[i], name, StringComparison.Ordinal))
                {
                    return i + 1 < _arguments.Count ? _arguments[i + 1] : null;
                }
            }

            return null;
        }
    }
}

/// <summary>
/// Fake endpoint source for tests: the list is manipulated directly by the test to model
/// plugging, unplugging and ambiguity.
/// </summary>
public sealed class FakeEdlEndpointDiscovery : IEdlEndpointDiscovery
{
    public List<EdlEndpoint> Present { get; } = new();

    public int ReadCount { get; private set; }

    public IReadOnlyList<EdlEndpoint> ReadPresent()
    {
        ReadCount++;
        return Present.ToList();
    }

    public static EdlEndpoint Endpoint(string serialHex, string instanceSuffix = "5&1234ABCD&0&1") =>
        new(
            "USB\\VID_05C6&PID_9008\\" + instanceSuffix,
            null,
            "QUSB_BULK_CID:045A_SN:" + serialHex.ToUpperInvariant());
}
