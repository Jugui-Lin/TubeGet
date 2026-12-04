using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace TubeGet
{
    internal sealed class WeChatEditionInfo
    {
        public string Title { get; set; }
        public string Creator { get; set; }
        public string CandidateUrl { get; set; }
        public string FrameSet { get; set; }
        public double Duration { get; set; }
        [ScriptIgnore] public IDictionary<double,string> Frames { get; set; }
    }

    internal static class WeChatEditionStore
    {
        private static readonly object Gate = new object();

        private static string DirectoryFor(string share)
        {
            string original = ResDownloader.ShareAddress(share);
            if (original == null) throw new ArgumentException("请提供微信内复制的作品分享链接。");
            using (var sha = SHA256.Create())
            {
                string key = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(original))).Replace("-", "");
                return Path.Combine(Engine.Data, "wechat-editions", key);
            }
        }

        internal static WeChatEditionInfo Load(string share)
        {
            var dir = DirectoryFor(share);
            lock (Gate)
            {
                var info = Engine.ReadWithBackup(Path.Combine(dir, "reference.json"), new WeChatEditionInfo());
                info.Frames = new SortedDictionary<double,string>();
                Guid set;
                if (!Guid.TryParseExact(info.FrameSet, "N", out set)) return info;
                var frameDir = Path.Combine(dir, set.ToString("N"));
                if (!Directory.Exists(frameDir)) return info;
                foreach (var path in Directory.GetFiles(frameDir, "frame-*.jpg").Take(17))
                {
                    long ms;
                    if (Int64.TryParse(Path.GetFileNameWithoutExtension(path).Substring(6), out ms))
                        info.Frames[ms / 1000d] = path;
                }
                return info;
            }
        }

        internal static void RememberTitle(string share, string title)
        {
            if (String.IsNullOrWhiteSpace(title) || title == "微信视频号视频") return;
            lock (Gate)
            {
                var current = Load(share);
                if (!String.IsNullOrWhiteSpace(current.Title)) return;
                current.Title = title.Trim().Substring(0, Math.Min(350, title.Trim().Length));
                Save(DirectoryFor(share), current);
            }
        }

        private static void Save(string dir, WeChatEditionInfo info)
        {
            Directory.CreateDirectory(dir);
            var to = Path.Combine(dir, "reference.json");
            var temp = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllText(temp, Engine.Json().Serialize(info), new UTF8Encoding(false));
                if (File.Exists(to)) File.Replace(temp, to, to + ".bak");
                else File.Move(temp, to);
            }
            finally { Engine.TryDelete(temp); }
        }

        internal static async Task UpdateAsync(string share, string title, string creator, string candidateUrl,
            double duration, IDictionary<double,string> pictures, string originalVideo, CancellationToken token)
        {
            var dir = DirectoryFor(share);
            string url = PublicVideoSearch.CanonicalVideoUrl(candidateUrl);
            if (!String.IsNullOrWhiteSpace(candidateUrl) && url == null)
                throw new ArgumentException("候选链接须为公开的 YouTube 或哔哩哔哩作品页。");
            string set = null, staging = null;
            try
            {
                if (!String.IsNullOrEmpty(originalVideo) || pictures != null && pictures.Count > 0)
                {
                    set = Guid.NewGuid().ToString("N");
                    staging = Path.Combine(dir, set);
                    Directory.CreateDirectory(staging);
                    if (!String.IsNullOrEmpty(originalVideo))
                    {
                        await EditionMatcher.CaptureReferenceAsync(originalVideo, staging, token).ConfigureAwait(false);
                        duration = Double.Parse(File.ReadAllText(Path.Combine(staging, "duration.txt")), CultureInfo.InvariantCulture);
                    }
                    else
                    {
                        if (duration <= 0 || Double.IsNaN(duration) || Double.IsInfinity(duration) || pictures.Count < 4 || pictures.Count > 16)
                            throw new ArgumentException("请输入原片时长并选择 4 至 16 张带时间点的原片画面。");
                        foreach (var pair in pictures)
                        {
                            token.ThrowIfCancellationRequested();
                            if (!(pair.Key >= 0 && pair.Key < duration)) throw new ArgumentException("截图时间超出了原片时长。");
                            string name = "frame-" + ((long)Math.Round(pair.Key * 1000)).ToString(CultureInfo.InvariantCulture) + ".jpg";
                            using (var picture = System.Drawing.Image.FromFile(pair.Value))
                                picture.Save(Path.Combine(staging, name), System.Drawing.Imaging.ImageFormat.Jpeg);
                        }
                    }
                }
                lock (Gate)
                {
                    token.ThrowIfCancellationRequested();
                    var info = Load(share);
                    info.Title = (title ?? "").Trim();
                    info.Creator = (creator ?? "").Trim();
                    info.CandidateUrl = url;
                    if (set != null) { info.Duration = duration; info.FrameSet = set; }
                    Save(dir, info);
                    staging = null;
                }
            }
            finally
            {
                if (staging != null && Directory.Exists(staging)) Directory.Delete(staging, true);
            }
        }
    }
}
