# Armada Windows 9008 安装器（原型）使用与恢复指南

本目录是 ArmadaOS 官方计划的 Windows x64 桌面原型（.NET 10 / WPF，单文件自包含 EXE）。
三个入口全部围绕高通 9008（EDL）通道工作：

| 入口 | 功能 | 写入设备 |
| --- | --- | --- |
| ① 安装 Armada OS | 官方 `armada-YYYYMMDD.img.gz` → 双系统（Android + Armada） | 是（重分区 + 写 ESP/boot/root + 清 userdata 头部） |
| ② 9008 备份 | 工厂 GPT + 受支持系统分区的分块压缩备份（带清单与全量校验） | 只读 |
| ③ 9008 恢复 | 同机绑定恢复到出厂布局；仅档案明确允许时写 BCB | 是（覆盖分区 + 两份 GPT + 档案指定的 Android 初始化） |

## 1. 运行环境与目录布局

- Windows 10 19041+ / Windows 11，x64；无需安装 .NET（自包含单文件）。
- **下载 v0.1.19：** 从[正式发布页](https://github.com/mydanyi/ArmadaOS-Installer/releases/tag/v0.1.19)选择 `ArmadaInstaller-0.1.19.exe`，或下载同名 ZIP 并解压；两者包含同一份 Windows x64 程序。GitHub 自动生成的 `Source code` 压缩包不是安装程序。
- **核验下载：** 在下载目录用 PowerShell 运行 `Get-FileHash .\ArmadaInstaller-0.1.19.exe -Algorithm SHA256`，与发布页的 `SHA256SUMS.txt` 对照。该 EXE 未做 Authenticode 代码签名。
- 本版内置 22/29 个型号的 9008 档案；档案覆盖不代表所有机型已经真机验收，详见[测试报告](TEST-REPORT.md)。
- **单实例运行**：同一用户只能运行一个实例。第二次启动会显示与主界面同风格的品牌弹窗：
  右侧主动作“保留原窗口”（默认，Esc/关闭弹窗同义），左侧“关闭原窗口并打开此版本”；
  选择后者后，旧实例优雅退出并交接互斥锁，新实例才创建主窗口。正在执行设备操作时拒绝接管，
  忙碌与无法接管也使用同一品牌弹窗；旧实例崩溃残留的互斥锁会被自动接管。
- **连接工具与驱动全部随包内置**（嵌入资源，首次运行解包到工作目录 `bundled\`）：
  edl-ng 客户端（MIT，源码构建）、libusb-1.0.dll（LGPL-2.1）、Android platform-tools
  37.0.1（adb/fastboot）、Qualcomm qcser 与 Google/Oplus WinUSB 驱动包、各机型 loader
  与随包机型档案（`profiles/*.json`）。解包按 **长度 + SHA-256** 复核（篡改自动重解）；
  程序按解析出的机型档案在内存中合成 manifest-first 工具链载荷并逐项哈希复核（edl-ng
  与 libusb 校验审阅 pin，loader 校验档案 pin），**不再要求 EXE 旁放置 edl-toolchain.zip**。

- 安装流程另外要求一份官方镜像 `armada-YYYYMMDD.img.gz`（在界面里选择，
  首先做 SHA-256 核对，可选官方发布哈希）。
- 备份/恢复目录由界面选择；恢复只接受**本机 9008 会话已绑定**的备份。

## 2. 界面结构（对齐 ArmadaOS-Freedom）

单窗口三层视图，启动顺序与 Freedom 一致：

1. **运行环境与驱动准备**（启动默认页）：Windows 系统 / .NET 运行组件 / 内置连接工具 /
   Qualcomm 9008 驱动 / Android ADB 驱动 / Android Fastboot 驱动 六项检查
   （✓/✗ 状态符、驱动版本来自 INF DriverVer、只读 SetupAPI 探测）；
   **临时文件位置**卡（默认 `%LOCALAPPDATA%\ArmadaInstaller\Work`，自动选择可用空间最多的
   本地固定磁盘、≥1 GiB、可写探针；可手动更换；工作开始后锁定）；
   底部 重新检查 / 下一步 / 安装或修复驱动（后者在平台就绪且随包驱动解包完成时可用，
   与 Freedom 语义一致；pnputil + 管理员授权，3010 只提示手动重启）。
   全部就绪后“下一步”才可用。
2. **选择要执行的操作**：2 列功能卡片，仅展示本期计划内的 3 个入口
   （安装到内部存储 / 9008 全局备份 / 9008 全局恢复），不放置未实现功能的占位卡片。
3. **步骤向导**：左侧 196px 分栏（← 功能选择、当前功能、01/02/03 步骤高亮），
   主区每步一张卡片；第 1 步含“连接设备前的准备”引导卡（编号 chips + 三页**原创矢量图示** +
   说明文案 + 上一张/下一张/重播/收起图示）；页脚右侧 上一步/下一步 按门禁启用。
   图示为掌机主题原创矢量画（Viewbox 680×220，颜色走主题笔刷、深浅色自适应）：
   安装/备份 A1 连接安卓 / A2 授权调试 / A3 指令进 9008；恢复 R1 连接设备 / R2 进入 9008 / R3 等待识别。
   安装/备份的引导为**安卓优先**：1 连接安卓（连点版本号 7 次开启开发者选项）→
   2 授权调试（打开 USB 调试并允许授权）→ 3 指令进 9008（程序发 `adb reboot edl`）；
   恢复为双路径（能启动安卓走指令，无法启动按机型按键组合）。
   安装：检查设备 → 分配空间 → 确认安装；备份：连接设备 → 备份保存位置 → 确认备份；
   恢复：检测 9008 → 选择并校验备份 → 确认恢复。
4. **关于项目**：独立页面（非弹窗），页内“← 返回”回到来源视图；含版本、作者头像卡
   （单翼 + GitHub/哔哩哔哩链接）、GPL 归属、**支持项目**赞助区（支付宝/微信自愿赞助二维码）
   与免费声明。

主题：深色默认（强调色 `#B8E46B`）/ 浅色（强调色 `#6366F1`），页眉圆点按钮热切换并持久化；
原生标题栏跟随 DWM 深色模式。页眉含 关于项目 / 导出诊断包；页脚含 作者单翼 /
哔哩哔哩主页 / GitHub 主页 / “免费软件，谨防被骗”。**日志与证据分模块显示**：环境页与
安装/备份/恢复三个向导各自带可折叠日志卡（仅当前功能可见），无全局日志面板；
导出诊断包汇总四个模块日志。

## 3. 三个流程的操作步骤

### ① 安装 Armada OS（双系统）

1. 选择官方镜像 → 安装器计算并核对 SHA-256，解析 MBR 三分区布局
   （ESP FAT16 501 MiB、/boot 1 GiB、Btrfs 根分区），核对 KERNEL/DTBS/LOADER/OPENABL；
2. 让掌机启动安卓并连接本机，开启开发者选项与 USB 调试 → 点击“检查设备（自动发指令
   进入 9008）”，程序发 `adb reboot edl` 并等待 9008 端点出现（设备已在 9008 时可用
   手动检测入口）→ 安装器绑定唯一 9008 设备，加载工具链，完成 Sahara 初始探测与硬件身份证明；
3. 逐 LUN 探测存储几何（扇区大小、容量）并读取现有 GPT；
4. 容量滑条：Android 保留容量（8 GiB 起，默认 32 GiB，上限 = 可用空间 − Armada 保留量）；
   已有尾部只有在严格匹配连续的 `ARMADA` / `ARMADA_BOOT` / `ARMADA_ROOT` 类型与边界时才允许重分区，
   复用其分区号；任何未知尾部分区都会拒绝安装；
5. 生成**冻结安装计划**（分区号、起止扇区、写入负载哈希），界面二次确认（默认“否”）；
6. 执行：先写经独立哈希固定的 OpenABL 到 `abl_a`、`abl_b`，再按实际 v1.2 格式更新 misc 末尾
   4 KiB 设置（机型、旋转、中英文及 Android 默认启动），随后写 ESP → /boot → root → 主 GPT →
   备份 GPT → 重读 GPT 逐字段比对 → 最后清零 userdata 头部 8 MiB；每项写入均独立读回；
7. 六项写入/回读与新 GPT 全部通过后，发送 Firehose 正常复位并记录 `reset-accepted`，随后弹窗说明
   设备正在重启到 Android、首次启动进入 OOBE，请用户按屏幕完成初始化并验收；需要 Armada 时可从
   OpenABL 选择 Linux。若复位结果未确认，保留全部写入成功证据，并提示必要时手动关机后开机，
   不把复位问题误报成写入失败。

失败安全：执行前每 LUN 重新探测几何并比对 GPT 指纹，任何漂移立即中止且**不写任何字节**；
执行中途失败会输出恢复指引（用入口 ③ 恢复出厂布局）。

### ② 9008 备份（只读）

1. 选择备份输出目录 → 进入 9008 → 绑定 + 探测；最终在其下生成一个 `armada-backup-时间.zip`；
2. 检查 misc 分区无挂起的 Virtual A/B BCB（有挂起则拒绝，避免备份不一致状态）；
3. 捕获每 LUN 的主/备份 GPT 片段 + 受支持系统分区负载；**不采集 userdata、cache（若存在）、
   metadata、rawdump 的内容**，这些分区只在 GPT 中保留布局条目；machine-critical 系统分区必收；
4. 64 MiB 分块 GZip 压缩，**每块写后读回并做长度 + SHA-256 双校验**，逐块更新清单；
5. 全部块验证通过后清单置 `complete` 并写 `.sha256` 边车，再把清单、边车和已压缩分块封装为
   单个 ZIP。外层不重复压缩 GZip；逐成员长度和 SHA-256 复核通过后由 `.part` 改为正式 `.zip`，
   再清理本次临时分块目录。打包失败会保留已验证的 complete 目录，不会把它降级成 partial。
6. 恢复可直接选择 ZIP；旧版目录备份可选择其中的 `manifest.json`。解包后仍执行原有同机绑定、
   几何、压缩/原始双哈希与恢复前校验，原始 ZIP 不被修改。

### ③ 9008 恢复（同机绑定）

1. 选择备份目录 → 离线校验清单（边车哈希、state=complete、分块双哈希、路径穿越拒绝）；
2. 四字段同机绑定核对（ProfileId / Model / HardwareId / 总线序列号）→ 裸几何探测比对；
3. 执行顺序（每步写后读回验证、journal 逐条落盘）：
   分区负载（LUN、起始扇区序）→ 每 LUN 备份 GPT → 主 GPT → 重读 GPT 指纹比对；
4. 仅当该机型的完整审阅档案明确使用 `bcb-wipe-data` 时，最后向 misc 写 BCB；恢复包导入的
   null-HWID 模板一律使用 `none`，不擅自清除用户数据。

## 4. 安全纪律（实现层面）

- 完整档案必须与现场身份一致；null-HWID 恢复模板则必须先绑定本次 Sahara 原始身份，再完成
  loader 上传与实机几何/GPT 校验。档案与工具链的 loader 材料双向哈希对齐，任何不匹配拒绝加载。
- 所有 EDL 写命令都做独立**读回验证**（Write-then-Verify），未知结局一律按失败处理并
  作废会话证明，没有隐式重试。
- 恢复严格同机：换设备、换备份目录之外的任何漂移都会被拒绝。
- 安装执行器在任何失败路径上都记录 `anyWriteStarted`，用于日志与恢复提示。

## 5. 机型支持与 9008 档案（profiles/*.json）

**Armada/OpenABL 支持目录与本程序的 9008 档案是两个独立集合**。v0.1.16 不再以网页的 26 行
作为最终口径，而是按 OpenABL v1.2 的真实扫描规则核对 `armada-20261109.img.gz`：逐一读取 ESP
`dtbs/qcom` 下 29 份 DTB 的根节点 `model`，登记全部 29 个型号名称、DTB 名和 SoC。新增的独立名称为
`Retroid Pocket 5 Visionox`、`Retroid Pocket Flip2 Visionox`、`Retroid Pocket 6 TOP-DPAD`；同时将
KONKR 两款、MANGMI Air Y Pro 和 Retroid Pocket Flip2 的显示名改为 OpenABL 原文，旧网页名称保留为
精确别名。完整提取证据见 `evidence/openabl-models-0.1.16.json`， Freedom 平板 SKU 仍不参与此目录。

Android 的 `ro.product.model` 只通过明确登记的别名精确匹配（例如 `Odin3` → AYN Odin 3 / SM8750），
不做模糊推断。v0.1.15 起不再随 EXE 嵌入 Freedom 平板档案或 loader，外部 `profiles/*.json` 中的
非 Armada 官方机型也会在加载时跳过。

**当前 0.1.19 源码的内置覆盖为 22/29，并非全机型完成**：Odin3 使用已真机审阅的完整档案；
另有 21 个 null-HWID 恢复模板，其中基础 Retroid Pocket Flip2 来自社区完整 LUN 包。其余 7 款
AYANEO Pocket ACE / DMG / EVO / MICRO 2、AYN Thor Lite、Retroid Pocket Flip2 Visionox 和
Retroid Pocket Mini V2 仍无内置模板。基础 Flip2 不自动覆盖 Visionox，Mini 也不自动覆盖 Mini V2。

恢复目录导入支持两种严格格式：Flat Build 的 `rawprogram*.xml` + 主备 GPT + `patch*.xml`，以及
连续、不重复的 `lun0_complete.bin` 等整 LUN 映像。后者复用 GPT 解码器验证主表头、数组 CRC、GUID、
分区边界与重叠；备份尾部全零时只登记为 `primary-only`，部分损坏则拒绝。无论资料格式如何，
模板都必须先绑定现场 Sahara HWID，且写入前仍重新验证实机几何和**完整主备 GPT**。恢复包解析、
loader 文件校验和合成测试都不构成真机安装证明。

字段与校验规则见 `docs/profile-template.json`（复制后逐项替换 TODO 值；`profileId` 带
TODO 前缀的档案视为未完成）。要点：

- `schemaVersion` 必须为 1；`loaderKind` 为 `single` 或 `sahara-xml`；
- `materials[]` 是审阅过的 loader 材料（role / path / bytes / sha256，与工具链清单一致）；
- `storage`：LUN 数、每 LUN 期望扇区大小（缺省接受 512/4096）、userdata 所在 LUN；
- `backup`：排除/必备分区名单（默认即上游约定）；
- `androidInit`：完整档案可明确审阅 `bcb-wipe-data`；恢复模板固定为 `none`；
- `fullHardwareId`：完整档案记录完整 Sahara HWID；恢复模板必须为 null，并仅绑定当前设备身份。

`docs/profile-template.json` 和校验器用于后续档案审阅，不能用占位值开放设备写入。

## 6. 工具链载荷的格式与打包

v0.2.0 起工具链已**随包内置**：程序按解析出的机型档案在内存中合成 manifest-first
zip 并逐项哈希复核（见 §1），无需外部 `edl-toolchain.zip`。以下验收规则与打包脚本
保留用于材料审阅与重新打包：

安装器对工具链包的验收规则（`EdlToolchain`）：

- 第一个 zip 条目必须是 `manifest.json`：`schemaVersion=1`、`platform=windows-x64`、
  `profileId` / `model` / `hardwareId` 与所选档案一致；
- `entries[]`：每项 `role`（唯一）+ `path`（相对安全路径，zip 内不含目录条目）+
  `bytes` + `sha256`；必备角色 `client`（edl-ng 客户端）与 `usbLibrary`；
- loader 材料的 role/path/bytes/sha256 必须与机型档案的审阅 pin **逐字段一致**；
- 每条目 ≤512 MiB，总条目 ≤256；解包到临时 GUID 目录，长度与哈希逐项复核。

用 `tools/make-edl-toolchain.ps1` 生成：

```powershell
powershell -ExecutionPolicy Bypass -File tools\make-edl-toolchain.ps1 `
  -ProfileJson profiles\<your-device>.json `
  -MaterialsDir <审阅材料目录（含 client\edl-ng.exe、client\edlusb.dll、loader 文件）> `
  -OutputPath edl-toolchain.zip
```

脚本会拒绝带 TODO 占位符的档案；`docs/profile-template.json` 只作字段参考，
填好后复制到 `profiles/` 再使用。

脚本按 manifest-first 顺序写入 zip 并自检与档案 pin 的一致性，可直接放到 EXE 旁使用。

## 7. 构建与测试（复现）

在 Linux Docker（示例镜像 `mcr.microsoft.com/dotnet/sdk:10.0.401`）交叉构建：

```bash
dotnet test  tests/ArmadaInstaller.Core.Tests/ArmadaInstaller.Core.Tests.csproj -c Release
dotnet publish src/ArmadaInstaller.App/ArmadaInstaller.App.csproj -c Release -r win-x64 \
  --self-contained true -p:PublishSingleFile=true -o out/publish
```

- 当前 0.1.19 源码在指定服务器 Docker 中 **178/178 通过**，包含真实官方镜像、18 个 Flat Build
  恢复包的 19 个严格映射、Flip2 完整 LUN 包、OpenABL v1.2 misc 设置、中英文资源、安装执行及恢复回归。
  日志为 `evidence/test-0.1.19.log`；新增一项关于页/恢复文案事实回归，该计数不是 22 款真机验证计数。
- 真实资料测试通过环境变量启用：`ARMADA_REAL_IMAGE=<镜像路径> ARMADA_REAL_IMAGE_SHA=<官方 SHA-256>`、
  `ARMADA_RECOVERY_ROOT=<恢复包根目录>`；可选 `ARMADA_RECOVERY_EVIDENCE` 和 `ARMADA_FLIP2_EVIDENCE`
  用于输出逐项证据。缺少这些路径时对应真实资料测试不执行其断言，不能用这种跳过代替完整验证。
- 已验证镜像：armada-20261109.img.gz（SHA-256 `5e27e294…f6712d9f`），
  解压 30,441,209,856 字节，C# 解析与独立 python 取证逐字一致。

## 8. 当前边界（如实声明）

- Odin3 已有经实机身份、专用 loader 和 LUN/GPT 取证支撑的完整档案。2026-12-05 已在同一台
  Odin3 上完成 127 region / 360 分块的全局备份，并按 Android 256 GiB、其余空间给 Armada 的计划
  完成安装写入：ESP、/boot、根卷、主/备份 GPT、userdata 头部清零六项均通过独立回读，新 GPT
  已解码逐字段核对。详见 `docs/TEST-REPORT.md` 与实机证据
  `evidence/odin3-live-20261205/install-0.1.13.md`。
- 安装后观察到同序列 Odin3 的 Android MTP 用户态，用户已在机器上确认刷入成功。默认进入 Android、
  userdata 清除后进入 OOBE 均为预期交付流程；OOBE 未恢复 ADB 不是安装失败。Armada 可从 OpenABL
  启动，其实际 Btrfs 扩容与独立恢复流程仍分别属于后续检查项。
- v0.1.14 的“校验后自动复位 + OOBE 弹窗”由模拟设备完整安装回归覆盖；现有真机成功记录来自
  v0.1.13，不把它倒写为 v0.1.14 的真机复位证据。
- Freedom 平板档案与 loader 不再嵌入 EXE，外部非 Armada 档案也不会加载到 9008 目录。当前 22/29
  内置覆盖中，只有 Odin3 有历史真机安装成功记录；其余 21 个恢复模板仍需要逐机型 Sahara、loader、
  实机几何/GPT 与 Android OOBE 验收，不能用平板材料或同 SoC 型号替代。
- 安装流程对镜像的要求与上游一致（三分区 MBR、FAT16 ESP、ext4 /boot、Btrfs root）；
  32 GiB 根分区是**装机容量规划**规则，不是镜像布局规则（官方镜像根分区 ≈26.87 GiB）。
- 本原型不做 OTA、不做多镜像管理、不做解锁 bootloader 状态修改。
- UI 与 Freedom 的已知差异：引导图为原创静态矢量图示（掌机主题，非 Freedom 的平板插画，亦无动画）。
  界面支持简体中文/英文动态切换；切换语言会作废旧冻结计划。中文安装写入 OpenABL `ZhHans`，英文
  通过删除 `MenuLanguage` 记录使用上游默认英文。驱动包已随包内置（qcser + Google/Oplus WinUSB），
  “安装或修复驱动”在平台就绪且内置资产解包完成后即可用。
