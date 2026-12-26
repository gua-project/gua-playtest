using System.Security.Cryptography;
using System.Text.Json;

namespace Gua.Playtest.Runner.Artifacts;

public sealed partial class RunArtifactStore
{
    internal const string VideoEncodingPrefix = ".video-encode-";
    private VideoIdentity? videoIdentity;
    private VideoBundle? pendingVideo;
    internal VideoReceipt? Video { get; private set; }

    internal void OfferVideo(VideoBundle bundle)
    {
        if (completionAttempted || pendingVideo is not null) throw new InvalidOperationException("VideoAlreadyClosed");
        pendingVideo = bundle;
        Video = new("SaveFailed");
    }

    private (byte[] Completion, byte[] Result, bool Success)? PublishVideo(VideoBundle bundle, int fileCount,
        Func<VideoReceipt, (byte[] Completion, byte[] Result, bool Success)> reserve, out VideoReceipt? proposed)
    {
        proposed = null;
        try
        {
            var receipt = bundle.Receipt;
            var summaries = reserve(receipt);
            var bytes = bundle.Files.Values.Sum(file => (long)file.Length);
            if (bundle.Manifest.RunId != RunId || bundle.Identity is not null &&
                (bundle.Identity != videoIdentity || bundle.Identity.BuildId.StartsWith("sha256-", StringComparison.Ordinal) &&
                bundle.Identity.BuildId[7..] != bundle.Identity.BuildSha256) ||
                fileCount + bundle.Files.Count > limits.MaxItems || receipt.Bytes is not (> 0 and <= 4096) ||
                bundle.Files.Values.Any(file => file.Length < 1 || file.Length > limits.MaxFileBytes) ||
                usedBytes + bytes + summaries.Completion.Length + summaries.Result.Length > limits.MaxRunBytes)
                throw new ArtifactLimitException();
            PublishVideoDirectory(bundle);
            usedBytes += bytes;
            proposed = receipt;
            return summaries;
        }
        catch (Exception error) when (OptionalFailure(error))
        {
            // Even the short status may not fit. The owner still returns SaveFailed
            // independently of the already reserved, unchanged primary and result.
            try
            {
                var fallback = reserve(Video!);
                if (usedBytes + fallback.Completion.Length + fallback.Result.Length <= limits.MaxRunBytes)
                    return fallback;
            }
            catch (Exception failure) when (OptionalFailure(failure)) { }
            return null;
        }
    }

    private void PublishVideoDirectory(VideoBundle bundle)
    {
        CheckPath(DirectoryPath);
        var pending = Path.Combine(DirectoryPath, ".video-pending-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(pending);
        try
        {
            CheckPath(pending);
            var identities = new HashSet<FileIdentity>();
            foreach (var (name, data) in bundle.Files)
            {
                var digest = name switch
                {
                    "movie.mp4" => bundle.MovieHash,
                    "timeline.json" => bundle.Manifest.Timeline?.Sha256,
                    "actions.json" => bundle.Manifest.Actions?.Sha256,
                    "states.json" => bundle.Manifest.States?.Sha256,
                    "manifest.json" => bundle.Receipt.Sha256,
                    _ => throw new InvalidDataException()
                };
                var path = Path.Combine(pending, name);
                using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(data);
                    file.Flush(flushToDisk: true);
                }
                CheckPath(path);
                using var stream = FileIdentity.OpenRegular(path).Stream;
                if (stream.Length != data.Length || !identities.Add(FileIdentity.Read(stream.SafeFileHandle, singleLink: true)) ||
                    Convert.ToHexStringLower(SHA256.HashData(stream)) != digest) throw new InvalidDataException();
            }
            Directory.Move(pending, Path.Combine(DirectoryPath, "video"));
        }
        finally
        {
            if (Directory.Exists(pending)) Directory.Delete(pending, recursive: true);
        }
    }

    private static bool OptionalFailure(Exception error) => error is IOException or UnauthorizedAccessException or
        ArtifactLimitException or InvalidDataException or JsonException or OverflowException or ArgumentException;
}
