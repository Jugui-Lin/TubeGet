using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TubeGet
{
    internal static class PublicStoryboards
    {
        // Request only the public storyboard format, so media streams and signed video URLs
        // are neither fetched nor stored while comparing potential editions.
        private const string Fields = "%(.{id,duration,protocol,rows,columns,width,height,fps,fragments})j";
        private const int MaxSheetBytes = 3 * 1024 * 1024;

        internal static async Task<bool> MatchesAsync(PublicVideoCandidate candidate, double originalSeconds,
            IDictionary<double, string> frames, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (candidate == null || frames == null || frames.Count < 4 || frames.Count > 16 ||
                !(originalSeconds > 0) || Double.IsInfinity(originalSeconds) ||
                frames.Any(f => !(f.Key >= 0 && f.Key < originalSeconds) || !File.Exists(f.Value))) return false;
            string page = PublicVideoSearch.CanonicalVideoUrl(candidate.Url);
            const string watch = "https://www.youtube.com/watch?v=";
            if (page == null) return false;
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                limit.CancelAfter(TimeSpan.FromSeconds(35));
                try
                {
                    if (page.StartsWith("https://www.bilibili.com/video/", StringComparison.Ordinal))
                        return await CompareBilibiliAsync(new Uri(page), originalSeconds, frames, limit.Token).ConfigureAwait(false);
                    if (!page.StartsWith(watch, StringComparison.Ordinal)) return false;
                    string id = page.Substring(watch.Length);
                    string metadata = await Engine.Capture(Engine.Downloader(), new[] {
                        "--ignore-config", "--no-plugin-dirs", "--no-playlist", "--skip-download", "--no-warnings",
                        "--socket-timeout", "8", "--retries", "0", "--extractor-retries", "0",
                        "-f", "sb0", "--print", Fields, "--", page
                    }, limit.Token).ConfigureAwait(false);
                    if (metadata.Length > 2 * 1024 * 1024) return false;
                    var data = Engine.Json().Deserialize<Dictionary<string, object>>(metadata);
                    if (data == null || Engine.Value(data, "protocol") != "mhtml" || Engine.Value(data, "id") != id) return false;
                    return await CompareAsync(data, id, originalSeconds, frames, limit.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    token.ThrowIfCancellationRequested();
                    if (limit.IsCancellationRequested || ex is WebException || ex is IOException || ex is InvalidDataException ||
                        ex is InvalidOperationException || ex is ArgumentException ||
                        ex is System.Runtime.InteropServices.ExternalException) return false;
                    throw;
                }
            }
        }

        private static double Number(Dictionary<string, object> data, string key)
        {
            double value;
            return Double.TryParse(Engine.Value(data, key), NumberStyles.Float,
                CultureInfo.InvariantCulture, out value) && !Double.IsInfinity(value) ? value : 0;
        }

        private static async Task<bool> CompareAsync(Dictionary<string, object> data, string id, double originalSeconds,
            IDictionary<double, string> referenceFrames, CancellationToken token)
        {
            double duration = Number(data, "duration");
            int width = (int)Number(data, "width"), height = (int)Number(data, "height");
            int rows = (int)Number(data, "rows"), columns = (int)Number(data, "columns");
            if (!ValidDuration(originalSeconds, duration) || !ValidGrid(width, height, columns, rows)) return false;
            var fragments = Engine.Rows(data, "fragments").ToArray();
            int perSheet = rows * columns;
            // yt-dlp reports an average frame rate (frame count / rounded video duration).
            // The public watch page gives the actual storyboard interval, including its partial final sheet.
            double interval = await ReadIntervalAsync(id, width, height, columns, rows, token).ConfigureAwait(false);
            if (!(interval >= 0.033 && interval <= 60)) return false;
            var indices = referenceFrames.Keys.Select(t => (int)Math.Round(t / interval)).Distinct().ToArray();
            if (indices.Length != referenceFrames.Count || indices.Any(i => i / perSheet >= fragments.Length)) return false;
            return await CompareTilesAsync(width, height, columns, rows, indices.ToDictionary(i => i, i => i * interval),
                i => TrustedSheet(Engine.Value(fragments[i], "url"), id), originalSeconds, duration,
                referenceFrames, token).ConfigureAwait(false);
        }

        private static bool ValidDuration(double original, double candidate)
        {
            return candidate > 0 && candidate <= 86400 && Math.Abs(original - candidate) <= Math.Min(1, original * 0.02);
        }

        private static bool ValidGrid(int width, int height, int columns, int rows)
        {
            return width >= 64 && height >= 36 && width <= 1024 && height <= 1024 &&
                rows >= 1 && rows <= 16 && columns >= 1 && columns <= 16 && width * columns <= 4096 && height * rows <= 4096;
        }

        private static Uri TrustedSheet(string address, string youtubeId)
        {
            if (address == null) return null;
            Uri uri;
            if (address.StartsWith("//", StringComparison.Ordinal)) address = "https:" + address;
            if (!Uri.TryCreate(address, UriKind.Absolute, out uri) || uri.Scheme != Uri.UriSchemeHttps ||
                !uri.IsDefaultPort || uri.UserInfo.Length != 0) return null;
            if (youtubeId != null)
                return uri.Host == "i.ytimg.com" && uri.AbsolutePath.StartsWith("/sb/" + youtubeId + "/", StringComparison.Ordinal) ? uri : null;
            return (uri.Host == "i0.hdslb.com" || uri.Host == "i1.hdslb.com" || uri.Host == "i2.hdslb.com") &&
                uri.AbsolutePath.StartsWith("/bfs/videoshot/", StringComparison.Ordinal) ? uri : null;
        }

        private static async Task<bool> CompareTilesAsync(int width, int height, int columns, int rows,
            Dictionary<int, double> times, Func<int, Uri> sheetUri, double originalSeconds, double duration,
            IDictionary<double, string> referenceFrames, CancellationToken token)
        {
            int perSheet = rows * columns;
            var tiles = new Dictionary<double, string>();
            try
            {
                foreach (var group in times.Keys.GroupBy(i => i / perSheet))
                {
                    token.ThrowIfCancellationRequested();
                    var uri = sheetUri(group.Key);
                    if (uri == null) return false;
                    using (var sheet = await ReadSheetAsync(uri, token).ConfigureAwait(false))
                    {
                        if (sheet.Width > width * columns || sheet.Height > height * rows ||
                            sheet.Width % width != 0 || sheet.Height % height != 0) return false;
                        foreach (int index in group)
                        {
                            var rect = new Rectangle(index % columns * width, (index % perSheet) / columns * height, width, height);
                            if (rect.Right > sheet.Width || rect.Bottom > sheet.Height) return false;
                            string path = Path.Combine(Path.GetTempPath(), "TubeGet-storyboard-" + Guid.NewGuid().ToString("N") + ".png");
                            tiles.Add(times[index], path);
                            using (var tile = sheet.Clone(rect, PixelFormat.Format24bppRgb)) tile.Save(path, ImageFormat.Png);
                        }
                    }
                }
                token.ThrowIfCancellationRequested();
                return EditionMatcher.MatchFrames(originalSeconds, referenceFrames, duration, tiles);
            }
            finally { foreach (string path in tiles.Values) Engine.TryDelete(path); }
        }

        private static async Task<bool> CompareBilibiliAsync(Uri page, double originalSeconds,
            IDictionary<double, string> referenceFrames, CancellationToken token)
        {
            string requested = page.Segments.Last();
            bool bv = requested.StartsWith("BV", StringComparison.Ordinal);
            string identifier = bv ? "bvid=" + requested : "aid=" + requested.Substring(2);
            var data = await BilibiliDataAsync("web-interface/view?" + identifier, token).ConfigureAwait(false);
            if (data == null || (bv ? Engine.Value(data, "bvid") != requested :
                Engine.Value(data, "aid") != requested.Substring(2))) return false;
            int part = 1;
            if (page.Query.Length > 0 && !Int32.TryParse(page.Query.Substring(3), out part)) return false;
            var episode = Engine.Rows(data, "pages").FirstOrDefault(p => Number(p, "page") == part);
            if (episode == null) return false;
            double duration = Number(episode, "duration");
            string cid = Engine.Value(episode, "cid");
            if (!ValidDuration(originalSeconds, duration) || !Regex.IsMatch(cid, @"\A[1-9][0-9]{0,19}\z")) return false;

            var preview = await BilibiliDataAsync("player/videoshot?" + identifier + "&cid=" + cid + "&index=1", token).ConfigureAwait(false);
            if (preview == null) return false;
            int cols = (int)Number(preview, "img_x_len"), rows = (int)Number(preview, "img_y_len");
            int width = (int)Number(preview, "img_x_size"), height = (int)Number(preview, "img_y_size");
            if (!ValidGrid(width, height, cols, rows)) return false;
            object images, index;
            if (!preview.TryGetValue("image", out images) || !(images is IList) ||
                !preview.TryGetValue("index", out index) || !(index is IList)) return false;
            var urls = ((IList)images).Cast<object>().Select(s => s as string).ToArray();
            var timestamps = new List<double>();
            foreach (object value in (IList)index)
            {
                double t;
                if (!Double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out t) || !(t >= 0 && t <= duration) ||
                    timestamps.Count > 0 && t < timestamps[timestamps.Count - 1]) return false;
                timestamps.Add(t);
            }
            // Legacy videoshot indices may start with a zero header followed by the first frame at zero.
            if (timestamps.Count > 1 && timestamps[0] == 0 && timestamps[1] == 0) timestamps.RemoveAt(0);
            if (timestamps.Count < 4 || urls.Length == 0 || timestamps.Count > (long)urls.Length * cols * rows) return false;
            var chosen = new Dictionary<int, double>();
            foreach (double time in referenceFrames.Keys)
            {
                int tile = Enumerable.Range(0, timestamps.Count).OrderBy(i => Math.Abs(timestamps[i] - time)).First();
                if (Math.Abs(timestamps[tile] - time) > Math.Min(1, originalSeconds * 0.015) ||
                    chosen.ContainsValue(timestamps[tile])) return false;
                chosen.Add(tile, timestamps[tile]);
            }
            return await CompareTilesAsync(width, height, cols, rows, chosen, i => TrustedSheet(urls[i], null),
                originalSeconds, duration, referenceFrames, token).ConfigureAwait(false);
        }

        private static async Task<Dictionary<string, object>> BilibiliDataAsync(string endpoint, CancellationToken token)
        {
            string text = await ReadPublicTextAsync("https://api.bilibili.com/x/" + endpoint, "application/json",
                1024 * 1024, token).ConfigureAwait(false);
            if (text == null) return null;
            var result = Engine.Json().Deserialize<Dictionary<string, object>>(text);
            object data;
            return result != null && Engine.Value(result, "code") == "0" && result.TryGetValue("data", out data) ?
                data as Dictionary<string, object> : null;
        }

        private static async Task<string> ReadPublicTextAsync(string url, string mime, int maxChars, CancellationToken token)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.AllowAutoRedirect = false;
            request.Timeout = request.ReadWriteTimeout = 8000;
            using (token.Register(request.Abort))
            using (var response = (HttpWebResponse)await request.GetResponseAsync().ConfigureAwait(false))
            using (var reader = new StreamReader(response.GetResponseStream()))
            {
                if (response.StatusCode != HttpStatusCode.OK || !response.ContentType.Split(';')[0].Trim().Equals(mime, StringComparison.OrdinalIgnoreCase))
                    return null;
                var text = new StringBuilder();
                var buffer = new char[8192];
                int read;
                while ((read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                {
                    if (text.Length + read > maxChars) return null;
                    text.Append(buffer, 0, read);
                }
                return text.ToString();
            }
        }

        private static async Task<double> ReadIntervalAsync(string id, int width, int height,
            int columns, int rows, CancellationToken token)
        {
            string html = await ReadPublicTextAsync("https://www.youtube.com/watch?v=" + id, "text/html",
                4 * 1024 * 1024, token).ConfigureAwait(false);
            if (html == null) return 0;
            var match = Regex.Match(html, @"""playerStoryboardSpecRenderer""\s*:\s*\{\s*""spec""\s*:\s*(""[^""]{1,32768}"")");
            if (!match.Success) return 0;
            string[] levels = Engine.Json().Deserialize<string>(match.Groups[1].Value).Split('|');
            if (TrustedSheet(levels[0], id) == null) return 0;
            foreach (string level in levels.Skip(1))
            {
                string[] cells = level.Split('#');
                int w, h, c, r, milliseconds;
                if (cells.Length >= 6 && Int32.TryParse(cells[0], out w) && w == width &&
                    Int32.TryParse(cells[1], out h) && h == height && Int32.TryParse(cells[3], out c) && c == columns &&
                    Int32.TryParse(cells[4], out r) && r == rows && Int32.TryParse(cells[5], out milliseconds))
                    return milliseconds / 1000.0;
            }
            return 0;
        }

        private static async Task<Bitmap> ReadSheetAsync(Uri uri, CancellationToken token)
        {
            var request = (HttpWebRequest)WebRequest.Create(uri);
            request.AllowAutoRedirect = false;
            request.Timeout = request.ReadWriteTimeout = 8000;
            string stem = Path.Combine(Path.GetTempPath(), "TubeGet-sheet-" + Guid.NewGuid().ToString("N"));
            string file = stem + ".image", png = stem + ".png";
            try
            {
                string demuxer;
                using (token.Register(request.Abort))
                using (var response = (HttpWebResponse)await request.GetResponseAsync().ConfigureAwait(false))
                using (var input = response.GetResponseStream())
                using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    string mime = response.ContentType.Split(';')[0].Trim().ToLowerInvariant();
                    demuxer = mime == "image/jpeg" ? "jpeg_pipe" : mime == "image/webp" ? "webp_pipe" : null;
                    if (response.StatusCode != HttpStatusCode.OK || response.ContentLength > MaxSheetBytes || demuxer == null)
                        throw new InvalidDataException("公开预览图格式无效。");
                    var buffer = new byte[16384];
                    int read;
                    while ((read = await input.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) > 0)
                    {
                        if (output.Length + read > MaxSheetBytes) throw new InvalidDataException("公开预览图过大。");
                        await output.WriteAsync(buffer, 0, read, token).ConfigureAwait(false);
                    }
                }
                // A .jpg preview URL can serve WebP; GDI+ does not support that codec on .NET Framework.
                await Engine.Capture(Engine.FFmpeg(), new[] {
                    "-nostdin", "-v", "error", "-threads", "1", "-max_pixels", "16777216",
                    "-protocol_whitelist", "file", "-f", demuxer, "-i", file,
                    "-frames:v", "1", "-update", "1", png
                }, token).ConfigureAwait(false);
                using (var decoded = new Bitmap(png)) return new Bitmap(decoded);
            }
            finally { Engine.TryDelete(file); Engine.TryDelete(png); }
        }
    }
}
