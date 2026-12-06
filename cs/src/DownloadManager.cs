using CefSharp;
using System;
using System.Collections.Generic;
using System.IO;

namespace YeyouPlusPlus
{
    /// <summary>下载项状态。</summary>
    public enum DownloadStatus
    {
        Downloading,
        Completed,
        Cancelled,
        Failed
    }

    /// <summary>
    /// 一条下载记录。字段由 DownloadManager 在锁内维护，UI 只读。
    /// （Snapshot 返回的是字段拷贝副本，锁外读取也安全。）
    /// </summary>
    public class DownloadEntry
    {
        /// <summary>CEF 下载项唯一标识（downloadItem.Id）。</summary>
        public int Id { get; internal set; }

        /// <summary>展示用文件名。</summary>
        public string FileName { get; internal set; }

        /// <summary>保存到磁盘的完整路径。</summary>
        public string FullPath { get; internal set; }

        /// <summary>当前状态。</summary>
        public DownloadStatus Status { get; internal set; }

        /// <summary>进度百分比（0~100，未知总量时为 -1，UI 侧兜底为 0）。</summary>
        public int PercentComplete { get; internal set; }

        /// <summary>已接收字节数。</summary>
        public long ReceivedBytes { get; internal set; }

        /// <summary>总字节数（未知时为 0 或 -1）。</summary>
        public long TotalBytes { get; internal set; }

        /// <summary>是否由用户主动点「取消」触发（用于区分「已取消」与「失败/中断」）。</summary>
        public bool UserCancelled { get; internal set; }

        /// <summary>当前是否可取消（已拿到 CEF 的 IDownloadItemCallback）。</summary>
        public bool CanCancel { get; internal set; }

        /// <summary>CEF 取消回调（仅下载中有效，取消失效后 IsDisposed 为 true）。</summary>
        internal IDownloadItemCallback Callback { get; set; }
    }

    /// <summary>
    /// 下载状态管理：维护下载项列表，线程安全（CEF 在非 UI 线程回调，
    /// 这里用锁保护），并在列表变化时触发 <see cref="Changed"/> 供 UI 订阅刷新。
    /// 同时负责下载目标路径的进程内唯一分配（纯内存判重，避免 CEF 线程做磁盘 I/O）。
    /// </summary>
    public class DownloadManager
    {
        private static readonly DownloadManager instance = new DownloadManager();

        /// <summary>全局唯一实例（BrowserDownloadHandler 与 UI 共用）。</summary>
        public static DownloadManager Instance => instance;

        private readonly object sync = new object();
        private readonly List<DownloadEntry> items = new List<DownloadEntry>();

        // 下载路径分配：锁内操作，static 保证进程内跨实例（单例）共享。
        private static readonly object pathSync = new object();
        private static readonly HashSet<string> reservedPaths =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // 按文件名（去掉扩展名）独立计数，避免不同文件共享全局序号导致跳号。
        private static readonly Dictionary<string, int> nameSeq =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static bool reservationsPrepared;

        /// <summary>列表变化（新增 / 进度 / 状态）时触发，可能在非 UI 线程。</summary>
        public event Action Changed;

        /// <summary>返回当前列表快照（字段拷贝副本，锁外读取线程安全）。</summary>
        public IReadOnlyList<DownloadEntry> Snapshot()
        {
            lock (sync)
            {
                var copy = new DownloadEntry[items.Count];
                for (int i = 0; i < items.Count; i++)
                {
                    copy[i] = Clone(items[i]);
                }
                return copy;
            }
        }

        /// <summary>登记一条下载中的记录。</summary>
        public DownloadEntry Add(int id, string fileName, string fullPath)
        {
            var entry = new DownloadEntry
            {
                Id = id,
                FileName = fileName,
                FullPath = fullPath,
                Status = DownloadStatus.Downloading,
                PercentComplete = 0,
                ReceivedBytes = 0,
                TotalBytes = 0,
                UserCancelled = false,
                CanCancel = false
            };

            lock (sync)
            {
                items.Add(entry);
            }

            RaiseChanged();
            return entry;
        }

        /// <summary>更新下载进度 / 状态（按 id 匹配）。</summary>
        public void Update(int id, int percentComplete, long receivedBytes, long totalBytes,
            bool isInProgress, bool isComplete, bool isCancelled, IDownloadItemCallback callback)
        {
            bool changed = false;

            lock (sync)
            {
                var entry = items.Find(e => e.Id == id);
                if (entry == null)
                {
                    return;
                }

                entry.PercentComplete = percentComplete;
                entry.ReceivedBytes = receivedBytes;
                entry.TotalBytes = totalBytes;

                // 每次回调都刷新为最新的 callback（新 wrapper 持有存活的原生回调），
                // 以便 UI 后续点「取消」时能真正调用到 CEF。
                if (callback != null)
                {
                    entry.Callback = callback;
                }

                DownloadStatus newStatus;
                if (isCancelled)
                {
                    // CefSharp 的 IsCancelled 语义是「canceled or interrupted」，
                    // 需用 UserCancelled 区分用户主动取消与网络中断/写盘失败。
                    newStatus = entry.UserCancelled
                        ? DownloadStatus.Cancelled
                        : DownloadStatus.Failed;
                }
                else if (isComplete)
                {
                    newStatus = DownloadStatus.Completed;
                    entry.PercentComplete = 100;
                }
                else if (!isInProgress)
                {
                    // 既非下载中、也非完成/取消，属于中断/失败等终止态。
                    newStatus = DownloadStatus.Failed;
                }
                else
                {
                    newStatus = DownloadStatus.Downloading;
                }

                entry.Status = newStatus;
                entry.CanCancel = newStatus == DownloadStatus.Downloading &&
                                  entry.Callback != null && !entry.UserCancelled;

                changed = true;
            }

            if (changed)
            {
                RaiseChanged();
            }
        }

