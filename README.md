# 欧加真刷机工具 V5

**ColorOS / realme UI 固件刷机工具 · Windows 单文件图形界面**

OPPO · 一加（OnePlus）· realme —— 圈内合称「欧加真」。

[![Release](https://img.shields.io/github/v/release/yetier55/ColorOS_Flash_Tool?label=release)](https://github.com/yetier55/ColorOS_Flash_Tool/releases/latest)
![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0078D6)
![.NET](https://img.shields.io/badge/.NET%20Framework-4.x-512BD4)
[![License](https://img.shields.io/badge/license-MIT-green)](LICENSE)

[下载](#下载与运行) · [功能](#功能) · [使用说明](#使用说明) · [从源码构建](#从源码构建) · [常见问题](#常见问题)

![界面预览](docs/preview.png)

---

## 简介

这是一个面向 OPPO / 一加 / realme 机型（ColorOS、realme UI 固件）的 Windows 图形刷机工具。整个工具只有一个 EXE：内置 `adb`、`fastboot` 与 `payload.bin` 解包器，双击即用，不需要安装、不需要单独的 Android SDK，也不在系统里留下配置。

它解决的是「整包刷入」这一个具体问题：把手上的 `payload.bin` 或已解包的镜像文件夹，按固定顺序、固定分区清单，一次刷进手机；或者只解包、只重启、只写一个镜像。

设计上的取舍是**保守**：目标设备在操作前按序列号与连接模式双重锁定，每条命令都绑定原序列号；镜像清单一旦预检通过就固定，后续不再接纳新镜像；任何一步失败只中止后续步骤，不擅自换设备、不自动重试、不回滚。

## 功能

| 功能 | 说明 |
| --- | --- |
| **整包刷入** | 从镜像文件夹或 `payload.bin` 生成固定清单，按「引导阶段 → fastbootd → 动态分区重建」顺序刷入，支持保留数据 / 清除数据两种方式；刷写模式可选「标准」或「全部在 fastbootd」 |
| **解包** | `payload.bin` → 镜像文件，带 payload 校验，只产生文件，不操作手机 |
| **单镜像刷入** | 指定分区名 + `.img`，向选定分区写入一次；Bootloader Fastboot 与 fastbootd 下均可刷入（`init_boot` / `recovery` / `boot` 为快捷项，可手输替换） |
| **重启** | ADB 与 Fastboot / fastbootd 下均可进入 fastbootd、Bootloader、Recovery 或重启到系统 |
| **设备管理** | 自动探测 ADB / Fastboot，区分「ADB 未授权」「ADB 离线」「Fastboot」「fastbootd」；单设备自动选中，多设备必须手选 |
| **实时日志** | 命令输出逐行进入日志面板，支持复制全部或选中内容 |
| **便携运行** | 内置工具释放到本次系统临时目录并逐个校验 SHA-256，正常退出后清理；配置与日志不落盘 |

### 刷入顺序

整包刷入只允许从 **Bootloader Fastboot** 开始，默认「标准」步骤如下（与 `FlashOperations.cs` 的 `Flash` 一致）：

1. `--set-active=a`
2. 刷入**引导阶段**镜像：`modem`、`vbmeta`、`vbmeta_system`、`vbmeta_vendor`（`vbmeta*` 自动附带 `--disable-verity --disable-verification`）
3. `reboot fastboot` 进入 **fastbootd**，按原序列号等待（最长 30 秒）
4. 刷入**杂项**镜像（清单中不属于已知分区名的 `.img`，例如 `boot`、`dtbo`）
5. 重建**动态分区**：先删除 `<分区>_a-cow`、`<分区>_b-cow`，再删除逻辑分区，最后刷入
6. 再次 `--set-active=a`
7. 选择「清除数据刷入」时，擦除 `cache`、`userdata`、`metadata`
8. `reboot`

刷机页的「刷写模式」为二选一，默认「标准（现有流程）」即上述步骤。选择「全部在 fastbootd」时，起始仍必须是 **Bootloader Fastboot**，但只向它发出 `reboot fastboot`；进入 fastbootd 后才执行 `--set-active=a`、刷入引导阶段 / 杂项 / 动态分区，以及之后的设活动槽、（可选）清数据和 `reboot`。两种模式的镜像范围与刷入顺序相同，确认弹窗会标明所选模式；切换模式不需要重新预检。

必需镜像共 19 个：`modem`、`vbmeta`、`vbmeta_system`、`vbmeta_vendor`，以及 `my_bigball`、`my_carrier`、`my_engineering`、`my_heytap`、`my_manifest`、`my_product`、`my_region`、`my_stock`、`odm`、`product`、`system`、`system_dlkm`、`system_ext`、`vendor`、`vendor_dlkm`。缺任意一个，预检直接报错，不会开始刷机。

`my_preload`、`my_company` 存在时归入可选；`frp`、`cache`、`userdata`、`metadata`（含 `_a` / `_b` 变体）会被自动排除，不参与刷入。

## 下载与运行

从 [v5.0.0 发布页](https://github.com/yetier55/ColorOS_Flash_Tool/releases/tag/v5.0.0) 下载 `ColorOS_Flash_Tool_v5.0.0.exe`，双击运行。

- **系统要求**：Windows 10 / 11 x64（系统自带的 .NET Framework 4.x 即可，无需额外安装）
- **无需安装**：单个 EXE，可放在任意目录，包括含中文和空格的路径
- **校验**：每个版本都附带 `SHA256SUMS.txt`，可用 `certutil -hashfile <文件> SHA256` 核对

### 首次使用

1. 手机打开「开发者选项 → USB 调试」，连接电脑
2. 工具右栏会显示探测到的设备；**缺失 ADB 密钥**时点「初始化 ADB」，按提示在 `%USERPROFILE%\.android` 生成密钥
3. 手机上确认「允许 USB 调试」的授权弹窗

> 工具内置的 ADB 使用本次进程独占的环回端口，不会复用也不会停止你系统里已有的 adb 服务；但仍建议刷机前退出手机助手、投屏、模拟器等可能抢占 USB 接口的程序。

## 使用说明

### 整包刷入

1. 左栏选「刷机」，选择镜像来源：
   - **镜像文件夹**：已解包的固件目录（任意子目录不支持，只读该层）
   - **payload.bin**：填写 `payload.bin` 路径与一个**空的**解包输出目录
2. 点「预检」（选择 payload 时为「解包并预检」）。预检只读文件、不碰手机，通过后清单固定
3. 手机进入 **Bootloader Fastboot**，在右栏选中目标设备
4. 在「刷写模式」选择：
   - **标准（现有流程）**：默认，引导阶段在 Bootloader Fastboot 刷入，其余在 fastbootd 执行
   - **全部在 fastbootd**：在 Bootloader Fastboot 只发出进入 fastbootd 的 `reboot fastboot`，进入后设置活动槽、刷入全部分区、清除数据与重启都在 fastbootd 执行
5. 点「保留数据刷入」或「清除数据刷入」（后者需要二次确认）
6. 看右侧实时日志；任何一步失败会立即停止，已完成的操作不会回滚

> 两种刷写模式的起始都必须是 Bootloader Fastboot，不是 fastbootd。若手机当前在系统里，请先在「重启」页进入 Bootloader。

### 解包

左栏选「解包」：指定 `payload.bin` 和一个空文件夹，点「开始解包」。工具会带上镜像校验提取全部分区，结束后不触碰手机。输出目录必须为空，避免覆盖已有文件。

> 如果日志出现「镜像哈希校验失败」，即使界面显示「已完成」，也不要刷入这个目录的镜像。解包器可能只写出了部分分区；请核对固件来源和完整性，再用新的空目录解包。

### 单镜像刷入

左栏选「镜像刷入」：手机处于 Bootloader Fastboot 或 fastbootd 均可。填写分区名（或从 `init_boot` / `recovery` / `boot` 快捷项选择后改写）、选择 `.img` 文件，确认后向该分区写入一次。不切槽、不擦除、不重启。

### 重启

左栏选「重启」：ADB 与 Fastboot / fastbootd 各有一组按钮。命令发送成功后，工具会在 60 秒内尝试找回**同一序列号、同一目标模式**的设备并自动选中；超时或出现多台同序列号设备时保持未选中，需要你手选。

> 「命令发送成功」不等于「手机已经开机」。重启后能否进系统，需要你自己观察。

## 从源码构建

要求：Windows x64、Python 3、.NET Framework 4.x 自带的 `csc.exe`（找不到时用 `CSC` 环境变量指定编译器路径）。

```powershell
# 构建到一个尚不存在的路径（脚本会拒绝覆盖已有文件）
$candidate = Join-Path ([IO.Path]::GetTempPath()) ("ouga-v5-" + [guid]::NewGuid().ToString('N') + '.exe')
python -B build_single_exe.py --output "$candidate"

# GUI 回归（模拟命令与交互、中文空格路径、--check-bundle、临时目录清理）
python -B tests/test_desktop.py --exe "$candidate"
```

不指定 `--output` 时，默认在仓库根输出 `ColorOS_Flash_Tool_v<版本>.exe`（版本从 `FlashDesktop.ReleaseVersion` 读取，当前为 `ColorOS_Flash_Tool_v5.0.0.exe`），与 GitHub Release 附件同名；输出已存在时脚本会拒绝覆盖。

构建脚本会：编译 WPF 源码 → 计算 `tool/` 下 5 个内置工具的 SHA-256 → 重写 `BundledTools.g.cs` → 把工具作为资源嵌入 → 输出单个 EXE。`BundledTools.g.cs` 是生成文件，不要手改。

### 自动发布（GitHub Actions）

[发布工作流](.github/workflows/release.yml) 在推送形如 `v5.0.0` 的标签时自动执行，运行环境为 `windows-latest`：

1. 校验标签与 `FlashDesktop.ReleaseVersion` 完全一致，不一致直接失败
2. 构建 `ColorOS_Flash_Tool_v<版本>.exe`
3. 运行完整 Windows GUI 回归
4. 生成 `SHA256SUMS.txt`
5. 用仓库自带的 `GITHUB_TOKEN` 创建 GitHub Release 并上传 EXE 与校验文件

发布新版本：先更新 `FlashDesktop.ReleaseVersion`、CHANGELOG 中对应版本的条目和 README，提交并推送 `main`，再创建并推送对应的 `v<版本>` 标签。前面的校验、构建或回归失败时不会创建 Release。也可以在 Actions 页面手动运行该工作流：只构建并运行回归，不创建 Release，适合验证流程。

> 已发布的 v5.0.0 是在启用该工作流之前本地构建上传的，附件保持不变；后续新标签由 GitHub Actions 直接构建并发布，不再手动上传发布附件。

## 目录结构

```
.
├── FlashDesktop.cs        # WPF 界面：三栏布局、页面、确认框、实时日志、重启后跟随选中
├── FlashOperations.cs     # 镜像清单、解包、整包刷入、单镜像刷入、重启、设备探测
├── DesktopToolSession.cs  # 内置工具释放与会话：私有 ADB 服务、环回端口、环境隔离
├── BundledTools.cs        # 内嵌工具的释放与 SHA-256 校验
├── BundledTools.g.cs      # 构建生成：工具名、哈希、包版本
├── build_single_exe.py    # 编译并打包成单个 EXE
├── tests/test_desktop.py  # GUI 回归用例
├── tool/                  # 内嵌工具：adb、fastboot、payload 解包器
├── 一加.ico               # 图标
├── GLOSSARY.md            # 术语表
└── docs/preview.png       # 界面预览
```

## 常见问题

**提示「ADB 无法打开 USB 接口」**
有其他程序占用了手机的 USB 接口。退出手机助手、投屏软件、模拟器或系统里常驻的 adb 服务后点「检测连接」重试。

**显示「ADB 未授权」**
在手机上确认「允许 USB 调试」弹窗；若从未弹窗，点「初始化 ADB」生成密钥后重新插拔数据线。

**设备列表里有多台设备，但没自动选中**
这是有意为之：工具不会替你猜目标。只连一台手机，或手动在列表中选择。

**等 fastbootd 超时**
手机没有在 30 秒内回到 fastbootd。检查数据线与驱动，重新进入 Bootloader 后再试；已完成的步骤不会回滚，需要重新刷入。

**预检提示缺少必需镜像**
镜像不完整（常见于只解出了部分分区，或文件夹里混入了别的机型固件）。换用完整的官方固件包。

**杀毒软件报毒**
单文件 EXE 会在临时目录释放 adb / fastboot，部分杀软据此判为可疑。请核对 Releases 中的 SHA-256；仍不放心可用源码自行构建。

## 已知限制

- 仅支持 Windows x64；不提供命令行版本、不支持 macOS / Linux
- 面向 A/B 动态分区机型，固定使用 **a 槽** 作为活动槽
- 整包刷入只从 Bootloader Fastboot 开始，不支持从 fastbootd 起始
- 不做失败回滚，也不验证刷入后能否开机
- 镜像只按分区名匹配，无法校验固件与机型的对应关系——刷错固件导致的后果需要自行承担

## 免责声明

刷机有风险：可能丢失数据、变砖或失去保修。请务必确认固件与机型匹配，并在刷机前完成备份。使用本工具造成的任何直接或间接后果，由使用者自行承担。

## 致谢

- [Android SDK Platform-Tools](https://developer.android.com/tools/releases/platform-tools)：`adb`、`fastboot`
- `payload.exe`：PayloadConsole（`payload.bin` 提取工具），作者 酷安 @雾之行

## License

[MIT](LICENSE)

---

### English

**ColorOS Flash Tool V5** — a single-file Windows GUI for flashing OPPO / OnePlus / realme (ColorOS / realme UI) firmware. It bundles `adb`, `fastboot` and a `payload.bin` extractor, builds a fixed partition plan from an image folder or `payload.bin`, and flashes in a conservative, device-locked order: bootloader-stage images → fastbootd → dynamic partition rebuild. The full-flash mode can be set to standard or all-in-fastbootd; a single custom image can be flashed from either Bootloader Fastboot or fastbootd. Also unpacks payloads and reboots into fastbootd / bootloader / recovery / system.

Windows 10/11 x64 only. No installation, no configuration written to disk, bundled tools verified by SHA-256 and cleaned up on exit. Build from source with Python 3 + .NET Framework `csc`. Licensed under MIT. Flash at your own risk — always back up first.
