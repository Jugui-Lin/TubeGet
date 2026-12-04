using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TubeGet
{
    internal sealed class ResResource
    {
        internal string Id, Title, ShareUrl;
        internal long Size;
    }

    internal sealed class ResCatalog
    {
        internal readonly List<ResResource> Items = new List<ResResource>();
        internal readonly Dictionary<string,string> WorkTitles = new Dictionary<string,string>(StringComparer.Ordinal);
        internal bool HasGenericWeChatVideo;
    }

    internal sealed class ResDownload
    {
        internal string Id, ResourceId, State, OutputPath, Error;
        internal double Percent;
        internal bool Resumable;
    }

    internal sealed class ResDownloaderOfflineException : InvalidOperationException
    {
        internal ResDownloaderOfflineException() : base("视频号服务未运行。可在「设置 → 组件 → 视频号组件设置」启动服务，再回到工作台点「重新解析」。") { }
    }

    internal static class ResDownloader
    {
        private const int CommandTimeoutMs = 20000;
        private const int MaxResponse = 8 * 1024 * 1024;
        private static readonly string[] TaskStates = {
            "pending", "resolving", "downloading", "processing", "pausing", "paused",
            "interrupted", "completed", "failed", "cancelled"
        };

        internal static bool IsValidId(string value)
        {
            return value != null && Regex.IsMatch(value, @"\A[A-Za-z0-9_.:\-]{1,200}\z");
        }

        private static bool LocalPath(string value)
        {
            return value != null && Regex.IsMatch(value, @"\A[a-zA-Z]:[\\/]") && value.IndexOf(':', 2) == -1;
        }

        private static string ClientPath(string value)
        {
            if (!LocalPath(value) || !File.Exists(value)) return null;
            string name = Path.GetFileName(value);
            return String.Equals(name, "res-downloader.exe", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(name, "resdctl.exe", StringComparison.OrdinalIgnoreCase) ? Path.GetFullPath(value) : null;
        }

        internal static string BundledExecutable()
        {
            string relative = Path.Combine("res-downloader", "res-downloader.exe");
            string path = Engine.ComponentUpdates.Resolve(relative) ?? Path.Combine(Engine.ComponentDirectory, relative);
            if (!File.Exists(path)) throw new FileNotFoundException("视频号组件缺失。请用 TubeGet 安装包修复安装。", path);
            return path;
        }

        internal static string OpenBundledWindow()
        {
            string path = BundledExecutable();
            var start = new ProcessStartInfo(path) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(path) };
            string ffmpeg = Engine.ComponentUpdates.Resolve(@"ffmpeg\ffmpeg.exe") ??
                Path.Combine(Engine.ComponentDirectory, "ffmpeg", "ffmpeg.exe");
            if (File.Exists(ffmpeg))
                start.EnvironmentVariables["PATH"] = Path.GetDirectoryName(ffmpeg) + Path.PathSeparator + start.EnvironmentVariables["PATH"];
            // The component handles activation of an existing instance. Its own
            // window owns its settings and the lifetime of its download service.
            using (Process.Start(start)) { }
            return path;
        }

        private static IEnumerable<Dictionary<string, object>> Objects(object value)
        {
            IEnumerable items = value as IEnumerable;
            if (items == null || value is string || value is IDictionary) throw BadResponse();
            foreach (object item in items)
            {
                var row = item as Dictionary<string, object>;
                if (row == null) throw BadResponse();
                yield return row;
            }
        }

        private static object Field(Dictionary<string, object> data, string key)
        {
            object value;
            return data != null && data.TryGetValue(key, out value) ? value : null;
        }

        private static string Text(Dictionary<string, object> data, string key)
        {
            return Field(data, key) as string ?? "";
        }

        private static long Number(Dictionary<string, object> data, string key)
        {
            long n;
            return Int64.TryParse(Convert.ToString(Field(data, key), CultureInfo.InvariantCulture), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out n) ? n : 0;
        }

        private static InvalidDataException BadResponse()
        {
            return new InvalidDataException("视频号组件返回的数据格式异常。请关闭组件窗口后从 TubeGet 重新打开。");
        }

        internal static string ShareAddress(string value)
        {
            Uri uri;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri) || uri.Scheme != Uri.UriSchemeHttps ||
                !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Host != "weixin.qq.com" ||
                !Regex.IsMatch(uri.AbsolutePath, @"\A/sph/[A-Za-z0-9_-]{1,200}/?\z")) return null;
            return "https://weixin.qq.com" + uri.AbsolutePath.TrimEnd('/');
        }

        private static void AddResources(IEnumerable<Dictionary<string, object>> rows, ResCatalog catalog, HashSet<string> seen)
        {
            foreach (var row in rows)
            {
                var source = Field(row, "source") as Dictionary<string, object>;
                var lifecycle = Field(row, "lifecycle") as Dictionary<string, object>;
                string availability = Text(lifecycle, "availability");
                var capabilities = Field(row, "capabilities") as IEnumerable;
                string id = Text(row, "id");
                string plugin = Text(source, "pluginId");
                bool video = Text(row, "primaryType") == "video";
                string share = ShareAddress(Text(source, "pageUrl"));
                string caption = Regex.Replace(Text(row, "title"), @"\s+", " ").Trim();
                if (video && plugin == "official.wechat" && share != null && caption.Length > 0 &&
                    caption.IndexOf("://", StringComparison.Ordinal) < 0)
                    catalog.WorkTitles[share] = caption.Substring(0, Math.Min(350, caption.Length));
                if (video && plugin == "builtin.generic-detector")
                {
                    string domain = Text(source, "domain");
                    if (domain.Equals("finder.video.qq.com", StringComparison.OrdinalIgnoreCase) ||
                        domain.Equals("finder.video.qq.com:443", StringComparison.OrdinalIgnoreCase) ||
                        ShareAddress(Text(source, "pageUrl")) != null)
                        catalog.HasGenericWeChatVideo = true;
                }
                if (video && plugin == "official.wechat" &&
                    Text(row, "state") != "partial" && availability != "unavailable" && availability != "pluginMissing" &&
                    availability != "pluginIncompatible" && capabilities != null && capabilities.OfType<string>().Contains("download") &&
                    IsValidId(id) && seen.Add(id))
                {
                    string title = caption;
                    if (title.Length == 0 || title.IndexOf("://", StringComparison.Ordinal) >= 0) title = "微信视频号视频";
                    var tracks = Engine.Rows(row, "tracks");
                    catalog.Items.Add(new ResResource {
                        Id = id, Title = title.Length <= 250 ? title : title.Substring(0, 250),
                        ShareUrl = share,
                        Size = tracks.Select(track => Number(track, "size")).DefaultIfEmpty(0).Max()
                    });
                }
                var children = Field(row, "children");
                if (children != null) AddResources(Objects(children), catalog, seen);
            }
        }

        internal static async Task<List<ResResource>> ListAsync(string exe, CancellationToken token)
        {
            return (await ReadCatalogAsync(exe, token).ConfigureAwait(false)).Items;
        }

        internal static async Task<ResCatalog> ReadCatalogAsync(string exe, CancellationToken token)
        {
            var catalog = new ResCatalog();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            long offset = 0;
            long? initialTotal = null;
            while (true)
            {
                var page = await Command(exe, "resources list --offset " + offset.ToString(CultureInfo.InvariantCulture) +
                    " --limit 32", token).ConfigureAwait(false) as Dictionary<string, object>;
                if (page == null || !page.ContainsKey("nextOffset")) throw BadResponse();
                if (initialTotal == null && page.ContainsKey("total")) initialTotal = Number(page, "total");
                AddResources(Objects(Field(page, "items")), catalog, seen);
                long next = Number(page, "nextOffset");
                if (next == 0) return catalog;
                if (next <= offset || next > Int32.MaxValue) throw BadResponse();
                // New arrivals can continuously grow a busy catalog. Pick them up on the next refresh.
                if (initialTotal.HasValue && next >= initialTotal.Value) return catalog;
                offset = next;
            }
        }

        internal static async Task<ResDownload> CreateAsync(string exe, string resourceId, CancellationToken token)
        {
            ValidateId(resourceId);
            var task = ReadTask(await Command(exe, "downloads create --resource-id=" + resourceId, token).ConfigureAwait(false));
            if (task.ResourceId != resourceId) throw BadResponse();
            return task;
        }

        internal static async Task<ResDownload> GetAsync(string exe, string taskId, CancellationToken token)
        {
            ValidateId(taskId);
            var task = ReadTask(await Command(exe, "downloads get --id=" + taskId, token).ConfigureAwait(false));
            if (task.Id != taskId) throw BadResponse();
            return task;
        }

        internal static async Task<ResDownload> ActionAsync(string exe, string action, string taskId, CancellationToken token)
        {
            ValidateId(taskId);
            if (action != "pause" && action != "resume" && action != "retry") throw new ArgumentException("未知的下载操作。");
            var task = ReadTask(await Command(exe, "downloads " + action + " --id=" + taskId, token).ConfigureAwait(false));
            if (task.Id != taskId) throw BadResponse();
            return task;
        }

        internal static async Task<ResDownload> FindDownloadAsync(string exe, string resourceId, CancellationToken token,
            long submittedAtUtcMs = 0)
        {
            ValidateId(resourceId);
            var rows = Objects(await Command(exe, "downloads list", token).ConfigureAwait(false));
            ResDownload found = null;
            foreach (var row in rows)
            {
                if (Text(row, "resourceId") != resourceId) continue;
                if (submittedAtUtcMs > 0 && Number(row, "createdAt") < submittedAtUtcMs) continue;
                var task = ReadTask(row);
                if (submittedAtUtcMs <= 0 && (task.State == "interrupted" || task.State == "completed" ||
                    task.State == "failed" || task.State == "cancelled")) continue;
                if (found != null) throw new InvalidOperationException("存在多个匹配的 res-downloader 任务，请在其下载中心确认。");
                found = task;
            }
            return found;
        }

        private static void ValidateId(string id)
        {
            if (!IsValidId(id)) throw new ArgumentException("无效的 res-downloader 条目标识。");
        }

        private static ResDownload ReadTask(object value)
        {
            var row = value as Dictionary<string, object>;
            string state = Text(row, "state");
            string id = Text(row, "id"), resourceId = Text(row, "resourceId");
            if (!TaskStates.Contains(state) || !IsValidId(id) || !IsValidId(resourceId)) throw BadResponse();
            long total = Number(row, "total"), done = Number(row, "downloaded");
            return new ResDownload {
                Id = id, ResourceId = resourceId, State = state, Resumable = Object.Equals(Field(row, "resumable"), true),
                Percent = state == "completed" ? 100 : total > 0 ? Math.Min(100, Math.Max(0, 100.0 * done / total)) : 0,
                OutputPath = state == "completed" ? CompletedFile(Text(row, "outputPath"), Text(row, "saveDirectory")) : null,
                Error = state == "failed" ? "res-downloader 下载失败，可在其下载中心查看任务详情。" : null
            };
        }

        private static string CompletedFile(string path, string directory)
        {
            if (!LocalPath(path)) return null;
            try
            {
                string full = Path.GetFullPath(path);
                if (directory.Length != 0 && (!LocalPath(directory) || !full.StartsWith(
                    Path.GetFullPath(directory).TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))) return null;
                return Regex.IsMatch(Path.GetExtension(full), @"\A\.(mp4|mkv|mov|m4v|webm|flv|ts|m2ts|avi|mpeg|mpg|3gp|wmv)\z",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ? full : null;
            }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (PathTooLongException) { return null; }
        }

        // Never return the raw response or CLI diagnostics to the UI: records can include signed URLs and headers.
        private static Task<object> Command(string exe, string arguments, CancellationToken token)
        {
            string path = ClientPath(exe);
            if (path == null) throw new FileNotFoundException("视频号组件不可用。请用 TubeGet 安装包修复安装。");
            return Task.Run<object>(() =>
            {
                token.ThrowIfCancellationRequested();
                var start = new ProcessStartInfo(path, "cli " + arguments + " --json") {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(path),
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
                };
                using (var process = Process.Start(start))
                {
                    var elapsed = Stopwatch.StartNew();
                    Action stop = () => {
                        try { if (!process.HasExited) process.Kill(); }
                        catch (InvalidOperationException) { }
                        catch (Win32Exception) { }
                    };
                    using (token.Register(stop))
                    {
                        var output = ReadLimited(process.StandardOutput, MaxResponse, stop);
                        var errors = ReadLimited(process.StandardError, 16384, stop);
                        try
                        {
                            if (!Task.WaitAll(new Task[] { output, errors }, CommandTimeoutMs, token) ||
                                !process.WaitForExit(Math.Max(0, CommandTimeoutMs - (int)elapsed.ElapsedMilliseconds)))
                                throw new TimeoutException("res-downloader 响应超时，请在其下载中心确认任务状态。");
                            token.ThrowIfCancellationRequested();
                            if (process.ExitCode == 3) throw new ResDownloaderOfflineException();
                            if (process.ExitCode == 2) throw new InvalidOperationException("视频号组件版本不兼容。请用 TubeGet 安装包修复安装。");
                            if (process.ExitCode != 0) throw CommandError(errors.Result);
                            Dictionary<string, object> response;
                            try { response = Engine.Json().DeserializeObject(output.Result) as Dictionary<string, object>; }
                            catch (ArgumentException) { throw BadResponse(); }
                            catch (InvalidOperationException) { throw BadResponse(); }
                            if (Number(response, "code") != 1 || response == null || !response.ContainsKey("data")) throw BadResponse();
                            return response["data"];
                        }
                        catch (AggregateException)
                        {
                            token.ThrowIfCancellationRequested();
                            throw new InvalidDataException("无法读取 res-downloader 的响应，数据可能过大。");
                        }
                        finally { stop(); }
                    }
                }
            }, token);
        }

        private static InvalidOperationException CommandError(string diagnostic)
        {
            Dictionary<string, object> error = null;
            try { error = Engine.Json().DeserializeObject(diagnostic) as Dictionary<string, object>; }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            string message = Text(error, "message");
            if (Text(error, "errorCode") == "not_found" || message == "download task not found")
                return new InvalidOperationException("res-downloader 中找不到该下载任务，请检查其下载中心。");
            if (message == "resource not found")
                return new InvalidOperationException("res-downloader 中找不到该作品，请刷新视频号资源列表。");
            if (message == "save directory is empty")
                return new InvalidOperationException("请先在 res-downloader 中选择下载目录。");
            return new InvalidOperationException("res-downloader 未能完成操作，请查看其下载中心。");
        }

        private static async Task<string> ReadLimited(StreamReader reader, int limit, Action stop)
        {
            var buffer = new char[4096];
            var text = new StringBuilder();
            int count;
            while ((count = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) != 0)
            {
                if (text.Length > limit - count)
                {
                    stop();
                    throw new InvalidDataException();
                }
                text.Append(buffer, 0, count);
            }
            return text.ToString();
        }
    }
}
