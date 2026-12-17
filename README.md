# ![ArmadaOS Installer](docs/readme/cover.svg)

<p align="center">
  <strong>Dual-boot Android and Armada OS.</strong><br>
  Use a Windows PC and a USB cable, or boot an installer SD card and open Decky on your handheld.
</p>

<p align="center">
  <a href="https://github.com/mydanyi/ArmadaOS-Installer/releases/latest"><img src="docs/readme/windows.svg" width="138" alt="Download the Windows x64 installer EXE"></a>&nbsp;
  <a href="https://github.com/mydanyi/Armada-Installer-Decky/releases/latest"><img src="docs/readme/decky.svg" width="116" alt="Download the Decky plugin ZIP"></a>
</p>

<p align="center">
  <a href="README.zh-CN.md">简体中文</a> ·
  <a href="https://github.com/armada-os/armada/releases/latest">OS image</a> ·
  <a href="https://armadaos.dev/devices/supported-devices/">Devices</a> ·
  <a href="windows/docs/README.md" title="Windows guide in Chinese">Guide</a>
</p>

![Windows installer home screen with internal installation, 9008 global backup and 9008 global restore](docs/readme/home-en.png)

<p align="center">Windows installer · v0.2.1 development build</p>

## What to download

Check your ARM64 Android handheld's model and display variant against the [Armada OS device list](https://armadaos.dev/devices/supported-devices/) and the installer release notes. Windows also needs a matching Qualcomm 9008 profile. If prompted, provide the manufacturer's recovery files for that exact model.

- **Install, back up or restore from a PC:** Get the [Windows EXE](https://github.com/mydanyi/ArmadaOS-Installer/releases/latest) or extract the same EXE from the ZIP. It runs on x64 Windows 10 (build 19041 or later) and Windows 11 without a separate .NET install. Verify the download against `SHA256SUMS.txt` before running it.
- **Install on the handheld or add a game library:** Get `armada-installer-<version>.zip` from the [Decky releases](https://github.com/mydanyi/Armada-Installer-Decky/releases/latest), not the `Source code` archive.
- **Installing the OS?** Download the [official image](https://github.com/armada-os/armada/releases/latest) separately. The Windows wizard reads `armada-YYYYMMDD.img.gz` directly. Leave it compressed.

**Odin 3 and Odin 3 Portal share a hardware ID but need different loaders.** Start detection from Android using v0.2.1 or later with explicit support for your model in the release notes. If that build isn't available yet, wait for it. Don't substitute the regular Odin 3 profile for the Portal.

## Windows · Set up dual boot

> [!WARNING]
> **Installation repartitions internal storage and erases Android user data.** The slider reserves space, not files. Save photos, game saves and app data separately. The 9008 system backup does not include them.

### 1. Back up this handheld

Check the drivers and temporary folder. Connect the handheld with a USB data cable, enable USB debugging in Android and authorize the PC. Select **9008 global backup**. The wizard switches the device to Qualcomm 9008 mode. Check the model and the destination folder on your PC.

<details>
<summary>Show the USB connection guide (Chinese UI)</summary>

![Built-in connection guide: plug the handheld into the PC, tap Build number seven times and enable USB debugging in Developer options](docs/readme/connect.png)

</details>

![Backup confirmation in Chinese showing an AYN Odin 3 Portal and the partitions covered. The serial number and folder are hidden.](docs/readme/backup.png)

Backup only reads from the handheld. The installer saves the original partition table and supported system partitions, verifies each chunk, then reopens and checks the ZIP. **Keep the ZIP intact. It can only restore the original handheld.**

### 2. Choose how much space Android keeps

Select **Install to internal storage**, open the OS image and compare its SHA-256 with the official release. Moving the slider right gives Android more space. Armada OS gets the rest.

![Storage slider in Chinese: 128 GiB for Android and about 324 GiB for Armada OS on this handheld](docs/readme/storage.png)

Here **Android gets 128 GiB** and **Armada OS gets about 324 GiB**. The boot partitions and OS take up some of that space, so less is available for games.

### 3. Review the plan and write

Check the model, target partitions and data to be erased before confirming. The installer reads each write back from the device and compares it with the plan. After reboot, check that Armada OS starts and reports the expected storage capacity. To switch systems, power off and hold Volume Down while powering on to open OpenABL.

[Installation and boot guide (中文)](windows/docs/README.md#安装双系统) · [Only seeing about 30 GB? (中文)](windows/docs/README.md#为什么分区够大系统却只显示约-30-gb)

<details>
<summary><strong>Need to restore?</strong> What 9008 global restore checks and overwrites</summary>

Select **9008 global restore** and open this handheld's backup ZIP. The wizard checks the manifest, chunk hashes, device identity and storage layout. It rejects backups from another device. After confirmation, it overwrites the partitions in the summary and reads them back for verification. The device profile determines whether Android is initialized.

System backups exclude the contents of `userdata`, `cache`, `metadata` and `rawdump`. See [restore instructions (中文)](windows/docs/README.md#恢复到原机).

</details>

## Decky · Work directly on the handheld

Boot from an Armada OS installer SD card and open **Armada Installer** in the Decky panel. You don't need to sign in to Steam.

- **Internal installation:** Detect the disk first. A fresh layout erases Android user data. Reusing an existing layout overwrites the Armada partitions listed in the plan. Review the [plugin guide](https://github.com/mydanyi/Armada-Installer-Decky) before confirming.
- **TF card game library:** Start with [Smart TF Card Allocator](https://github.com/ArmadaOS-Freedom/smart-tf-allocator) on Android. **A fresh allocation erases the entire microSD card. Back it up first.** Then select the card in Decky. The plugin formats only the Linux reserve as ext4, leaving the Android partitions intact. An existing Armada library is remounted without formatting.

## Support and development

[Windows installer issues](https://github.com/mydanyi/ArmadaOS-Installer/issues) · [Decky plugin issues](https://github.com/mydanyi/Armada-Installer-Decky/issues)

Include the exact model, tool version, image date and step that failed. Redact serial numbers and personal paths from screenshots and logs. **Never upload your device backup.**

<details>
<summary>Source, builds and tests</summary>

- [Windows](windows/) contains the .NET 10 / WPF app, core library, [device profiles](windows/profiles/) and tests. See the [build guide (中文)](windows/docs/README.md#从源码构建) for the single-file EXE.
- The Decky plugin lives at the repository root. Run:

```sh
npm ci
npm test
npm run typecheck
npm run build
```

</details>

Source code: [GPL-3.0-or-later](LICENSE). Bundled drivers, tools and loaders have [their own notices and provenance](windows/assets/licenses/).

---

Thanks to **深圳市退格科技有限公司** for supporting Armada OS plugin development, testing and maintenance.

[Afdian](https://afdian.com/a/meetmiku) · QQ fan group: 487945399 · QQ chat group: 477426414
