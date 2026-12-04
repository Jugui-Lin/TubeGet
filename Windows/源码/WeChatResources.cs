using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace TubeGet
{
    internal sealed partial class MainForm
    {
        private string weChatResultShare;

        // The preview landing page shares the same path across works. Only an
        // /sph/ link identifies a work by path.
        internal static bool SameWeChatWork(string first, string second)
        {
            string expected = ResDownloader.ShareAddress(first);
            return expected != null && expected == ResDownloader.ShareAddress(second);
        }

        internal static List<ResResource> ExactWeChatMatches(string shareUrl, IEnumerable<ResResource> items)
        {
            return items.Where(item => SameWeChatWork(shareUrl, item.ShareUrl)).ToList();
        }

        private async Task AnalyzeWeChatInComposer(string shareUrl)
        {
            ResetComposerResult();
            ConfigureComposerResult(WeChatWorks);
            weChatResultShare = shareUrl;
            var request = new CancellationTokenSource();
            analysis = request;
            SetAnalysisButtonState(true);
            UpdateComposerSelection();
            emptyResults.Text = "正在读取视频号作品…";
            choiceStatus.Text = "正在匹配视频号作品…";
            string share = ResDownloader.ShareAddress(shareUrl);
            try
            {
                if (share != null)
                {
                    var text = links.Text;
                    if (Urls(text).Count() == 1 && SameWeChatWork(share, Urls(text).First()))
                        WeChatEditionStore.RememberTitle(share, ShareCaption(text));
                }
                if (!await TryOriginalWeChatWork(shareUrl, share, request) && share != null &&
                    analysis == request && !request.IsCancellationRequested && !IsDisposed && !quitting)
                    await FindAlternateForComposer(share, request);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (analysis == request && !request.IsCancellationRequested && !IsDisposed && !quitting)
                {
                    choiceStatus.Text = emptyResults.Text = ex.Message;
                    RecordRunLog("视频号同版查找 · " + ex.Message);
                }
            }
            finally
            {
                if (analysis == request)
                {
                    analysis = null;
                    if (!IsDisposed && !quitting)
                    {
                        SetAnalysisButtonState(false);
                        UpdateComposerSelection();
                    }
                }
                request.Dispose();
            }
        }

        private async Task<bool> TryOriginalWeChatWork(string shareUrl, string share, CancellationTokenSource request)
        {
            var elapsed = Stopwatch.StartNew();
            try
            {
                string exe = ResDownloader.BundledExecutable();
                while (analysis == request && !IsDisposed && !quitting)
                {
                    if (share != null && (AlreadyHaveEdition(share) || OriginalPendingOrAvailable(share)))
                    {
                        emptyResults.Text = choiceStatus.Text = "这条作品已在 TubeGet 的任务列表中";
                        return true;
                    }

                    var catalog = await ResDownloader.ReadCatalogAsync(exe, request.Token);
                    if (analysis != request || IsDisposed || quitting) return true;
                    string title;
                    if (share != null && catalog.WorkTitles.TryGetValue(share, out title))
                        WeChatEditionStore.RememberTitle(share, title);
                    var matches = ExactWeChatMatches(shareUrl, catalog.Items);
                    if (matches.Count == 1)
                    {
                        var work = matches[0];
                        if (jobs.Any(j => j.ResResourceId == work.Id && j.State == "失败" && j.ResSubmittedAt == 0))
                            return false;
                        int added = HasQueuedWeChatShare(shareUrl) ? 0 : QueueWeChatResource(work, false);
                        emptyResults.Text = work.Title;
                        ReportQueued(added);
                        RecordRunLog(added == 0 ? "视频号作品已在任务列表中" : "视频号作品已匹配并加入下载队列");
                        return true;
                    }

                    var visible = shareUrl == null ? catalog.Items : matches;
                    if (visible.Count > 0)
                    {
                        ShowWeChatChoices(visible);
                        choiceStatus.Text = shareUrl == null ? "选择作品后可加入下载队列" :
                            "此分享链接对应多个下载条目，请选择";
                        return true;
                    }

                    emptyResults.Text = shareUrl != null && catalog.Items.Count > 0 ?
                        "已识别的作品中还没有与这条分享链接匹配的条目" : catalog.HasGenericWeChatVideo ?
                        "已检测到媒体，但视频号组件还没有识别出可下载的作品" :
                        "暂未找到可下载的视频号作品";
                    if (elapsed.Elapsed >= TimeSpan.FromMinutes(1))
                    {
                        choiceStatus.Text = "视频号组件未找到可下载的原作品";
                        return false;
                    }
                    choiceStatus.Text = "正在自动刷新作品列表…";
                    await Task.Delay(TimeSpan.FromSeconds(5), request.Token);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                if (analysis == request && !IsDisposed && !quitting)
                {
                    emptyResults.Text = ex.Message;
                    choiceStatus.Text = ex is ResDownloaderOfflineException ? "视频号服务未运行" : "无法读取视频号作品";
                    RecordRunLog("视频号匹配 · " + ex.Message);
                }
            }
            return false;
        }

        private void ShowWeChatChoices(List<ResResource> items)
        {
            choices.BeginUpdate();
            updatingRows = true;
            try
            {
                foreach (var item in items)
                    choices.Items.Add(new ListViewItem(new[] {
                        item.Title, "微信视频号", item.Size > 0 ? SizeText(item.Size) : "未知"
                    }) { Tag = item, ToolTipText = item.Title });
            }
            finally { updatingRows = false; choices.EndUpdate(); }
            UpdateComposerSelection();
        }
    }
}
