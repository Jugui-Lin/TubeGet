using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace TubeGet
{
    internal sealed partial class ComponentUpdater
    {
        private const long ResBinaryLimit = 160L * 1024 * 1024;
        private const string ResExe = "res-downloader.exe";
        private const string ResReceipt = "installed.sha256";

        private sealed class ResVersion : IComparable<ResVersion>
        {
            internal string Label;
            internal Version Core;
            internal int Stage, Number;

            internal static ResVersion Parse(string value)
            {
                var m = Regex.Match(value ?? "", @"\Av?(4\.(?:0|[1-9][0-9]{0,7})\.(?:0|[1-9][0-9]{0,7}))(?:-(alpha|beta|rc)\.(0|[1-9][0-9]{0,7}))?\z");
                if (!m.Success) return null;
                return new ResVersion {
                    Label = value.TrimStart('v'), Core = new Version(m.Groups[1].Value),
                    Stage = Array.IndexOf(new[] { "alpha", "beta", "rc", "" }, m.Groups[2].Value),
                    Number = m.Groups[3].Success ? Int32.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) : 0
                };
            }

            internal bool Stable { get { return Stage == 3; } }
            public int CompareTo(ResVersion other)
            {
                int core = Core.CompareTo(other.Core);
                if (core != 0) return core;
                int stage = Stage.CompareTo(other.Stage);
                return stage == 0 ? Number.CompareTo(other.Number) : stage;
            }
        }

        private static Asset ResAsset(Release release, ResVersion version)
        {
            string name = "res-downloader_" + version.Label + "_win_amd64.exe";
            var assets = (release.assets ?? new Asset[0]).Where(a => a != null && a.name == name).Take(2).ToArray();
            if (assets.Length != 1 || assets[0].size <= 0 || assets[0].size > MaxAssetSize)
                throw new InvalidDataException("发布中缺少唯一且有效的标准 Windows x64 视频号组件。");
            if (!Regex.IsMatch(assets[0].digest ?? "", @"\Asha256:[0-9a-fA-F]{64}\z"))
                throw new InvalidDataException("视频号组件发布缺少有效的 SHA-256 摘要。");
            return assets[0];
        }

        internal static Release SelectResRelease(IEnumerable<Release> releases, string current)
        {
            var installed = ResVersion.Parse(current);
            if (installed == null) throw new InvalidDataException("无法识别当前视频号组件版本。");
            var best = releases.Where(r => r != null && !r.draft)
                .Select(r => new { Release = r, Version = ResVersion.Parse(r.tag_name) })
                .Where(x => x.Version != null && x.Version.Stable != x.Release.prerelease &&
                    x.Version.CompareTo(installed) > 0 && (!installed.Stable || x.Version.Stable))
                .OrderByDescending(x => x.Version.Stable).ThenByDescending(x => x.Version).FirstOrDefault();
            if (best == null) return null;
            ResAsset(best.Release, best.Version);
            return best.Release;
        }

        private static Release FetchResRelease(IWebProxy proxy, string current)
        {
            var releases = new List<Release>();
            const int pageSize = 25;
            for (int page = 1; page <= 100; page++)
            {
                var uri = new Uri("https://api.github.com/repos/" + ResComponent.Repository + "/releases?per_page=" +
                    pageSize + "&page=" + page.ToString(CultureInfo.InvariantCulture));
                using (var response = Request(uri, proxy, true))
                using (var input = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                {
                    string json = ReadBounded(input, 4 * 1024 * 1024, false);
                    var rows = Engine.Json().Deserialize<Release[]>(json);
                    if (rows == null) throw new InvalidDataException("GitHub 发布列表格式无效。");
                    releases.AddRange(rows);
                    if ((response.Headers["Link"] ?? "").IndexOf("rel=\"next\"", StringComparison.OrdinalIgnoreCase) < 0)
                        return SelectResRelease(releases, current);
                }
            }
            throw new InvalidDataException("GitHub 发布列表超出查询范围。");
        }

        private static string ResHash(string file)
        {
            using (var sha = SHA256.Create())
            using (var stream = File.OpenRead(file))
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        private static bool ValidResInstall(string directory, string version)
        {
            string receipt = Path.Combine(directory, ResReceipt), exe = Path.Combine(directory, ResExe);
            try
            {
                var metadata = new FileInfo(receipt);
                var binary = new FileInfo(exe);
                if (!metadata.Exists || metadata.Length > 256 || !binary.Exists || binary.Length <= 0 ||
                    binary.Length > ResBinaryLimit) return false;
                string[] lines = File.ReadAllLines(receipt, Encoding.ASCII);
                return lines.Length == 2 && lines[0] == version && Regex.IsMatch(lines[1], @"\A[0-9a-f]{64}\z") &&
                    ResHash(exe) == lines[1];
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private string FindResInstall(out string version)
        {
            version = BundledResVersion;
            string directory = Path.Combine(root, ResComponent.Key);
            if (!Directory.Exists(directory)) return null;
            try
            {
                var bundled = ResVersion.Parse(BundledResVersion);
                var candidates = Directory.EnumerateDirectories(directory)
                    .Select(path => new { Path = path, Version = ResVersion.Parse(Path.GetFileName(path).Split('~')[0]) })
                    .Where(x => x.Version != null && x.Version.CompareTo(bundled) > 0)
                    .OrderByDescending(x => x.Version.Stable).ThenByDescending(x => x.Version);
                foreach (var item in candidates)
                {
                    if (!ValidResInstall(item.Path, item.Version.Label)) continue;
                    version = item.Version.Label;
                    return Path.Combine(item.Path, ResExe);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return null;
        }

        private void InstallRes(Release release, IWebProxy proxy)
        {
            if (SelectResRelease(new[] { release }, InstalledDisplayVersion(ResComponent)) == null) return;
            var version = ResVersion.Parse(release.tag_name);
            Asset asset = ResAsset(release, version);
            string directory = Path.Combine(root, ResComponent.Key);
            string staging = Path.Combine(directory, "pending-" + Guid.NewGuid().ToString("N"));
            string archive = Path.Combine(staging, "release.nsis");
            Directory.CreateDirectory(staging);
            try
            {
                var uri = new Uri("https://github.com/" + ResComponent.Repository + "/releases/download/" +
                    Uri.EscapeDataString(release.tag_name) + "/" + Uri.EscapeDataString(asset.name));
                using (var response = Request(uri, proxy, false))
                using (var input = response.GetResponseStream())
                using (var output = File.Create(archive)) CopyAsset(input, output, asset.size);
                VerifyDigest(archive, asset.digest);
                PrepareResPayload(archive, staging, version.Label);
                File.Delete(archive);
                string target = Path.Combine(directory, version.Label);
                if (ValidResInstall(target, version.Label)) return;
                // Leave damaged or locked installs untouched. Jobs pin their current executable.
                if (Directory.Exists(target)) target += "~" + Guid.NewGuid().ToString("N");
                try { Directory.Move(staging, target); }
                catch (IOException) { if (!ValidResInstall(target, version.Label)) throw; }
            }
            finally
            {
                try { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        // The verified release asset is an NSIS installer. Extract only the named file to
        // stdout; archive paths and installer scripts never choose destinations or execute.
        internal static void PrepareResPayload(string archive, string staging, string version)
        {
            var expected = ResVersion.Parse(version);
            if (expected == null) throw new InvalidDataException("视频号组件目标版本无效。");
            string extractor = Path.Combine(Engine.ComponentDirectory, "7zip", "7z.exe");
            if (!File.Exists(extractor) || !File.Exists(Path.Combine(Path.GetDirectoryName(extractor), "7z.dll")))
                throw new InvalidDataException("内置解包组件缺失，请使用 TubeGet 安装包修复安装。");
            string binary = Path.Combine(staging, ResExe);
            RunComponentTool(extractor, "x -tNSIS -so -bd -bb0 -spd -- \"" + Path.GetFullPath(archive) + "\" " + ResExe, p =>
            {
                p.StandardInput.Close();
                var buffer = new byte[65536];
                using (var output = new FileStream(binary, FileMode.CreateNew, FileAccess.Write))
                {
                    int n;
                    var stdout = p.StandardOutput.BaseStream;
                    while ((n = stdout.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        if (output.Length + n > ResBinaryLimit) throw new InvalidDataException("视频号组件解包文件过大。");
                        output.Write(buffer, 0, n);
                    }
                }
            });
            VerifyExecutable(binary);
            RunComponentTool(binary, "cli --help", p =>
            {
                p.StandardInput.Close();
                string help = ReadBounded(p.StandardOutput, 64 * 1024, false);
                if (!help.Contains("resources list") || !help.Contains("downloads create") || !help.Contains("downloads get"))
                    throw new InvalidDataException("视频号组件缺少下载命令接口。");
            });
            // Beta and RC builds use the same numeric PE version. The stdio initialize
            // reply exposes the actual release label, including the prerelease number.
            RunComponentTool(binary, "mcp --stdio --session-file TubeGet-version-check.no-session", p =>
            {
                p.StandardInput.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-03-26\",\"capabilities\":{},\"clientInfo\":{\"name\":\"TubeGet\",\"version\":\"1\"}}}");
                p.StandardInput.Flush();
                string line = ReadBounded(p.StandardOutput, 64 * 1024, true);
                p.StandardInput.Close();
                var reply = Engine.Json().Deserialize<Dictionary<string, object>>(line);
                object value;
                var result = reply != null && reply.TryGetValue("result", out value) ? value as Dictionary<string, object> : null;
                var info = result != null && result.TryGetValue("serverInfo", out value) ? value as Dictionary<string, object> : null;
                var actual = info == null ? null : ResVersion.Parse(Engine.Value(info, "version"));
                if (info == null || Engine.Value(info, "name") != "res-downloader" || actual == null || actual.Label != expected.Label)
                    throw new InvalidDataException("视频号组件实际版本与发布版本不一致。");
            });
            File.WriteAllLines(Path.Combine(staging, ResReceipt), new[] { expected.Label, ResHash(binary) }, Encoding.ASCII);
        }

        private static string ReadBounded(StreamReader input, int limit, bool oneLine)
        {
            var result = new StringBuilder();
            var buffer = new char[4096];
            int n;
            while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                int end = oneLine ? Array.IndexOf(buffer, '\n', 0, n) : -1;
                int length = end < 0 ? n : end;
                if (result.Length + length > limit) throw new InvalidDataException("发布信息或组件响应过大。");
                result.Append(buffer, 0, length);
                if (end >= 0) break;
            }
            return result.ToString();
        }

        private static void RunComponentTool(string executable, string arguments, Action<Process> action)
        {
            var start = new ProcessStartInfo(executable, arguments) {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(executable),
                RedirectStandardInput = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8
            };
            using (var process = Process.Start(start))
            {
                var io = Task.Run(() => { action(process); process.WaitForExit(); });
                try
                {
                    if (!io.Wait(TimeSpan.FromSeconds(40))) throw new InvalidDataException("视频号组件解包或验证超时。");
                    if (process.ExitCode != 0) throw new InvalidDataException("视频号组件解包或验证失败。");
                }
                catch (AggregateException ex)
                {
                    throw ex.GetBaseException() as InvalidDataException ?? new InvalidDataException("视频号组件验证失败。", ex.GetBaseException());
                }
                finally
                {
                    try { if (!process.HasExited) process.Kill(); }
                    catch (InvalidOperationException) { }
                    try { io.Wait(2000); } catch (AggregateException) { }
                }
            }
        }
    }
}
