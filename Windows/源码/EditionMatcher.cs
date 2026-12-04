using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TubeGet
{
    internal static class EditionMatcher
    {
        // The caller supplies cropped pictures from the original player's timeline.
        // A cover or repeated publisher logo is not evidence of the edit.
        private const int Width = 32, Height = 20;
        private const string Containers = "mov,matroska,webm,avi,mpegts,flv,mpeg";

        private static bool FinitePositive(double value)
        {
            return value > 0 && !Double.IsInfinity(value);
        }

        private static bool DurationsMatch(double original, double candidate)
        {
            return FinitePositive(original) && FinitePositive(candidate) &&
                Math.Abs(original - candidate) <= Math.Min(1.0, original * 0.02);
        }

        private static bool HasCoverage(double duration, IEnumerable<double> times)
        {
            var positions = times.Select(t => t / duration).OrderBy(t => t).ToArray();
            return positions.Length >= 4 && positions.All(p => p >= 0 && p < 1) &&
                positions[0] <= 0.20 && positions[positions.Length - 1] >= 0.80 &&
                positions.Zip(positions.Skip(1), (a, b) => b - a).All(gap => gap <= 0.40);
        }

        private sealed class Picture
        {
            internal readonly double Aspect;
            internal readonly int[] Pixels = new int[Width * Height * 3];
            internal readonly double Contrast;

            internal Picture(string path)
            {
                using (var image = new Bitmap(path))
                using (var reduced = new Bitmap(Width, Height))
                {
                    Aspect = (double)image.Width / image.Height;
                    using (var graphics = Graphics.FromImage(reduced))
                    {
                        graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
                        graphics.PixelOffsetMode = PixelOffsetMode.Half;
                        graphics.DrawImage(image, new Rectangle(0, 0, Width, Height));
                    }
                    double sum = 0, squares = 0;
                    for (int y = 0; y < Height; y++)
                    for (int x = 0; x < Width; x++)
                    {
                        var color = reduced.GetPixel(x, y);
                        int index = (y * Width + x) * 3;
                        Pixels[index] = color.R;
                        Pixels[index + 1] = color.G;
                        Pixels[index + 2] = color.B;
                        double luminance = (color.R * 0.299 + color.G * 0.587 + color.B * 0.114);
                        sum += luminance;
                        squares += luminance * luminance;
                    }
                    double mean = sum / (Width * Height);
                    Contrast = Math.Sqrt(Math.Max(0, squares / (Width * Height) - mean * mean));
                }
            }

            internal double Distance(Picture other)
            {
                long error = 0;
                for (int i = 0; i < Pixels.Length; i++)
                {
                    int delta = Pixels[i] - other.Pixels[i];
                    error += delta * delta;
                }
                return Math.Sqrt((double)error / Pixels.Length);
            }
        }

        // Candidate frames may come from a publicly supplied storyboard or a local preview.
        // Times are seconds from the start of each edition; candidates without a timeline cannot pass.
        internal static bool MatchFrames(double originalSeconds, IDictionary<double, string> referenceFrames,
            double candidateSeconds, IDictionary<double, string> candidateFrames)
        {
            if (!DurationsMatch(originalSeconds, candidateSeconds) || referenceFrames == null ||
                candidateFrames == null || !HasCoverage(originalSeconds, referenceFrames.Keys)) return false;

            var distinct = new List<Picture>();
            var evidenceTimes = new List<double>();
            var used = new HashSet<double>();
            foreach (var frame in referenceFrames.OrderBy(pair => pair.Key))
            {
                if (!File.Exists(frame.Value)) return false;
                var original = new Picture(frame.Value);
                var nearest = candidateFrames.Where(pair => pair.Key >= 0 && pair.Key < candidateSeconds &&
                    !used.Contains(pair.Key)).OrderBy(pair => Math.Abs(pair.Key - frame.Key)).FirstOrDefault();
                if (!File.Exists(nearest.Value) ||
                    Math.Abs(nearest.Key - frame.Key) > Math.Min(1.0, originalSeconds * 0.015)) return false;
                var candidate = new Picture(nearest.Value);
                if (Math.Abs(original.Aspect / candidate.Aspect - 1) > 0.035 ||
                    original.Distance(candidate) > Math.Min(16, original.Contrast * 0.40 + 3)) return false;
                used.Add(nearest.Key);
                if (original.Contrast >= 14 && distinct.All(previous => original.Distance(previous) >= 24))
                {
                    distinct.Add(original);
                    evidenceTimes.Add(frame.Key);
                }
            }
            return HasCoverage(originalSeconds, evidenceTimes);
        }

        private static async Task<double> ReadDuration(string video, CancellationToken token)
        {
            string ffprobe = Path.Combine(Path.GetDirectoryName(Engine.FFmpeg()), "ffprobe.exe");
            string duration = await Engine.Capture(ffprobe, new[] {
                "-v", "error", "-protocol_whitelist", "file", "-format_whitelist", Containers,
                "-show_entries", "format=duration", "-of", "default=noprint_wrappers=1:nokey=1", video
            }, token).ConfigureAwait(false);
            double seconds;
            if (!Double.TryParse(duration.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out seconds) ||
                !FinitePositive(seconds)) throw new InvalidDataException("无法读取作品时长。");
            return seconds;
        }

        private static Task<string> ExtractPicture(string video, double seconds, string path, CancellationToken token)
        {
            return Engine.Capture(Engine.FFmpeg(), new[] {
                "-nostdin", "-v", "error", "-ss", seconds.ToString("0.######", CultureInfo.InvariantCulture),
                "-protocol_whitelist", "file", "-format_whitelist", Containers, "-i", video,
                "-map", "0:V:0", "-frames:v", "1", "-vf", "scale=256:-2:flags=area", "-update", "1", path
            }, token);
        }

        // The caller establishes that originalVideo belongs to the WeChat share before calling.
        // Write duration last, so it can serve as the completion marker for the reference.
        internal static async Task CaptureReferenceAsync(string originalVideo, string directory, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var duration = await ReadDuration(originalVideo, token).ConfigureAwait(false);
            Directory.CreateDirectory(directory);
            var metadata = Path.Combine(directory, "duration.txt");
            if (File.Exists(metadata) || Directory.EnumerateFiles(directory, "frame-*.jpg").Any())
                throw new IOException("原片参照目录中已有画面或时长记录。");
            var frames = new Dictionary<double, string>();
            var pictures = new List<Picture>();
            var tried = new HashSet<long>();
            var temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".jpg");
            var metadataTemp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".txt");
            // Normal storyboard sheets often use two seconds. Longer videos also benefit
            // from choosing integral multiples of common five- and ten-second intervals.
            double interval = duration >= 400 ? 10 : duration >= 20 ? 2 : Math.Min(0.25, duration / 100);
            try
            {
                foreach (double position in new[] { 0.08, 0.25, 0.42, 0.58, 0.75, 0.92 })
                foreach (double delta in new[] { 0.0, -0.04, 0.04 })
                {
                    token.ThrowIfCancellationRequested();
                    long ms = (long)Math.Round(1000 * interval * Math.Round(duration * (position + delta) / interval));
                    double time = ms / 1000.0;
                    if (time >= duration || !tried.Add(ms)) continue;
                    await ExtractPicture(originalVideo, time, temp, token).ConfigureAwait(false);
                    if (!File.Exists(temp)) continue;
                    var frame = new Picture(temp);
                    if (frame.Contrast < 14 || !pictures.All(previous => frame.Distance(previous) >= 24))
                    {
                        File.Delete(temp);
                        continue;
                    }
                    string path = Path.Combine(directory, "frame-" + ms.ToString(CultureInfo.InvariantCulture) + ".jpg");
                    File.Move(temp, path);
                    frames.Add(time, path);
                    pictures.Add(frame);
                    break;
                }
                if (!HasCoverage(duration, frames.Keys))
                    throw new InvalidDataException("这条作品中可区分剪辑的参照画面不足。");
                File.WriteAllText(metadataTemp, duration.ToString("R", CultureInfo.InvariantCulture));
                token.ThrowIfCancellationRequested();
                File.Move(metadataTemp, metadata);
            }
            catch
            {
                foreach (var path in frames.Values) Engine.TryDelete(path);
                throw;
            }
            finally
            {
                Engine.TryDelete(temp);
                Engine.TryDelete(metadataTemp);
            }
        }

        // Validate the staged file against the reference before promoting it to a completed download.
        internal static async Task<bool> MatchesAsync(string candidateVideo, double originalDurationSeconds,
            IDictionary<double, string> referenceFrames, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!File.Exists(candidateVideo) || !FinitePositive(originalDurationSeconds) || referenceFrames == null ||
                !HasCoverage(originalDurationSeconds, referenceFrames.Keys)) return false;
            double seconds = await ReadDuration(candidateVideo, token).ConfigureAwait(false);
            if (!DurationsMatch(originalDurationSeconds, seconds)) return false;
            var frames = new Dictionary<double, string>();
            try
            {
                foreach (double time in referenceFrames.Keys)
                {
                    if (time >= seconds) return false;
                    string path = Path.Combine(Path.GetTempPath(), "TubeGet-frame-" + Guid.NewGuid().ToString("N") + ".bmp");
                    frames.Add(time, path);
                    await ExtractPicture(candidateVideo, time, path, token).ConfigureAwait(false);
                }
                token.ThrowIfCancellationRequested();
                return MatchFrames(originalDurationSeconds, referenceFrames, seconds, frames);
            }
            finally
            {
                foreach (string path in frames.Values) Engine.TryDelete(path);
            }
        }
    }
}
