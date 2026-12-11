# Armada Windows 9008 原型 — 分项测试报告

- 报告日期：2026-12-06；测试版本：v0.1.19。
- 环境：Linux Docker（`mcr.microsoft.com/dotnet/sdk:10.0.401`，Windows x64 交叉构建）
- 命令：`dotnet test ArmadaInstaller.sln -c Release`（真实镜像与恢复包环境变量见下）
- v0.1.19 自动化测试结果：**178 / 178 通过**（xUnit 2.9.3；日志 `evidence/test-0.1.19.log`）
- 静态审查：本阶段未改 XAML 或业务流程；重新核对项目说明、公开文档、嵌入资源和源码目录完整性。

## v0.1.19：项目汇报与源码整理

- [项目介绍](../../PROJECT_INTRODUCTION.zh-CN.md)说明安装、备份和同机恢复流程，以及各项写入校验。
- 根目录中英文 README 增加项目组成和 Windows 源码入口；完整公开源码目录包含 Decky 插件、Windows
  应用、核心库、测试、机型档案、构建配置和随包资源，不包含设备备份、官方系统镜像或恢复固件。
- 公开文档移除本机交付路径和内网构建地址；Odin 3 的具体 ADB、SoC、USB/Sahara 序列号不再写入公开
  文档、档案来源说明或代码注释。序列转换测试改用合成示例值，不改变生产逻辑。

## v0.1.18：中英文界面检查

- 检查了中英文资源中的项目许可证、安装清除范围和恢复摘要。
- 已在 Windows 上实际启动编译后的 v0.1.18 EXE，打开“关于项目”，分别检查中文和英文文本并保存截图；
  证据位于 `evidence/ui-0.1.18-about/`。

## v0.1.17 历史阶段：恢复模板与整 LUN 导入

本轮完整测试同时使用：

- `ARMADA_REAL_IMAGE=/work/image/armada-20261109.img.gz` 及其固定 SHA-256；
- `ARMADA_RECOVERY_ROOT=/work/research/recovery-packages`；
- `ARMADA_RECOVERY_EVIDENCE=/work/evidence/recovery-packages-0.1.17.json`；
- `ARMADA_FLIP2_EVIDENCE=/work/evidence/retroid-flip2-profile-0.1.17.json`。

真实资料路径实际执行并通过：29 个 OpenABL DTB 型号及全部 SoC ABL 固定哈希、18 个 Flat Build
恢复包的 19 个型号映射，以及新增加的基础 Flip2 完整 LUN 包。生成器另保留 RP6 TOP-DPAD 的明确复用
映射；加入 Flip2 后，当前内嵌恢复 JSON 为 **21 个**，资源测试逐一核对型号、loader 长度/哈希和嵌入名。
加上 Odin3 档案，v0.1.17 的资源测试核对了 22 个型号名称。

新增导入路径只接受连续且不重复的 `lunN_complete.bin`；每个文件按 512/4096 字节扇区唯一识别，
有界读取主表及可用备份片段。主表头 CRC、数组 CRC、GUID、分区范围与重叠均复用
`OriginalGptImporter` 检查。Flip2 包六个 LUN 的备份尾部均缺失，因此逐项记录为 `primary-only`；
备份区部分损坏、主头 CRC 损坏、LUN 缺号及 Flat Build/整 LUN 混放均有拒绝回归。实机安装/恢复仍调用
完整 `Parse`，必须验证现场主备 GPT，不使用主表-only入口替代。

Flip2 证据来源为 TheGammaSqueeze 的公开社区 Release，不是 Retroid 官方支持声明。实际包只命名基础
Flip2，未标 Visionox；当前模板仅覆盖基础型号。loader 为 705,808 字节，SHA-256
`4155cd565422dc00c95a35a9325c7b47f7b42213b1df487a9f2fd1e241111807`。来源、四个分卷和提取成员
哈希见 `evidence/retroid-flip2-source.md`、`retroid-flip2-extracted.json` 与
`retroid-flip2-profile-0.1.17.json`。

v0.1.17 的自动化回归测试 177/177 项通过。Docker 发布的 `ArmadaInstaller-0.1.17.exe` 为
97,527,304 字节，SHA-256 为 `03D072475473CA485897E472F20651CAE7F9F5CCCE7E62BDCACB2EA3BE8BC6A0`。
在 Windows 上启动后显示中文环境页，切换到英文后页面资源随之更新。

