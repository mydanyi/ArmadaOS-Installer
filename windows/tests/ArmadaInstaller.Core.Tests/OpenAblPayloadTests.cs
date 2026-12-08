using System;
using System.IO;
using System.Text;
using ArmadaInstaller.Core.OpenAbl;
using Xunit;

namespace ArmadaInstaller.Core.Tests;

public sealed class OpenAblPayloadTests
{
    private const string FileName = "abl_signed-SM8550.elf";
    private static readonly byte[] Payload = { 0x7F, 0x45, 0x4C, 0x46, 1, 2, 3, 4 };

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("")]
    public void Verify_accepts_one_exact_official_sidecar_record(string lineEnding)
    {
        string hash = Sha256Text.Hex(Payload);
        // Armada finalize-armada-image.sh uses printf '%s  %s': two spaces, as in sha256sum.
        byte[] sidecar = Encoding.ASCII.GetBytes(
            $"{hash.ToUpperInvariant()}  {FileName}{lineEnding}");

        Assert.Equal(hash, OpenAblPayload.Verify(Payload, sidecar, FileName));
    }

    [Fact]
    public void Verify_rejects_empty_payload_even_with_valid_empty_hash()
    {
        byte[] empty = Array.Empty<byte>();
        string hash = Sha256Text.Hex(empty);
        byte[] sidecar = Encoding.ASCII.GetBytes($"{hash}  {FileName}\n");

        Assert.Throws<InvalidDataException>(() => OpenAblPayload.Verify(empty, sidecar, FileName));
    }

    [Fact]
    public void Verify_rejects_hash_mismatch()
    {
        byte[] sidecar = Encoding.ASCII.GetBytes($"{new string('0', 64)}  {FileName}\n");

        InvalidDataException failure = Assert.Throws<InvalidDataException>(
            () => OpenAblPayload.Verify(Payload, sidecar, FileName));
        Assert.Contains("SHA-256", failure.Message);
    }

    [Fact]
    public void Verify_rejects_malformed_sidecars_without_substring_recovery()
    {
        string hash = Sha256Text.Hex(Payload);
        string[] malformed =
        {
            string.Empty,
            hash + "\n",
            $"{hash} {FileName}\n",
            $"{hash}  wrong-name.elf\n",
            $"{hash}  {FileName}\n\n",
            $" {hash}  {FileName}\n",
            $"{hash}  {FileName}\r",
            $"{hash[..63]}  {FileName}\n",
            $"{new string('g', 64)}  {FileName}\n",
            $"{hash}  {FileName} trailing\n",
        };

        foreach (string text in malformed)
        {
            byte[] sidecar = Encoding.UTF8.GetBytes(text);
            Assert.Throws<InvalidDataException>(
                () => OpenAblPayload.Verify(Payload, sidecar, FileName));
        }
    }
}
