---
name: ouga-flash-tool
description: 维护欧加真刷机工具时加载：修改 WPF 界面、Fastboot 刷入或 payload.bin 解包；排查字体闪退、解包日志乱码、设备连接和重启跟随；构建、验收或发布 Windows 单文件 EXE。
---

# 欧加真刷机工具 V4

当前发布基线为 [V4.3.0](../../../CHANGELOG.md)。工作区程序使用构建脚本约定的 `欧加真刷机工具-GUI-v4.exe`，以程序版本判断内容。试测协作者更新时用独立检出目录，保留现有程序；工作区同步和发布均复制同一份已验收的正式包。

## 1. 定位

从对应分支的入口和 [GUI 回归用例](../../../tests/test_desktop.py) 开始。领域术语见 [GLOSSARY.md](../../../GLOSSARY.md)。

| 分支 | 源码入口 |
|---|---|
| 界面、确认和实时日志 | [FlashDesktop.cs](../../../FlashDesktop.cs) 的 `BuildLayout`、`BuildLog`、`UpdateControls`、`RunOperation`。保留三栏、紧凑窗口和高 DPI 布局。 |
| 镜像、解包和刷入 | [FlashOperations.cs](../../../FlashOperations.cs) 的 `ReadImagePlan`、`Unpack`、`Flash`、`FlashCustomImage`。分区清单与顺序以这里为准。 |
| 连接与重启 | [DesktopToolSession.cs](../../../DesktopToolSession.cs) 的 `StartAdb` 处理私有服务；[FlashOperations.cs](../../../FlashOperations.cs) 的 `GetDevices`、`Reboot` 处理探测与命令；[FlashDesktop.cs](../../../FlashDesktop.cs) 的 `FollowRebootSelection` 处理界面选中。 |
| 单 EXE | [build_single_exe.py](../../../build_single_exe.py) 编译 UTF-8 C# 并嵌入工具；[BundledTools.cs](../../../BundledTools.cs) 负责释放与校验。更换内嵌工具后由构建重算 [BundledTools.g.cs](../../../BundledTools.g.cs)，生成文件不手改。 |

定位完成：能指出行为归属，以及能观察到改动的回归用例。

## 2. 保持行为边界

- **窗口字体**：`BuildLog` 日志框与 `PartitionCellTemplate` 分区名列使用 `Consolas, Microsoft YaHei UI`。`GetFirstMatchingFont` 抛出 `UnauthorizedAccessException` 时按发生时机定位：主窗口刚打开，查日志框；点击预检后栈含 `GridViewRowPresenter.MeasureOverride`，查分区名列。后者用 `DesktopTests.test_preflight_renders_plan_rows` 回归，仅测清单数据不会触发布局。
- **解包日志**：从 [DesktopToolSession.cs](../../../DesktopToolSession.cs) 的 `DecodePayloadLine` 查起。解包器的控制台代码页不一定与 GUI 相同；stdout、stderr 都要用真实中文提示和路径验收，ADB/Fastboot 保持 UTF-8。对应回归为 `DesktopTests.test_payload_log_keeps_chinese_text_and_paths`。
- **锁定目标**：操作前按序列号与连接模式复核，每条设备命令绑定原序列号。多台设备未选中或原目标失效时，等待手选；不改用别的手机。
- **内置 ADB**：用本次进程专用的环回端口，不复用或停止外部 ADB。WinUSB 接口打不开、无设备、未授权和未初始化分别提示；Fastboot 独立探测。缺 ADB 密钥时，经用户确认才允许在 Windows 用户的 `.android` 目录生成。
- **重启跟随**：手动重启命令成功后，最多等 60 秒，只选回唯一同序列号且匹配预期模式的设备。手选覆盖跟随；同模式重启要允许短暂断线再回连。收到命令成功不代表手机已开机。
- **预检与解包**：已有镜像目录只预检；选择 `payload.bin` 时解到用户指定的空目录，保留镜像校验。和脚本比速度时先对齐解包器及 `-f`（跳过校验）设置，再用相同输入计时并逐分区核对 SHA-256。解包和预检不触发刷入，清单固定后不接纳新加入的镜像。部分失败可能仍显示「已完成」，处理见[解包说明](../../../README.md#解包)。
- **整包刷入**：仅从 Bootloader Fastboot 开始。清除数据需二次确认；动态分区维持「清 COW → 删除逻辑分区 → 刷入」顺序。缺镜像或关键命令失败就中止后续步骤，已执行的操作不回滚。
- **单镜像刷入**：分区名与文件路径独立，快捷项可手输替换。确认后只向选定分区写入一次，不额外切槽、擦除或重启。
- **便携运行**：工具释放到本次系统临时目录并校验 SHA-256，正常退出清理。配置和日志不落盘；用户选择的解包输出及确认生成的 ADB 密钥是例外。

改动完成：相应回归同时验证预期路径和失败、断连或取消等相关边界。

## 3. 构建与验收

在 Windows x64 工作区根使用 Python 3 和 .NET Framework 的 `csc`。编译器找不到时，用 `CSC` 指定 `csc.exe`。用不存在的路径构建候选包，脚本在编译前拒绝已存在的输出。

```powershell
$candidate = Join-Path ([IO.Path]::GetTempPath()) ("ouga-v4-" + [guid]::NewGuid().ToString('N') + '.exe')
python -B build_single_exe.py --output "$candidate"
if ($LASTEXITCODE -ne 0) { throw '构建失败' }
python -B tests/test_desktop.py --exe "$candidate"
if ($LASTEXITCODE -ne 0) { throw '回归失败' }
(Get-Item -LiteralPath $candidate).VersionInfo | Select-Object ProductVersion, FileVersion
```

验收完成：构建退出码为 0 并报告内嵌包版本；GUI 回归全绿，含模拟命令和交互、中文空格路径、跨工作目录的 `--check-bundle` 与临时目录清理。另报真机验证范围；涉及真机写入、擦除或重启时单独确认。

## 4. 版本与发布

- **版本来源**：只在 `FlashDesktop.ReleaseVersion` 设置程序版本。顶栏显示 `V<版本>`，Windows 产品版本为 `<版本>`，文件版本为 `<版本>.0`。若测试包仍是旧版本号，先设置正式号，构建并重新验收这一份；不要只改文件名。构建输出的 `bundle_version` 标识内嵌工具内容，不是程序版本。
- **正式发布**：仅在用户要求发布时，更新 [变更日志](../../../CHANGELOG.md) 和 [下载说明](../../../README.md)，以 `v<版本>` 标记对应源码提交。使用已验收的 EXE，不重新构建；附件命名为 `ColorOS_Flash_Tool_v<版本>.exe`，同时提供 `SHA256SUMS.txt`。
- **发布完成**：核对远程标签指向预期提交；验收包、替换后的工作区程序和 Release 附件的 SHA-256 三者一致。
