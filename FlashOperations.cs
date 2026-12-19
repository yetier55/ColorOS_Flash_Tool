using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

internal delegate ToolResult ToolRunner(string tool, string[] args, int timeoutMs, Action<string> log);

internal sealed class ToolResult
{
    internal int Code;
    internal string Output;
    internal bool AdbUsbOpenFailed;
}

internal enum ConnectionMode { Adb, AdbUnauthorized, AdbOffline, Fastboot, Fastbootd, FastbootUnknown }

internal sealed class DeviceStatus
{
    internal string Serial;
    internal ConnectionMode Mode;
    internal string Transport { get { return Mode <= ConnectionMode.AdbOffline ? "adb" : "fastboot"; } }
    internal string Key { get { return Transport + ":" + Serial; } }
    internal string ModeLabel
    {
        get
        {
            switch (Mode)
            {
                case ConnectionMode.Adb: return "ADB";
                case ConnectionMode.AdbUnauthorized: return "ADB 未授权";
                case ConnectionMode.AdbOffline: return "ADB 离线";
                case ConnectionMode.Fastboot: return "Fastboot";
                case ConnectionMode.Fastbootd: return "fastbootd";
                default: return "Fastboot（模式未知）";
            }
        }
    }
}

internal sealed class DeviceSnapshot
{
    internal DeviceStatus[] Devices;
    internal bool AdbUsbOpenFailed;
    internal string AdbWarning, FastbootWarning;
    internal string Warning
    {
        get { return string.Join("\n", new[] { AdbWarning, FastbootWarning }.Where(warning => !string.IsNullOrEmpty(warning))); }
    }
}

internal sealed class FlashImage
{
    internal string Part;
    internal string Path;
    internal string Group;
}

internal sealed class FlashPlan
{
    internal string Directory;
    internal IList<FlashImage> Images;
    internal IList<string> ExcludedImages;
}