## 按测试类与流程的覆盖

下表是 v0.1.8 的 77 项基线分类；v0.1.13 新增 6 项身份/重分区/4Kn 回归，v0.1.14 新增 2 项
安装后复位与失败反馈；v0.1.15 再新增 3 项，验证单包备份完整恢复准备、ZIP 路径穿越拒绝及真实
Odin3 档案的用户/缓存/元数据排除规则；v0.1.16 新增 2 项 OpenABL 变体和旧名称别名回归，合计 90 项。

| 测试类 | 用例数 | 覆盖的流程/能力 |
| --- | --- | --- |
| EdlSessionTests | 28 | 9008 通道纪律：手动/adb 进入、Sahara 初始证明、会话证明失效（设备更换/序列漂移/重置）、每 LUN 几何与扇区门限、读写校验（假 ACK、读回损坏、未知结局）、只读流零写入、越界/非整扇区/哈希不符前置拒绝、擦除与复位 |
| ArmadaDeviceCatalogTests | 11 | 真实镜像 OpenABL 29 个型号/DTB/SoC 逐项锁定、别名全局唯一、Visionox/TOP-DPAD 变体与旧网页名称兼容、Freedom 平板排除、`Odin3` 精确别名及非模糊匹配、官方支持与完整档案分离、平板/错误 SoC/不完整档案不得进入 adb 重启、手动观察不依赖占位档案 |
| Fat16Tests | 13 | ESP 文件系统：格式化/解析往返（512B 与 4KiB 扇区）、16 KiB 簇与 FAT16 类型门限、子目录与长文件名、容量边界、卷 ID 保留复制 |
| UpstreamImageTests | 9 | 官方镜像：哈希先行、MBR 布局门限（签名/分区数/连续性/GPT 保护拒绝）、截断 gzip 拒绝、范围提取精确字节与哈希、版本命名、**真实镜像全量检查**（见下） |
| InstallPlanTests | 6 | 装机规划：上游滑条范围（fresh 工厂布局）、占用尾部拒绝、冻结计划与负载哈希、4KiB 扇区 GPT 构建、GPT 片段往返解析 |
| RescueRoundTripTests | 8 | 备份/恢复：捕获几何+GPT+分区、挂起 BCB 拒绝、非完整/被篡改分块拒绝、跨设备与几何不匹配拒绝、GPT 被毁后不读当前表恢复、完整往返（分区+双 GPT+BCB） |
| InternalInstallExecutionTests | 4 | 安装执行：未确认零写入、GPT 漂移中止零写入、journal 与失败证据、完整安装（负载+双 GPT 提交+userdata 清零） |

## 真实官方镜像验证（离线，无真机）

`ARMADA_REAL_IMAGE=/image/armada-20261109.img.gz`、
`ARMADA_REAL_IMAGE_SHA=5e27e294ba73bda74c09d4b1b7b3913c497f1640d63dd961e138ba98f6712d9f`：

- SHA-256 核对一致 → MBR 三分区（p1 501 MiB FAT16/`ARMADA`/KERNEL+DTBS+LOADER+OPENABL，
  p2 恰 1 GiB ext4 0xEF53，p3 28,841,065,984 B Btrfs）→ 30 GiB 全量解压校验；
- 断言与独立 python 取证逐字锁定（ESP 起点 1,048,576、各分区字节数、解压总长 ≥30,441,209,856、版本 20261109）。

## Odin3 实机身份与档案证据

