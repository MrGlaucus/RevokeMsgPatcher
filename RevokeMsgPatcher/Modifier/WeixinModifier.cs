using RevokeMsgPatcher.Forms;
using RevokeMsgPatcher.Matcher;
using RevokeMsgPatcher.Model;
using RevokeMsgPatcher.Utils;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace RevokeMsgPatcher.Modifier
{
    class WeixinModifier : AppModifier
    {
        /// <summary>
        /// 由 BetterWX 的 resources（防止文件过期）功能提供的选项：
        /// 收到新的图片/视频消息时，自动下载原图/原视频到微信自己的数据目录。
        /// </summary>
        public const string AutoDownloadCategory = "自动下载原图/原视频";

        private const string WeixinDllName = "Weixin.dll";

        // 最近一次 ValidateAndFindModifyInfo 传入的功能列表
        private List<string> selectedCategories = new List<string>();

        public WeixinModifier(App config)
        {
            this.config = config;
        }

        public override void AfterPatchSuccess()
        {
            if (selectedCategories != null && selectedCategories.Contains(AutoDownloadCategory))
            {
                string dllPath = GetWeixinDllPath();
                if (dllPath == null)
                {
                    throw new BusinessException("weixin_dll_missing", "未找到 Weixin.dll，无法启用“自动下载原图/原视频”功能。");
                }
                BetterWx.EnableResources(dllPath);
            }
        }

        public override void AfterPatchFail()
        {
            // 失败回滚时清理 BetterWX 的备份，避免残留的 .bak 影响下一次补丁
            try
            {
                string dllPath = GetWeixinDllPath();
                if (dllPath != null)
                {
                    RemoveBetterWxBackup(dllPath);
                }
            }
            catch (Exception e)
            {
                Console.WriteLine(e.Message);
            }
        }

        /// <summary>
        /// 如果上一次启用了 BetterWX 的 resources 补丁，先回退到本程序补丁的基线，
        /// 避免在已应用 resources 补丁的文件上重复打补丁或叠加修改。
        /// </summary>
        public override void BeforePatch()
        {
            RevertBetterWxPatch();
        }

        public override bool Restore()
        {
            string dllPath = GetWeixinDllPath();

            // 仅使用过 BetterWX 补丁、没有本程序备份时，用 BetterWX 的备份还原（版本一致才允许）
            if (!BackupExists() && dllPath != null && File.Exists(GetBetterWxBackupPath(dllPath))
                && FileUtil.GetFileVersion(dllPath) == FileUtil.GetFileVersion(GetBetterWxBackupPath(dllPath)))
            {
                File.Copy(GetBetterWxBackupPath(dllPath), dllPath, true);
                File.Delete(GetBetterWxBackupPath(dllPath));
                return true;
            }

            bool succ = base.Restore();
            if (succ && dllPath != null)
            {
                RemoveBetterWxBackup(dllPath);
            }
            return succ;
        }

        /// <summary>
        /// 显示版本与可选功能（本程序的特征码功能 + BetterWX 的自动下载原图/原视频）
        /// </summary>
        public override void SetVersionLabelAndCategoryCategories(Label label, Panel panel)
        {
            string version = GetVersion();
            List<string> categories = new List<string>();
            List<string> installed = new List<string>();

            // 1. 本程序的特征码功能（防撤回、多开等）
            if (editors != null && editors.Count > 0 && config.FileCommonModifyInfos != null
                && config.FileCommonModifyInfos.ContainsKey(WeixinDllName))
            {
                FileHexEditor editor = editors[0];
                foreach (CommonModifyInfo commonModifyInfo in config.FileCommonModifyInfos[WeixinDllName])
                {
                    if (IsInVersionRange(editor.FileVersion, commonModifyInfo.StartVersion, commonModifyInfo.EndVersion))
                    {
                        AnalyzePatterns(editor.FilePath, commonModifyInfo.ReplacePatterns, categories, installed);
                        break;
                    }
                }
            }

            // 2. BetterWX 的自动下载原图/原视频（resources）
            string dllPath = GetWeixinDllPath();
            if (dllPath != null && BetterWx.FindExePath() != null)
            {
                BetterWx.FeatureStatus status = BetterWx.GetStatus(dllPath);
                if (status.Supported)
                {
                    if (!categories.Contains(AutoDownloadCategory))
                    {
                        categories.Add(AutoDownloadCategory);
                    }
                    if (status.Enabled && !installed.Contains(AutoDownloadCategory))
                    {
                        installed.Add(AutoDownloadCategory);
                    }
                }
            }

            if (categories.Count > 0)
            {
                bool onlyAutoDownload = categories.Count == 1 && categories[0] == AutoDownloadCategory;
                label.Text = version + (onlyAutoDownload ? "（支持自动下载原图/原视频）" : "（支持特征防撤回）");
                label.ForeColor = Color.LimeGreen;
                UIController.AddCategoryCheckBoxToPanel(panel, categories.ToArray(), installed.ToArray());
            }
            else
            {
                label.Text = version + "（不支持）";
                label.ForeColor = Color.Red;
                UIController.AddMsgToPanel(panel, "无功能选项");
            }
        }

        public override void ValidateAndFindModifyInfo(List<string> categories)
        {
            selectedCategories = categories == null ? new List<string>() : new List<string>(categories);

            List<string> revokeCategories = null;
            if (categories != null)
            {
                revokeCategories = categories.Where(c => c != AutoDownloadCategory).ToList();
            }

            if (revokeCategories != null && revokeCategories.Count == 0)
            {
                // 只选择了“自动下载原图/原视频”，不需要本程序的特征码替换
                foreach (FileHexEditor editor in editors)
                {
                    editor.TargetChanges = new List<Change>();
                }
            }
            else
            {
                base.ValidateAndFindModifyInfo(revokeCategories);
            }

            if (selectedCategories.Contains(AutoDownloadCategory) && BetterWx.FindExePath() == null)
            {
                throw new BusinessException("betterwx_missing", "未找到 betterwx.exe，无法启用“自动下载原图/原视频”功能。");
            }
        }

        /// <summary>
        /// 统计当前文件中各功能的真实状态：
        /// 特征码（查找串或替换串）至少命中一个才认为该功能可用于当前文件；
        /// 所有特征都已是替换后的状态才认为该功能已安装。
        /// </summary>
        private static void AnalyzePatterns(string filePath, List<ReplacePattern> patterns, List<string> categories, List<string> installed)
        {
            if (patterns == null || patterns.Count == 0)
            {
                return;
            }
            byte[] content = File.ReadAllBytes(filePath);
            foreach (IGrouping<string, ReplacePattern> group in patterns.GroupBy(p => p.Category))
            {
                bool anyFound = false;
                bool allInstalled = true;
                int shift;
                foreach (ReplacePattern pattern in group)
                {
                    bool hasSearch = FuzzyMatcher.TryMatch(content, pattern.Search, out shift);
                    bool hasReplace = FuzzyMatcher.TryMatch(content, pattern.Replace, out shift);
                    if (hasSearch || hasReplace)
                    {
                        anyFound = true;
                    }
                    if (hasSearch || !hasReplace)
                    {
                        allInstalled = false;
                    }
                }
                if (anyFound)
                {
                    if (!categories.Contains(group.Key))
                    {
                        categories.Add(group.Key);
                    }
                    if (allInstalled && !installed.Contains(group.Key))
                    {
                        installed.Add(group.Key);
                    }
                }
            }
        }

        private string GetWeixinDllPath()
        {
            if (editors != null && editors.Count > 0)
            {
                foreach (FileHexEditor editor in editors)
                {
                    if (editor.FileName == WeixinDllName)
                    {
                        return editor.FilePath;
                    }
                }
            }
            return null;
        }

        private static string GetBetterWxBackupPath(string dllPath)
        {
            return dllPath + ".bak";
        }

        private static void RemoveBetterWxBackup(string dllPath)
        {
            string bakPath = GetBetterWxBackupPath(dllPath);
            if (File.Exists(bakPath))
            {
                File.Delete(bakPath);
            }
        }

        /// <summary>
        /// 把 BetterWX 的备份（启用 resources 时的基线，已包含本程序的补丁）还原回 Weixin.dll，
        /// 并删除该备份。版本不一致的旧备份直接丢弃，避免把旧版本文件覆盖到当前版本。
        /// </summary>
        private void RevertBetterWxPatch()
        {
            string dllPath = GetWeixinDllPath();
            if (dllPath == null)
            {
                return;
            }
            string bakPath = GetBetterWxBackupPath(dllPath);
            if (!File.Exists(bakPath))
            {
                return;
            }
            string dllVersion = FileUtil.GetFileVersion(dllPath);
            string bakVersion = FileUtil.GetFileVersion(bakPath);
            if (dllVersion == bakVersion)
            {
                File.Copy(bakPath, dllPath, true);
            }
            File.Delete(bakPath);
        }

        /// <summary>
        /// 自动寻找获取微信安装路径
        /// </summary>
        /// <returns></returns>
        public override string FindInstallPath()
        {
            try
            {
                string installPath = PathUtil.FindInstallPathFromRegistryWOW6432Node("Weixin");
                string realPath = null;
                if (!string.IsNullOrEmpty(installPath))
                {
                    installPath = Path.GetDirectoryName(installPath);
                    realPath = GetRealInstallPath(installPath);
                }
                if (string.IsNullOrEmpty(realPath))
                {
                    List<string> defaultPathList = PathUtil.GetDefaultInstallPaths(@"Tencent\Weixin");
                    foreach (string defaultPath in defaultPathList)
                    {
                        realPath = GetRealInstallPath(defaultPath);
                        if (!string.IsNullOrEmpty(realPath))
                        {
                            return defaultPath;
                        }
                    }
                }
                else
                {
                    return realPath;
                }
            }
            catch (Exception e)
            {
                Console.WriteLine(e.Message);
            }
            return null;
        }

        /// <summary>
        /// 微信目录结构
        /// </summary>
        /// <param name="basePath"></param>
        /// <returns></returns>
        private string GetRealInstallPath(string basePath)
        {
            if (basePath == null)
            {
                return null;
            }
            DirectoryInfo[] directories = new DirectoryInfo(basePath).GetDirectories();
            PathUtil.SortByLastWriteTimeDesc(ref directories); // 按修改时间倒序
            foreach (DirectoryInfo folder in directories)
            {
                if (IsAllFilesExist(folder.FullName))
                {
                    return folder.FullName;
                }
            }
            return null;
        }


        /// <summary>
        /// 获取整个APP的当前版本
        /// </summary>
        /// <returns></returns>
        public override string GetVersion()
        {
            if (editors != null && editors.Count > 0)
            {
                foreach (FileHexEditor editor in editors)
                {
                    if (editor.FileName == WeixinDllName)
                    {
                        return editor.FileVersion;
                    }
                }
            }
            return "";
        }
    }
}
