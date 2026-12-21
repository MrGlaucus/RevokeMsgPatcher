using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace RevokeMsgPatcher.Utils
{
    /// <summary>
    /// 封装上游 BetterWX（https://github.com/zetaloop/BetterWX）命令行工具。
    /// 用于“防止文件过期”（resources）功能：收到新的图片/视频消息时自动下载原图/原视频。
    /// </summary>
    public static class BetterWx
    {
        public const string FeatureId = "resources";
        public const string FeatureName = "防止文件过期";
        private const string ExeName = "betterwx.exe";

        // 按文件路径、大小、修改时间缓存状态，避免界面刷新时重复扫描 200MB 的 Weixin.dll
        private static readonly Dictionary<string, FeatureStatus> statusCache = new Dictionary<string, FeatureStatus>();

        public class FeatureStatus
        {
            /// <summary>
            /// 工具存在且当前微信版本可以应用该补丁
            /// </summary>
            public bool Supported { get; set; }

            /// <summary>
            /// 补丁是否已经启用
            /// </summary>
            public bool Enabled { get; set; }

            /// <summary>
            /// 原始状态描述
            /// </summary>
            public string Message { get; set; }
        }

        /// <summary>
        /// 查找与主程序放在同一目录下的 betterwx.exe
        /// </summary>
        public static string FindExePath()
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ExeName);
            if (File.Exists(path))
            {
                return path;
            }
            return null;
        }

        private static string Run(string exePath, string arguments, out int exitCode)
        {
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = exePath;
            psi.Arguments = arguments;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;

            StringBuilder output = new StringBuilder();
            using (Process process = new Process())
            {
                process.StartInfo = psi;
                process.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data != null)
                    {
                        lock (output) { output.AppendLine(e.Data); }
                    }
                };
                process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data != null)
                    {
                        lock (output) { output.AppendLine(e.Data); }
                    }
                };
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                if (!process.WaitForExit(120000))
                {
                    try { process.Kill(); } catch { }
                    exitCode = -1;
                    lock (output) { return output.ToString() + Environment.NewLine + "betterwx.exe 执行超时"; }
                }
                // 等待异步输出流读取完毕
                process.WaitForExit();
                exitCode = process.ExitCode;
            }
            lock (output) { return output.ToString(); }
        }

        /// <summary>
        /// 查询 resources（防止文件过期）功能当前状态
        /// </summary>
        public static FeatureStatus GetStatus(string dllPath)
        {
            FeatureStatus status = new FeatureStatus();
            status.Supported = false;
            status.Enabled = false;

            string exePath = FindExePath();
            if (exePath == null)
            {
                status.Message = "未找到 " + ExeName;
                return status;
            }

            string cacheKey = null;
            try
            {
                FileInfo fi = new FileInfo(dllPath);
                if (fi.Exists)
                {
                    cacheKey = fi.FullName + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks;
                    lock (statusCache)
                    {
                        FeatureStatus cached;
                        if (statusCache.TryGetValue(cacheKey, out cached))
                        {
                            return cached;
                        }
                    }
                }
            }
            catch (Exception)
            {
                cacheKey = null;
            }

            int exitCode;
            string output;
            try
            {
                output = Run(exePath, "status \"" + dllPath + "\"", out exitCode);
            }
            catch (Exception e)
            {
                status.Message = e.Message;
                return status;
            }

            // 输出示例：防止文件过期：已启用 / 未启用 / 已启用，待更新 / 不可用：xxx
            string prefix = FeatureName + "：";
            string state = null;
            using (StringReader reader = new StringReader(output))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    line = line.Trim();
                    if (line.StartsWith(prefix))
                    {
                        state = line.Substring(prefix.Length).Trim();
                        break;
                    }
                }
            }

            if (state == null)
            {
                status.Message = exitCode == 0 ? "无法解析 betterwx.exe 状态输出" : output.Trim();
                return status;
            }

            status.Message = state;
            status.Supported = !state.StartsWith("不可用");
            status.Enabled = state.StartsWith("已启用") || state.StartsWith("部分启用");
            if (cacheKey != null)
            {
                lock (statusCache)
                {
                    statusCache[cacheKey] = status;
                }
            }
            return status;
        }

        /// <summary>
        /// 启用 resources（防止文件过期）功能。
        /// 调用前应保证 Weixin.dll.bak（BetterWX 的备份）不存在，以便 BetterWX 以当前文件为基线重新生成备份。
        /// </summary>
        public static void EnableResources(string dllPath)
        {
            string exePath = FindExePath();
            if (exePath == null)
            {
                throw new BusinessException("betterwx_missing", "未找到 " + ExeName + "，无法启用“自动下载原图/原视频”功能。");
            }

            int exitCode;
            string output = Run(exePath, "enable " + FeatureId + " --force \"" + dllPath + "\"", out exitCode);
            if (exitCode != 0)
            {
                throw new BusinessException("betterwx_enable_failed",
                    "启用“自动下载原图/原视频”失败：" + Environment.NewLine + output.Trim());
            }

            FeatureStatus status = GetStatus(dllPath);
            if (!status.Enabled)
            {
                throw new BusinessException("betterwx_enable_failed",
                    "启用“自动下载原图/原视频”后状态校验失败：" + Environment.NewLine + (status.Message == null ? output.Trim() : status.Message));
            }
        }
    }
}
