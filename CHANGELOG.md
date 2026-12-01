# 更新日志

格式参考 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/)。

## V4 — 2026-12-01

首个公开版本。Windows 10/11 x64 单文件 GUI，内置 `adb`、`fastboot` 与 payload 解包器。

### 刷机

- 整包刷入支持两种镜像来源：已解包的镜像文件夹，或 `payload.bin`（解包到指定空目录后自动预检）
- 预检阶段固定本次镜像清单：19 个必需镜像（`modem`、`vbmeta`、`vbmeta_system`、`vbmeta_vendor` 与 15 个动态分区）缺失即报错，清单固定后不再接纳新镜像
- 按「`--set-active=a` → 引导阶段 → 切 fastbootd → 杂项 → 重建动态分区 → 再设活动槽 →（可选）清数据 → 重启」的固定顺序执行
- `vbmeta*` 镜像自动附带 `--disable-verity --disable-verification`
- 动态分区按「删 `<分区>_a-cow` / `<分区>_b-cow` → 删逻辑分区 → 刷入」重建
- 「保留数据刷入」与「清除数据刷入」两种方式，后者二次确认并擦除 `cache`、`userdata`、`metadata`
- `frp`、`cache`、`userdata`、`metadata` 及其 `_a` / `_b` 变体自动排除，不参与刷入
- 任一步失败立即中止后续步骤，不回滚、不换设备、不自动重试

### 解包与单镜像

- `payload.bin` 解包带镜像校验，只写文件不操作手机，输出目录必须为空
- 单镜像刷入：分区名与文件路径独立填写，`init_boot` / `recovery` / `boot` 作为快捷项可改写；确认后只写入一次，不切槽、不擦除、不重启

### 设备与连接

- 区分 ADB、ADB 未授权、ADB 离线、Fastboot、fastbootd 五种状态
- 目标设备按序列号 + 连接模式在操作前复核，每条命令绑定 `-s <序列号>`；多设备时默认不选中，必须手选
- 内置 ADB 使用本次进程独占的环回端口（`-L tcp:0` + 监听表反查），不复用也不停止外部 adb 服务
- 缺失 ADB 密钥时提示「初始化 ADB」，经确认后才在 `%USERPROFILE%\.android` 生成
- 重启命令发送后最长跟随 60 秒，只选回唯一同序列号且模式匹配的设备；手选优先于自动跟随

### 便携与构建

- 单个 EXE，内置 5 个工具运行时释放到 `%TEMP%\OugaFlashDesktop-<guid>\`，逐个 SHA-256 校验，正常退出清理
- 配置与日志不落盘；仅用户选择的解包输出目录与确认生成的 ADB 密钥例外
- `build_single_exe.py` 从 `tool/` 重算哈希并生成 `BundledTools.g.cs`，输出可复现的候选包
- `tests/test_desktop.py` 覆盖刷入序列、失败中止、目标锁定、重启跟随超时、中文空格路径与临时目录清理等 17 项回归
