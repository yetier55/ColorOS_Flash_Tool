using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

internal sealed class DesktopToolSession : IDisposable
{
    private const string FolderPrefix = "OugaFlashDesktop-";
    // 用一字节对应一字符的编码先分行，避免替换字符毁掉 payload 管道里的原始字节。
    private static readonly Encoding PayloadBytes = Encoding.GetEncoding(28591);
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private readonly object gate = new object();
    private string directory;
    private bool disposed;
    private volatile bool allowAdbSetup;
    private Process adbServer;
    private ushort adbPort;
    private long lastAdbUsbOpenFailure;

    internal bool NeedsAdbSetup
    {
        get
        {
            if (allowAdbSetup) return false;
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return profile.Length == 0 || !File.Exists(Path.Combine(profile, ".android", "adbkey"));
        }
    }

    internal void AllowAdbSetup() { allowAdbSetup = true; }

    internal void Prepare()
    {
        lock (gate)
        {
            if (disposed) throw new ObjectDisposedException("DesktopToolSession");
            if (directory != null) return;
            string folder = Path.Combine(Path.GetTempPath(), FolderPrefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try { BundledTools.ExtractTemporary(folder); }
            catch
            {
                Directory.Delete(folder, true);
                throw;
            }
            directory = folder;
        }
    }

    internal ToolResult Run(string tool, string[] args, int timeoutMs, Action<string> log)
    {
        lock (gate)
        {
            try
            {
                if (tool != "adb" && tool != "fastboot" && tool != "payload") throw new ArgumentException("未知内置工具：" + tool);
                if (tool == "adb" && NeedsAdbSetup) return Failed("尚未初始化 ADB。可在右栏选择「初始化 ADB」；Fastboot 和解包不受影响。");
                Prepare();
                if (tool == "adb")
                {
                    StartAdb();
                    // 数字地址阻止 ADB 客户端在连接失败时自动启动服务；端口必须仍归本会话所有。
                    if (GetAdbPort(adbServer.Id) != adbPort) return Failed("本次 ADB 服务不再监听预期端口，未发送命令。");
                    args = new[] { "-H", "127.0.0.1", "-P", adbPort.ToString(CultureInfo.InvariantCulture) }.Concat(args).ToArray();
                }
                using (Process process = new Process { StartInfo = ToolStartInfo(tool, args) })
                {
                    var output = new StringBuilder();
                    Encoding payloadLegacy = null;
                    DataReceivedEventHandler capture = delegate(object sender, DataReceivedEventArgs e)
                    {
                        if (e.Data == null) return;
                        string line = e.Data;
                        lock (output)
                        {
                            if (tool == "payload") line = DecodePayloadLine(line, ref payloadLegacy);
                            if (output.Length > 64000) output.Remove(0, output.Length - 32000);
                            output.AppendLine(line);
                        }
                        if (log != null) log(line);
                    };
                    process.OutputDataReceived += capture;
                    process.ErrorDataReceived += capture;
                    process.Start();
                    process.StandardInput.Close();
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    if (!process.WaitForExit(timeoutMs))
                    {
                        Stop(process);
                        return Failed(tool + " 等待超时。已停止本次命令；此前完成的操作不会回滚。");
                    }
                    process.WaitForExit();
                    lock (output) return new ToolResult
                    {
                        Code = process.ExitCode,
                        Output = output.ToString(),
                        AdbUsbOpenFailed = tool == "adb" && HasRecentAdbUsbOpenFailure()
                    };
                }
            }
            catch (Exception ex) { return Failed(ex.Message); }
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();

    private static string DecodePayloadLine(string line, ref Encoding legacy)
    {
        if (line.All(c => c < 128)) return line;
        byte[] bytes = PayloadBytes.GetBytes(line);
        if (legacy != null) return legacy.GetString(bytes);
        try { return StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException)
        {
            // 解包器跟随自己的 Windows 控制台代码页，不一定与 GUI 或父终端相同。
            Encoding gbk = Encoding.GetEncoding(936);
            string text = gbk.GetString(bytes);
            if (text.EndsWith(" 个分区", StringComparison.Ordinal) || text.StartsWith("提取", StringComparison.Ordinal) || text.StartsWith("错误:", StringComparison.Ordinal))
            {
                legacy = gbk;
                return text;
            }
            legacy = Encoding.GetEncoding((int)GetOEMCP());
            return legacy.GetString(bytes);
        }
    }

    private ProcessStartInfo ToolStartInfo(string tool, string[] args)
    {
        var info = new ProcessStartInfo(Path.Combine(directory, tool + ".exe"), string.Join(" ", args.Select(Quote)));
        info.WorkingDirectory = directory;
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        info.RedirectStandardInput = true;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        Encoding pipeEncoding = tool == "payload" ? PayloadBytes : Encoding.UTF8;
        info.StandardOutputEncoding = pipeEncoding;
        info.StandardErrorEncoding = pipeEncoding;
        info.EnvironmentVariables["TEMP"] = directory;
        info.EnvironmentVariables["TMP"] = directory;
        info.EnvironmentVariables.Remove("ANDROID_SERIAL");
        if (tool == "adb")
        {
            foreach (string name in new[] { "ADB_SERVER_SOCKET", "ANDROID_ADB_SERVER_ADDRESS", "ANDROID_ADB_SERVER_PORT", "ADB_VENDOR_KEYS", "ANDROID_ADB_LOG_PATH", "ADB_TRACE" })
                info.EnvironmentVariables.Remove(name);
            info.EnvironmentVariables["ADB_MDNS"] = "0";
            info.EnvironmentVariables["ADB_EMU"] = "0";
            info.EnvironmentVariables["ADB_USB"] = "1";
            info.EnvironmentVariables["ADB_REJECT_KILL_SERVER"] = "1";
        }
        return info;
    }

    internal static string Quote(string argument)
    {
        var quoted = new StringBuilder().Append('"');
        int slashes = 0;
        foreach (char c in argument)
        {
            if (c == '\\') { slashes++; continue; }
            if (c == '"') quoted.Append('\\', slashes + 1);
            quoted.Append('\\', slashes).Append(c);
            slashes = 0;
        }
        return quoted.Append('\\', slashes * 2).Append('"').ToString();
    }

    private bool HasRecentAdbUsbOpenFailure()
    {
        long failure = Interlocked.Read(ref lastAdbUsbOpenFailure);
        // Windows 版内置 ADB 每秒扫描一次 USB；旧错误在拔线后自动过期。
        return failure != 0 && Stopwatch.GetTimestamp() - failure < 2 * Stopwatch.Frequency;
    }

    private void StartAdb()
    {
        if (adbServer != null && !adbServer.HasExited) return;
        CloseAdb();
        // 由 Windows 原子分配环回端口；用监听表按进程 ID 取回实际端口。
        var process = new Process { StartInfo = ToolStartInfo("adb", new[] { "-L", "tcp:0", "server", "nodaemon" }) };
        process.StartInfo.EnvironmentVariables["ADB_TRACE"] = "usb";
        process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
        {
            // 只识别固定的函数失败标记，不依赖本地化错误，也不保留 USB 路径等原始跟踪。
            if (e.Data != null && e.Data.IndexOf("AdbCreateInterfaceByName failed:", StringComparison.Ordinal) >= 0)
                Interlocked.Exchange(ref lastAdbUsbOpenFailure, Stopwatch.GetTimestamp());
        };
        try
        {
            process.Start();
            adbServer = process;
            process.StandardInput.Close();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < 3000 && !process.HasExited)
            {
                adbPort = GetAdbPort(process.Id);
                if (adbPort != 0) return;
                Thread.Sleep(50);
            }
            if (process.HasExited) throw new IOException("无法启动本次 ADB 服务（返回码 " + process.ExitCode + "）。");
            throw new IOException("本次 ADB 服务未在预期时间内开始监听。");
        }
        catch
        {
            if (adbServer != null) CloseAdb(); else process.Dispose();
            throw;
        }
    }

    // MIB_TCPTABLE_OWNER_PID：Windows 环回 IPv4 的 LISTEN 行，每行六个 DWORD。
    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int length, [MarshalAs(UnmanagedType.Bool)] bool sort, uint family, int tableClass, uint reserved);

    private static ushort GetAdbPort(int processId)
    {
        int length = 0;
        const uint insufficientBuffer = 122;
        const uint ipv4 = 2;
        const int ownerPidListener = 3;
        if (GetExtendedTcpTable(IntPtr.Zero, ref length, false, ipv4, ownerPidListener, 0) != insufficientBuffer) return 0;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            IntPtr table = Marshal.AllocHGlobal(length);
            try
            {
                uint result = GetExtendedTcpTable(table, ref length, false, ipv4, ownerPidListener, 0);
                if (result == insufficientBuffer) continue;
                if (result != 0) return 0;
                int count = Marshal.ReadInt32(table);
                ushort port = 0;
                for (int i = 0; i < count; i++)
                {
                    int row = 4 + i * 24;
                    if (Marshal.ReadInt32(table, row + 4) != 0x0100007f || Marshal.ReadInt32(table, row + 20) != processId) continue;
                    if (port != 0) return 0;
                    int wire = Marshal.ReadInt32(table, row + 8);
                    port = (ushort)(((wire & 255) << 8) | ((wire >> 8) & 255));
                }
                return port;
            }
            finally { Marshal.FreeHGlobal(table); }
        }
        return 0;
    }

    private static ToolResult Failed(string message) { return new ToolResult { Code = -1, Output = message }; }

    private static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(); }
        catch (InvalidOperationException) { if (!process.HasExited) throw; }
        if (!process.WaitForExit(5000)) throw new IOException("内置工具未能退出。");
    }

    private void CloseAdb()
    {
        if (adbServer == null) return;
        Stop(adbServer);
        adbServer.WaitForExit();
        adbServer.Dispose();
        adbServer = null;
        adbPort = 0;
        Interlocked.Exchange(ref lastAdbUsbOpenFailure, 0);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            CloseAdb();
            if (directory == null) return;
            for (int attempt = 0; ; attempt++)
            {
                try { Directory.Delete(directory, true); return; }
                catch (IOException) { if (attempt == 4) throw; }
                catch (UnauthorizedAccessException) { if (attempt == 4) throw; }
                Thread.Sleep(100);
            }
        }
    }
}
