# ArmadaOS Installer

[English](README.md) | **简体中文**

Armada Installer 是面向 ARM64 安卓掌机的图形化工具。你可以在安装前备份原机系统，为 Android 和 [Armada OS](https://github.com/armada-os/armada) 分配内部存储空间，再通过 OpenABL 选择启动哪个系统。如果只想扩展游戏存储，也可以把 TF 卡的 Linux 分区接入 Steam 游戏库，和卡上的 Android 存储共存。

## 我该用哪个工具？

| 你想做什么 | 使用哪个工具 |
| --- | --- |
| 在电脑上备份掌机、安装双系统，或把系统备份恢复到原机 | [Windows 安装器使用与恢复指南](windows/docs/README.md)。适用于 Windows 10（内部版本 19041 起）或 Windows 11 x64，通过高通 9008 连接掌机。 |
| 已从 Armada OS 安装 SD 卡启动，想把系统装到内部存储，或把 TF 卡接入游戏库 | [Armada Installer Decky](https://github.com/mydanyi/Armada-Installer-Decky/blob/main/README.zh-CN.md)。直接在掌机的 Decky 面板操作，无需登录 Steam。 |

**下载**

- **Windows x64：** [下载 Armada Installer v0.1.19（EXE）](https://github.com/mydanyi/ArmadaOS-Installer/releases/download/v0.1.19/ArmadaInstaller-0.1.19.exe)，无需另装 .NET。[发布页](https://github.com/mydanyi/ArmadaOS-Installer/releases/tag/v0.1.19)另提供含同一 EXE 的 ZIP，以及用于核验下载文件的 `SHA256SUMS.txt`。
- **Decky 插件：** 请到独立插件仓库下载 [Decky 插件 ZIP](https://github.com/mydanyi/Armada-Installer-Decky/releases/latest)。系统镜像不在安装器包内，请从 [Armada OS 主项目](https://github.com/armada-os/armada) 获取。

## Windows：从备份到恢复

1. **先备份原机系统。** 备份只读取设备，保存分区表和恢复所需的系统分区。压缩分块、清单和 SHA-256 校验值封装为一个 ZIP，封装后还会重新读取核验。备份不包含 `userdata`、`cache`、`metadata` 或 `rawdump` 分区的内容，**不能用来找回照片、存档和应用数据**；请在安装前另行备份这些文件。
2. **规划双系统空间，再确认写入。** 选择官方镜像和要为 Android 保留的容量。向导会计算镜像 SHA-256（可与官方值比对），检查镜像布局和实际设备的分区表，并列出哪些分区会写入、哪些数据会清除。**Windows 安装会重新分区并清除 Android 用户数据。** 确认后才开始写入；每项写入都要从设备独立读回比对，而不是只看刷写工具是否报告成功。安装后可通过 OpenABL 选择 Android 或 Armada OS。
3. **需要时恢复到同一台掌机。** 选择备份包后，向导先检查清单与分块哈希，再核对设备身份和存储布局，不接受其他设备的备份。恢复会覆盖确认摘要中列出的分区，写入后也会读回校验。

Windows 界面支持简体中文、英文和深浅色主题。程序可构建为自包含的单文件 EXE，使用者无需另装 .NET 运行时。

## Decky：把 TF 卡接入游戏库

先用 Android 端的[智能 TF 卡分配器](https://github.com/ArmadaOS-Freedom/smart-tf-allocator)划分空间。**首次重新分配会清空整张卡**，请先备份。随后在 Decky 的 **TF 卡游戏库** 中选中该卡：插件只把 Linux 保留分区格式化为 ext4，保留 Android 分区；已有 Armada 游戏库的卡只会重新挂载，不会再次格式化。完整操作和内部存储安装的清除范围见[插件指南](https://github.com/mydanyi/Armada-Installer-Decky/blob/main/README.zh-CN.md)。

## 哪些机型已经验证？

Windows 安装器用[独立机型档案](windows/profiles/)描述设备身份、存储布局和恢复规则。同一芯片不等于同一机型。下面三项回答的是不同的问题：

| Windows v0.1.19 的验证范围 | 已有记录 |
| --- | --- |
| 自动化回归 | [测试报告](windows/docs/TEST-REPORT.md)记录 **178/178 项通过**，包含官方镜像和恢复资料的离线验证。 |
| 机型档案 | Armada/OpenABL 目录有 29 个型号名称，其中 **22 个**有内置 9008 档案；这是档案覆盖数，不是真机通过数。 |
| 真机 | **AYN Odin 3** 在 v0.1.13 完成系统备份、安装写入和独立读回，用户现场确认安装成功。原机恢复有自动化测试，尚无独立的真机恢复验收记录。 |

## 源码、许可与反馈

- 仓库根目录是 Decky 插件，可运行 `npm ci`、`npm test`、`npm run typecheck` 和 `npm run build`。[Windows 源码](windows/)包含 .NET 10 / WPF 应用、核心库、机型档案和测试；[构建指南](windows/docs/README.md)说明如何生成单文件 EXE。更多背景见[项目介绍](PROJECT_INTRODUCTION.zh-CN.md)。
- 安装器问题请在[本仓库 Issues](https://github.com/mydanyi/ArmadaOS-Installer/issues)反馈；Decky 面板或插件 ZIP 问题请到[插件 Issues](https://github.com/mydanyi/Armada-Installer-Decky/issues)。
- 项目源码采用 [GPL-3.0-or-later](LICENSE)。随包驱动、工具和加载器保留[各自的许可与来源说明](windows/assets/licenses/)。

感谢 **深圳市退格科技有限公司** 对 Armada OS 插件开发、测试和维护的支持。[爱发电](https://afdian.com/a/meetmiku) · QQ 粉丝群：487945399 · QQ 交流二群：477426414