        /// <summary>取消下载（仅下载中且已拿到回调时有效）。</summary>
        public bool Cancel(int id)
        {
            IDownloadItemCallback callback = null;

            lock (sync)
            {
                var entry = items.Find(e => e.Id == id);
                if (entry != null && entry.Status == DownloadStatus.Downloading && entry.Callback != null)
                {
                    // 先在锁内标记用户主动取消（与 Update 同锁读写，保证跨线程可见性），
                    // 再释放锁调用 CEF 的 Cancel()，确保随后 IsCancelled 回调正确归为「已取消」。
                    entry.UserCancelled = true;
                    entry.CanCancel = false;
                    callback = entry.Callback;
                }
            }

            if (callback == null)
            {
                return false;
            }

            try
            {
                if (!callback.IsDisposed)
                {
                    callback.Cancel();
                    return true;
                }
            }
            catch
            {
                // 取消失败静默忽略；CEF 后续会通过 OnDownloadUpdated 回传真实状态。
            }

            return false;
        }

        /// <summary>移除指定下载项（不区分状态）。</summary>
        public void Remove(int id)
        {
            lock (sync)
            {
                items.RemoveAll(e => e.Id == id);
            }
            RaiseChanged();
        }

        /// <summary>清空已完成 / 已取消 / 失败的下载项，仅保留下载中。</summary>
        public void ClearCompleted()
        {
            lock (sync)
            {
                items.RemoveAll(e => e.Status == DownloadStatus.Completed ||
                                     e.Status == DownloadStatus.Cancelled ||
                                     e.Status == DownloadStatus.Failed);
            }
            RaiseChanged();
        }

        /// <summary>
        /// 启动时调用（UI 线程）：预创建下载目录并扫描已有文件进预留集合，
        /// 使下载线程的 ReservePath 只做纯内存判重、不做磁盘 I/O。
        /// </summary>
        public void PrepareReservations()
        {
            lock (pathSync)
            {
                if (reservationsPrepared)
                {
                    return;
                }
                reservationsPrepared = true;

                var dir = AppPaths.DownloadDirPath;
                try
                {
                    Directory.CreateDirectory(dir);
                    foreach (var file in Directory.EnumerateFiles(dir))
                    {
                        reservedPaths.Add(Path.GetFullPath(file));
                    }
                }
                catch
                {
                    // 扫描失败仅退化为「只保证进程内并发不冲突」。
                }
            }
        }

        /// <summary>
        /// 下载目录变更后调用：清空既有预留与计数，下次 PrepareReservations 按新目录重扫。
        /// </summary>
        public void ResetReservations()
        {
            lock (pathSync)
            {
                reservationsPrepared = false;
                reservedPaths.Clear();
                nameSeq.Clear();
            }
        }

        /// <summary>
        /// 分配当前进程内唯一的目标下载路径（纯内存判重，不做磁盘 I/O）。
        /// 基础名冲突时叠加静态自增序号兜底，避免多标签并发下载同名文件互相覆盖。
        /// </summary>
        public string ReservePath(string dir, string name)
        {
            var stem = Path.GetFileNameWithoutExtension(name);
            var ext = Path.GetExtension(name);

            lock (pathSync)
            {
                var path = Path.GetFullPath(Path.Combine(dir, name));
                if (reservedPaths.Add(path))
                {
                    return path;
                }

                // 同名文件才递增序号（a(1)、a(2)…），不同文件名序号互相独立，避免跳号。
                int seq;
                nameSeq.TryGetValue(stem, out seq);
                for (;;)
                {
                    seq++;
                    path = Path.GetFullPath(Path.Combine(dir, stem + "(" + seq + ")" + ext));
                    if (reservedPaths.Add(path))
                    {
                        nameSeq[stem] = seq;
                        return path;
                    }
                }
            }
        }

        private static DownloadEntry Clone(DownloadEntry e)
        {
            return new DownloadEntry
            {
                Id = e.Id,
                FileName = e.FileName,
                FullPath = e.FullPath,
                Status = e.Status,
                PercentComplete = e.PercentComplete,
                ReceivedBytes = e.ReceivedBytes,
                TotalBytes = e.TotalBytes,
                UserCancelled = e.UserCancelled,
                CanCancel = e.CanCancel
                // Callback 不拷贝：快照仅用于 UI 展示，取消仍走 DownloadManager.Cancel(id)。
            };
        }

        private void RaiseChanged()
        {
            var handler = Changed;
            if (handler != null)
            {
                try
                {
                    handler();
                }
                catch
                {
                    // 订阅方异常不应影响下载流程。
                }
            }
        }
    }
}
