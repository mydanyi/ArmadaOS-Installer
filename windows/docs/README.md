# Windows 安装与恢复

Armada Installer 通过高通 9008（EDL）连接掌机，可以安装 Android / Armada OS 双系统、备份系统分区，或把备份恢复到原机。支持 x64 版 Windows 10（内部版本 19041 起）和 Windows 11，无需另装 .NET。

## 下载与连接

1. 从 [v0.1.19 发布页](https://github.com/mydanyi/ArmadaOS-Installer/releases/tag/v0.1.19) 下载 `ArmadaInstaller-0.1.19.exe`，或下载 ZIP 后解压出同一个 EXE。发布页的 `Source code` 是源码，不是安装程序。
2. 在下载目录运行 `Get-FileHash .\ArmadaInstaller-0.1.19.exe -Algorithm SHA256`，将结果与发布页的 `SHA256SUMS.txt` 对照。该 EXE 未签名。
3. 启动安装器，在「运行环境与驱动准备」中检查驱动和临时文件位置。如需安装驱动，点击「安装或修复驱动」并允许管理员授权；若提示重启，重启 Windows 后再检查。
4. 用 USB 数据线连接掌机。能启动 Android 时，打开开发者选项和 USB 调试，在掌机上允许这台电脑调试，再由向导进入 9008。设备已经处于 9008 模式时可以直接检测；无法启动 Android 时，按对应机型的方法进入 9008。

## 备份系统

选择「9008 备份」，检查设备，选择电脑上的保存位置，再确认备份。安装器只读取掌机，把原始分区表、系统分区和 SHA-256 校验信息保存为 `armada-backup-时间.zip`。保留完整 ZIP，恢复时无需手动解压。

**系统备份不包含个人文件。** `userdata`、`cache`、`metadata` 和 `rawdump` 的内容不会备份；安装前请把照片、游戏存档和应用数据另存到其他位置。

## 安装双系统

**安装会重新分区并清除 Android 用户数据。**

1. 从 [Armada OS](https://github.com/armada-os/armada) 下载对应的官方 `armada-YYYYMMDD.img.gz`，在「安装 Armada OS」中选择镜像，核对 SHA-256。
2. 检查掌机型号和容量，选择为 Android 保留的空间。查看确认页的目标设备、分区和清除范围；不符就返回，不要开始写入。
3. 确认后保持 USB 连接。安装器写入 OpenABL、系统分区和分区表，并从设备读回校验。完成后按提示重启，完成 Android 首次设置；要启动 Armada OS，在 OpenABL 菜单选择 Linux。

## 恢复到原机

选择「9008 恢复」，检测设备，打开备份 ZIP；旧版目录备份可选择其中的 `manifest.json`。安装器先核对清单、哈希、设备身份及存储布局，**不接受另一台掌机的备份**。核对确认页后再恢复：列出的系统分区和分区表会被覆盖；是否初始化 Android 由该机型的档案决定。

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
