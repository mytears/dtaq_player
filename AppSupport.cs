using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Web.WebView2.Core;

namespace dtaq_player
{
    internal static class AppPaths
    {
        public static readonly string BaseDirectory = AppDomain.CurrentDomain.BaseDirectory;
        public static readonly string DataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "dtaq_player",
            Hash(Encoding.UTF8.GetBytes(Path.GetFullPath(BaseDirectory).ToUpperInvariant())).Substring(0, 16));

        public static string Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }
    }

    internal static class PlayerLog
    {
        private static readonly object Sync = new object();
        public static string FilePath { get { return Path.Combine(AppPaths.DataDirectory, "player.log"); } }
        public static void Write(string message, Exception error = null)
        {
            try
            {
                lock (Sync)
                {
                    Directory.CreateDirectory(AppPaths.DataDirectory);
                    if (File.Exists(FilePath) && new FileInfo(FilePath).Length > 5 * 1024 * 1024)
                        File.WriteAllText(FilePath, "");
                    File.AppendAllText(FilePath, DateTimeOffset.Now.ToString("o") + " " + message
                        + (error == null ? "" : Environment.NewLine + error) + Environment.NewLine, Encoding.UTF8);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static class EmbeddedWebViewLoader
    {
        public static void Initialize()
        {
            string architecture = NativeMethods.ProcessArchitecture;
            byte[] bytes;
            using (Stream resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("dtaq_player.native." + architecture + ".dll"))
            {
                if (resource == null) throw new InvalidOperationException("포함된 WebView2Loader를 찾을 수 없습니다.");
                using (var buffer = new MemoryStream())
                {
                    resource.CopyTo(buffer);
                    bytes = buffer.ToArray();
                }
            }
            string hash = AppPaths.Hash(bytes);
            string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "dtaq_player", "native", architecture, hash);
            Directory.CreateDirectory(directory);
            string target = Path.Combine(directory, "WebView2Loader.dll");
            if (!IsValidFile(target, hash))
                WriteVerifiedFile(directory, target, bytes, hash);
            if (!IsValidFile(target, hash))
                throw new IOException("WebView2Loader 파일 검증에 실패했습니다: " + target);
            CoreWebView2Environment.SetLoaderDllFolderPath(directory);
        }

        private static bool IsValidFile(string path, string expectedHash)
        {
            if (!File.Exists(path)) return false;
            try
            {
                return string.Equals(AppPaths.Hash(File.ReadAllBytes(path)), expectedHash, StringComparison.Ordinal);
            }
            catch (IOException) { return false; }
        }

        private static void WriteVerifiedFile(string directory, string target, byte[] bytes, string expectedHash)
        {
            string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllBytes(temporary, bytes);
                try
                {
                    if (File.Exists(target)) File.Delete(target);
                    File.Move(temporary, target);
                }
                catch (IOException)
                {
                    if (!IsValidFile(target, expectedHash)) throw;
                }
                catch (UnauthorizedAccessException)
                {
                    if (!IsValidFile(target, expectedHash)) throw;
                }
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (IOException) { }
            }
        }
    }
}
