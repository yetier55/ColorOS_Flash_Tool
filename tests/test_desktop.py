"""Windows GUI 回归；用 --exe 指定待验证的候选包。"""
import argparse
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
from build_single_exe import GUI_NAME, wpf_csc_args

HARNESS = r'''using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

internal static class DesktopTest
{
    private static readonly string[] Special = "modem vbmeta vbmeta_system vbmeta_vendor".Split(' ');
    private static readonly string[] Dynamic = ("my_bigball my_carrier my_engineering my_heytap my_manifest my_product " +
        "my_region my_stock odm product system system_dlkm system_ext vendor vendor_dlkm").Split(' ');
    private static readonly string[] All = Special.Concat(Dynamic).Concat(new[] { "my_preload", "boot" }).ToArray();
    private static readonly DeviceStatus Target = new DeviceStatus { Serial = "PHONE1", Mode = ConnectionMode.Fastboot };

    private sealed class Fake
    {
        internal readonly List<string> Calls = new List<string>();
        internal readonly List<string[]> PayloadCalls = new List<string[]>();
        internal readonly List<string[]> ImageCalls = new List<string[]>();
        internal string Adb = "List of devices attached\nADB1 device\nLOCKED unauthorized\nOLD offline\n";
        internal string Fastboot = "PHONE1 fastboot\nPHONE2 fastboot\n";
        internal string After = "PHONE1 fastboot\nPHONE2 fastboot\n";
        internal Action<string> During = delegate { };
        internal string Fail = "";
        internal bool Rebooted;
        internal bool Userspace;
        internal bool ProduceImages = true;

        internal ToolResult Run(string tool, string[] args, int timeout, Action<string> log)
        {
            string key = tool + " " + string.Join(" ", args);
            Calls.Add(key);
            if (tool == "fastboot" && args.Length >= 5 && args[2] == "flash") ImageCalls.Add(args);
            During(key);
            if (key == Fail) return Result(1, "FAILED (remote: 'write failed')");
            if (key == "adb devices") return Result(0, Adb);
            if (key == "fastboot devices") return Result(0, Rebooted ? After : Fastboot);
            if (args.Length == 4 && args[2] == "getvar")
                return args[1] == "PHONE1" && !Rebooted && !Userspace ? Result(0, "(bootloader) is-userspace: no\r\n") : Result(0, "is-userspace: yes\n");
            if (key == "fastboot -s PHONE1 reboot fastboot") Rebooted = true;
            if (args.Length == 4 && args[2] == "delete-logical-partition" && args[3].EndsWith("-cow", StringComparison.Ordinal))
                return Result(1, "FAILED (remote: 'Partition not found')");
            if (tool == "payload")
            {
                PayloadCalls.Add(args);
                if (ProduceImages) MakeImages(args[5]);
                if (log != null) log("已模拟解包");
            }
            return Result(0, "");
        }

        private static ToolResult Result(int code, string output) { return new ToolResult { Code = code, Output = output }; }
        internal FlashOperations Operations() { return new FlashOperations(Run, delegate { }); }
    }

    private static void Need(bool condition, string detail)
    {
        if (!condition) throw new Exception(detail);
    }

    private static void FailWith(Action action, string text)
    {
        try { action(); }
        catch (InvalidOperationException ex) { Need(ex.Message.Contains(text), ex.Message); return; }
        throw new Exception("没有拒绝：" + text);
    }

    private static void MakeImages(string directory)
    {
        foreach (string part in All) File.WriteAllText(Path.Combine(directory, part + ".img"), part);
    }

    private static void Plan(string directory)
    {
        var fake = new Fake();
        var ops = fake.Operations();
        MakeImages(directory);
        foreach (string part in new[] { "frp", "userdata_b", "metadata", "cache" })
            File.WriteAllText(Path.Combine(directory, part + ".img"), part);
        File.WriteAllText(Path.Combine(directory, "说明.txt"), "不是镜像");
        FlashPlan plan = ops.ReadImagePlan(directory);
        Need(plan.Images.Select(x => x.Part).SequenceEqual(All), "清单顺序或范围错误");
        Need(plan.Images.All(image => Path.GetDirectoryName(image.Path) == directory), "路径未固定");
        Need(plan.ExcludedImages.SequenceEqual(new[] { "cache.img", "frp.img", "metadata.img", "userdata_b.img" }), "数据/FRP 镜像未排除");
        File.WriteAllText(Path.Combine(directory, "system.img"), "");
        FailWith(() => ops.ReadImagePlan(directory), "缺失或为空");
        File.Delete(Path.Combine(directory, "system.img"));
        FailWith(() => ops.ReadImagePlan(directory), "缺少必需镜像");
        Need(fake.Calls.Count == 0, "目录预检不应调用设备工具");
    }

    private static void Payload(string root)
    {
        string payload = Path.Combine(root, "更新 测试.bin");
        File.WriteAllText(payload, "模拟输入");
        string output = Directory.CreateDirectory(Path.Combine(root, "解包 输出")).FullName;
        string marker = Path.Combine(output, "保留.txt");
        File.WriteAllText(marker, "保留");
        var fake = new Fake();
        var ops = fake.Operations();
        FailWith(() => ops.Unpack(payload, output, null), "不是空文件夹");
        Need(fake.Calls.Count == 0 && File.ReadAllText(marker) == "保留", "不得覆盖非空目录");
        File.Delete(marker);
        var logs = new List<string>();
        ops.Unpack(payload, output, logs.Add);
        FlashPlan plan = ops.ReadImagePlan(output);
        Need(fake.Calls.Count == 1 && fake.PayloadCalls.Single().SequenceEqual(new[] { "-p", "a", "-t", "0", "-o", output, payload }),
            "解包与预检只能调用 payload，且应启用镜像校验");
        Need(plan.Images.Count == All.Length && logs.Contains("已模拟解包"), "解包清单或日志未返回");
        fake.ProduceImages = false;
        string empty = Directory.CreateDirectory(Path.Combine(root, "无产物")).FullName;
        FailWith(() => ops.Unpack(payload, empty, null), "未在输出目录生成有效镜像");
        fake.Fail = "payload -p a -t 0 -o " + empty + " " + payload;
        FailWith(() => ops.Unpack(payload, empty, null), "解包（输出目录可能含有不完整文件）失败");
    }

    private static void PayloadLog(string root, string tool)
    {
        // 单分区 OTA：一个带 SHA-256 的 REPLACE_BZ 操作，解出 4096 个 A。
        string input = Path.Combine(root, "更新 测试.bin");
        File.WriteAllBytes(input, Convert.FromBase64String(
            "Q3JBVQAAAAAAAAACAAAAAAAAAGIAAAAAGIAgal0KBGJvb3Q6JQiAIBIgaJbZ6j9zpENPWDK8ZXFOfQZv" +
            "F3Nz82803Ipvc12qQbFCLggBEAAYLjIECAAQAUIgAK6r7pOvrdw6VmXJeqputG8XaarJ5HIW15Th" +
            "bbff7AtCWmg5MUFZJlNZzRYWLQAACkQAgAQgAAAIIAAwzAVTamIKA8XckU4UJDNFhYtA"));
        string output = Directory.CreateDirectory(Path.Combine(root, "镜像 输出")).FullName;
        var logs = new List<string>();
        Action<string> capture = line => { lock (logs) logs.Add(line); };
        bool lossy = false;
        BundledTools.PayloadForTest = tool;
        using (var session = new DesktopToolSession())
        {
            new FlashOperations(session.Run).Unpack(input, output, capture);
            byte[] image = File.ReadAllBytes(Path.Combine(output, "boot.img"));
            Need(image.Length == 4096 && image.All(b => b == (byte)'A'), "测试镜像内容不符");
            // 英文 Windows 的 ANSI 代码页无法编码中文，payload.exe 写管道前已把中文变成 '?'，应用无法还原。
            lossy = logs.Any(line => line.Contains("???")) && logs.Any(line => line.StartsWith("????: boot -> ", StringComparison.Ordinal));
            if (!lossy)
            {
                Need(logs.Contains("1 个分区") && logs.Any(line => line.StartsWith("提取分区: boot -> " + output, StringComparison.Ordinal)),
                    "解包器的分区或输出路径乱码：" + string.Join("\n", logs));
            }
            string missing = Path.Combine(root, "缺失 文件.bin");
            ToolResult error = session.Run("payload", new[] { "-p", "a", "-o", output, missing }, 5000, capture);
            if (lossy)
            {
                Need(error.Output.Length > 0, "缺失文件没有错误输出");
            }
            else
            {
                Need(error.Output.Contains("错误:") && error.Output.Contains(missing) && logs.Any(line => line.Contains("错误:") && line.Contains(missing)),
                    "解包器的错误输出或路径乱码：" + error.Output);
            }
        }
        // 用测试进程替代工具发出确定的 UTF-8 / GBK 双流，不依赖宿主的 ANSI 代码页。
        BundledTools.PayloadForTest = Assembly.GetExecutingAssembly().Location;
        using (var session = new DesktopToolSession())
        {
            ToolResult utf8 = session.Run("payload", new[] { "emit-utf8" }, 5000, null);
            Need(utf8.Code == 0 && utf8.Output.Contains("提取分区: 中文🙂") && utf8.Output.Contains("错误: 路径🙂"), "UTF-8 输出退化：" + utf8.Output);
            ToolResult gbk = session.Run("payload", new[] { "emit-gbk" }, 5000, null);
            Need(gbk.Code == 0 && gbk.Output.Contains("提取分区: 中文") && gbk.Output.Contains("错误: 路径"), "GBK 输出退化：" + gbk.Output);
        }
    }

    private static void Flash(string directory, bool wipe)
    {
        MakeImages(directory);
        var fake = new Fake();
        var ops = fake.Operations();
        FlashPlan plan = ops.ReadImagePlan(directory);
        File.WriteAllText(Path.Combine(directory, "late.img"), "不在清单里");
        ops.Flash(Target, plan, wipe, null);
        const string prefix = "fastboot -s PHONE1 ";
        string[] selected = fake.Calls.Where(c => c != "fastboot devices").ToArray();
        Need(selected.All(c => c.StartsWith(prefix, StringComparison.Ordinal)), "刷机没有始终绑定原序列号");
        string[] actual = selected.Select(c => c.Substring(prefix.Length)).ToArray();
        Func<string, string> flash = part => "flash " + part + " " + Path.Combine(directory, part + ".img") +
            (part.StartsWith("vbmeta", StringComparison.Ordinal) ? " --disable-verity --disable-verification" : "");
        string[] dynamic = Dynamic.Concat(new[] { "my_preload" }).ToArray();
        var expected = new List<string> { "getvar is-userspace", "--set-active=a" };
        expected.AddRange(Special.Select(flash));
        expected.AddRange(new[] { "reboot fastboot", "getvar is-userspace", flash("boot") });
        expected.AddRange(dynamic.SelectMany(p => new[] { "delete-logical-partition " + p + "_a-cow", "delete-logical-partition " + p + "_b-cow" }));
        expected.AddRange(dynamic.Select(p => "delete-logical-partition " + p));
        expected.AddRange(dynamic.Select(flash));
        expected.Add("--set-active=a");
        if (wipe) expected.AddRange(new[] { "erase cache", "erase userdata", "erase metadata" });
        expected.Add("reboot");
        Need(actual.SequenceEqual(expected), "刷入顺序、镜像范围或清除数据模式不正确\n" + string.Join("\n", actual));
    }

    private static void FlashAllFastbootd(string directory)
    {
        foreach (bool wipe in new[] { false, true })
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, wipe ? "wipe" : "keep")).FullName;
            MakeImages(folder);
            var fake = new Fake();
            var ops = fake.Operations();
            FlashPlan plan = ops.ReadImagePlan(folder);
            ops.Flash(Target, plan, wipe, true, null);
            const string prefix = "fastboot -s PHONE1 ";
            string[] selected = fake.Calls.Where(c => c != "fastboot devices").ToArray();
            Need(selected.All(c => c.StartsWith(prefix, StringComparison.Ordinal)), "全部在 fastbootd 模式没有始终绑定原序列号");
            string[] actual = selected.Select(c => c.Substring(prefix.Length)).ToArray();
            Func<string, string> flash = part => "flash " + part + " " + Path.Combine(folder, part + ".img") +
                (part.StartsWith("vbmeta", StringComparison.Ordinal) ? " --disable-verity --disable-verification" : "");
            string[] dynamic = Dynamic.Concat(new[] { "my_preload" }).ToArray();
            var expected = new List<string> { "getvar is-userspace", "reboot fastboot", "getvar is-userspace", "--set-active=a" };
            expected.AddRange(Special.Select(flash));
            expected.Add(flash("boot"));
            expected.AddRange(dynamic.SelectMany(p => new[] { "delete-logical-partition " + p + "_a-cow", "delete-logical-partition " + p + "_b-cow" }));
            expected.AddRange(dynamic.Select(p => "delete-logical-partition " + p));
            expected.AddRange(dynamic.Select(flash));
            expected.Add("--set-active=a");
            if (wipe) expected.AddRange(new[] { "erase cache", "erase userdata", "erase metadata" });
            expected.Add("reboot");
            Need(actual.SequenceEqual(expected), "全部在 fastbootd 模式的命令顺序、分区范围或清除数据不正确\n" + string.Join("\n", actual));
            int rebootAt = fake.Calls.IndexOf("fastboot -s PHONE1 reboot fastboot");
            Need(rebootAt > 0 && fake.Calls.Take(rebootAt).All(c => !c.Contains(" flash ") && !c.Contains("--set-active")),
                "全部在 fastbootd 模式在 Bootloader Fastboot 阶段只能发出进入 fastbootd 的命令");
        }

        string shared = Directory.CreateDirectory(Path.Combine(directory, "shared")).FullName;
        MakeImages(shared);
        var fromFastbootd = new Fake { Userspace = true };
        FlashPlan sharedPlan = fromFastbootd.Operations().ReadImagePlan(shared);
        var alreadyFastbootd = new DeviceStatus { Serial = "PHONE1", Mode = ConnectionMode.Fastbootd };
        FailWith(() => fromFastbootd.Operations().Flash(alreadyFastbootd, sharedPlan, true, true, null), "bootloader Fastboot 模式");
        Need(fromFastbootd.Calls.Count == 0, "全部在 fastbootd 选项不能直接从 fastbootd 起始，也不应发出命令");

        var failed = new Fake { Fail = "fastboot -s PHONE1 flash modem " + Path.Combine(shared, "modem.img") };
        FailWith(() => failed.Operations().Flash(Target, sharedPlan, true, true, null), "刷入 modem失败");
        Need(failed.Calls.Last() == failed.Fail && !failed.Calls.Any(c => c.Contains("delete-logical-partition") || c.EndsWith(" reboot")),
            "全部在 fastbootd 模式下镜像刷写失败后仍继续执行");

        var timedOut = new Fake { After = "PHONE2 fastboot\n" };
        FailWith(() => timedOut.Operations().Flash(Target, sharedPlan, true, true, null), "等待原目标进入 fastbootd 超时");
        Need(!timedOut.Calls.Any(c => c.Contains(" flash ") || c.Contains("--set-active") || c.EndsWith(" reboot")),
            "未进入 fastbootd 时不得刷写、设活动槽、清数据或重启");
    }

    private static void FlashModeUi(string directory)
    {
        MakeImages(directory);
        var fake = new Fake { Adb = "", Fastboot = "PHONE1 fastboot\n", After = "PHONE1 fastboot\n" };
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var window = new FlashDesktop(fake.Operations()) { ShowActivated = false, ShowInTaskbar = false };
        window.Loaded += delegate { UiField<DispatcherTimer>(window, "deviceTimer").Stop(); };
        try
        {
            window.Show();
            var detect = UiField<Button>(window, "detectConnection");
            WaitUi(() => detect.IsEnabled, "初始探测未完成");
            UiField<TextBox>(window, "folderPath").Text = directory;
            var list = UiField<ListView>(window, "planList");
            var standard = UiField<RadioButton>(window, "standardFlashMode");
            var allFbd = UiField<RadioButton>(window, "allFastbootdFlashMode");
            var hint = UiField<TextBlock>(window, "flashModeHint");
            Need(standard.IsChecked == true && allFbd.IsChecked == false && hint.Text.Contains("引导阶段在 Bootloader Fastboot"),
                "刷写模式默认值不是现有标准流程");
            ClickUi(UiField<Button>(window, "preflightButton"));
            WaitUi(() => list.IsVisible && list.Items.Count == All.Length, "预检后未显示完整清单");
            window.UpdateLayout();
            var keep = UiField<Button>(window, "keepButton");
            Need(keep.IsEnabled, "预检完成后刷入按钮不可用");
            allFbd.IsChecked = true;
            Need(allFbd.IsChecked == true && standard.IsChecked == false && hint.Text.Contains("先进入 fastbootd") &&
                list.IsVisible && list.Items.Count == All.Length && keep.IsEnabled,
                "切换全部在 fastbootd 后提示、预检清单或刷入按钮状态错误");

            ConfirmReboot(window, keep, true);
            var log = UiField<TextBox>(window, "logBox");
            WaitUi(() => detect.IsEnabled && log.Text.Contains("刷入流程已完成"), "全部在 fastbootd 模式界面刷入未完成");
            int rebootAt = fake.Calls.IndexOf("fastboot -s PHONE1 reboot fastboot");
            int finalRebootAt = fake.Calls.IndexOf("fastboot -s PHONE1 reboot");
            Need(rebootAt > 0 && fake.Calls.Take(rebootAt).All(c => !c.Contains(" flash ") && !c.Contains("--set-active")),
                "界面选择全部在 fastbootd 后仍在 Bootloader Fastboot 刷写或设置活动槽");
            Need(finalRebootAt > rebootAt && fake.Calls.Skip(rebootAt).Any(c => c.Contains(" flash boot ")) &&
                fake.Calls.Where(c => c.Contains(" flash ")).All(c => fake.Calls.IndexOf(c) > rebootAt),
                "界面选择全部在 fastbootd 后未在 fastbootd 完成刷写与重启");
            Need(!fake.Calls.Any(c => c.Contains(" erase ")), "保留数据刷入不应擦除数据");
        }
        finally { window.Close(); app.Shutdown(); }
    }

    private static void Failure(string directory)
    {
        MakeImages(directory);
        var fake = new Fake();
        var ops = fake.Operations();
        FlashPlan plan = ops.ReadImagePlan(directory);
        fake.Fail = "fastboot -s PHONE1 delete-logical-partition my_bigball_a-cow";
        FailWith(() => ops.Flash(Target, plan, true, null), "删除逻辑分区");
        Need(fake.Calls.Last() == fake.Fail, "分区错误后未停止");

        fake = new Fake();
        fake.Fail = "fastboot -s PHONE1 flash my_bigball " + Path.Combine(directory, "my_bigball.img");
        FailWith(() => fake.Operations().Flash(Target, plan, true, null), "刷入 my_bigball失败");
        Need(fake.Calls.Last() == fake.Fail, "刷写错误后未停止");

        fake = new Fake();
        fake.During = cmd => { if (cmd.StartsWith("fastboot -s PHONE1 flash boot ", StringComparison.Ordinal)) File.Delete(Path.Combine(directory, "vendor.img")); };
        FailWith(() => fake.Operations().Flash(Target, plan, true, null), "缺失或为空");
        Need(!fake.Calls.Any(c => c.Contains("delete-logical-partition") || c.Contains(" erase ")), "动态分区缺图仍执行删除");
    }

    private static void Devices(string directory)
    {
        var fake = new Fake();
        var snapshot = fake.Operations().GetDevices();
        Need(snapshot.Devices.Select(d => d.Mode).SequenceEqual(new[] { ConnectionMode.Adb, ConnectionMode.AdbUnauthorized,
            ConnectionMode.AdbOffline, ConnectionMode.Fastboot, ConnectionMode.Fastbootd }), "模式识别错误");
        MakeImages(directory);
        var ops = fake.Operations();
        FlashPlan plan = ops.ReadImagePlan(directory);
        fake.Calls.Clear();
        var alreadyFastbootd = new DeviceStatus { Serial = "PHONE2", Mode = ConnectionMode.Fastbootd };
        FailWith(() => ops.Flash(alreadyFastbootd, plan, true, null), "bootloader Fastboot 模式");
        Need(fake.Calls.Count == 0, "不能从 fastbootd 启动刷入流程");

        fake.Fastboot = "PHONE2 fastboot\n";
        FailWith(() => ops.Flash(Target, plan, true, null), "原目标已断开");
        Need(fake.Calls.SequenceEqual(new[] { "fastboot devices" }), "目标缺失后不得切换设备");

        fake.Fastboot = "PHONE1 fastboot\nPHONE1 fastboot\n";
        FailWith(() => ops.Flash(Target, plan, true, null), "重复的设备序列号");
        fake.Calls.Clear();
        fake.Fastboot = "PHONE1 fastboot\nPHONE2 fastboot\n";
        fake.After = "PHONE2 fastboot\n";
        FailWith(() => ops.Flash(Target, plan, true, null), "等待原目标进入 fastbootd 超时");
        Need(!fake.Calls.Any(c => c.StartsWith("fastboot -s PHONE2 ", StringComparison.Ordinal) || c.Contains("delete-logical-partition")),
            "切换模式时误用另一台或写入动态分区");
    }

    private static void ProbeBoth()
    {
        var fake = new Fake { Adb = "List of devices attached\n", Fastboot = "" };
        var ops = fake.Operations();
        DeviceSnapshot snapshot = ops.GetDevices();
        Need(snapshot.Devices.Length == 0 && snapshot.Warning.Length == 0, "两种模式均断开时应返回空结果");
        Need(fake.Calls.SequenceEqual(new[] { "adb devices", "fastboot devices" }), "没有探测两种连接");

        fake.Calls.Clear();
        fake.Fail = "adb devices";
        fake.Fastboot = "PHONE1 fastboot\n";
        snapshot = ops.GetDevices();
        Need(!string.IsNullOrEmpty(snapshot.AdbWarning) && string.IsNullOrEmpty(snapshot.FastbootWarning), "ADB 失败状态未标记");
        Need(snapshot.Devices.Single().Mode == ConnectionMode.Fastboot, "ADB 失败不应阻断 Fastboot 检测");

        fake.Fail = "fastboot devices";
        fake.Adb = "LOCKED unauthorized\n";
        snapshot = ops.GetDevices();
        Need(!string.IsNullOrEmpty(snapshot.FastbootWarning) && string.IsNullOrEmpty(snapshot.AdbWarning), "Fastboot 失败状态未标记");
        Need(snapshot.Devices.Single().Mode == ConnectionMode.AdbUnauthorized, "ADB 未授权不应显示为断开");
    }

    private static void AdbUsbFailure()
    {
        var fake = new Fake { Adb = "List of devices attached\n", Fastboot = "PHONE1 fastboot\n" };
        bool usbFailed = true;
        var ops = new FlashOperations(delegate(string tool, string[] args, int timeout, Action<string> log)
        {
            ToolResult result = fake.Run(tool, args, timeout, log);
            if (tool == "adb") result.AdbUsbOpenFailed = usbFailed;
            return result;
        });
        DeviceSnapshot snapshot = ops.GetDevices();
        Need(snapshot.AdbUsbOpenFailed && (snapshot.AdbWarning ?? "").Contains("USB 接口"),
            "内置 ADB 打开接口失败被当成未连接");
        Need(snapshot.Devices.Single().Mode == ConnectionMode.Fastboot && string.IsNullOrEmpty(snapshot.FastbootWarning),
            "ADB 接口失败不应阻断 Fastboot 检测");

        fake.Adb = "LOCKED unauthorized\n";
        snapshot = ops.GetDevices();
        Need(string.IsNullOrEmpty(snapshot.AdbWarning) && snapshot.Devices.Any(device => device.Mode == ConnectionMode.AdbUnauthorized),
            "接口打不开不应覆盖真正的未授权状态");

        fake.Adb = "ADB1 device\n";
        snapshot = ops.GetDevices();
        Need(string.IsNullOrEmpty(snapshot.AdbWarning) && snapshot.Devices.Any(device => device.Mode == ConnectionMode.Adb),
            "接口恢复后应识别授权设备，不应继续显示错误");

        usbFailed = false;
        fake.Adb = "List of devices attached\n";
        fake.Fastboot = "";
        snapshot = ops.GetDevices();
        Need(!snapshot.AdbUsbOpenFailed && snapshot.Devices.Length == 0 && snapshot.Warning.Length == 0,
            "没有设备和接口打开失败应是不同状态");
    }

    private static void Reboot()
    {
        var targets = new[] { new DeviceStatus { Serial = "ADB1", Mode = ConnectionMode.Adb }, Target,
            new DeviceStatus { Serial = "PHONE2", Mode = ConnectionMode.Fastbootd } };
        foreach (DeviceStatus target in targets)
            foreach (string destination in new[] { "system", "bootloader", "recovery", "fastbootd" })
            {
                var fake = new Fake();
                fake.Operations().Reboot(target, destination, null);
                string suffix = destination == "system" ? "" : " " + (destination == "fastbootd" ? "fastboot" : destination);
                Need(fake.Calls.Last() == target.Transport + " -s " + target.Serial + " reboot" + suffix, "重启命令错误");
            }
        var locked = new Fake();
        FailWith(() => locked.Operations().Reboot(new DeviceStatus { Serial = "LOCKED", Mode = ConnectionMode.AdbUnauthorized }, "system", null), "请选择已授权");
        Need(locked.Calls.Count == 0, "不能操作未授权设备");
    }

    private static void CustomImage(string directory)
    {
        string image = Path.Combine(directory, "另一个 名字.bin");
        File.WriteAllText(image, "模拟镜像");
        foreach (string part in new[] { "init_boot", "recovery", "boot", "vendor_boot", "dtbo_b", "vbmeta" })
        {
            var fake = new Fake();
            fake.Operations().FlashCustomImage(Target, part, image, null);
            Need(fake.Calls.Count == 3 && fake.Calls[0] == "fastboot devices" && fake.Calls[1] == "fastboot -s PHONE1 getvar is-userspace",
                "自定义刷入应先确认目标，不改槽、不清数据、不自动重启");
            Need(fake.ImageCalls.Single().SequenceEqual(new[] { "-s", "PHONE1", "flash", part, image }), "分区名或镜像路径参数错误");
        }

        var locked = new Fake();
        var ops = locked.Operations();
        foreach (string part in new[] { "", "-w", "boot --slot all", "../boot", "boot&reboot" })
            FailWith(() => ops.FlashCustomImage(Target, part, image, null), "有效分区名");
        FailWith(() => ops.FlashCustomImage(Target, "boot", directory, null), "缺失或为空");
        string empty = Path.Combine(directory, "空镜像.img");
        File.WriteAllBytes(empty, new byte[0]);
        FailWith(() => ops.FlashCustomImage(Target, "boot", empty, null), "缺失或为空");
        foreach (ConnectionMode unsupported in new[] { ConnectionMode.Adb, ConnectionMode.AdbUnauthorized,
            ConnectionMode.AdbOffline, ConnectionMode.FastbootUnknown })
            FailWith(() => ops.FlashCustomImage(new DeviceStatus { Serial = "PHONE1", Mode = unsupported }, "boot", image, null),
                "需要 Bootloader Fastboot 或 fastbootd");
        Need(locked.Calls.Count == 0, "无效输入或模式不应触发设备命令");

        // fastbootd 同样可以单刷：先按原序列号复核仍处于 fastbootd，再写入一次，不切槽、不擦除、不重启。
        var fastbootdFake = new Fake { Userspace = true };
        var fastbootd = new DeviceStatus { Serial = "PHONE1", Mode = ConnectionMode.Fastbootd };
        fastbootdFake.Operations().FlashCustomImage(fastbootd, "boot", image, null);
        Need(fastbootdFake.ImageCalls.Single().SequenceEqual(new[] { "-s", "PHONE1", "flash", "boot", image }),
            "fastbootd 下分区名或镜像路径参数错误");
        Need(fastbootdFake.Calls.SequenceEqual(new[] { "fastboot devices", "fastboot -s PHONE1 getvar is-userspace",
            "fastboot -s PHONE1 flash boot " + image }), "fastbootd 下不应执行额外命令：" + string.Join(" | ", fastbootdFake.Calls));

        // 目标从 fastbootd 回到 Bootloader 后模式复核失败，不得按旧模式写入。
        var modeChanged = new Fake();
        FailWith(() => modeChanged.Operations().FlashCustomImage(fastbootd, "boot", image, null), "原目标已断开");
        Need(modeChanged.Calls.SequenceEqual(new[] { "fastboot devices", "fastboot -s PHONE1 getvar is-userspace" })
            && modeChanged.ImageCalls.Count == 0, "模式改变后仍写入或切换设备");

        locked.Fastboot = "PHONE2 fastboot\n";
        FailWith(() => ops.FlashCustomImage(Target, "boot", image, null), "原目标已断开");
        Need(locked.Calls.SequenceEqual(new[] { "fastboot devices" }), "原目标断开后不应切换手机");

        var failed = new Fake { Fail = "fastboot -s PHONE1 flash boot " + image };
        FailWith(() => failed.Operations().FlashCustomImage(Target, "boot", image, null), "刷入 boot失败");
        Need(failed.Calls.Count == 3 && failed.ImageCalls.Count == 1, "刷写失败后不应执行其它操作");
    }

    private static void CustomFlashUi(string directory)
    {
        string image = Path.Combine(directory, "另一个 名字.bin");
        File.WriteAllText(image, "模拟镜像");
        var fake = new Fake { Adb = "", Fastboot = "PHONE1 fastboot\n", After = "PHONE1 fastboot\n", Userspace = true };
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var window = new FlashDesktop(fake.Operations()) { ShowActivated = false, ShowInTaskbar = false };
        window.Loaded += delegate { UiField<DispatcherTimer>(window, "deviceTimer").Stop(); };
        try
        {
            window.Show();
            ClickUi(UiField<Button[]>(window, "navigation")[3]);
            var picker = UiField<ComboBox>(window, "devicePicker");
            var detect = UiField<Button>(window, "detectConnection");
            var button = UiField<Button>(window, "customFlashButton");
            var banner = UiField<TextBlock>(window, "customTargetText");
            var log = UiField<TextBox>(window, "logBox");
            WaitUi(() => detect.IsEnabled && picker.SelectedIndex == 0, "初始 fastbootd 设备未选中");
            Need(picker.Text == "PHONE1 · fastbootd", "未识别 fastbootd：" + picker.Text);
            UiField<TextBox>(window, "customImagePath").Text = image;
            var partition = UiField<ComboBox>(window, "customPartition");
            partition.ApplyTemplate();
            ((TextBox)partition.Template.FindName("PART_EditableTextBox", partition)).Text = "boot";
            Need(button.IsEnabled && banner.Text == "目标：PHONE1 · fastbootd",
                "fastbootd 下自定义刷入未启用：" + button.IsEnabled + " / " + banner.Text + " / 分区=" + partition.Text +
                " / 路径=" + UiField<TextBox>(window, "customImagePath").Text);

            ConfirmReboot(window, button, true);
            WaitUi(() => detect.IsEnabled && log.Text.Contains("已刷入 boot"), "fastbootd 下自定义刷入未完成");
            Need(fake.ImageCalls.Count == 1 && fake.ImageCalls[0].SequenceEqual(new[] { "-s", "PHONE1", "flash", "boot", image }),
                "fastbootd 刷入命令错误");
            Need(!fake.Calls.Any(c => c.Contains("--set-active") || c.Contains(" erase ") || c.EndsWith(" reboot")),
                "自定义刷入不应切槽、擦除或重启");

            fake.Userspace = false;
            ProbeUi(window, detect);
            Need(picker.Text == "PHONE1 · Fastboot" && button.IsEnabled && banner.Text == "目标：PHONE1 · Fastboot",
                "Bootloader Fastboot 下自定义刷入未启用");
            ConfirmReboot(window, button, true);
            WaitUi(() => detect.IsEnabled && fake.ImageCalls.Count == 2 && log.Text.Contains("已刷入 boot"),
                "Bootloader Fastboot 下自定义刷入未完成");

            fake.Adb = "List of devices attached\nADB1 device\n";
            fake.Fastboot = "";
            ProbeUi(window, detect);
            Need(!button.IsEnabled && banner.Text == "未选择 Fastboot / fastbootd 设备" && fake.ImageCalls.Count == 2,
                "非 Fastboot 设备不应允许自定义刷入");
        }
        finally { window.Close(); app.Shutdown(); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CommandLineToArgvW(string command, out int count);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr pointer);

    private static void WindowsSession()
    {
        string[] args = { "command.exe", "", "中文 路径\\", "--foo", "引号\"与\\\\", "\\\\\"" };
        int count;
        IntPtr native = CommandLineToArgvW(string.Join(" ", args.Select(DesktopToolSession.Quote)), out count);
        Need(native != IntPtr.Zero, "Windows 命令行解析失败");
        try
        {
            var actual = Enumerable.Range(0, count).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(native, i * IntPtr.Size)));
            Need(actual.SequenceEqual(args), "Windows 子进程路径转义错误");
        }
        finally { LocalFree(native); }
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var method = typeof(DesktopToolSession).GetMethod("GetAdbPort", BindingFlags.Static | BindingFlags.NonPublic);
            using (var self = System.Diagnostics.Process.GetCurrentProcess())
                Need((ushort)method.Invoke(null, new object[] { self.Id }) == ((IPEndPoint)listener.LocalEndpoint).Port,
                    "未按进程 ID 找到 Windows 分配的环回端口");
        }
        finally { listener.Stop(); }
    }

    private const BindingFlags UiMembers = BindingFlags.Instance | BindingFlags.NonPublic;

    private static T UiField<T>(FlashDesktop window, string name)
    {
        return (T)typeof(FlashDesktop).GetField(name, UiMembers).GetValue(window);
    }

    private static void WaitUi(Func<bool> ready, string message)
    {
        var watch = Stopwatch.StartNew();
        while (!ready())
        {
            if (watch.ElapsedMilliseconds > 5000) throw new TimeoutException(message);
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(delegate { }));
            Thread.Sleep(8);
        }
    }

    private static void ClickUi(Button button)
    {
        button.Dispatcher.Invoke(DispatcherPriority.Normal, new Action(delegate
        {
            Need(button.IsEnabled, "测试按钮不可用");
            typeof(Button).GetMethod("OnClick", UiMembers).Invoke(button, null);
        }));
    }

    private static void PreflightUi(string directory)
    {
        MakeImages(directory);
        var fake = new Fake { Adb = "", Fastboot = "" };
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var window = new FlashDesktop(fake.Operations()) { ShowActivated = false, ShowInTaskbar = false };
        window.Loaded += delegate { UiField<DispatcherTimer>(window, "deviceTimer").Stop(); };
        try
        {
            window.Show();
            WaitUi(() => UiField<Button>(window, "detectConnection").IsEnabled, "初始探测未完成");
            UiField<TextBox>(window, "folderPath").Text = directory;
            ClickUi(UiField<Button>(window, "preflightButton"));
            var list = UiField<ListView>(window, "planList");
            WaitUi(() => list.IsVisible && list.Items.Count == All.Length, "预检后未显示完整清单");
            // 绑定成功不等于行已渲染；原闪退发生在布局阶段的字体选择。
            window.UpdateLayout();
            Need(window.IsVisible && list.ItemContainerGenerator.ContainerFromIndex(0) != null, "预检清单行未渲染");
        }
        finally { window.Close(); app.Shutdown(); }
    }

    private static void ConfirmReboot(FlashDesktop window, Button button, bool accept)
    {
        window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(delegate
        {
            Window dialog = Application.Current.Windows.Cast<Window>().Single(item => item.Owner == window);
            var actions = (StackPanel)((DockPanel)dialog.Content).Children[0];
            ClickUi((Button)actions.Children[accept ? 1 : 0]);
        }));
        ClickUi(button);
    }

    private static void ProbeUi(FlashDesktop window, Button detect)
    {
        // 调用定时器使用的自动探测入口，以便明确控制每次快照的内容。
        window.Dispatcher.Invoke(DispatcherPriority.Background, new Action(delegate
        {
            typeof(FlashDesktop).GetMethod("StartProbe", UiMembers).Invoke(window, new object[] { false });
        }));
        WaitUi(() => detect.IsEnabled, "自动探测未完成");
    }

    private static void RebootUi(string scenario)
    {
        var fake = new Fake { Adb = "PHONE1 device\n", Fastboot = "" };
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var window = new FlashDesktop(fake.Operations()) { ShowActivated = false, ShowInTaskbar = false };
        window.Loaded += delegate { UiField<DispatcherTimer>(window, "deviceTimer").Stop(); };
        try
        {
            window.Show();
            ClickUi(UiField<Button[]>(window, "navigation")[2]);
            var picker = UiField<ComboBox>(window, "devicePicker");
            var detect = UiField<Button>(window, "detectConnection");
            var actions = UiField<List<KeyValuePair<Button, bool>>>(window, "rebootButtons");
            var log = UiField<TextBox>(window, "logBox");
            Button adbBootloader = actions[1].Key, fastbootSystem = actions[7].Key;
            const string bootloader = "adb -s PHONE1 reboot bootloader";
            const string system = "fastboot -s PHONE1 reboot";
            WaitUi(() => detect.IsEnabled && adbBootloader.IsEnabled, "初始 ADB 设备未选中");
            ConfirmReboot(window, adbBootloader, false);
            Need(adbBootloader.IsEnabled && !fake.Calls.Contains(bootloader), "取消重启时发出了命令或更换了选择");
            if (scenario == "reboot-ui-failure")
            {
                fake.Fail = bootloader;
                ConfirmReboot(window, adbBootloader, true);
                WaitUi(() => detect.IsEnabled && log.Text.Contains("失败："), "重启失败未提示");
                Need(adbBootloader.IsEnabled && picker.SelectedIndex >= 0, "重启失败后应保留仍连接的原模式");
                fake.Adb = "";
                fake.Fastboot = "PHONE1 fastboot\n";
                ProbeUi(window, detect);
                Need(picker.SelectedIndex == -1 && !fastbootSystem.IsEnabled, "失败后不能自动跟随；普通断开应保留现有保护");
                return;
            }
            if (scenario == "reboot-ui-same-mode")
            {
                ConfirmReboot(window, actions[3].Key, true);
                WaitUi(() => detect.IsEnabled && log.Text.Contains("重启请求已发送"), "同模式重启未完成");
                Need(picker.Text == "PHONE1 · ADB", "同模式下第一份快照仍可识别原目标");
                fake.Adb = "";
                ProbeUi(window, detect);
                Need(picker.SelectedIndex == -1 && UiField<TextBlock>(window, "deviceText").Text.Contains("等待原设备"),
                    "同模式重启遇到延迟断开时仍应等待");
                fake.Adb = "PHONE1 device\n";
                ProbeUi(window, detect);
                Need(picker.Text == "PHONE1 · ADB" && adbBootloader.IsEnabled, "同模式重连后没有选回原目标");
                return;
            }
            fake.During = command => { if (command == bootloader) fake.Adb = ""; };
            ConfirmReboot(window, adbBootloader, true);
            WaitUi(() => detect.IsEnabled && picker.Items.Count == 0 && log.Text.Contains("重启请求已发送"), "重启后的设备断开未被探测到");
            Need(picker.SelectedIndex == -1 && !adbBootloader.IsEnabled && !fastbootSystem.IsEnabled, "空设备快照不能操作手机");

            fake.Adb = "PHONE1 device\n";
            fake.Fastboot = "PHONE1 fastboot\n";
            ProbeUi(window, detect);
            Need(picker.Items.Count == 2 && picker.SelectedIndex == -1, "同序列号同时出现在两种连接方式中时不能自动选择");
            fake.Adb = "";
            fake.Rebooted = true;
            fake.After = "PHONE1 fastboot\n";
            ProbeUi(window, detect);
            Need(picker.Items.Count == 1 && picker.SelectedIndex == -1, "进入 Bootloader 不能提前选中 fastbootd");
            fake.Rebooted = false;
            fake.Fastboot = "PHONE2 fastboot\n";
            ProbeUi(window, detect);
            Need(picker.Items.Count == 1 && picker.SelectedIndex == -1 && !fastbootSystem.IsEnabled, "不能自动选中另一台手机");
            if (scenario == "reboot-ui-manual") picker.SelectedIndex = 0;
            if (scenario == "reboot-ui-expired")
                typeof(FlashDesktop).GetField("rebootFollowDeadline", UiMembers).SetValue(window, 0L);
            fake.Fastboot = "PHONE1 fastboot\nPHONE2 fastboot\n";
            ProbeUi(window, detect);
            if (scenario == "reboot-ui-manual")
            {
                Need(picker.Text.StartsWith("PHONE2 ·", StringComparison.Ordinal), "应保留用户手动选择的设备");
                return;
            }
            if (scenario == "reboot-ui-expired")
            {
                Need(picker.SelectedIndex == -1 && !fastbootSystem.IsEnabled, "等待超时后必须手动选择");
                return;
            }
            Need(picker.Text == "PHONE1 · Fastboot" && fastbootSystem.IsEnabled && !adbBootloader.IsEnabled,
                "自动探测列出了同序列号的 Fastboot，却没有选中或启用按钮");

            fake.During = command => { if (command == system) fake.Fastboot = "PHONE2 fastboot\n"; };
            ConfirmReboot(window, fastbootSystem, true);
            WaitUi(() => detect.IsEnabled && picker.Items.Count == 1 && picker.SelectedIndex == -1, "Fastboot 重启后未等待原目标");
            fake.Adb = "PHONE1 device\n";
            ProbeUi(window, detect);
            Need(picker.Text == "PHONE1 · ADB" && adbBootloader.IsEnabled && !fastbootSystem.IsEnabled, "重启到系统后没有跟随同一台 ADB 设备");
            Need(fake.Calls.Where(command => command.Contains(" reboot")).SequenceEqual(new[] { bootloader, system }), "重启应始终使用原目标序列号");
        }
        finally { window.Close(); app.Shutdown(); }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            // Python 在部分 Windows 环境传入 8.3 短路径（如 RUNNER~1）；产品代码会 Path.GetFullPath 规范化为长路径。
            // 测试输入先同样规范化，避免把短/长路径形式差异误判为刷写命令或清单错误。
            if (args.Length > 1) args[1] = Path.GetFullPath(args[1]);
            switch (args[0])
            {
                case "plan": Plan(args[1]); break;
                case "preflight-ui": PreflightUi(args[1]); break;
                case "payload": Payload(args[1]); break;
                case "payload-log": PayloadLog(args[1], args[2]); break;
                case "emit-utf8": Console.WriteLine("提取分区: 中文🙂"); Console.Error.WriteLine("错误: 路径🙂"); break;
                case "emit-gbk":
                    {
                        Encoding gbk = Encoding.GetEncoding(936);
                        byte[] stdoutBytes = gbk.GetBytes("提取分区: 中文\r\n");
                        byte[] stderrBytes = gbk.GetBytes("错误: 路径\r\n");
                        using (Stream stdout = Console.OpenStandardOutput()) { stdout.Write(stdoutBytes, 0, stdoutBytes.Length); stdout.Flush(); }
                        using (Stream stderr = Console.OpenStandardError()) { stderr.Write(stderrBytes, 0, stderrBytes.Length); stderr.Flush(); }
                        break;
                    }
                case "keep": Flash(args[1], false); break;
                case "wipe": Flash(args[1], true); break;
                case "failure": Failure(args[1]); break;
                case "devices": Devices(args[1]); break;
                case "probe-both": ProbeBoth(); break;
                case "adb-usb-failure": AdbUsbFailure(); break;
                case "reboot": Reboot(); break;
                case "reboot-ui-follow": case "reboot-ui-failure": case "reboot-ui-manual":
                case "reboot-ui-same-mode": case "reboot-ui-expired": RebootUi(args[0]); break;
                case "custom-image": CustomImage(args[1]); break;
                case "custom-image-ui": CustomFlashUi(args[1]); break;
                case "flash-all-fastbootd": FlashAllFastbootd(args[1]); break;
                case "flash-mode-ui": FlashModeUi(args[1]); break;
                case "windows-session": WindowsSession(); break;
                default: return 2;
            }
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
internal static class BundledTools
{
    internal static string PayloadForTest;
    internal static void ExtractTemporary(string dir)
    {
        if (PayloadForTest == null) throw new Exception("模拟测试不得释放真实设备工具");
        File.Copy(PayloadForTest, Path.Combine(dir, "payload.exe")); // 只允许解包器，目录内没有设备工具。
    }
}
'''


