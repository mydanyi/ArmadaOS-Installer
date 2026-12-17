# ![ArmadaOS Installer](docs/readme/cover.svg)

<p align="center">
  <strong>掌机双系统：Android + Armada OS</strong><br>
  用 Windows 电脑通过 USB 安装，或从 SD 卡启动后在掌机上用 Decky 安装。
</p>

<p align="center">
  <a href="https://github.com/mydanyi/ArmadaOS-Installer/releases/latest"><img src="docs/readme/windows.svg" width="138" alt="下载 Windows x64 安装器 EXE"></a>&nbsp;
  <a href="https://github.com/mydanyi/Armada-Installer-Decky/releases/latest"><img src="docs/readme/decky.svg" width="116" alt="下载 Decky 插件 ZIP"></a>
</p>

<p align="center">
  <a href="README.md">English</a> ·
  <a href="https://github.com/armada-os/armada/releases/latest">系统镜像</a> ·
  <a href="https://armadaos.dev/devices/supported-devices/">支持机型</a> ·
  <a href="windows/docs/README.md">指南</a>
</p>

![Windows 安装助手首页：安装到内部存储、9008 全局备份和 9008 全局恢复](docs/readme/home-zh.png)

<p align="center">Windows 安装助手 · v0.2.1 开发版截图</p>

## 下载前先看机型

本工具面向 ARM64 安卓掌机。先在 [Armada OS 支持列表](https://armadaos.dev/devices/supported-devices/)里核对具体型号和屏幕版本，再查看安装器的发布说明。Windows 安装还需要匹配的 9008 机型档案。若向导要求恢复资料，请提供该机型的官方恢复包。

- **在电脑上安装、备份或恢复**：下载 [Windows 安装器](https://github.com/mydanyi/ArmadaOS-Installer/releases/latest)的 EXE，或从同页 ZIP 解压出相同的程序。支持 Windows 10（19041 起）和 Windows 11 的 x64 版本，无需另装 .NET。运行前请用 `SHA256SUMS.txt` 核验文件。
- **掌机安装或扩展游戏库**：下载 [Decky 插件](https://github.com/mydanyi/Armada-Installer-Decky/releases/latest)的 `armada-installer-版本号.zip`，不要选 `Source code`。
- **系统镜像**：安装包里没有系统，请单独下载[官方镜像](https://github.com/armada-os/armada/releases/latest)。在 Windows 向导中直接选择 `armada-YYYYMMDD.img.gz`，不用解压。

**Odin 3 和 Odin 3 Portal 共用硬件 ID，加载器却不同。** 请使用发布说明明确支持对应机型的 v0.2.1 或更新版本，从 Android 自动识别。若尚未发布，请等新版，不要用普通版档案代替 Portal。

## Windows · 安装双系统

> [!WARNING]
> **安装会重新分区，清除 Android 用户数据。** 滑块保留的是空间，不是原来的文件。请先另存照片、游戏存档和应用数据，9008 系统备份不包含这些内容。

### 1. 先备份这台掌机

检查驱动和临时文件位置。用 USB 数据线连接掌机，在 Android 上开启并允许 USB 调试。选择 **9008 全局备份**，让向导进入高通 9008 模式，核对机型和电脑上的保存目录。

<details>
<summary>查看向导里的 USB 连接图示</summary>

![安装器内置图示：连接掌机和电脑，连续点七次版本号，再到开发者选项中开启 USB 调试](docs/readme/connect.png)

</details>

![备份确认页：核对 AYN Odin 3 Portal、备份范围和保存目录。设备序列号和路径已遮挡](docs/readme/backup.png)

备份只读取掌机。安装器把原始分区表和支持的系统分区打包成一个 ZIP，逐块校验后还会重新打开 ZIP 复核。**请保留完整备份包，只能用它恢复原机。**

### 2. 给 Android 留多少空间？

选择 **安装到内部存储**，载入镜像并与官方发布页核对 SHA-256。滑块往右拖，Android 分到的空间就越多，其余可分配空间归 Armada OS。

![分配空间滑块：这台掌机为 Android 保留 128 GiB，Armada OS 约分到 324 GiB](docs/readme/storage.png)

图中 **Android 占 128 GiB**，**Armada OS 约占 324 GiB**。后者包括启动分区和系统本身，实际能装游戏的空间会少一些。

### 3. 核对计划，再开始写入

确认机型、分区和清除范围后再开始。安装器会逐项从掌机读回数据并比对。重启后请在掌机上确认 Armada OS 能启动、存储容量符合预期。要切换系统，关机后按住音量减键开机，进入 OpenABL 菜单。

[安装与启动步骤](windows/docs/README.md#安装双系统) · [容量只显示约 30 GB？](windows/docs/README.md#为什么分区够大系统却只显示约-30-gb)

<details>
<summary><strong>需要恢复原机？</strong> 查看 9008 全局恢复的检查与覆盖范围</summary>

选择 **9008 全局恢复**，打开原机的备份 ZIP。向导会核对清单、分块哈希、设备身份和存储布局，拒绝其他掌机的备份。确认后会覆盖摘要列出的分区并读回校验。是否初始化 Android 取决于机型档案。

系统备份不含 `userdata`、`cache`、`metadata` 和 `rawdump` 分区的内容。详见[恢复到原机](windows/docs/README.md#恢复到原机)。

</details>

## Decky · 在掌机上操作

从 Armada OS 安装 SD 卡启动，打开 Decky 面板里的 **Armada Installer**，无需登录 Steam。

- **系统安装**：先检测磁盘。全新布局会清除 Android 用户数据；已有布局会覆盖方案列出的 Armada 分区。动手前请看[插件指南中的清除范围](https://github.com/mydanyi/Armada-Installer-Decky/blob/main/README.zh-CN.md)。
- **TF 卡游戏库**：在 Android 上用[智能 TF 卡分配器](https://github.com/ArmadaOS-Freedom/smart-tf-allocator)划分空间。**首次重新分配会清空整张卡，请先备份。** 随后在 Decky 中选卡，只将 Linux 保留分区格式化为 ext4，保留 Android 分区。已有 Armada 游戏库的卡只会重新挂载。

## 反馈与开发

[反馈 Windows 安装器问题](https://github.com/mydanyi/ArmadaOS-Installer/issues) · [反馈 Decky 插件问题](https://github.com/mydanyi/Armada-Installer-Decky/issues)

请附上掌机完整型号、工具版本、镜像日期和出错步骤。公开截图或日志前，请遮住序列号和个人路径，**不要上传原机备份**。

<details>
<summary>源码目录、构建与测试</summary>

- [Windows](windows/) 使用 .NET 10 和 WPF，包含核心库、[机型档案](windows/profiles/)和测试。单文件 EXE 的生成方式见[构建指南](windows/docs/README.md#从源码构建)。
- Decky 插件位于仓库根目录。依次执行：

```sh
npm ci
npm test
npm run typecheck
npm run build
```

</details>

项目源码采用 [GPL-3.0-or-later](LICENSE)。随包驱动、工具和加载器保留[各自的许可与来源说明](windows/assets/licenses/)。

---

感谢 **深圳市退格科技有限公司** 对 Armada OS 插件开发、测试和维护的支持。

[爱发电](https://afdian.com/a/meetmiku) · QQ 粉丝群：487945399 · QQ 交流二群：477426414
