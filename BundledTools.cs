using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;

// Names, hashes and BundleVersion are generated from the five embedded tools.
internal static partial class BundledTools
{
    private static string Hash(Stream stream)
    {
        using (SHA256 sha = SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
    }

    private static bool Matches(string path, string expected)
    {
        if (!File.Exists(path)) return false;
        using (FileStream file = File.OpenRead(path)) return Hash(file) == expected;
    }

    private static void Extract(int index, string destination)
    {
        using (Stream resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("tools." + Names[index]))
        {
            if (resource == null) throw new IOException("缺少内嵌工具：" + Names[index]);
            using (FileStream output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                resource.CopyTo(output);
        }
        if (!Matches(destination, Hashes[index])) throw new IOException("工具释放校验失败：" + Names[index]);
    }

    internal static void ExtractTemporary(string directory)
    {
        for (int i = 0; i < Names.Length; i++)
            Extract(i, Path.Combine(directory, Names[i]));
    }

    internal static string Prepare()
    {
        string cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OugaFlashTools", BundleVersion);
        Directory.CreateDirectory(cache);
        using (Mutex mutex = new Mutex(false, "Local\\OugaFlashTools-" + BundleVersion))
        {
            bool acquired = false;
            try
            {
                try { acquired = mutex.WaitOne(60000); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired) throw new IOException("另一实例正在释放工具，请稍后重试。");
                for (int i = 0; i < Names.Length; i++)
                {
                    string destination = Path.Combine(cache, Names[i]);
                    if (Matches(destination, Hashes[i])) continue;
                    string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        Extract(i, temp);
                        if (File.Exists(destination)) File.Replace(temp, destination, null);
                        else File.Move(temp, destination);
                    }
                    finally { if (File.Exists(temp)) File.Delete(temp); }
                }
            }
            finally { if (acquired) mutex.ReleaseMutex(); }
        }
        return cache;
    }
}
