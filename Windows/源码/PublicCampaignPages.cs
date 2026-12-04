using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TubeGet
{
    internal static class PublicCampaignPages
    {
        private const int MaxBody = 512 * 1024, MaxHeaders = 16 * 1024;
        private static readonly Regex Words = new Regex(@"[a-zA-Z][a-zA-Z0-9]{2,39}", RegexOptions.CultureInvariant);
        private static readonly HashSet<string> GenericWords = new HashSet<string>(
            "www com net org official website brand product products home launch video film movie trailer review watch download shop store online campaign channel press best robot robotic mower kickstarter youtube facebook instagram google link bio demo features the for with and".Split(' '),
            StringComparer.OrdinalIgnoreCase);

        internal static async Task<List<string>> DiscoverAsync(string title, string description,
            IEnumerable<string> publicDescriptions, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string input = (title ?? "") + " " + (description ?? "");
            var names = new HashSet<string>(Words.Matches(input.Substring(0, Math.Min(input.Length, 4096)))
                .Cast<Match>().Select(m => m.Value).Where(w => !GenericWords.Contains(w)), StringComparer.OrdinalIgnoreCase);
            var results = new List<string>();
            if (names.Count < 2 || publicDescriptions == null) return results;
            var pages = new HashSet<string>(StringComparer.Ordinal);
            foreach (string snippet in publicDescriptions.Take(32))
            {
                if (String.IsNullOrEmpty(snippet)) continue;
                string text = WebUtility.HtmlDecode(snippet.Substring(0, Math.Min(snippet.Length, 8192)));
                foreach (Match link in Regex.Matches(text, @"https://[^\s<>""'（）()\[\]]{1,2048}", RegexOptions.IgnoreCase))
                {
                    Uri uri;
                    string candidate = link.Value.TrimEnd('.', ',', '。', '，', '!', '！', '、', ';');
                    if (!Uri.TryCreate(candidate, UriKind.Absolute, out uri) || !IsProductPage(uri, names) ||
                        !pages.Add(uri.AbsoluteUri)) continue;
                    using (var limit = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        limit.CancelAfter(TimeSpan.FromSeconds(6));
                        try
                        {
                            string html = await ReadPage(uri, limit.Token).ConfigureAwait(false);
                            foreach (string url in EmbeddedVideos(html))
                            {
                                if (!results.Contains(url)) results.Add(url);
                                if (results.Count == 4) return results;
                            }
                        }
                        catch (Exception ex)
                        {
                            token.ThrowIfCancellationRequested();
                            if (!limit.IsCancellationRequested && !(ex is IOException || ex is SocketException || ex is AuthenticationException ||
                                  ex is OperationCanceledException || ex is ObjectDisposedException)) throw;
                        }
                    }
                    if (pages.Count >= 3 || results.Count >= 4) return results;
                }
            }
            return results;
        }

        private static bool IsProductPage(Uri uri, HashSet<string> names)
        {
            if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.HostNameType != UriHostNameType.Dns ||
                uri.AbsolutePath.Length > 512 || uri.IdnHost.EndsWith(".", StringComparison.Ordinal)) return false;
            string[] labels = uri.IdnHost.Split('.');
            if (labels.Length < 2) return false;
            int site = labels.Length - 2;
            if (labels[site].Length <= 3 && labels[site + 1].Length == 2 && site > 0) site--;
            var brand = new HashSet<string>(labels[site].Split('-').Where(names.Contains), StringComparer.OrdinalIgnoreCase);
            return brand.Count != 0 && Words.Matches(uri.AbsolutePath).Cast<Match>()
                .Any(m => names.Contains(m.Value) && !brand.Contains(m.Value));
        }

        private static bool PublicIPv4(IPAddress ip)
        {
            if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
            byte[] b = ip.GetAddressBytes();
            return !(b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224 ||
                b[0] == 100 && b[1] >= 64 && b[1] <= 127 ||
                b[0] == 169 && b[1] == 254 || b[0] == 172 && b[1] >= 16 && b[1] <= 31 ||
                b[0] == 192 && (b[1] == 0 || b[1] == 168 || b[1] == 88 && b[2] == 99) ||
                b[0] == 198 && (b[1] == 18 || b[1] == 19 || b[1] == 51 && b[2] == 100) ||
                b[0] == 203 && b[1] == 0 && b[2] == 113);
        }

        private static async Task<string> ReadPage(Uri uri, CancellationToken token)
        {
            var lookup = Dns.GetHostAddressesAsync(uri.IdnHost);
            if (await Task.WhenAny(lookup, Task.Delay(Timeout.Infinite, token)).ConfigureAwait(false) != lookup)
                throw new OperationCanceledException(token);
            var addresses = (await lookup.ConfigureAwait(false)).Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToArray();
            if (addresses.Length == 0 || !addresses.All(PublicIPv4)) return "";
            token.ThrowIfCancellationRequested();
            // Connect to the vetted address, not to the DNS name a second time. SslStream
            // still verifies the certificate chain and original hostname using system trust.
            using (var client = new TcpClient(AddressFamily.InterNetwork))
            using (token.Register(client.Close))
            {
                await client.ConnectAsync(addresses[0], 443).ConfigureAwait(false);
                using (var tls = new SslStream(client.GetStream()))
                {
                    await tls.AuthenticateAsClientAsync(uri.IdnHost, null, SslProtocols.Tls12, false).ConfigureAwait(false);
                    byte[] request = Encoding.ASCII.GetBytes("GET " + uri.PathAndQuery + " HTTP/1.1\r\nHost: " +
                        uri.IdnHost + "\r\nUser-Agent: TubeGet\r\nAccept: text/html\r\nAccept-Encoding: identity\r\nConnection: close\r\n\r\n");
                    await tls.WriteAsync(request, 0, request.Length, token).ConfigureAwait(false);
                    using (var response = new MemoryStream())
                    {
                        byte[] buffer = new byte[16384];
                        int read;
                        while ((read = await tls.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) > 0)
                        {
                            if (response.Length + read > MaxBody + 2 * MaxHeaders) return "";
                            response.Write(buffer, 0, read);
                        }
                        return HtmlBody(response.ToArray());
                    }
                }
            }
        }

        private static string HtmlBody(byte[] raw)
        {
            string prefix = Encoding.ASCII.GetString(raw, 0, Math.Min(raw.Length, MaxHeaders));
            int end = prefix.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end < 0) return "";
            string[] headers = prefix.Substring(0, end).Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (!Regex.IsMatch(headers[0], @"^HTTP/1\.[01] 200(?: |$)") ||
                !headers.Any(h => Regex.IsMatch(h, @"^Content-Type:\s*text/html(?:\s*;|\s*$)", RegexOptions.IgnoreCase)) ||
                headers.Any(h => h.StartsWith("Content-Encoding:", StringComparison.OrdinalIgnoreCase) &&
                    !h.Substring(17).Trim().Equals("identity", StringComparison.OrdinalIgnoreCase))) return "";
            int at = end + 4;
            var transfer = headers.FirstOrDefault(h => h.StartsWith("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase));
            if (transfer == null)
                return raw.Length - at > MaxBody ? "" : Encoding.UTF8.GetString(raw, at, raw.Length - at);
            if (!transfer.Substring(18).Trim().Equals("chunked", StringComparison.OrdinalIgnoreCase)) return "";
            using (var decoded = new MemoryStream())
            {
                while (at < raw.Length)
                {
                    int lf = Array.IndexOf(raw, (byte)'\n', at, Math.Min(128, raw.Length - at));
                    if (lf <= at || raw[lf - 1] != '\r') return "";
                    int count;
                    string size = Encoding.ASCII.GetString(raw, at, lf - at - 1).Split(';')[0];
                    if (!Int32.TryParse(size, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out count) ||
                        count < 0 || count > MaxBody - decoded.Length) return "";
                    if (count == 0) return Encoding.UTF8.GetString(decoded.ToArray());
                    at = lf + 1;
                    if (raw.Length - at < count + 2 || raw[at + count] != '\r' || raw[at + count + 1] != '\n') return "";
                    decoded.Write(raw, at, count);
                    at += count + 2;
                }
                return "";
            }
        }

        private static IEnumerable<string> EmbeddedVideos(string html)
        {
            foreach (Match tag in Regex.Matches(html, @"<iframe\b[^>]{1,4096}>", RegexOptions.IgnoreCase))
            {
                var attr = Regex.Match(tag.Value, @"\ssrc\s*=\s*[""'](?<url>[^""']{1,1024})[""']", RegexOptions.IgnoreCase);
                Uri uri;
                if (!attr.Success || !Uri.TryCreate(WebUtility.HtmlDecode(attr.Groups["url"].Value), UriKind.Absolute, out uri) ||
                    uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                    !(uri.IdnHost == "www.youtube.com" || uri.IdnHost == "youtube.com" ||
                      uri.IdnHost == "www.youtube-nocookie.com" || uri.IdnHost == "youtube-nocookie.com")) continue;
                var id = Regex.Match(uri.AbsolutePath, @"^/embed/([A-Za-z0-9_-]{11})/?$");
                if (id.Success) yield return "https://www.youtube.com/watch?v=" + id.Groups[1].Value;
            }
        }
    }
}
