using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace TubeGet
{
    internal sealed partial class MainForm
    {
        private string EditionReferenceShare()
        {
            if (String.IsNullOrWhiteSpace(links.Text))
                return resultMode == WeChatWorks ? ResDownloader.ShareAddress(weChatResultShare) : null;
            var input = Urls(links.Text).Distinct().Take(2).ToArray();
            return input.Length == 1 ? ResDownloader.ShareAddress(input[0]) : null;
        }

        private static bool EditionTime(string text, out double seconds)
        {
            return Double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out seconds) &&
                !Double.IsInfinity(seconds) && !Double.IsNaN(seconds) && seconds >= 0;
        }

        private static bool EditionFileTime(string path, out double seconds)
        {
            seconds = 0;
            var match = Regex.Match(Path.GetFileNameWithoutExtension(path),
                @"(?:^|[^0-9])([0-9]{1,3})-([0-5][0-9](?:\.[0-9]{1,3})?)$");
            if (!match.Success) return false;
            seconds = Int32.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) * 60 +
                Double.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            return true;
        }

        private async void EditEditionReference()
        {
            string share = EditionReferenceShare();
            if (share == null) return;
            try
            {
                var prior = WeChatEditionStore.Load(share);
                using (var dlg = Dialog("视频号原片参照", 730, 482, new FirstPaintWindow()))
                using (var cancel = new CancellationTokenSource())
                {
                    var info = new PreferenceCard("作品信息");
                    var evidence = new PreferenceCard("画面参照");
                    var title = info.Text("微信作品标题", prior == null ? "" : prior.Title);
                    var creator = info.Text("发布者", prior == null ? "" : prior.Creator);
                    var candidate = info.Text("已知候选视频链接（可选）", prior == null ? "" : prior.CandidateUrl);
                    var status = new Label { Text = share, ForeColor = Material.Muted,
                        TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
                    info.Row(status, 68);

                    var video = new TextBox();
                    var chooseVideo = ButtonOf("选择", 60, () =>
                    {
                        using (var picker = new OpenFileDialog { Title = "选择微信原片",
                            Filter = "视频文件|*.mp4;*.mov;*.mkv;*.webm;*.m4v;*.avi|所有文件|*.*" })
                            if (picker.ShowDialog(dlg) == DialogResult.OK) video.Text = picker.FileName;
                    }, "从本地原片提取参照画面");
                    evidence.Add("原片视频文件（自动提取画面）", video, chooseVideo);
                    int previousFrameCount = prior == null || prior.Frames == null ? 0 : prior.Frames.Count;
                    string help = "也可选 4 至 16 张原片截图，覆盖开头、中段和结尾，例如进度 10%、35%、65%、90%。";
                    if (previousFrameCount > 0) help = "已保存 " + previousFrameCount + " 张原片参照。新导入的一组将替换现有画面。";
                    evidence.Row(new Label { Text = help, ForeColor = Material.Muted,
                        TextAlign = ContentAlignment.MiddleLeft }, 38);
                    var duration = evidence.Text("原片总时长（秒）", prior != null && prior.Duration > 0 ?
                        prior.Duration.ToString("0.###", CultureInfo.InvariantCulture) : "");
                    var timestamp = new TextBox();
                    var frames = new SortedDictionary<double, string>();
                    var list = new ListBox { BackColor = Material.Container, ForeColor = Material.Ink,
                        BorderStyle = BorderStyle.FixedSingle, IntegralHeight = false, HorizontalScrollbar = true };
                    Action refresh = () =>
                    {
                        list.Items.Clear();
                        foreach (var pair in frames)
                            list.Items.Add(pair.Key.ToString("0.###", CultureInfo.InvariantCulture) + " 秒    " + Path.GetFileName(pair.Value));
                    };
                    var chooseFrames = ButtonOf("选图", 60, () =>
                    {
                        using (var picker = new OpenFileDialog { Title = "选择原片画面", Multiselect = true,
                            Filter = "图片文件|*.png;*.jpg;*.jpeg;*.bmp" })
                        {
                            if (picker.ShowDialog(dlg) != DialogResult.OK) return;
                            var selected = new SortedDictionary<double, string>();
                            foreach (string path in picker.FileNames)
                            {
                                double t;
                                bool typed = picker.FileNames.Length == 1 && !String.IsNullOrWhiteSpace(timestamp.Text);
                                if (!(typed ? EditionTime(timestamp.Text.Trim(), out t) : EditionFileTime(path, out t)))
                                {
                                    status.Text = "单张可先填写截图秒数。批量选择时，文件名请以分-秒结尾，例如 01-24.png。";
                                    return;
                                }
                                if (selected.ContainsKey(t))
                                {
                                    status.Text = "多张图片使用了同一时间点，请核对文件名。";
                                    return;
                                }
                                selected[t] = path;
                            }
                            foreach (var pair in selected) frames[pair.Key] = pair.Value;
                            timestamp.Clear();
                            refresh();
                            status.Text = "已选 " + frames.Count + " 张原片画面。";
                        }
                    }, "可多选文件名以分-秒结尾的原片截图");
                    evidence.Add("截图时间（秒），或文件名如 01-24.png", timestamp, chooseFrames);
                    evidence.Row(list, 77);
                    evidence.Row(ButtonOf("移除所选截图", 98, () =>
                    {
                        if (list.SelectedIndex < 0) return;
                        frames.Remove(frames.Keys.ElementAt(list.SelectedIndex));
                        refresh();
                    }, null, null, ButtonStyle.Quiet), 30);

                    bool saving = false;
                    dlg.FormClosing += (s, e) =>
                    {
                        if (!saving) return;
                        e.Cancel = true;
                        cancel.Cancel();
                    };
                    var footer = Footer();
                    var save = ButtonOf("保存并重试", 112, async () =>
                    {
                        if (saving) return;
                        string sourceFile = video.Text.Trim();
                        string url = candidate.Text.Trim();
                        if (sourceFile.Length > 0 && frames.Count > 0)
                        {
                            status.Text = "原片视频和带时间点的截图任选一种。";
                            return;
                        }
                        if (url.Length > 0 && PublicVideoSearch.CanonicalVideoUrl(url) == null)
                        {
                            status.Text = "候选地址应为 YouTube 或哔哩哔哩的单个视频链接。";
                            return;
                        }
                        double seconds = 0;
                        if (duration.Text.Trim().Length > 0 && !EditionTime(duration.Text.Trim(), out seconds))
                        {
                            status.Text = "请用秒填写总时长，可填写小数。";
                            return;
                        }
                        if (frames.Count > 0 && (frames.Count < 4 || seconds <= frames.Keys.Last()))
                        {
                            status.Text = "请提供至少 4 个不同时间点的画面，并填写大于最后一个时间点的原片总时长。";
                            return;
                        }
                        saving = true;
                        info.View.Enabled = evidence.View.Enabled = false;
                        status.Text = "正在保存原片参照…";
                        try
                        {
                            await WeChatEditionStore.UpdateAsync(share, title.Text.Trim(), creator.Text.Trim(), url, seconds,
                                frames.Count == 0 ? null : frames, sourceFile.Length > 0 ? sourceFile : null, cancel.Token);
                            saving = false;
                            dlg.DialogResult = DialogResult.OK;
                        }
                        catch (OperationCanceledException) { saving = false; dlg.DialogResult = DialogResult.Cancel; }
                        catch (Exception ex) { status.Text = ex.Message; }
                        finally { saving = false; info.View.Enabled = evidence.View.Enabled = true; }
                    }, null, null, ButtonStyle.Filled);
                    footer.Controls.Add(save);
                    footer.Controls.Add(CloseButton(dlg));
                    dlg.AcceptButton = save;
                    dlg.Controls.Add(PreferencePage(info, evidence));
                    dlg.Controls.Add(footer);
                    if (ShowAppDialog(dlg, this) != DialogResult.OK) return;
                }
                if (!IsDisposed && !quitting && SameWeChatWork(share, EditionReferenceShare()))
                    await AnalyzeWeChatInComposer(share);
            }
            catch (Exception ex)
            {
                if (!IsDisposed && !quitting) { choiceStatus.Text = ex.Message; RecordRunLog("原片参照 · " + ex.Message); }
            }
        }
    }
}