internal sealed class FlashOperations
{
    private static readonly string[] Special = { "modem", "vbmeta", "vbmeta_system", "vbmeta_vendor" };
    private static readonly string[] Dynamic = { "my_bigball", "my_carrier", "my_engineering", "my_heytap", "my_manifest", "my_product", "my_region", "my_stock", "odm", "product", "system", "system_dlkm", "system_ext", "vendor", "vendor_dlkm" };
    private static readonly string[] Optional = { "my_preload", "my_company" };
    private static readonly Regex SerialPattern = new Regex(@"\A[A-Za-z0-9][A-Za-z0-9_.:+-]{0,159}\z", RegexOptions.CultureInvariant);
    private static readonly Regex PartPattern = new Regex(@"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,127}\z", RegexOptions.CultureInvariant);
    private static readonly Regex ExcludedPartPattern = new Regex(@"\A(?:frp|cache|userdata|metadata)(?:_[ab])?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex UserspacePattern = new Regex(@"^\s*(?:\(bootloader\)\s*)?is-userspace:\s*(yes|no)\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex MissingPartitionPattern = new Regex(@"remote:\s*['"" ]*(?:partition (?:not found|(?:does not|doesn't) exist)|unknown partition)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private const string SpecialGroup = "引导阶段", RequiredGroup = "必需", OptionalGroup = "可选", OtherGroup = "杂项";
    private const int QueryTimeout = 4000, RebootTimeout = 60000, WriteTimeout = 120000, LargeFileTimeout = 90 * 60 * 1000;
    private readonly ToolRunner run;
    private readonly Action<int> delay;

    internal FlashOperations(ToolRunner run) : this(run, Thread.Sleep) { }

    internal FlashOperations(ToolRunner run, Action<int> delay)
    {
        this.run = run;
        this.delay = delay;
    }

    internal DeviceSnapshot GetDevices()
    {
        var devices = new List<DeviceStatus>();
        var snapshot = new DeviceSnapshot();
        foreach (string tool in new[] { "adb", "fastboot" })
        {
            try
            {
                var found = ReadDevices(tool, snapshot);
                foreach (DeviceStatus device in found)
                {
                    if (tool == "fastboot") device.Mode = GetFastbootMode(device);
                    devices.Add(device);
                }
            }
            catch (Exception ex)
            {
                if (tool == "adb") snapshot.AdbWarning = ex.Message;
                else snapshot.FastbootWarning = ex.Message;
            }
        }
        snapshot.Devices = devices.ToArray();
        return snapshot;
    }

    private DeviceStatus[] ReadDevices(string tool, DeviceSnapshot snapshot = null)
    {
        ToolResult result = run(tool, new[] { "devices" }, QueryTimeout, null);
        Check(result, tool == "adb" ? "ADB 连接探测" : "Fastboot 连接探测");
        var devices = new List<DeviceStatus>();
        foreach (string line in Lines(result.Output))
        {
            string[] fields = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 2 || !SerialPattern.IsMatch(fields[0])) continue;
            ConnectionMode mode;
            if (tool == "fastboot")
            {
                if (fields[1] != "fastboot") continue;
                mode = ConnectionMode.FastbootUnknown;
            }
            else
            {
                switch (fields[1])
                {
                    case "device": case "recovery": mode = ConnectionMode.Adb; break;
                    case "unauthorized": mode = ConnectionMode.AdbUnauthorized; break;
                    case "offline": case "sideload": case "bootloader": mode = ConnectionMode.AdbOffline; break;
                    default: continue;
                }
            }
            devices.Add(new DeviceStatus { Serial = fields[0], Mode = mode });
        }
        if (devices.GroupBy(d => d.Serial, StringComparer.Ordinal).Any(group => group.Count() > 1))
            throw new InvalidOperationException((tool == "adb" ? "ADB" : "Fastboot") + " 检测到重复的设备序列号，不能安全选择目标。请只连接要操作的手机。");
        if (snapshot != null && tool == "adb" && devices.Count == 0 && result.AdbUsbOpenFailed)
        {
            snapshot.AdbUsbOpenFailed = true;
            snapshot.AdbWarning = "内置 ADB 无法打开 USB 接口。若有其他 ADB 服务正在使用手机，请退出该服务后重试。";
        }
        return devices.ToArray();
    }

    private ConnectionMode GetFastbootMode(DeviceStatus target)
    {
        ToolResult mode = RunTarget(target, QueryTimeout, null, "getvar", "is-userspace");
        if (mode.Code != 0) return ConnectionMode.FastbootUnknown;
        Match value = UserspacePattern.Match(mode.Output ?? "");
        if (!value.Success) return ConnectionMode.FastbootUnknown;
        return string.Equals(value.Groups[1].Value, "yes", StringComparison.OrdinalIgnoreCase) ? ConnectionMode.Fastbootd : ConnectionMode.Fastboot;
    }

    internal FlashPlan ReadImagePlan(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) throw new InvalidOperationException("请选择镜像文件夹。");
        directory = Path.GetFullPath(directory);
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var excluded = new List<string>();
        foreach (string image in Directory.EnumerateFiles(directory).OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            if (!string.Equals(Path.GetExtension(image), ".img", StringComparison.OrdinalIgnoreCase)) continue;
            string part = Path.GetFileNameWithoutExtension(image);
            if (ExcludedPartPattern.IsMatch(part))
            {
                excluded.Add(Path.GetFileName(image));
                continue;
            }
            if (!PartPattern.IsMatch(part)) throw new InvalidOperationException("镜像的分区名不受支持：" + Path.GetFileName(image));
            if (paths.ContainsKey(part)) throw new InvalidOperationException("镜像分区名重复：" + part);
            paths.Add(part, image);
        }
        string[] missing = Special.Concat(Dynamic).Where(part => !paths.ContainsKey(part)).ToArray();
        if (missing.Length != 0) throw new InvalidOperationException("缺少必需镜像：\n" + string.Join(", ", missing.Select(part => part + ".img")));

        var known = new HashSet<string>(Special.Concat(Dynamic).Concat(Optional), StringComparer.OrdinalIgnoreCase);
        var images = new List<FlashImage>();
        AddImages(images, paths, Special, SpecialGroup);
        AddImages(images, paths, Dynamic, RequiredGroup);
        AddImages(images, paths, Optional.Where(paths.ContainsKey), OptionalGroup);
        AddImages(images, paths, paths.Keys.Where(part => !known.Contains(part)).OrderBy(part => part, StringComparer.OrdinalIgnoreCase), OtherGroup);
        VerifyImages(images);
        return new FlashPlan { Directory = directory, Images = images.AsReadOnly(), ExcludedImages = excluded.AsReadOnly() };
    }

    private static void AddImages(List<FlashImage> images, Dictionary<string, string> paths, IEnumerable<string> parts, string group)
    {
        foreach (string part in parts) images.Add(new FlashImage { Part = part, Path = paths[part], Group = group });
    }

