# ArmadaOS Installer

**English** | [简体中文](README.zh-CN.md)

Armada Installer helps you run Android and [Armada OS](https://github.com/armada-os/armada) on the same ARM64 Android handheld. Back up the original system, decide how much internal storage to keep for Android, then choose which system to boot with OpenABL. If you only want more space for games, you can use the Linux partition of a microSD (TF) card for your Steam library while keeping Android storage on the same card.

## Which tool do I need?

| What you want to do | Where to start |
| --- | --- |
| Back up the handheld, install a dual-boot system, or restore a system backup to the original device from a PC | [Windows installation and recovery guide](windows/docs/README.md) (Chinese). The installer runs on x64 Windows 10 (build 19041 or later) or Windows 11 and connects to the handheld through Qualcomm 9008 mode. |
| Install to internal storage from an Armada OS installer SD card, or add a TF card to the game library | [Armada Installer Decky](https://github.com/mydanyi/Armada-Installer-Decky). Use the Decky panel on the handheld; no Steam sign-in is required. |

**Downloads**

- **Windows x64:** [Download Armada Installer v0.1.19 (.exe)](https://github.com/mydanyi/ArmadaOS-Installer/releases/download/v0.1.19/ArmadaInstaller-0.1.19.exe). The [release page](https://github.com/mydanyi/ArmadaOS-Installer/releases/tag/v0.1.19) also provides a ZIP containing the same EXE and a `SHA256SUMS.txt` file for verification. No separate .NET installation is required.
- **Decky plugin:** Get the [plugin ZIP](https://github.com/mydanyi/Armada-Installer-Decky/releases/latest) from the Decky repository. For the OS image itself, see the [Armada OS project](https://github.com/armada-os/armada).

## Windows: back up, install, restore

1. **Back up the original system.** Backup reads from the handheld without writing to it. It saves the partition table and the system partitions needed for recovery. Compressed chunks, a manifest and SHA-256 checksums go into one ZIP, which is reopened and verified. The backup excludes the contents of `userdata`, `cache`, `metadata` and `rawdump`. **It cannot restore your photos, game saves or app data.** Back those up separately before installing.
2. **Plan the dual-boot layout before writing.** Select an official image and choose how much space to keep for Android. The wizard calculates the image's SHA-256 (which you can compare with the official value), checks the image layout against the device's storage information, and shows what it will write or erase. **The Windows installation repartitions internal storage and erases Android user data.** Writing starts only after confirmation. The installer reads each write back from the device and compares it with the expected result instead of relying on the flashing tool's success message. After installation, use OpenABL to choose Android or Armada OS.
3. **Restore to the same handheld.** The wizard verifies the backup manifest and chunk hashes, then checks the connected device's identity and storage layout. It rejects backups from a different device. Restore overwrites the partitions listed in the confirmation summary and reads them back for verification.

The Windows wizard supports English and Simplified Chinese, with light and dark themes. It builds as a self-contained, single-file EXE; users do not need to install the .NET runtime separately.

## Decky: add a TF card to the game library

Use [Smart TF Card Allocator](https://github.com/ArmadaOS-Freedom/smart-tf-allocator) on Android to divide the space first. **A fresh allocation erases the whole card**, so back it up beforehand. Then select the card in Decky's **TF card game library** tab. The plugin formats only the Linux reserve as ext4 and leaves the Android partitions intact. A card that already holds an Armada library is remounted without reformatting. See the [plugin guide](https://github.com/mydanyi/Armada-Installer-Decky) for the full workflow and the separate erase rules for internal installation.

## What has been verified?

The Windows installer uses [per-device profiles](windows/profiles/) for device identity, storage layout and restore rules. A shared chipset does not make two models interchangeable.

| Scope for Windows v0.1.19 | Recorded result |
| --- | --- |
| Automated regression tests | The [test report](windows/docs/TEST-REPORT.md) records **178/178 passing**, including offline checks with an official OS image and recovery files. |
| Device profiles | The Armada/OpenABL catalog lists 29 model names. **22** have bundled 9008 profiles; that is profile coverage, not a count of tested handhelds. |
| Physical hardware | On an **AYN Odin 3**, v0.1.13 completed a system backup, installation writes and independent read-back. The owner confirmed installation on the device. Same-device restore has automated coverage but no separate hardware acceptance record yet. |

## Source, license and support

- The Decky plugin lives at the repository root: `npm ci`, `npm test`, `npm run typecheck`, `npm run build`. The [Windows source](windows/) includes the .NET 10 / WPF app, core library, device profiles and tests. See the [build guide](windows/docs/README.md) for the single-file EXE and the [project overview](PROJECT_INTRODUCTION.zh-CN.md) (Chinese) for background.
- Report installer problems in [this repository's Issues](https://github.com/mydanyi/ArmadaOS-Installer/issues). For the Decky panel or plugin ZIP, use the [plugin issue tracker](https://github.com/mydanyi/Armada-Installer-Decky/issues).
- The source is licensed under [GPL-3.0-or-later](LICENSE). Bundled drivers, tools and loaders have [their own notices and provenance](windows/assets/licenses/).

Thanks to **深圳市退格科技有限公司** for supporting Armada OS plugin development, testing and maintenance. [Afdian](https://afdian.com/a/meetmiku) · QQ fan group: 487945399 · QQ chat group: 477426414
