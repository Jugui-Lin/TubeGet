using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TubeGet
{
    internal sealed partial class MainForm
    {
        private static string ShareCaption(string input)
        {
            return Regex.Replace(Regex.Replace(input ?? "", @"https?://\S+", " "), @"\s+", " ").Trim();
        }

        private async Task<PublicVideoCandidate> FindVerifiedEdition(string share, CancellationToken token, Action<string> statusText)
        {
            var info = WeChatEditionStore.Load(share);
            string title = info.Title;
            // Cross-posts sometimes include the original share identifier in their description.
            // Send only its public /sph/ identifier, never redirect parameters or session data.
            bool titleUnknown = String.IsNullOrWhiteSpace(title);
            if (titleUnknown) title = new Uri(share).AbsolutePath.Substring("/sph/".Length);
            statusText("正在 YouTube、哔哩哔哩查找同一作品…");
            var knownUrl = PublicVideoSearch.CanonicalVideoUrl(info.CandidateUrl);
            List<PublicVideoCandidate> candidates;
            try { candidates = await PublicVideoSearch.FindAsync(title, info.CandidateUrl, info.Creator, token); }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            {
                if (knownUrl == null) throw;
                candidates = new List<PublicVideoCandidate>();
            }
            if (knownUrl != null && !candidates.Any(c => c.Url == knownUrl))
                candidates.Insert(0, new PublicVideoCandidate { Url = knownUrl, Title = title });
            token.ThrowIfCancellationRequested();
            if (candidates.Count == 0)
            {
                statusText(titleUnknown ? "按分享编号未找到作品。可在「原片参照」补充微信标题再查找。" :
                    "公开平台未返回与作品信息相关的候选。");
                return null;
            }
            foreach (var item in candidates.Take(3))
                RecordRunLog("待核对候选 · " + item.Title + " · " + item.DurationSeconds.ToString("0.#") + " 秒 · " + item.Url);
            if (info.Frames.Count < 4 || info.Duration <= 0)
            {
                statusText("找到 " + candidates.Count + " 个候选，缺少微信原片的时长和时间点画面，未加入下载队列。");
                return null;
            }
            var comparable = candidates.Where(c => c.DurationSeconds <= 0 ||
                Math.Abs(c.DurationSeconds - info.Duration) <= 1.0).ToList();
            for (int i = 0; i < comparable.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var candidate = comparable[i];
                statusText("正在核对同版画面（" + (i + 1) + "/" + comparable.Count + "）");
                if (await PublicStoryboards.MatchesAsync(candidate, info.Duration, info.Frames, token))
                    return candidate;
            }
            statusText("已检索 " + candidates.Count + " 个候选，未能确认时长和多处画面一致。");
            return null;
        }

        private bool AlreadyHaveEdition(string share)
        {
            return jobs.Any(job => SameWeChatWork(job.OriginalWeChatShare, share) &&
                (job.State != "已完成" || File.Exists(job.File)));
        }

        private bool OriginalPendingOrAvailable(string share)
        {
            return jobs.Any(j => IsWeChatTask(j) && SameWeChatWork(j.Source, share) &&
                (j.ResSubmittedAt > 0 || j.State != "失败" && (j.State != "已完成" || File.Exists(j.File))));
        }

        private async Task FindAlternateForComposer(string share, CancellationTokenSource request)
        {
            Action<string> show = message => {
                if (analysis != request || request.IsCancellationRequested || IsDisposed || quitting) return;
                choiceStatus.Text = emptyResults.Text = message;
                RecordRunLog("视频号同版查找 · " + message);
            };
            var candidate = await FindVerifiedEdition(share, request.Token, show);
            if (candidate == null || analysis != request || IsDisposed || quitting) return;
            request.Token.ThrowIfCancellationRequested();
            if (AlreadyHaveEdition(share) || OriginalPendingOrAvailable(share)) { show("这条作品已在下载任务中"); return; }
            var target = destination.Text.Trim();
            if (!Path.IsPathRooted(target)) throw new ArgumentException("请输入完整的下载目录。");
            jobs.Add(new MediaTask {
                Source = candidate.Url, OriginalWeChatShare = share, Title = candidate.Title ?? candidate.Url,
                Kind = "视频", Folder = target, State = options.AutoStart ? "等待中" : "已暂停"
            });
            show("时长和多处画面一致，已加入队列 · " + new Uri(candidate.Url).Host);
            Changed(); Schedule();
        }

        private async Task<string[]> DownloadOriginalOrEdition(MediaTask job, Options snapshot, CancellationToken token,
            Action<double,double,string> progress)
        {
            string share = ResDownloader.ShareAddress(job.Source);
            Exception failure = null;
            string[] original = null;
            try { original = await DownloadWeChatResource(job, token, progress); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                // A lost acknowledgement can leave a real upstream transfer running.
                if (share == null || job.ResSubmittedAt != 0 || !(ex is WeChatTransferFailedException ||
                    String.IsNullOrEmpty(job.ResTaskId) && (ex is InvalidDataException || ex is ResDownloaderOfflineException ||
                    ex is FileNotFoundException))) throw;
                failure = ex;
            }
            if (original != null)
            {
                if (share != null && job.HasComponentShare)
                {
                    try
                    {
                        var info = WeChatEditionStore.Load(share);
                        if (info.Frames.Count == 0)
                            await WeChatEditionStore.UpdateAsync(share, info.Title ?? job.Title, info.Creator,
                                info.CandidateUrl, 0, null, original[0], token);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception e) { RecordRunLog("未能缓存原片参照 · " + e.Message, task: job); }
                }
                return original;
            }
            token.ThrowIfCancellationRequested();
            RecordRunLog("视频号原片下载失败 · " + failure.Message, task: job);
            var result = await FindVerifiedEdition(share, token, message => {
                progress(0, 0, message); RecordRunLog("视频号同版查找 · " + message, task: job);
            });
            token.ThrowIfCancellationRequested();
            if (result == null) throw new IOException("原片下载失败，未找到可核实的同版来源。", failure);
            if (AlreadyHaveEdition(share)) throw new IOException("同版作品已在队列中。");
            job.OriginalWeChatShare = share;
            job.Source = result.Url;
            job.Title = result.Title ?? job.Title;
            job.ResResourceId = job.ResTaskId = null;
            job.HasComponentShare = false;
            job.Folder = Path.IsPathRooted(job.Folder ?? "") ? job.Folder : snapshot.Downloads;
            if (!smokeTest) Persist();
            RecordRunLog("时长和多处画面一致，改用 " + new Uri(result.Url).Host, task: job);
            return await DownloadVerifiedEdition(job, snapshot, token, progress);
        }

        private async Task<string[]> DownloadVerifiedEdition(MediaTask job, Options snapshot, CancellationToken token,
            Action<double,double,string> progress)
        {
            if (PublicVideoSearch.CanonicalVideoUrl(job.Source) != job.Source)
                throw new InvalidDataException("同版视频来源地址无效。");
            var info = WeChatEditionStore.Load(job.OriginalWeChatShare);
            if (info.Frames.Count < 4 || info.Duration <= 0) throw new InvalidDataException("此作品的原片参照已缺失。");
            progress(0, 0, "正在复核所选版本");
            if (!await PublicStoryboards.MatchesAsync(new PublicVideoCandidate { Url = job.Source }, info.Duration, info.Frames, token))
                throw new InvalidDataException("当前无法从公开预览核实所选版本。");
            string output = Path.GetFullPath(job.Folder);
            string stage = Path.Combine(output, ".tubeget-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            try
            {
                var transfer = Engine.Json().Deserialize<MediaTask>(Engine.Json().Serialize(job));
                transfer.Folder = stage;
                snapshot.Cookies = snapshot.CookieBrowser = snapshot.Referer = null;
                var files = await Engine.Download(snapshot, transfer, token, progress, title => job.Title = title,
                    diagnostics: RunDiagnostics(null, job));
                var video = files.FirstOrDefault(file => String.Equals(Path.GetDirectoryName(Path.GetFullPath(file)),
                    stage, StringComparison.OrdinalIgnoreCase));
                if (video == null) throw new InvalidDataException("本次下载没有产生可校验的视频。");
                progress(99, 0, "正在核对下载文件");
                if (!await EditionMatcher.MatchesAsync(video, info.Duration, info.Frames, token))
                    throw new InvalidDataException("下载文件与微信原片参照不一致。");
                await CheckWeChatVideo(video, token);
                token.ThrowIfCancellationRequested();
                // Publish the video last. Roll back sidecars if any move fails.
                var moves = new Dictionary<string,string>();
                try
                {
                    foreach (string source in Directory.GetFiles(stage).OrderBy(p => p == video ? 1 : 0))
                    {
                        string dest = Path.Combine(output, Path.GetFileName(source));
                        for (int n = 2; File.Exists(dest); n++)
                            dest = Path.Combine(output, Path.GetFileNameWithoutExtension(source) + " (" + n + ")" + Path.GetExtension(source));
                        File.Move(source, dest);
                        moves.Add(source, dest);
                    }
                }
                catch
                {
                    foreach (var move in moves) File.Move(move.Value, move.Key);
                    throw;
                }
                return new[] { moves[video] };
            }
            finally
            {
                if (Directory.Exists(stage)) Directory.Delete(stage, true);
            }
        }
    }
}
