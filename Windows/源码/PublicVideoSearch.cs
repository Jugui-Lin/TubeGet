using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TubeGet
{
    internal sealed class PublicVideoCandidate
    {
        internal string Url, Title, Uploader, Description;
        internal double DurationSeconds;
    }

    internal static class PublicVideoSearch
    {
        private const string MetadataFields = "%(.{id,webpage_url,url,title,uploader,channel,duration,description})j";

        internal static async Task<List<PublicVideoCandidate>> FindAsync(string originalTitle,
            string originalDescription, string originalCreator, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string title = SearchText(originalTitle);
            string description = SearchText(originalDescription);
            string firstPhrase = Regex.Split(title.Length == 0 ? description : title, @"[。？！!?\r\n]")[0].Trim();
            if (firstPhrase.Length > 80) firstPhrase = firstPhrase.Substring(0, 80).Trim();

            // Product/film names in a Chinese caption are often better cross-language search terms.
            string words = String.Join(" ", Regex.Matches(title + " " + description,
                @"\b[A-Za-z][A-Za-z0-9-]{1,35}\b", RegexOptions.ECMAScript)
                .Cast<Match>().Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase).Take(5));
            bool useLatinWords = Regex.IsMatch(title + description, @"[\u3400-\u9fff]") && words.Contains(" ");
            string creator = SearchText(originalCreator);
            if (firstPhrase.Length > 0 && firstPhrase.Length < 12 && creator.Length > 0 && creator.Length <= 40)
                firstPhrase += " " + creator;

            var searches = new List<string>();
            if (firstPhrase.Length >= 3)
            {
                searches.Add("ytsearch12:" + (useLatinWords ? words : firstPhrase));
                searches.Add("bilisearch6:" + firstPhrase);
            }
            // A publisher can also include its public video page in the original caption.
            foreach (Match m in Regex.Matches((originalDescription ?? ""), @"https?://[^\s<>""'\u3000-\u303f\u3400-\u9fff\uff00-\uffef]+",
                RegexOptions.IgnoreCase))
            {
                string page = CanonicalVideoUrl(m.Value.TrimEnd('.', ',', ')', ']'));
                if (page != null && !searches.Contains(page)) searches.Insert(0, page);
                if (searches.Count >= 4) break;
            }
            if (searches.Count == 0) return new List<PublicVideoCandidate>();

            var calls = searches.Select(query => ReadAsync(query, token)).ToArray();
            try { await Task.WhenAll(calls).ConfigureAwait(false); }
            catch
            {
                token.ThrowIfCancellationRequested();
                if (calls.All(call => call.Status != TaskStatus.RanToCompletion)) throw;
            }
            token.ThrowIfCancellationRequested();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var found = calls.Where(call => call.Status == TaskStatus.RanToCompletion)
                .SelectMany(call => call.Result).Where(item => seen.Add(item.Url)).ToList();
            var embedded = await PublicCampaignPages.DiscoverAsync(title, description,
                found.Select(item => item.Description), token).ConfigureAwait(false);
            foreach (string link in embedded.Where(seen.Add).Take(3))
            {
                token.ThrowIfCancellationRequested();
                try { found.InsertRange(0, await ReadAsync(link, token).ConfigureAwait(false)); }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { found.Add(new PublicVideoCandidate { Url = link, Title = "品牌页面中的作品" }); }
            }
            return found;
        }

        private static string SearchText(string value)
        {
            if (String.IsNullOrEmpty(value)) return "";
            // Never put source addresses, their query parameters, or hashtags in a search query.
            string text = Regex.Replace(value, @"https?://\S+|[#＃]\S+", " ", RegexOptions.IgnoreCase);
            return Regex.Replace(text, @"\s+", " ").Trim();
        }

        internal static string CanonicalVideoUrl(string value)
        {
            Uri uri;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri) || uri.Scheme != Uri.UriSchemeHttps ||
                !uri.IsDefaultPort || uri.UserInfo.Length != 0) return null;
            string host = uri.IdnHost.ToLowerInvariant();
            if (host == "www.bilibili.com" || host == "bilibili.com" || host == "m.bilibili.com")
            {
                var page = Regex.Match(uri.AbsolutePath, @"^/video/(BV[0-9A-Za-z]{10}|av[0-9]{1,20})/?$");
                if (!page.Success) return null;
                // A multipart Bilibili work can contain different videos for each p= value.
                var part = Regex.Match(uri.Query, @"(?:[?&])p=([1-9][0-9]{0,5})(?:&|$)");
                return "https://www.bilibili.com/video/" + page.Groups[1].Value +
                    (part.Success && part.Groups[1].Value != "1" ? "?p=" + part.Groups[1].Value : "");
            }
            string id;
            if (host == "youtu.be") id = uri.AbsolutePath.Trim('/');
            else if (host == "www.youtube.com" || host == "youtube.com" || host == "m.youtube.com")
            {
                if (uri.AbsolutePath == "/watch")
                    id = Regex.Match(uri.Query, @"(?:[?&])v=([A-Za-z0-9_-]{11})(?:&|$)").Groups[1].Value;
                else
                    id = Regex.Match(uri.AbsolutePath, @"^/(?:shorts|embed)/([A-Za-z0-9_-]{11})/?$").Groups[1].Value;
            }
            else return null;
            return Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{11}\z") ? "https://www.youtube.com/watch?v=" + id : null;
        }

        private static async Task<List<PublicVideoCandidate>> ReadAsync(string target, CancellationToken token)
        {
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                limit.CancelAfter(TimeSpan.FromSeconds(25));
                var args = new[] { "--ignore-config", "--no-plugin-dirs", "--flat-playlist", "--no-playlist",
                    "--skip-download", "--no-warnings", "--socket-timeout", "8", "--retries", "1",
                    "--extractor-retries", "1", "--playlist-end", "12", "--print", MetadataFields, "--", target };
                string output;
                try { output = await Engine.Capture(Engine.Downloader(), args, limit.Token).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    token.ThrowIfCancellationRequested();
                    throw new TimeoutException("搜索公开候选视频超时。");
                }
                var results = new List<PublicVideoCandidate>();
                using (var lines = new StringReader(output))
                {
                    string line;
                    while ((line = lines.ReadLine()) != null && results.Count < 12)
                    {
                        if (String.IsNullOrWhiteSpace(line)) continue;
                        var row = Engine.Json().Deserialize<Dictionary<string, object>>(line);
                        string url = CanonicalVideoUrl(Engine.Value(row, "webpage_url")) ??
                                     CanonicalVideoUrl(Engine.Value(row, "url"));
                        string title = Engine.Value(row, "title");
                        if (url == null || String.IsNullOrWhiteSpace(title)) continue;
                        double duration;
                        Double.TryParse(Engine.Value(row, "duration"), NumberStyles.Float,
                            CultureInfo.InvariantCulture, out duration);
                        string uploader = Engine.Value(row, "channel");
                        results.Add(new PublicVideoCandidate {
                            Url = url, Title = title, DurationSeconds = duration, Description = Engine.Value(row, "description"),
                            Uploader = uploader.Length > 0 ? uploader : Engine.Value(row, "uploader")
                        });
                    }
                }
                return results;
            }
        }
    }
}
