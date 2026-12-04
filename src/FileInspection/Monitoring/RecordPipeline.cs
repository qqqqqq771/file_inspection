using System.Threading.Channels;
using FileInspection.Models;
using FileInspection.Storage;

namespace FileInspection.Monitoring;

/// <summary>
/// ETW 回调线程只负责入队；后台线程批量写入数据库并回调显示，
/// 避免磁盘或控制台 I/O 拖慢事件处理导致 ETW 丢事件。
/// </summary>
public sealed class RecordPipeline
{
    private const int MaxBatchSize = 512;

    private readonly Channel<CreationRecord> _channel = Channel.CreateUnbounded<CreationRecord>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });

    private readonly RecordStore _store;
    private readonly Action<CreationRecord>? _onRecord;
    private readonly Action<Exception>? _onError;
    private readonly Task _worker;
    private long _written;

    public RecordPipeline(RecordStore store, Action<CreationRecord>? onRecord, Action<Exception>? onError)
    {
        _store = store;
        _onRecord = onRecord;
        _onError = onError;
        _worker = Task.Run(RunAsync);
    }

    public long Written => Interlocked.Read(ref _written);

    public void Post(CreationRecord record) => _channel.Writer.TryWrite(record);

    /// <summary>停止接收并等待队列中的记录全部写入。</summary>
    public async Task CompleteAsync()
    {
        _channel.Writer.TryComplete();
        await _worker.ConfigureAwait(false);
    }

    private async Task RunAsync()
    {
        var reader = _channel.Reader;
        var batch = new List<CreationRecord>(MaxBatchSize);
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (batch.Count < MaxBatchSize && reader.TryRead(out var record))
            {
                batch.Add(record);
            }

            try
            {
                _store.Insert(batch);
                Interlocked.Add(ref _written, batch.Count);
            }
            catch (Exception ex)
            {
                _onError?.Invoke(ex);
            }

            if (_onRecord is not null)
            {
                foreach (var record in batch)
                {
                    _onRecord(record);
                }
            }

            batch.Clear();
        }
    }
}
