namespace ArmadaInstaller.Core.OpenAbl;

/// <summary>
/// SHA-256 pins published with the upstream OpenABL v1.2 GitHub release. These are independent of
/// the Armada image's own sidecar files. Armada's image carries an SM7750-named byte-identical copy
/// of the SM8750 payload, so both image paths intentionally use the same reviewed payload hash.
/// </summary>
public static class OpenAblReleasePins
{
    public const string Version = "1.2";
    public const string ReleaseUrl = "https://github.com/OpenHandheldCollective/OpenABL/releases/tag/v1.2";

    public static string RequireSha256(string soc) => soc switch
    {
        "SM7750" or "SM8750" => "0dba7b90d1a36e13977c00fec87f4f5ccc8f49b98864ad495a1ed04d35e33c3a",
        "SM8250" => "628dbff74f5b570b897c14725f2c36ff2ca5fe018998e2c248a3d15d906ccef9",
        "SM8550" => "2a2808d12f2d494ddd2c39093bbffa90bc43402050be1a87baf6a4c37c830163",
        "SM8650" => "303e389b1e3909074b42415276872c3fc0dcc997200918b4d055fd264b0736dc",
        _ => throw new InvalidDataException(CoreLocalization.T("OpenAbl.ReleasePinMissing", soc)),
    };
}
