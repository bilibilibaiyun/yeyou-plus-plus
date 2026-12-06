using System;
using System.IO;

namespace YeyouPlusPlus
{
    /// <summary>
    /// 应用路径配置。数据目录 / 下载目录支持用户自定义（设置里更改）。
    /// </summary>
    public static class AppPaths
    {
        static AppPaths()
        {
            // 预创建下载目录：让下载处理器在 CEF UI 线程只做纯路径计算，避免目录创建 I/O。
            try
            {
                var _ = DownloadDir;
            }
            catch
            {
                // 预创建失败时下载处理器仍会兜底。
            }
        }

        /// <summary>程序目录（exe 所在）。</summary>
        public static string BaseDir => AppDomain.CurrentDomain.BaseDirectory;

        /// <summary>数据存储目录（收藏/快捷入口/图标等），可在设置中自定义。</summary>
        public static string DataDir
        {
            get
            {
                var custom = AppSettingsStore.Current.DataDirPath;
                var dir = string.IsNullOrWhiteSpace(custom)
                    ? Path.Combine(BaseDir, "data")
                    : custom.Trim();
                try
                {
                    Directory.CreateDirectory(dir);
                }
                catch
                {
                    // 自定义路径不可用时回退到程序目录。
                    dir = Path.Combine(BaseDir, "data");
                    try { Directory.CreateDirectory(dir); } catch { }
                }
                return dir;
            }
        }

        /// <summary>下载目录解析缓存（含无效路径回退，结果缓存避免 CEF 线程重复 I/O）。</summary>
        private static readonly object downloadDirSync = new object();
        private static string cachedDownloadDir;

        /// <summary>下载保存目录纯路径解析（与 DownloadDir 同源同回退，供 CEF 下载线程使用）。</summary>
        public static string DownloadDirPath => GetDownloadDir();

        /// <summary>下载保存目录，可在设置中自定义；无效时回退到数据目录 downloads。</summary>
        public static string DownloadDir => GetDownloadDir();

        /// <summary>下载目录设置变更后调用，使缓存失效，下次访问按新设置重新解析并预创建。</summary>
        public static void InvalidateDownloadDir()
        {
            lock (downloadDirSync)
            {
                cachedDownloadDir = null;
            }
        }

        private static string GetDownloadDir()
        {
            lock (downloadDirSync)
            {
                if (cachedDownloadDir != null)
                {
                    return cachedDownloadDir;
                }

                var custom = AppSettingsStore.Current.DownloadDirPath;
                var dir = string.IsNullOrWhiteSpace(custom)
                    ? Path.Combine(DataDir, "downloads")
                    : custom.Trim();

                try
                {
                    Directory.CreateDirectory(dir);
                }
                catch
                {
                    dir = Path.Combine(DataDir, "downloads");
                    try { Directory.CreateDirectory(dir); } catch { }
                }

                cachedDownloadDir = dir;
                return dir;
            }
        }

        /// <summary>快捷入口网站图标缓存目录。</summary>
        public static string IconsDir
        {
            get
            {
                var dir = Path.Combine(DataDir, "icons");
                try { Directory.CreateDirectory(dir); } catch { }
                return dir;
            }
        }

        /// <summary>CEF 所有 profile 的根目录（RootCachePath）。</summary>
        public static string ProfilesRoot
        {
            get
            {
                var dir = Path.Combine(DataDir, "profiles");
                try { Directory.CreateDirectory(dir); } catch { }
                return dir;
            }
        }

        /// <summary>CEF 全局缓存目录（默认 profile）。</summary>
        public static string CacheDir
        {
            get
            {
                var dir = Path.Combine(ProfilesRoot, "default");
                try { Directory.CreateDirectory(dir); } catch { }
                return dir;
            }
        }

        /// <summary>浏览历史记录数据文件（JSON 单文件，随数据目录迁移）。</summary>
        public static string HistoryFilePath
        {
            get { return Path.Combine(DataDir, "history.json"); }
        }

        /// <summary>密码管理器数据文件（DPAPI 加密，明文不落盘）。</summary>
        public static string PasswordsFilePath
        {
            get { return Path.Combine(DataDir, "passwords.json"); }
        }
    }
}
