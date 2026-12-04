using System.Diagnostics;
using FileInspection.Models;
using FileInspection.Storage;

namespace FileInspection.Verification;

/// <summary>一次批量验证的结果。</summary>
public sealed class VerificationSummary
{
    private readonly long[] _counts = new long[Enum.GetValues<ExistenceStatus>().Length];

    public long Total { get; private set; }

    /// <summary>状态与验证前不同的记录数。</summary>
    public long Changed { get; private set; }

    /// <summary>实际检查的不同路径数。</summary>
    public int ProbedPathCount { get; internal set; }

    public TimeSpan Elapsed { get; internal set; }

    /// <summary>是否被取消（已完成部分的结果已写回数据库）。</summary>
    public bool Cancelled { get; internal set; }

    public long CountOf(ExistenceStatus status) => _counts[(int)status];

    internal void Add(ExistenceStatus previous, ExistenceStatus current)
    {
        Total++;
        if (previous != current)
        {
            Changed++;
        }

        _counts[(int)current]++;
    }
}

/// <summary>验证记录是否仍存在并把结果写回数据库（verify 命令与 UI 面板共用）。</summary>
public static class RecordVerification
{
    public const int PageSize = 5000;

    private const int ProgressInterval = 200;

    /// <summary>
    /// 按 id 分页验证符合条件的全部记录：每页验证后立即写回，数据量大时也不会占用过多内存。
    /// 取消时已验证的部分会写回。
    /// </summary>
    /// <param name="onVerified">每条记录验证后调用（记录的 Status 已更新）。</param>
    /// <param name="onProgress">定期报告已验证条数。</param>
    public static VerificationSummary VerifyAll(
        RecordStore store,
        RecordFilter filter,
        Action<CreationRecord>? onVerified = null,
        Action<long>? onProgress = null,
        CancellationToken token = default)
    {
        var verifier = new ExistenceVerifier();
        var summary = new VerificationSummary();
        var stopwatch = Stopwatch.StartNew();

        long afterId = 0;
        while (!summary.Cancelled)
        {
            var page = store.GetPage(filter, afterId, PageSize);
            if (page.Count == 0)
            {
                break;
            }

            VerifyBatch(store, verifier, page, summary, onVerified, onProgress, token);
            afterId = page[^1].Id;
        }

        summary.ProbedPathCount = verifier.ProbedPathCount;
        summary.Elapsed = stopwatch.Elapsed;
        onProgress?.Invoke(summary.Total);
        return summary;
    }

    /// <summary>验证指定的记录（例如 UI 中选中的几条）。</summary>
    public static VerificationSummary VerifyRecords(RecordStore store, IReadOnlyList<CreationRecord> records, CancellationToken token = default)
    {
        var verifier = new ExistenceVerifier();
        var summary = new VerificationSummary();
        var stopwatch = Stopwatch.StartNew();
        VerifyBatch(store, verifier, records, summary, onVerified: null, onProgress: null, token);
        summary.ProbedPathCount = verifier.ProbedPathCount;
        summary.Elapsed = stopwatch.Elapsed;
        return summary;
    }

    private static void VerifyBatch(
        RecordStore store,
        ExistenceVerifier verifier,
        IReadOnlyList<CreationRecord> records,
        VerificationSummary summary,
        Action<CreationRecord>? onVerified,
        Action<long>? onProgress,
        CancellationToken token)
    {
        var updates = new List<(long Id, ExistenceStatus Status)>(records.Count);
        foreach (var record in records)
        {
            if (token.IsCancellationRequested)
            {
                summary.Cancelled = true;
                break;
            }

            var status = verifier.Verify(record);
            summary.Add(record.Status, status);
            record.Status = status;
            updates.Add((record.Id, status));
            onVerified?.Invoke(record);

            if (onProgress is not null && summary.Total % ProgressInterval == 0)
            {
                onProgress(summary.Total);
            }
        }

        store.UpdateStatuses(updates, DateTime.UtcNow);
    }
}