    internal void Unpack(string payloadPath, string outputDirectory, Action<string> log)
    {
        if (string.IsNullOrWhiteSpace(payloadPath) || !File.Exists(payloadPath)) throw new InvalidOperationException("请选择可读取的 payload.bin 文件。");
        if (!string.Equals(Path.GetExtension(payloadPath), ".bin", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("请选择 .bin 文件。");
        if (string.IsNullOrWhiteSpace(outputDirectory) || !Directory.Exists(outputDirectory)) throw new InvalidOperationException("请选择一个已存在的空文件夹作为解包输出目录。");
        payloadPath = Path.GetFullPath(payloadPath);
        outputDirectory = Path.GetFullPath(outputDirectory);
        if (Directory.EnumerateFileSystemEntries(outputDirectory).Any()) throw new InvalidOperationException("解包输出目录不是空文件夹。请选择一个空文件夹，避免覆盖已有文件。");

        Report(log, "开始解包（启用镜像校验）：" + payloadPath);
        Report(log, "解包输出：" + outputDirectory);
        ToolResult result = run("payload", new[] { "-p", "a", "-t", "0", "-o", outputDirectory, payloadPath }, LargeFileTimeout, log);
        Check(result, "解包（输出目录可能含有不完整文件）");
        if (!Directory.EnumerateFiles(outputDirectory).Any(file => string.Equals(Path.GetExtension(file), ".img", StringComparison.OrdinalIgnoreCase) && new FileInfo(file).Length > 0))
            throw new InvalidOperationException("解包工具未在输出目录生成有效镜像：" + outputDirectory);
        Report(log, "解包完成；未对手机执行任何操作。");
    }

    internal void Flash(DeviceStatus target, FlashPlan plan, bool wipe, Action<string> log)
    {
        Flash(target, plan, wipe, false, log);
    }

    // allInFastbootd 为 true 时只在 Bootloader Fastboot 发出进入 fastbootd 的命令；
    // 进入 fastbootd 后再设置活动槽、刷入全部镜像、清除数据并重启。
    internal void Flash(DeviceStatus target, FlashPlan plan, bool wipe, bool allInFastbootd, Action<string> log)
    {
        if (target == null || target.Mode != ConnectionMode.Fastboot)
            throw new InvalidOperationException("开始刷入前，目标手机必须处于 bootloader Fastboot 模式。");
        if (plan == null) throw new InvalidOperationException("请先生成本次镜像清单。");
        VerifyImages(plan.Images);
        RequireTarget(target);

        var dynamic = plan.Images.Where(image => image.Group == RequiredGroup || image.Group == OptionalGroup).ToArray();
        Report(log, "开始" + (wipe ? "清除数据刷入" : "保留数据刷入") + "，目标：" + target.Serial +
            (allInFastbootd ? "，模式：全部在 fastbootd 执行" : "，模式：标准（引导阶段在 Bootloader Fastboot）"));
        if (!allInFastbootd)
        {
            Execute(target, "设置活动槽", WriteTimeout, log, "--set-active=a");
            foreach (FlashImage image in plan.Images.Where(image => image.Group == SpecialGroup)) FlashPart(target, image, log);
        }

        Execute(target, "切换 fastbootd", RebootTimeout, log, "reboot", "fastboot");
        Report(log, "正在等待原目标进入 fastbootd：" + target.Serial);
        if (!WaitForFastbootd(target)) throw new InvalidOperationException("等待原目标进入 fastbootd 超时。已停止后续步骤，请检查手机、数据线和驱动。");
        Report(log, "原目标已进入 fastbootd：" + target.Serial);
        if (allInFastbootd)
        {
            Execute(target, "设置活动槽", WriteTimeout, log, "--set-active=a");
            foreach (FlashImage image in plan.Images.Where(image => image.Group == SpecialGroup)) FlashPart(target, image, log);
        }
        foreach (FlashImage image in plan.Images.Where(image => image.Group == OtherGroup)) FlashPart(target, image, log);

        VerifyImages(dynamic);
        Report(log, "正在重建动态分区。");
        foreach (FlashImage image in dynamic)
        {
            DeleteLogical(target, image.Part + "_a-cow", log);
            DeleteLogical(target, image.Part + "_b-cow", log);
        }
        foreach (FlashImage image in dynamic) DeleteLogical(target, image.Part, log);
        foreach (FlashImage image in dynamic) FlashPart(target, image, log);

        Execute(target, "确认活动槽", WriteTimeout, log, "--set-active=a");
        if (wipe)
        {
            Report(log, "正在清除用户数据。");
            foreach (string partition in new[] { "cache", "userdata", "metadata" })
                Execute(target, "清除 " + partition, WriteTimeout, log, "erase", partition);
        }
        Execute(target, "重启（此前刷入步骤已完成）", RebootTimeout, log, "reboot");
        Report(log, "刷入步骤已完成，重启命令已发送；未验证手机是否成功开机。");
    }

    internal static FlashImage ReadCustomImage(string partition, string imagePath)
    {
        partition = (partition ?? "").Trim();
        if (!PartPattern.IsMatch(partition))
            throw new InvalidOperationException("请填写有效分区名（字母或数字开头，可含下划线、短横线和点）。");
        if (string.IsNullOrWhiteSpace(imagePath)) throw new InvalidOperationException("请选择镜像文件。");
        var image = new FlashImage { Part = partition, Path = Path.GetFullPath(imagePath) };
        VerifyImage(image);
        return image;
    }

    internal void FlashCustomImage(DeviceStatus target, string partition, string imagePath, Action<string> log)
    {
        if (target == null || (target.Mode != ConnectionMode.Fastboot && target.Mode != ConnectionMode.Fastbootd))
            throw new InvalidOperationException("刷入自定义镜像需要 Bootloader Fastboot 或 fastbootd 模式。");
        FlashImage image = ReadCustomImage(partition, imagePath);
        RequireTarget(target);
        FlashPart(target, image, log);
    }

    internal void Reboot(DeviceStatus target, string destination, Action<string> log)
    {
        if (target == null || (target.Mode != ConnectionMode.Adb && target.Mode != ConnectionMode.Fastboot && target.Mode != ConnectionMode.Fastbootd))
            throw new InvalidOperationException("请选择已授权的 ADB 手机，或处于已确认 Fastboot 模式的手机。");
        if (destination != "system" && destination != "fastbootd" && destination != "recovery" && destination != "bootloader")
            throw new InvalidOperationException("不支持该重启方式。");
        RequireTarget(target);
        Report(log, "重启目标：" + target.Serial + "（" + target.ModeLabel + "）→ " + destination);
        string[] args = destination == "system" ? new[] { "reboot" } : new[] { "reboot", destination == "fastbootd" ? "fastboot" : destination };
        Execute(target, "重启", RebootTimeout, log, args);
        Report(log, "重启命令已发送；未验证手机是否成功进入目标模式。");
    }

    private void RequireTarget(DeviceStatus target)
    {
        DeviceStatus current = ReadDevices(target.Transport).SingleOrDefault(device => device.Key == target.Key);
        if (current != null && current.Transport == "fastboot") current.Mode = GetFastbootMode(current);
        if (current == null || current.Mode != target.Mode)
            throw new InvalidOperationException("原目标已断开或连接模式已改变：" + target.Serial + "。请重新选择并确认，未向手机发送操作命令。");
    }

    private bool WaitForFastbootd(DeviceStatus target)
    {
        for (int i = 0; i < 30; i++)
        {
            if (i > 0) delay(1000);
            DeviceStatus current = ReadDevices("fastboot").SingleOrDefault(device => device.Key == target.Key);
            if (current != null && GetFastbootMode(current) == ConnectionMode.Fastbootd) return true;
        }
        return false;
    }

    private void FlashPart(DeviceStatus target, FlashImage image, Action<string> log)
    {
        VerifyImage(image);
        Report(log, "正在刷入 " + image.Part + " …");
        string[] args = image.Group == SpecialGroup && image.Part.StartsWith("vbmeta", StringComparison.OrdinalIgnoreCase)
            ? new[] { "flash", image.Part, image.Path, "--disable-verity", "--disable-verification" }
            : new[] { "flash", image.Part, image.Path };
        Execute(target, "刷入 " + image.Part, LargeFileTimeout, log, args);
    }

    private void DeleteLogical(DeviceStatus target, string part, Action<string> log)
    {
        ToolResult result = RunTarget(target, RebootTimeout, null, "delete-logical-partition", part);
        if (result.Code == 0) return;
        if (result.Code == 1 && MissingPartitionPattern.IsMatch(result.Output ?? ""))
        {
            Report(log, "逻辑分区不存在，跳过：" + part);
            return;
        }
        Check(result, "删除逻辑分区 " + part);
    }

    private void Execute(DeviceStatus target, string step, int timeout, Action<string> log, params string[] args)
    {
        Check(RunTarget(target, timeout, log, args), step);
    }

    private ToolResult RunTarget(DeviceStatus target, int timeout, Action<string> log, params string[] args)
    {
        if (!SerialPattern.IsMatch(target.Serial ?? "")) throw new InvalidOperationException("设备序列号无法识别。");
        return run(target.Transport, new[] { "-s", target.Serial }.Concat(args).ToArray(), timeout, log);
    }

    private static void VerifyImages(IEnumerable<FlashImage> images)
    {
        foreach (FlashImage image in images) VerifyImage(image);
    }

    private static void VerifyImage(FlashImage image)
    {
        if (!File.Exists(image.Path) || new FileInfo(image.Path).Length == 0)
            throw new InvalidOperationException("已选镜像缺失或为空：" + image.Path);
    }

    private static string[] Lines(string text)
    {
        return (text ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
    }

    private static void Check(ToolResult result, string step)
    {
        if (result.Code == 0) return;
        string detail = string.Join("\n", Lines(result.Output).Where(line => !string.IsNullOrWhiteSpace(line)).Reverse().Take(4).Reverse());
        if (detail.Length > 550) detail = detail.Substring(detail.Length - 550);
        throw new InvalidOperationException(step + "失败（返回码 " + result.Code + "）。" + (detail.Length == 0 ? "" : "\n" + detail));
    }

    private static void Report(Action<string> log, string message)
    {
        if (log != null) log(message);
    }
}
