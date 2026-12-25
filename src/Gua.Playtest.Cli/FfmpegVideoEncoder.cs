using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Gua.Playtest.Runner.Artifacts;

namespace Gua.Playtest.Cli;

internal sealed record VideoSample(long RunUs, byte[] Png, bool GapBefore);

// The user explicitly selects a trusted local tool installation. No PATH
// search, shell, screen device, audio input or tool download is involved.
internal sealed class FfmpegVideoEncoder : IDisposable
{
    private readonly FileStream encoder, probe;
    private readonly string encoderPath, probePath;
    internal string EncoderSha256 { get; }
    internal string ProbeSha256 { get; }

    internal FfmpegVideoEncoder(string executable, IEnumerable<string> roots)
    {
        const string refused = "VideoEncoderUnavailable";
        var name = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        if (!Path.IsPathFullyQualified(executable) || Path.GetFileName(executable) != name)
            throw new InvalidDataException(refused);
        var folder = Path.GetDirectoryName(executable)!;
        string companion = Path.Combine(folder, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
        encoderPath = StaticPathAuthority.File(executable, roots, refused);
        probePath = StaticPathAuthority.File(companion, roots, refused);
        encoder = FileIdentity.OpenRegular(encoderPath).Stream;
        try
        {
            probe = FileIdentity.OpenRegular(probePath).Stream;
            try
            {
                EncoderSha256 = Convert.ToHexStringLower(SHA256.HashData(encoder));
                ProbeSha256 = Convert.ToHexStringLower(SHA256.HashData(probe));
            }
            catch { probe.Dispose(); throw; }
        }
        catch { encoder.Dispose(); throw; }
    }

    public void Dispose() { probe.Dispose(); encoder.Dispose(); }

    // Drop ancillary chunks (for example text or EXIF) before retaining a
    // frame. Only static Player PNGs are passed to the local PNG decoder.
    internal static byte[] PixelsOnly(byte[] png)
    {
        if (png.Length is < 45 or > 1_048_576 || BinaryPrimitives.ReadUInt64BigEndian(png) != 0x89504e470d0a1a0a)
            throw new InvalidDataException();
        using var clean = new MemoryStream(png.Length);
        clean.Write(png, 0, 8);
        int position = 8;
        bool data = false;
        while (position <= png.Length - 12)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(position));
            if (length < 0 || length > png.Length - position - 12) throw new InvalidDataException();
            var kind = png.AsSpan(position + 4, 4);
            if (kind.SequenceEqual("IHDR"u8))
            {
                if (position != 8 || length != 13 || Size(png) is not (>= 1 and <= 1920, >= 1 and <= 1080))
                    throw new InvalidDataException();
            }
            else if (position == 8) throw new InvalidDataException();
            else if (kind.SequenceEqual("IDAT"u8)) data = true;
            else if (kind.SequenceEqual("IEND"u8))
            {
                if (!data || length != 0 || position + 12 != png.Length) throw new InvalidDataException();
                clean.Write(png, position, 12);
                return clean.ToArray();
            }
            else if (!kind.SequenceEqual("PLTE"u8) && !kind.SequenceEqual("tRNS"u8))
            {
                if ((kind[0] & 32) == 0 || kind.SequenceEqual("acTL"u8)) throw new InvalidDataException();
                position += 12 + length;
                continue;
            }
            clean.Write(png, position, length + 12);
            position += 12 + length;
        }
        throw new InvalidDataException();
    }

    private static (int Width, int Height) Size(byte[] png) =>
        (BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)), BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)));

    internal static long LastSampleMilliseconds(long lastUs, long endUs) => Math.Max(1, (endUs - lastUs + 500) / 1000);

    internal async Task<EncodedMovie> EncodeAsync(string privateRoot, IReadOnlyList<VideoSample> samples,
        long stoppedUs, int maxBytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        RunArtifactStore.CheckPath(privateRoot);
        var work = Path.Combine(privateRoot, RunArtifactStore.VideoEncodingPrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            RunArtifactStore.CheckPath(work);
            var (width, height) = Size(samples[0].Png);
            long Position(int i) => (samples[i].RunUs - samples[0].RunUs + 500) / 1000;
            var list = new StringBuilder("ffconcat version 1.0\n");
            for (int i = 0; i < samples.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                if (Size(samples[i].Png) != (width, height)) throw new InvalidDataException();
                // Only generated names and invariant numbers can enter the concat file.
                var name = FormattableString.Invariant($"frame-{i:D5}.png");
                WriteNew(Path.Combine(work, name), samples[i].Png);
                list.Append("file ").Append(name).Append("\noption framerate 1000\n");
                if (i + 1 == samples.Count) break;
                var delta = Position(i + 1) - Position(i);
                if (delta <= 0) throw new InvalidDataException();
                list.Append("duration ").Append((delta / 1000m).ToString("F3", CultureInfo.InvariantCulture)).Append('\n');
            }
            WriteNew(Path.Combine(work, "input.ffconcat"), Encoding.ASCII.GetBytes(list.ToString()));
            // A truncated capture ends at the last sample plus one container tick.
            var tail = LastSampleMilliseconds(samples[^1].RunUs, stoppedUs);
            var duration = FormattableString.Invariant($"setts=duration='if(eq(N,{samples.Count - 1}),{tail},DURATION)'");
            // QA accepts non-fragmented MP4. The muxer needs a seekable private
            // file to finalize its sample table. Never accept an -fs truncation.
            await ExecuteAsync(encoderPath, work, 0, token,
                "-nostdin", "-n", "-v", "error", "-xerror", "-protocol_whitelist", "file", "-safe", "0", "-f", "concat",
                "-i", "input.ffconcat", "-map", "0:v:0", "-map_metadata", "-1", "-an", "-sn", "-dn",
                "-vf", "pad=ceil(iw/2)*2:ceil(ih/2)*2", "-c:v", "libx264", "-preset", "veryfast", "-threads", "2",
                "-pix_fmt", "yuv420p", "-bf", "0", "-fps_mode", "vfr", "-video_track_timescale", "1000",
                "-bsf:v", duration, "-movflags", "+faststart", "-fs", maxBytes.ToString(CultureInfo.InvariantCulture),
                "-f", "mp4", "movie.mp4");
            var path = Path.Combine(work, "movie.mp4");
            RunArtifactStore.CheckPath(path);
            using var input = FileIdentity.OpenRegular(path).Stream;
            _ = FileIdentity.Read(input.SafeFileHandle, singleLink: true);
            if (input.Length <= 0 || input.Length > maxBytes) throw new ArtifactLimitException();
            var mp4 = new byte[(int)input.Length];
            await input.ReadExactlyAsync(mp4, token);
            var decoded = await ExecuteAsync(probePath, work, 8 * 1024 * 1024, token,
                "-v", "error", "-protocol_whitelist", "file", "-f", "mov", "-show_entries",
                "stream=codec_name,codec_type,width,height,time_base,duration_ts:frame=pts,width,height",
                "-of", "json=compact=1", "movie.mp4");
            using var document = JsonDocument.Parse(decoded);
            var streams = document.RootElement.GetProperty("streams");
            var frames = document.RootElement.GetProperty("frames");
            var stream = streams[0];
            var end = stream.GetProperty("duration_ts").GetInt64();
            if (streams.GetArrayLength() != 1 || stream.GetProperty("codec_type").GetString() != "video" ||
                stream.GetProperty("codec_name").GetString() != "h264" || stream.GetProperty("time_base").GetString() != "1/1000" ||
                frames.GetArrayLength() != samples.Count || end != Position(samples.Count - 1) + tail)
                throw new InvalidDataException();
            width += width % 2;
            height += height % 2;
            bool Matches(JsonElement item) => item.GetProperty("width").GetInt32() == width &&
                item.GetProperty("height").GetInt32() == height;
            if (!Matches(stream)) throw new InvalidDataException();
            var mapping = new VideoFrame[samples.Count];
            var index = 0;
            foreach (var frame in frames.EnumerateArray())
            {
                var pts = frame.GetProperty("pts").GetInt64();
                if (pts != Position(index) || !Matches(frame)) throw new InvalidDataException();
                mapping[index] = new(index, pts, samples[index].RunUs, samples[index].GapBefore);
                index++;
            }
            return new(mp4, width, height, 1, 1000, mapping, end * 1000);
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    private static void WriteNew(string path, byte[] bytes)
    {
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(bytes);
    }

    internal static async Task<byte[]> ExecuteAsync(string program, string work, int maximum, CancellationToken token,
        params string[] arguments)
    {
        var start = new ProcessStartInfo(program)
        {
            WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment.Clear();
        if (OperatingSystem.IsWindows()) start.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException();
        // Drain diagnostics without retaining paths, rendered content or tool messages.
        var errors = DrainAsync(process.StandardError.BaseStream);
        try
        {
            process.StandardInput.Close();
            using var output = new MemoryStream();
            var block = new byte[65536];
            int count;
            while ((count = await process.StandardOutput.BaseStream.ReadAsync(block, token)) != 0)
            {
                if (output.Length + count > maximum) throw new ArtifactLimitException();
                output.Write(block, 0, count);
            }
            await process.WaitForExitAsync(token);
            if (await errors.WaitAsync(token) || process.ExitCode != 0 || maximum != 0 && output.Length == 0)
                throw new InvalidDataException();
            return output.ToArray();
        }
        finally
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
                }
            }
            finally { await errors.WaitAsync(TimeSpan.FromSeconds(2)); }
        }
    }

    private static async Task<bool> DrainAsync(Stream stream)
    {
        var buffer = new byte[4096];
        var any = false;
        while (await stream.ReadAsync(buffer) != 0) any = true;
        return any;
    }
}
