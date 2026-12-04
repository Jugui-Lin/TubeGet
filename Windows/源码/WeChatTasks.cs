using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TubeGet
{
    internal sealed class WeChatTransferFailedException : IOException
    {
        internal WeChatTransferFailedException(string message) : base(message) { }
    }

    internal sealed partial class MainForm
    {
        private static bool IsWeChatTask(MediaTask job)
        {
            return !String.IsNullOrEmpty(job.ResResourceId);
        }

        private static string WeChatResourceSource(string id)
        {
            return "res-downloader:channels/" + id;
        }

        private int QueueWeChatResource(ResResource resource, bool showQueue = true)
        {
            if (resource == null || !ResDownloader.IsValidId(resource.Id))
                throw new InvalidDataException("视频号资源编号无效，请刷新资源列表。");
            if (jobs.Any(j => j.ResResourceId == resource.Id)) return 0;
            var job = new MediaTask {
                ResResourceId = resource.Id,
                HasComponentShare = ResDownloader.ShareAddress(resource.ShareUrl) != null,
                Source = ResDownloader.ShareAddress(resource.ShareUrl) ?? WeChatResourceSource(resource.Id),
                Title = String.IsNullOrWhiteSpace(resource.Title) ? "微信视频号视频" : resource.Title,
                Kind = "视频", State = options.AutoStart ? "等待中" : "已暂停"
            };
            jobs.Add(job);
            if (showQueue) SetPage(DownloadPage);
            Changed();
            Schedule();
            return 1;
        }

        private void SaveWeChatCheckpoint()
        {
            // The companion process owns the transfer and may outlive this process.
            if (!smokeTest) Engine.Save("tasks.json", jobs);
        }

        private async Task<ResDownload> OpenWeChatDownload(string exe, MediaTask job, CancellationToken token)
        {
            if (!String.IsNullOrEmpty(job.ResTaskId))
            {
                var known = await ResDownloader.GetAsync(exe, job.ResTaskId, CancellationToken.None);
                if (known.ResourceId != job.ResResourceId)
                    throw new InvalidDataException("下载任务与所选视频号资源不匹配。");
                return known;
            }

            bool allowResubmit = job.RetryUnconfirmedSubmission;
            job.RetryUnconfirmedSubmission = false;
            ResDownload remote = null;
            if (job.ResSubmittedAt > 0)
                remote = await ResDownloader.FindDownloadAsync(exe, job.ResResourceId, CancellationToken.None, job.ResSubmittedAt);
            if (remote == null)
            {
                // Imported tasks carry only a resource ID. Re-check the companion's
                // downloadable Channels catalog before adopting or creating a transfer.
                var resources = await ResDownloader.ListAsync(exe, token);
                if (!resources.Any(item => item.Id == job.ResResourceId))
                    throw new InvalidDataException("当前可下载的视频号资源列表中没有此作品。请刷新视频号资源列表并核对作品。");
                remote = await ResDownloader.FindDownloadAsync(exe, job.ResResourceId, token);
            }
            if (remote == null)
            {
                if (job.ResSubmittedAt > 0 && !allowResubmit)
                    throw new IOException("上一次创建请求的结果未知。请在 res-downloader 确认没有此下载，再右键此任务点「开始 / 重试」。");
                token.ThrowIfCancellationRequested();
                job.ResSubmittedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                SaveWeChatCheckpoint();
                // A pause must wait for the create reply to obtain the ID of the task to pause.
                remote = await ResDownloader.CreateAsync(exe, job.ResResourceId, CancellationToken.None);
            }
            if (!ResDownloader.IsValidId(remote.Id) || remote.ResourceId != job.ResResourceId)
                throw new InvalidDataException("res-downloader 返回了不匹配的任务。");
            job.ResTaskId = remote.Id;
            job.ResSubmittedAt = 0;
            SaveWeChatCheckpoint();
            return remote;
        }

        private async Task<string[]> DownloadWeChatResource(MediaTask job, CancellationToken token,
            Action<double, double, string> update)
        {
            string exe = ResDownloader.BundledExecutable();
            bool reopening = !String.IsNullOrEmpty(job.ResTaskId) || job.RetryUnconfirmedSubmission;
            var remote = await OpenWeChatDownload(exe, job, token);
            bool firstCheck = true;
            bool pauseSent = false;
            var pauseWait = new System.Diagnostics.Stopwatch();
            while (true)
            {
                if (remote.State == "completed")
                {
                    update(99, 0, "校验视频");
                    string path;
                    try { path = await CheckWeChatVideo(remote.OutputPath, token); }
                    catch (InvalidDataException)
                    {
                        token.ThrowIfCancellationRequested();
                        // A completed component task cannot be retried. Explicit retry
                        // will recheck the catalog and submit a new transfer.
                        job.ResTaskId = null;
                        job.ResSubmittedAt = 0;
                        SaveWeChatCheckpoint();
                        throw;
                    }
                    token.ThrowIfCancellationRequested();
                    job.Folder = Path.GetDirectoryName(path);
                    return new[] { path };
                }
                bool pausing = token.IsCancellationRequested;
                if (remote.State == "paused" && (!firstCheck || pausing))
                    throw new OperationCanceledException("视频号下载已暂停。");

                string action = null;
                switch (remote.State)
                {
                    case "paused":
                        action = "resume";
                        break;
                    case "interrupted":
                    case "failed":
                    case "cancelled":
                        if (!firstCheck || !reopening || pausing)
                        {
                            string message = String.IsNullOrWhiteSpace(remote.Error)
                                ? "视频号下载已停止（" + remote.State + "）。" : remote.Error;
                            if (remote.State == "failed" && !pausing) throw new WeChatTransferFailedException(message);
                            throw new IOException(message);
                        }
                        action = remote.State == "interrupted" && remote.Resumable ? "resume" : "retry";
                        break;
                    case "pending":
                    case "resolving":
                    case "downloading":
                    case "processing":
                        if (pausing && !pauseSent)
                        {
                            if (!remote.Resumable || remote.State == "processing")
                                throw new IOException("res-downloader 当前无法暂停此任务。任务可能仍在运行，可在其下载管理中查看。");
                            pauseSent = true;
                            action = "pause";
                        }
                        break;
                    case "pausing":
                        break;
                    default:
                        throw new InvalidDataException("res-downloader 返回了未知的下载状态：" + remote.State);
                }

                firstCheck = false;
                if (pausing && !pauseWait.IsRunning) pauseWait.Start();
                if (pauseWait.Elapsed > TimeSpan.FromSeconds(30))
                    throw new IOException("尚未确认视频号下载已暂停，请到 res-downloader 查看任务状态。");
                if (action != null)
                {
                    remote = await ResDownloader.ActionAsync(exe, action, job.ResTaskId, CancellationToken.None);
                    continue;
                }
                update(remote.Percent, 0, remote.State == "processing" ? Engine.PostprocessingDetail : "微信视频号");
                await Task.Delay(850);
                remote = await ResDownloader.GetAsync(exe, job.ResTaskId, CancellationToken.None);
            }
        }

        internal static Task<string> VerifyWeChatVideo(string path)
        {
            return CheckWeChatVideo(path, CancellationToken.None);
        }

        private static async Task<string> CheckWeChatVideo(string path, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (String.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
                throw new InvalidDataException("视频号组件已报告完成，但未提供有效的输出文件路径。");
            path = Path.GetFullPath(path);
            FileStream input;
            try { input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read); }
            catch (FileNotFoundException ex) { throw new InvalidDataException("视频号下载的输出文件已丢失。", ex); }
            catch (DirectoryNotFoundException ex) { throw new InvalidDataException("视频号下载的输出目录已丢失。", ex); }
            using (input)
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                if (input.Length == 0) throw new InvalidDataException("视频号下载的输出文件为空。");
                var stallLimit = TimeSpan.FromMinutes(2);
                timeout.CancelAfter(stallLimit);
                try
                {
                    long frames = 0;
                    string lastError = null;
                    bool corrupt = false;
                    // Decode the entire video track including its tail. Uppercase V
                    // excludes cover art, and progress extends the stall timeout.
                    int code = await Engine.Run(Engine.FFmpeg(), new[] {
                        "-nostdin", "-v", "error", "-xerror", "-err_detect", "explode", "-nostats", "-progress", "pipe:1",
                        "-protocol_whitelist", "file", "-format_whitelist", "mov,matroska,webm,flv,live_flv,mpegts,mpeg,mpegvideo,m4v,avi,asf",
                        "-i", path, "-map", "0:V:0", "-fps_mode", "passthrough", "-f", "null", "-"
                    }, timeout.Token, line =>
                    {
                        long count;
                        if (line.StartsWith("frame=", StringComparison.Ordinal) &&
                            Int64.TryParse(line.Substring(6), NumberStyles.Integer, CultureInfo.InvariantCulture, out count) && count > frames)
                        {
                            frames = count;
                            timeout.CancelAfter(stallLimit);
                        }
                    }, line =>
                    {
                        lastError = line.Replace(path, "");
                        if (Regex.IsMatch(lastError, "Invalid data found when processing input|moov atom not found|matches no streams|Format not on whitelist|Invalid NAL unit|corrupt (decoded frame|input packet)|Packet corrupt|File ended prematurely",
                            RegexOptions.IgnoreCase)) corrupt = true;
                    });
                    token.ThrowIfCancellationRequested();
                    if (corrupt || code == -1094995529) // FFmpeg AVERROR_INVALIDDATA
                        throw new InvalidDataException("视频号文件格式无效或视频帧损坏。");
                    if (code != 0) throw new IOException("视频号文件校验未完成，重试任务可再次校验此文件。" +
                        (String.IsNullOrWhiteSpace(lastError) ? "" : Environment.NewLine + lastError));
                    if (frames == 0)
                        throw new InvalidDataException("视频号文件中没有可解码的视频帧。");
                }
                catch (OperationCanceledException)
                {
                    token.ThrowIfCancellationRequested();
                    throw new IOException("校验视频号文件超时。重试任务可再次校验此文件。");
                }
            }
            return path;
        }
    }
}
