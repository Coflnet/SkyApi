using System;
using System.Collections.Generic;
using System.Linq;
using ClientExportRequest = Coflnet.Sky.Auctions.Client.Model.ExportRequest;
using ClientExportStatus = Coflnet.Sky.Auctions.Client.Model.ExportStatus;
using ClientExportFlags = Coflnet.Sky.Auctions.Client.Model.ExportFlags;

namespace Coflnet.Sky.Api.Models;

/// <summary>
/// One archive export of the signed-in user as the exports page shows it. Carries no email, webhook url or storage key;
/// <see cref="DownloadUrl"/> is a link signed by SkyAuctions on this request that stops working at <see cref="ExpiresAt"/>.
/// </summary>
public class ArchiveExportSummary
{
    /// <summary>How long a finished export stays listed (and downloadable).</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    /// <summary>Column preset of SkyAuctions for full auctions.</summary>
    public const string FullColumnsPreset = "full";

    /// <summary>Id of the export.</summary>
    public Guid JobId { get; set; }
    /// <summary>Item tag.</summary>
    public string ItemTag { get; set; }
    /// <summary>Start of the exported range (UTC, inclusive).</summary>
    public DateTime Start { get; set; }
    /// <summary>End of the exported range (UTC, exclusive).</summary>
    public DateTime End { get; set; }
    /// <summary>When it was requested (UTC).</summary>
    public DateTime RequestedAt { get; set; }
    /// <summary>When it finished, failed or was aborted (UTC).</summary>
    public DateTime? CompletedAt { get; set; }
    /// <summary>Pending, InProgress, Done, Failed, Aborted or Deleted.</summary>
    public string Status { get; set; }
    /// <summary>Rows in the file once done.</summary>
    public int RowCount { get; set; }
    /// <summary>Why it failed, only for Failed.</summary>
    public string Error { get; set; }
    /// <summary>Signed download link while the file is available, else null.</summary>
    public string DownloadUrl { get; set; }
    /// <summary>When the file and its link expire (UTC), set once done.</summary>
    public DateTime? ExpiresAt { get; set; }
    /// <summary>Item filters of the export, without the time range.</summary>
    public Dictionary<string, string> Filters { get; set; }
    /// <summary>Full auctions (every bid, enchantments, nbt and item bytes) instead of the summary columns.</summary>
    public bool FullAuctions { get; set; }
    /// <summary>Only the last sale of each item.</summary>
    public bool OnlyLastSale { get; set; }

    /// <summary>The summary of a job.</summary>
    public static ArchiveExportSummary From(ClientExportRequest job)
    {
        var status = job.Status ?? ClientExportStatus.Pending;
        var done = status == ClientExportStatus.Done;
        return new ArchiveExportSummary
        {
            JobId = job.JobId,
            ItemTag = job.ItemTag,
            Start = job.Start,
            End = job.End,
            RequestedAt = job.RequestedAt,
            CompletedAt = job.CompletedAt,
            Status = status.ToString(),
            RowCount = job.RowCount,
            Error = status == ClientExportStatus.Failed ? job.Error : null,
            DownloadUrl = done ? job.SignedUrl : null,
            ExpiresAt = done ? job.SignedUrlExpiresAt : null,
            Filters = (job.Filters ?? new Dictionary<string, string>())
                .Where(kv => !kv.Key.Trim().Equals("EndAfter", StringComparison.OrdinalIgnoreCase)
                          && !kv.Key.Trim().Equals("EndBefore", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(kv => kv.Key, kv => kv.Value),
            FullAuctions = job.Columns?.Count == 1 && string.Equals(job.Columns[0]?.Trim(), FullColumnsPreset, StringComparison.OrdinalIgnoreCase),
            OnlyLastSale = job.Flags?.HasFlag(ClientExportFlags.UniqueItems) == true,
        };
    }

    /// <summary>
    /// The jobs the exports page lists, newest first: waiting and running ones, and any other until <see cref="Retention"/> after it
    /// finished (or was requested, when it has no completion time). Deleted ones are left out.
    /// </summary>
    public static List<ArchiveExportSummary> Visible(IEnumerable<ClientExportRequest> jobs, DateTime now)
        => (jobs ?? Enumerable.Empty<ClientExportRequest>())
            .Where(j => j.Status != ClientExportStatus.Deleted)
            .Where(j => j.Status is ClientExportStatus.Pending or ClientExportStatus.InProgress or null
                     || (j.CompletedAt ?? j.RequestedAt).Add(Retention) > now)
            .OrderByDescending(j => j.RequestedAt)
            .Select(From)
            .ToList();
}