- [Armada 官方支持页](https://armadaos.dev/devices/supported-devices/)列出 AYN Odin 3 / SM8750；
  Android 型号 `Odin3` 与 SoC `SM8750` 均与目标机一致。
- ADB 序列、SoC serial 与 Sahara/USB 总线序列已在实机证据中交叉核对一致；公开源码文档不保留具体设备序列号；
  Sahara HWID 为 `003140E100000000`。Android USB 总线描述也提供同一序列证明。
- 完整 `Odin3_20260204.7z` 的长度为 1,859,618,862 字节，SHA-256 为
  `296e10d07dfa9d1c82bdf816d83cbb62066cf9f5282379b5724170f9a6636e94`；全部成员的 CRC 检查通过。
- 专用 loader `xbl_s_devprg_ns.melf` 为 1,704,356 字节，SHA-256
  `149db8ae7b66718c98affa1e7add0c2ead788a016f02358fb3d4c934a394effb`，本地与服务器提取副本一致。
- 实机 Firehose 几何显示 8 个 enabled LUN，均为 4096 字节扇区；LUN0–5 有 GPT并构成档案操作范围，
  LUN6/7 只有几何而无 GPT，未被擅自添加为分区目标。
- 现场备份为 `complete`：127 个 region、360 个分块，序列/HWID 与上述身份一致；manifest 与边车
  SHA-256 均为 `65d2c5d087e9e68363d1d46b62d2eed2f2cd614ea53d8482d3634cac25570879`。

## Odin3 真机安装（v0.1.13）

用户明确授权写入，并指定 Android 保留 256 GiB、其余空间给 Armada。最终安装计划使用 4096 字节扇区：

- userdata：起始 7,517,992，结束（不含）74,627,072，约 256.000824 GiB；
- ARMADA：74,627,072 + 131,072 扇区；
- ARMADA_BOOT：74,758,144 + 262,144 扇区；
- ARMADA_ROOT：75,020,288 + 180,823,808 扇区，结束（不含）255,844,096；
- Armada 总分配 742,264,930,304 字节（691.2880859375 GiB）。

最终日志 `install-success-0.1.13-journal.jsonl` 中，ESP、/boot、root、gpt-primary、gpt-backup、
userdata-zero 六项均有对应的 intent 和 verified，没有 failed；根卷实际补零载荷为
28,841,066,496 字节，回读 SHA-256 为
`D1DEFCDF7CC44154D71B4E159616949C93AE9DD3268777E8D8D19FD5C24E1491`。
主/备份 GPT 均独立回读，新表再次读取并解码，逐字段匹配上述边界。

安装后 Windows 观察到与实机记录相符的 Odin3 Android MTP（`VID_18D1/PID_4EE1`，服务
`WUDFWpdMtp`）。用户随后在现场确认机器已经刷入成功，并明确默认启动 Android、userdata 清空后进入
OOBE 是预期验收流程。

完整记录见 `evidence/odin3-live-20261205/install-0.1.13.md`；Android 现场值保存在同目录
`android-boot-observation.json`。

## OpenABL 实际型号目录复核（v0.1.16）

- OpenABL v1.2（`ae7dad0eec1cbd568f270e95b6ce401527e868c9`）的 `Efi/Models.c` 不是静态支持表：
  它扫描 `dtbs/qcom` 等目录，并由 `Core/DeviceTree.c` 读取每份 DTB 根节点的 `model` 后去重显示。
  `Panel.c` 仅是面板适配子集，未被用作支持目录来源。
- Armada pin `384ac7c03194a839edcecc5cc55628217bac621b` 的 `supported-dtbs` 有 29 项；实际
  `armada-20261109.img.gz` 的 ESP `dtbs/qcom` 也逐项包含这 29 份 DTB。提取后独立解析根节点，
  得到 29 个不重复型号名称，未用网页 26 行替代实际菜单。
- 相比 v0.1.15，新增 `Retroid Pocket 5 Visionox`、`Retroid Pocket Flip2 Visionox` 和
  `Retroid Pocket 6 TOP-DPAD`；显示名改为 OpenABL 原文的还有 `KONKR Pocket FIT`、
  `KONKR Pocket FIT Elite`、`MANGMI Air Y Pro`、`Retroid Pocket Flip2`。旧网页标签保留为精确别名。
- 每项目录同时锁定 DTB basename 和 OpenABL-facing SoC（QCS8550/CQ8725S 按 compatible 归一为
  SM8550/SM8750）。所有型号原文均可精确解析，所有 Android/profile 别名全局唯一；三项 Visionox/
  TOP-DPAD 变体不会抢占基础型号的既有 Android 别名。
- 证据 `evidence/openabl-models-0.1.16.json` 保存 29 项的 model、compatible、DTB 名、字节数和
  SHA-256；`evidence/openabl-models/` 保存从镜像 ESP 提取的对应 DTB。

## 9008 机型与单包备份复核（v0.1.15）

- 官方支持目录仍为 Armada 的 26 款掌机，不含 TB322FC/TB323FU/TB710FU；Android 入口与 Sahara 手动入口
  均同时约束官方机型、SoC、完整档案和真实硬件身份。
- 之前虽未允许平板通过门禁，但仍把三份平板档案及其 loader 嵌入 EXE。本版已移除这些产品资源，
  外部 profiles 目录里的非 Armada 档案也会跳过。对 Docker 发布的 `ArmadaInstaller.dll` 直接核对
  资源名：Odin3 档案与专用 loader 存在，三份平板档案及 g4/g5/tb710fu loader 均不存在；证据见
  `evidence/resources-0.1.15.json`。
- 备份排除项锁定 `userdata`、`cache`（存在时）、`metadata`、`rawdump`：不读取其分区内容，但 GPT
  条目保留。参考项目 `docs/package-contract.md` 同样排除 userdata/rawdump/metadata；本版另显式覆盖
  双清中的 cache 名称。
- 新备份最终交付一个 `armada-backup-时间.zip`。采集仍使用 64 MiB GZip 分块并做压缩/原始双哈希；
  外层 ZIP 只存储这些已压缩成员，避免无意义的二次压缩。封装后重新打开 ZIP，逐成员核对长度和
  SHA-256，再把 `.part` 改为正式 `.zip`，正式界面随后清理本次临时目录。
- 恢复可直接选 ZIP，也可选旧目录中的 manifest.json。ZIP 解包只接受安全的直接文件名和本程序的
  存储格式；之后仍执行同机、几何、全部压缩/原始哈希和恢复准备校验。回归实际走完
  “capture → package → extract → open → PrepareRestore”，另有 `../escaped` 拒绝测试。

## 发布产物

- **v0.1.16（历史）**：`ArmadaInstaller-0.1.16.exe`（win-x64 单文件自包含）：
  88,254,074 字节，SHA-256 `e7475c32b96912a715f75aedb7e091b23af7b44bb5506bd1be4f103debabee1a`。
  Docker 回归 **90/90**（含真实官方镜像）。本版变更：
  1. 支持目录改以 OpenABL 的真实 DTB 扫描结果为准，逐项登记 `armada-20261109` 的 29 个根节点
     model、DTB basename 和 SoC，不再把网页 26 行或 Panel.c 子集当成完整列表。
  2. 新增 Retroid Pocket 5 Visionox、Retroid Pocket Flip2 Visionox、Retroid Pocket 6 TOP-DPAD；
     KONKR Pocket FIT / FIT Elite、MANGMI Air Y Pro、Retroid Pocket Flip2 使用 OpenABL 原文。
  3. 旧网页名称继续作为精确别名；全部 Android/profile 别名做全局唯一性回归，变体不会抢占基础
     型号的既有别名。官方支持目录与完整 9008 档案门控仍保持分离。
  4. 新增两项变体/旧名称回归，静态检查 38 个 XAML 事件和资源/资产引用通过。
- **v0.1.15（历史）**：`ArmadaInstaller-0.1.15.exe`（win-x64 单文件自包含）：
  88,253,395 字节，SHA-256 `8ef25b1a83addf23c4a98ccfeb4e00cb764fa0240baaf244f14c67b63e4df434`。
  Docker 回归 **88/88**（含真实官方镜像）。本版变更：
  1. 移除 EXE 中 Freedom 平板的三份 9008 档案与 g4/g5/tb710fu loader；外部 profiles 目录里的非
     Armada 官方机型也拒绝加载。保留 Armada 官方 26 掌机目录和 Odin3 的实测完整档案。
  2. 新增 `BackupPackage`：complete 目录的 manifest、边车和 GZip 分块封装成单个 ZIP；逐成员
     长度/SHA-256 复核后才发布正式文件名，随后由正式流程清理临时目录。打包失败保留 complete 目录。
  3. 恢复可直接选择 ZIP，旧目录备份通过 manifest.json 进入；安全解包后复用全部同机、几何与双哈希
     校验。成功恢复或切换功能时清理本次解包目录，不改写原 ZIP。
  4. 排除 `userdata`、`cache`、`metadata`、`rawdump` 内容并保留其 GPT 条目；新增 ZIP 恢复准备往返、
     路径穿越及真实 Odin3 档案排除规则测试，静态检查 38 个 XAML 事件和资源/资产引用通过。
- v0.1.14（历史）：`ArmadaInstaller-0.1.14.exe`（win-x64 单文件自包含）：
  90,459,972 字节，SHA-256 `82afdae95d6f00ecd62ac764b707b58484cefb55c1c7a2724ce52aa8e81c0a7d`。
  Docker 回归 **85/85**（含真实官方镜像）。本版按用户确认的 Odin3 交付流程修改安装完成阶段：
  1. 六项写入/回读与新 GPT 解码全部通过后，调用既有 `EdlSession.ResetAsync()` 发送
     `reset --mode Reset --delay 1`，并追加 `reset-accepted` 日志；该证据只表示 Firehose 接受复位，
     不冒充 Android 已完成启动。
  2. 正式界面在复位被接受后弹窗：设备正在重启到 Android，首次启动进入 OOBE，请按屏幕完成设置
     并验收；另注明需要 Armada 时从 OpenABL 选择 Linux，不再要求先关闭安装器再手动关机。
  3. 若复位失败或结果未知，执行结果单独保存 `ResetFailure` 并记录 `reset-failed`；界面明确保留
     “全部写入和校验已完成”，仅在设备未自行重启时要求手动关机后开机，不把该问题误报成写入失败。
  4. 新增两项模拟安装回归，覆盖复位顺序、会话证明清理、失败结果和日志。
- v0.1.13（历史）：`ArmadaInstaller-0.1.13.exe`（win-x64 单文件自包含）：
  90,458,542 字节，SHA-256 `c6cfeba12da1773bdb07b00cab5ab9427bafe21b646f66b09cdb9365ccff7152`。
  Docker 回归 **83/83**（含真实官方镜像）。Odin3 安装记录：
  1. 加入 Sahara HWID、专用 loader、六个 GPT LUN 和 Android 初始化范围完备的 Odin3 档案；
     核对 SoC serial 与 9008 序列，并在常规转换不适用时读取唯一 Android USB 总线序列证明。
  2. 支持严格匹配 Armada 三分区尾部的重分区，保留前部分区与 userdata UUID/属性，复用 18/19/20；
     未知尾部、错误类型或不连续布局均拒绝。
  3. 根载荷的写入长度、扇区数与哈希均覆盖按扇区对齐后的字节。
  4. 已完成同机全局备份和 256 GiB Android 安装写入/回读；用户现场确认刷入成功，Android 默认启动
     并进入 OOBE 为预期结果。
- v0.1.8（历史）：`ArmadaInstaller-0.1.8.exe`（win-x64 单文件自包含）：
  89,726,102 字节，SHA-256 `17ca713c7e3f5805362ac7214e66ecfdd5f21a81fdb4e7aebeae40974a46f8da`。
  文件版本、产品版本与托管程序集版本均为 0.1.8。
  本版变更（对齐用户提供的 Freedom 弹窗截图与实际 PR 源码 `3dc373d4`）：
  1. 二次启动由系统 `MessageBox` 改为随主题的品牌弹窗，使用风帆、主界面字体、卡片与主次按钮；
     “保留原窗口”为右侧默认/取消动作，“关闭原窗口并打开此版本”为左侧明确替换动作。
  2. 忙碌与无法接管同样使用品牌弹窗；保留设备操作期间拒绝关闭、崩溃互斥锁接管和旧版本
     无法自动关闭时的失败处理。
  3. 启动改为取得单实例所有权后才创建 `MainWindow`；弹窗阶段显式控制应用退出，避免临时窗口
     关闭后误结束新进程。
  4. 回归 **77/77**（含真实 30 GiB 官方镜像检查）；静态审计 38 个 XAML 事件处理器及资源/资产/
     名称交叉引用全部通过。正式 EXE 实测“保留”与“替换”两种选择，均只留下预期实例；
     忙碌探针 + 正式第二 EXE 验证拒绝接管、第二实例退出且原窗口存活。截图见
     `evidence/single-instance-0.1.8.md` 与 `evidence/ui-0.1.8/`。未连接或写入设备。
- v0.1.7（历史）：`ArmadaInstaller-0.1.7.exe`（win-x64 单文件自包含）：
  89,721,786 字节，SHA-256 `c7c8216552839f09a2ff951e4d357a6d0cb0d7b10f0716cf749c4a3b1eb50650`。
  文件版本、产品版本与托管程序集版本均为 0.1.7。
  本版机型识别测试：
  1. 新增独立 Armada 官方支持矩阵（26 款掌机），不再以 Freedom 平板档案目录充当支持列表；
     `Odin3` 明确映射为 AYN Odin 3 / SM8750，其他别名也只精确匹配，不做模糊推断。
  2. 官方支持与完整 9008 档案分开判定；官方支持但缺硬件 ID、loader 或布局材料时，明确报告
     “档案未就绪”，并在 `adb reboot edl` 前停止，不声称可实机操作。
  3. 档案选择同时约束机型与 SoC；不完整档案、错误 SoC、Freedom 平板档案均不得进入重启或
     loader 上传。Android 型号与后续 Sahara 身份不一致也会停止。
  4. 手动 9008 观察不再任意选用目录中的第一份档案作占位；Sahara 识别后先核对官方支持和 SoC，
     再允许加载工具链。
  5. 回归 **77/77**（含真实 30 GiB 官方镜像检查）；已核对 37 个 XAML 事件处理器及资源引用，并在 Windows 上启动 v0.1.7，核验窗口标题、文件与程序集版本。
- v0.1.6（历史）：`ArmadaInstaller-0.1.6.exe`（win-x64 单文件自包含）：
  89,720,026 字节，SHA-256 `596b6afb894d3bbc9c7ba85d94f517e096bce017dc88fc1aa373bfe389bb4c28`
  （独立审核交付副本与构建产物的哈希一致）。
  本版检查项目：
  1. **单实例运行**：命名互斥锁检测首个实例；第二次启动弹出选择——「否」退出不重复开启；
     「是」通过命名事件请求旧实例优雅关闭（旧实例正在执行设备操作时拒绝关闭并提示），
     互斥锁交接后再打开新窗口。互斥锁被放弃（旧实例崩溃残留）时直接接管，不再弹窗。
  2. **工具链完整性闭环**：内置资产解包改为 长度+SHA-256 双验证，被篡改/截断自动重新解包；
     会话构建时 edl-ng 客户端与 libusb 强制校验审阅 pin（edl-ng `b70b2104…e0ac` 12,016,689 字节、
     libusb `72b00219…18ae` 157,696 字节），与 loader 档案 pin 同级。
  3. **档案回退**：程序旁 profiles 目录里的半成品档案不再遮蔽随包完整档案（无完整档案时自动回退内置）。
  4. **更换工作目录后内置资产重新解包**到新目录，`内置连接工具` 状态随动。
  5. **驱动「安装或修复」**：驱动全部正常时同样可用（修复语义，重装全部随包驱动）。
  6. 修正环境页遗留文案（“缺少 edl-toolchain.zip”→内置工具链措辞）。
- v0.1.5（历史）：89,717,892 字节，SHA-256 `454b3c4880ca1add889f47dde64acecb54c1d220c01466e1059fb490aaa24a98`。
  引导卡重绘 6 张原创矢量图示、版本号归正 0.1.5。
- v0.4.0（历史）：89,712,528 字节，SHA-256 `17e091d95a7f3d9f23525ab17bd17e434232dde581c6ee18d577635d1268d090`。
  日志分模块显示、关于页作者头像与赞助二维码。
- v0.3.0（历史）：87,485,744 字节，SHA-256 `2b904637fbd76a400c0f72213b399aeb2dbaf90bb5ed1b15affa7760a8e22d0b`。
  安卓优先进入 9008、关于项目独立页、带版本号文件名、功能切换面板隔离修复。
- v0.2.0（历史）：87,483,241 字节，SHA-256 `3a505a31ae92317c571b7a9b5a912d0fe75f69869dfab911d47bc856d0c87df7`。
- UI 层重构（环境/驱动准备页、功能卡片页、左分栏向导、深浅色主题）不改动 Core 规划/救援语义；
  重构后回归仍为 68/68 通过（v0.3.0 复跑确认）。
- 按用户审核纠正：首页仅保留计划内 3 个功能入口（删除未实现功能占位卡）；
  产品文案面向**安卓掌机**（不照搬 Freedom 的平板 wording）。
- 本机自审（v0.1.6）：**单实例双场景实测**——场景 A 二次启动弹窗选「否」：第二个进程退出、首实例存活、
  系统仅 1 进程；场景 B 选「是」：旧实例关闭、新实例接管、系统仅 1 进程、标题 v0.1.6。全界面回归断言
  （环境页/首页/安装向导双按钮/三分模块日志卡/关于页头像与赞助二维码）在 App 启动路径改动后复跑全过；
  静态交叉检查（37 个事件处理器、FindName、资源键、嵌入资产路径、x:Name 唯一性）通过；
  回归 68/68。v0.1.5 已目视验证 6 张矢量图示与浅色适配。
