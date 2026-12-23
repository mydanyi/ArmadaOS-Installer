# Windows 安装与恢复

Armada Installer 通过高通 9008（EDL）连接掌机，可以安装 Android / Armada OS 双系统、备份系统分区，或把备份恢复到原机。支持 x64 版 Windows 10（内部版本 19041 起）和 Windows 11，无需另装 .NET。

## 下载与连接

1. 从[最新发布页](https://github.com/mydanyi/ArmadaOS-Installer/releases/latest)下载 Windows x64 的 `ArmadaInstaller-版本号.exe`，或下载 ZIP 后解压出同一个 EXE。发布页的 `Source code` 是源码，不是安装程序。
2. 在下载目录运行 `Get-FileHash .\ArmadaInstaller-0.2.1.exe -Algorithm SHA256`（以 v0.2.1 为例，请换成实际文件名），将结果与同一发布页的 `SHA256SUMS.txt` 对照。该 EXE 未签名。
3. 启动安装器，在「运行环境与驱动准备」中检查驱动和临时文件位置。如需安装驱动，点击「安装或修复驱动」并允许管理员授权；若提示重启，重启 Windows 后再检查。
4. 用 USB 数据线连接掌机。能启动 Android 时，打开开发者选项和 USB 调试，在掌机上允许这台电脑调试，再由向导进入 9008。如果掌机已在 9008，点「直接检测」。若掌机已在运行 Firehose，安装器会提示重新进入一次 9008。点「是」并保持 USB 连接，安装器将重新读取硬件身份。共用硬件 ID 的机型仍需独立确认型号。

**Odin 3 / Odin 3 Portal：** 两款掌机共用硬件 ID，但加载器不同。使用 v0.2.1 或更新版本，先从 Android 自动检测。完成备份后保持连接、不要退出安装器，切换到安装功能，使用「设备已在 9008？直接检测」重新核对连接并读取分区表。

## 备份系统

选择「9008 全局备份」，检查设备，选择电脑上的保存位置，再确认备份。安装器只读取掌机，把原始分区表、系统分区和 SHA-256 校验信息保存为 `armada-backup-时间.zip`。保留完整 ZIP，恢复时无需手动解压。

**系统备份不包含个人文件。** `userdata`、`cache`、`metadata` 和 `rawdump` 的内容不会备份；安装前请把照片、游戏存档和应用数据另存到其他位置。

## 安装双系统

**安装会重新分区并清除 Android 用户数据。** 电脑还要保存解压文件和从掌机读回的校验副本。以 20261109 镜像为例，建议在临时文件所在盘预留 65 GiB 以上空间，下载和备份另计。安装器会在生成计划前和确认写入后、实际写入前分别检查剩余空间。

1. 从 [Armada OS](https://github.com/armada-os/armada) 下载对应的官方 `armada-YYYYMMDD.img.gz`，在「安装到内部存储」中选择镜像，核对 SHA-256。
2. 检查掌机型号和容量，选择为 Android 保留的空间。查看确认页的目标设备、分区和清除范围；不符就返回，不要开始写入。
3. 核对 OpenABL 摘要：默认从内部存储启动 Linux，菜单语言跟随安装器，机型和旋转来自镜像内匹配的设备树。奥丁 3P 应显示 `AYN Odin 3 Portal` 和 `270°`，不能是普通的 `AYN Odin 3`。安装器会检查本机 `uefivarstore` 的两份配置。分区缺失、格式不支持或校验失败时会停止，不会改写 `misc` 代替。
4. 确认后保持 USB 连接。安装器写入 OpenABL 和需要更新的配置，逐份回读，并重新解析两份 UEFI 配置。校验通过后才继续写入系统和分区表。重启后请在掌机上确认 Armada OS 是否启动，并核对根文件系统的总容量。可用空间还要扣除系统和游戏占用。
5. 要切回 Android，开机时按住音量减进入 [OpenABL 菜单](https://github.com/OpenHandheldCollective/OpenABL/releases/tag/v1.2)，用音量键移动、电源键确认，将「启动模式」切换为 Android 后启动，首次进入时按提示完成设置。要切回 Armada OS，同样进入菜单并切换到 Linux。

### 为什么分区够大，系统却只显示约 30 GB？

Windows 预先划好 `ARMADA_ROOT`，写入的是镜像原始大小的 Btrfs。20261109 镜像的 `bootc-generic-growpart` 在分区无须扩大时会以 `NOCHANGE` 退出，连带跳过文件系统扩容。v0.2.1 在重建 EFI 分区时，为指向该镜像根卷的 Armada 启动项加入 `systemd.wants=systemd-growfs@var.service`。启动时，系统挂载可写的 `/var` 后即可将 Btrfs 扩展到所在分区大小，不要求分区再长一次。后续从同一启动项启动时可能再次请求该服务，已满的分区不再增加容量。

此流程面向 Armada 的单设备 Btrfs 布局，要求 `/var` 与 `/sysroot` 使用同一根卷，镜像提供相应 systemd 服务。安装器会检查启动项、根卷 UUID 和镜像大小；不支持的启动项会在写入前报错。9008 回读能确认启动配置已写入，不能代替系统启动后的容量检查。

安装后可用 `lsblk -b -o NAME,SIZE,PARTLABEL,FSTYPE` 查看 `ARMADA_ROOT`，用 `findmnt -T /var`、`df -B1 /var /home` 核对挂载点和文件系统**总容量**。不要以只读的 `/`（composefs）判断游戏空间。旧版已装好的掌机不需要为扩容而重装；若两者仍相差很大，保留上述输出和 `journalctl -b -u bootc-generic-growpart -u systemd-growfs@var` 的日志再排查。

## 恢复到原机

选择「9008 全局恢复」，检测设备，打开备份 ZIP；旧版目录备份可选择其中的 `manifest.json`。安装器先核对清单、哈希、设备身份及存储布局，**不接受另一台掌机的备份**。核对确认页后再恢复：列出的系统分区和分区表会被覆盖；是否初始化 Android 由该机型的档案决定。

遇到错误时，可以用「导出诊断包」保存本次操作的日志。

## 机型档案

OpenABL 菜单里的型号名称和 Windows 9008 使用的[机型档案](../profiles/)不是一回事。安装器会核对硬件身份、加载器和存储布局；同芯片的不同机型不能互换档案或加载器。如果向导要求恢复资料，请选择**当前机型**的官方恢复目录（Flat Build 或完整 LUN 镜像）。这些是机型资料，不是用来恢复另一台设备的备份。

开发者可参考[档案模板](profile-template.json)和[工具链打包脚本](../tools/make-edl-toolchain.ps1)。模板中的 `TODO` 是占位符，不能直接用于设备。正常使用安装器无需另行下载工具链。

## 从源码构建

需要 .NET 10 SDK。从仓库根目录执行：

```sh
cd windows
dotnet test tests/ArmadaInstaller.Core.Tests/ArmadaInstaller.Core.Tests.csproj -c Release
dotnet publish src/ArmadaInstaller.App/ArmadaInstaller.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o out/publish
```

输出文件为 `windows/out/publish/ArmadaInstaller.exe`。如需运行使用真实镜像的测试，设置 `ARMADA_REAL_IMAGE`（镜像路径）和 `ARMADA_REAL_IMAGE_SHA`（官方 SHA-256）；恢复资料测试使用 `ARMADA_RECOVERY_ROOT`（恢复资料根目录）。
