using System.Text.Json;
using Gua.Playtest.Runner.Dashboard;
using Gua.Reporting;

namespace Gua.Playtest.Cli;

// Record no credential, arbitrary URL, local policy path or Runner configuration.
// Organization is optional because old policies only know the project and Runner.
internal sealed record QaDestination(int SchemaVersion, string RunId, string ManifestSha256,
    string? Origin, string? OrganizationId, string Project)
{
    internal void Check(string directory)
    {
        if (!JsonSerializer.SerializeToUtf8Bytes(this, CloudDeliveryPolicy.Json)
            .SequenceEqual(QaRunReport.Read(directory, "sharing.json", QaRunReport.DestinationLimit))) throw new InvalidDataException();
    }

    internal void Save(string directory)
    {
        var path = Path.Combine(directory, "sharing.json");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(this, CloudDeliveryPolicy.Json);
        if (bytes.Length > QaRunReport.DestinationLimit) throw new InvalidDataException();
        if (Path.Exists(path))
        {
            Check(directory);
            return;
        }
        var temp = Path.Combine(directory, Path.GetRandomFileName());
        try
        {
            using (var stream = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            File.Move(temp, path, false);
        }
        finally { File.Delete(temp); }
    }

    internal string? RunUrl(string id, string manifest)
    {
        if (SchemaVersion != 1 || RunId != id || ManifestSha256 != manifest || !HeadlessRunner.Id(Project))
            throw new InvalidDataException();
        if (OrganizationId is null && Origin is null) return null;
        if (!HeadlessRunner.Id(OrganizationId) || Origin is null || !CloudCredentialCommand.TryEndpoint(Origin, Project, out _))
            throw new InvalidDataException();
        return new Uri(Origin).GetLeftPart(UriPartial.Authority) + $"/logs/{OrganizationId}/{Project}/Playtest/{id}/";
    }
}

internal sealed record QaReportStatus(string State, string Sharing, string Transfer, string? RunUrl = null)
{
    private sealed record Receipt(int SchemaVersion, string RunId, string Status);
    internal bool CanPreviewVideo { get; private init; }

    internal static QaReportStatus Read(RunReview review, CancellationToken token)
    {
        if (review.DirectoryPath is not { } directory || review.Run.Result is not { } result ||
            !Guid.TryParseExact(result.RunId, "N", out var id) || id.ToString("N") != result.RunId)
            return new("Unavailable", "NotApproved", "Unknown");
        var indexed = QaRunReport.HasMetadata(directory);
        var candidate = VideoSharing.HasPreviewInputs(review);
        var absent = new QaReportStatus("NotRecorded", "NotApproved", "Unknown");
        if (!indexed && !candidate) return absent;
        QaRunReport.Snapshot snapshot;
        try { snapshot = QaRunReport.VerifyReview(review, token); }
        catch (Exception error) when (CloudOutbox.DeliveryError(error))
        { return indexed ? new("Unreadable", "Unknown", "Unknown") : absent; }

        // An unreadable transfer receipt alone does not invalidate the files
        // available for offline review. Older Runs may have no receipt at all.
        var status = snapshot.HasEnvelope ? ReadTransfer(directory, result.RunId, review.MaxFileBytes, snapshot)
            : snapshot.Digest is null ? absent : new("ManifestOnly", "NotApproved", "Unknown");
        return status with { CanPreviewVideo = candidate };
    }

    private static QaReportStatus ReadTransfer(string directory, string id, int maxFileBytes, QaRunReport.Snapshot snapshot)
    {
        try
        {
            var maximum = Math.Min(maxFileBytes, QaRunReport.MetadataLimit);
            var data = QaRunReport.Read(directory, "transfer.json", (int)Math.Min(maximum, snapshot.RemainingBytes));
            var receipt = JsonSerializer.Deserialize<Receipt>(data, CloudDeliveryPolicy.Json);
            if (receipt is not { SchemaVersion: 1 } || receipt.RunId != id ||
                receipt.Status is not ("LocalOnly" or "Pending" or "Submitted" or "Failed")) throw new InvalidDataException();
            var target = Path.Exists(Path.Combine(directory, "sharing.json"))
                ? QaRunReport.Read(directory, "sharing.json", (int)Math.Min(Math.Min(maximum, QaRunReport.DestinationLimit), snapshot.RemainingBytes - data.Length)) : null;
            if (target is null)
            {
                if (receipt.Status != nameof(TransferStatus.LocalOnly)) throw new InvalidDataException();
                return new("Saved", "NotApproved", receipt.Status);
            }
            var destination = JsonSerializer.Deserialize<QaDestination>(target, CloudDeliveryPolicy.Json) ?? throw new InvalidDataException();
            var url = destination.RunUrl(id, snapshot.Digest!);
            return new("Saved", "SummaryOnly", receipt.Status, receipt.Status == nameof(TransferStatus.Submitted) ? url : null);
        }
        catch (Exception error) when (CloudOutbox.DeliveryError(error))
        { return new("Unreadable", "Unknown", "Unknown"); }
    }
}