@unittest.skipUnless(os.name == 'nt', '需要 Windows 和 .NET Framework csc')
class DesktopTests(unittest.TestCase):
    exe = ROOT / GUI_NAME

    @classmethod
    def setUpClass(cls):
        temp = tempfile.TemporaryDirectory(prefix='欧加 GUI 回归 ')
        cls.addClassCleanup(temp.cleanup)
        cls.build = Path(temp.name)
        source = cls.build / 'DesktopTest.cs'
        source.write_text(HARNESS, encoding='utf-8')
        cls.harness = cls.build / 'DesktopTest.exe'
        subprocess.run([*wpf_csc_args(), '/main:DesktopTest', '/out:' + str(cls.harness), source,
                        ROOT / 'FlashOperations.cs', ROOT / 'DesktopToolSession.cs', ROOT / 'FlashDesktop.cs'],
                       cwd=cls.build, check=True, timeout=30)

    def exercise(self, case, *args):
        with tempfile.TemporaryDirectory(prefix='测试 镜像 ', dir=self.build) as folder:
            result = subprocess.run([self.harness, case, folder, *args], cwd=self.build, capture_output=True, timeout=15)
            self.assertEqual(result.returncode, 0, result.stderr.decode('utf-8', errors='replace'))

    def test_image_plan(self):
        self.exercise('plan')

    def test_preflight_renders_plan_rows(self):
        self.exercise('preflight-ui')

    def test_payload_and_preflight(self):
        self.exercise('payload')

    def test_payload_log_keeps_chinese_text_and_paths(self):
        self.exercise('payload-log', ROOT / 'tool' / 'payload.exe')

    def test_keep_sequence(self):
        self.exercise('keep')

    def test_wipe_sequence(self):
        self.exercise('wipe')

    def test_critical_errors_stop(self):
        self.exercise('failure')

    def test_device_modes_and_target_lock(self):
        self.exercise('devices')

    def test_probe_both_transports(self):
        self.exercise('probe-both')

    def test_adb_usb_failure_is_distinct_from_no_device(self):
        self.exercise('adb-usb-failure')

    def test_reboot_options(self):
        self.exercise('reboot')

    def test_reboot_follows_same_serial_across_transports(self):
        self.exercise('reboot-ui-follow')

    def test_failed_reboot_does_not_follow(self):
        self.exercise('reboot-ui-failure')

    def test_manual_selection_overrides_reboot_follow(self):
        self.exercise('reboot-ui-manual')

    def test_reboot_follows_after_delayed_disconnect_in_same_mode(self):
        self.exercise('reboot-ui-same-mode')

    def test_reboot_follow_expires(self):
        self.exercise('reboot-ui-expired')

    def test_custom_image_keeps_partition_and_path_separate(self):
        self.exercise('custom-image')

    def test_custom_image_ui_allows_fastboot_and_fastbootd(self):
        self.exercise('custom-image-ui')

    def test_flash_all_in_fastbootd_sequence(self):
        self.exercise('flash-all-fastbootd')

    def test_flash_mode_ui_selects_all_in_fastbootd(self):
        self.exercise('flash-mode-ui')

    def test_windows_session_helpers(self):
        self.exercise('windows-session')

    def test_single_exe_from_isolated_directory(self):
        self.assertTrue(self.exe.is_file(), '找不到待测 EXE：' + str(self.exe))
        program_dir = self.build / '单文件 独立目录'
        work_dir = self.build / '另一个 工作目录'
        temp_dir = self.build / '程序 临时目录'
        for path in (program_dir, work_dir, temp_dir):
            path.mkdir()
        program = program_dir / '刷机 GUI.exe'
        shutil.copyfile(self.exe, program)
        env = dict(os.environ, TEMP=str(temp_dir), TMP=str(temp_dir))
        subprocess.run([program, '--check-bundle'], cwd=work_dir, env=env, check=True, timeout=30)
        self.assertEqual(list(program_dir.iterdir()), [program])
        self.assertEqual(list(work_dir.iterdir()), [])
        self.assertEqual(list(temp_dir.iterdir()), [])


if __name__ == '__main__':
    parser = argparse.ArgumentParser(add_help=False, allow_abbrev=False)
    parser.add_argument('--exe', type=Path, default=DesktopTests.exe)
    options, unittest_args = parser.parse_known_args()
    DesktopTests.exe = options.exe.resolve()
    unittest.main(argv=[sys.argv[0], *unittest_args], verbosity=2)
