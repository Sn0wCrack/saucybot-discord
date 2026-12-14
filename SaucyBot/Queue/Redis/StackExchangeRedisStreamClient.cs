using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using SaucyBot.Diagnostics;
using StackExchange.Redis;

namespace SaucyBot.Queue.Redis;

public sealed class StackExchangeRedisStreamClient(
    IConnectionMultiplexer connection,
    RedisWorkQueueOptions options,
    ILogger<StackExchangeRedisStreamClient> logger,
    ISaucyBotMetrics? metrics = null) : IRedisStreamClient
{
    private readonly IDatabase _database = connection.GetDatabase();
    private readonly RedisWorkQueueOptions _options = options;
    private readonly ILogger<StackExchangeRedisStreamClient> _logger = logger;
    private readonly ISaucyBotMetrics? _metrics = metrics;
    private readonly ConcurrentDictionary<string, string> _reclaimCursors = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _reclaimLocks = new(StringComparer.Ordinal);

    public async Task EnsureGroupAsync(CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await GroupExistsAsync(cancellationToken))
            {
                return;
            }

            // WaitAsync cancels this caller's wait; it cannot cancel an issued Redis command.
            await _database.StreamCreateConsumerGroupAsync(_options.StreamName, _options.ConsumerGroup, "0-0", createStream: true)
                .WaitAsync(cancellationToken);
        }
        catch (RedisServerException exception) when (exception.Message.Contains("BUSYGROUP", StringComparison.OrdinalIgnoreCase))
        {
        }
        catch (RedisTimeoutException)
        {
            RecordBackendTimeout("startup");
            throw;
        }
    }

    private async Task<bool> GroupExistsAsync(CancellationToken cancellationToken)
    {
        try
        {
            var groups = await _database.StreamGroupInfoAsync(_options.StreamName).WaitAsync(cancellationToken);
            return groups.Any(group => group.Name == _options.ConsumerGroup);
        }
        catch (RedisServerException exception) when (exception.Message.Contains("no such key", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
    }

    public async Task<string> AddAsync(string payload, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Do not issue a command after admission cancellation; WaitAsync is not command cancellation.
            var id = await _database.StreamAddAsync(_options.StreamName, RedisWorkQueue.PayloadField, payload)
                .WaitAsync(cancellationToken);
            return id.ToString();
        }
        catch
            (RedisServerException exception)
            when (
                exception.Message.Contains("MISCONF", StringComparison.OrdinalIgnoreCase) ||
                exception.Message.Contains("OOM", StringComparison.OrdinalIgnoreCase)
            )
        {
            // The server explicitly rejected the write, so the item is not queued
            // and a bounded retry stays safe.
            throw new RedisBackpressureException(exception.Message);
        }
        catch (Exception exception) when (exception is RedisTimeoutException or RedisConnectionException)
        {
            if (exception is RedisTimeoutException)
            {
                RecordBackendTimeout("enqueue");
            }

            // The write may still reach Redis after the caller stops waiting, so
            // the outcome is ambiguous and must not be retried automatically.
            throw new RedisEnqueueAmbiguousException(exception.Message, exception);
        }
    }

    public async Task<RedisStreamEntry?> ReadNewAsync(
        string consumer,
        string leaseToken,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var owner = RedisWorkQueue.ConsumerName(consumer, leaseToken);
        var read = _database.StreamReadGroupAsync(_options.StreamName, _options.ConsumerGroup, owner, ">", count: 1);
        StreamEntry[] entries;
        try
        {
            entries = await read.WaitAsync(cancellationToken);
        }
        catch (RedisTimeoutException)
        {
            RecordBackendTimeout("read");
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            using var grace = new CancellationTokenSource(_options.PendingReadTimeout);
            try
            {
                entries = await read.WaitAsync(grace.Token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or RedisException or TimeoutException)
            {
                if (exception is not OperationCanceledException || grace.IsCancellationRequested)
                {
                    RecordBackendTimeout("read");
                }

                _logger.LogWarning(
                    exception,
                    "Stream read for consumer {Consumer} did not finish within {PendingReadTimeout}.",
                    consumer,
                    _options.PendingReadTimeout);
                return null;
            }

            // The read may have claimed an entry remotely. Leave it pending so
            // recovery can reclaim it; cancellation must not acknowledge work.
            throw;
        }

        if (entries.Length == 0)
        {
            await DeleteUnusedConsumerAsync(owner, cancellationToken);
            await Task.Delay(_options.RetryDelay, cancellationToken);
            return null;
        }

        return ToEntry(entries[0]);
    }

    public async Task<bool> RenewAsync(
        string consumer,
        string entryId,
        string leaseToken,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var result = await _database.ScriptEvaluateAsync(
                    RedisQueueScripts.RenewLease,
                    [_options.StreamName],
                    [_options.ConsumerGroup, entryId, consumer, leaseToken])
                .WaitAsync(cancellationToken);
            return (long)result == 1;
        }
        catch (RedisTimeoutException)
        {
            RecordBackendTimeout("renew");
            throw;
        }
    }

    public async Task<RedisStreamEntry?> ReclaimAsync(
        string consumer,
        TimeSpan minimumIdleTime,
        string leaseToken,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var owner = RedisWorkQueue.ConsumerName(consumer, leaseToken);
        var reclaimLock = _reclaimLocks.GetOrAdd(consumer, static _ => new SemaphoreSlim(1, 1));
        await reclaimLock.WaitAsync(cancellationToken);
        try
        {
            var cursor = _reclaimCursors.GetValueOrDefault(consumer, "0-0");
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var reclaimed = await _database.StreamAutoClaimAsync(
                        _options.StreamName,
                        _options.ConsumerGroup,
                        owner,
                        Math.Max(0, (long)minimumIdleTime.TotalMilliseconds),
                        cursor,
                        count: 1)
                    .WaitAsync(cancellationToken);

                cursor = reclaimed.NextStartId.ToString();
                if (cursor == "0-0")
                {
                    _reclaimCursors.TryRemove(consumer, out _);
                }
                else
                {
                    _reclaimCursors[consumer] = cursor;
                }

                if (reclaimed.ClaimedEntries.Length == 0)
                {
                    if (cursor == "0-0")
                    {
                        // Every XAUTOCLAIM in this call used the same one-off owner
                        // and claimed nothing, so it owns no pending entries.
                        await DeleteUnusedConsumerAsync(owner, cancellationToken);
                        return null;
                    }

                    continue;
                }

                var entry = reclaimed.ClaimedEntries[0];
                var pending = await _database.StreamPendingMessagesAsync(
                        _options.StreamName,
                        _options.ConsumerGroup,
                        1,
                        owner,
                        entry.Id,
                        entry.Id)
                    .WaitAsync(cancellationToken);

                await RemoveEmptyConsumersAsync(cancellationToken);
                var deliveryCount = pending.Length > 0
                    ? pending[0].DeliveryCount
                    : entry.DeliveryCount;
                return ToEntry(entry, deliveryCount);
            }
        }
        catch (RedisTimeoutException)
        {
            RecordBackendTimeout("recovery");
            throw;
        }
        finally
        {
            reclaimLock.Release();
        }
    }

    /// <summary>
    /// Removes a one-off consumer record that received no entries.
    /// </summary>
    /// <remarks>
    /// Only call this for an owner whose commands all returned no entries: XGROUP
    /// DELCONSUMER also drops the consumer's pending entries. A failure is logged
    /// and ignored, because a leftover empty consumer is removed by later cleanup.
    /// </remarks>
    private async Task DeleteUnusedConsumerAsync(string owner, CancellationToken cancellationToken)
    {
        try
        {
            await _database.StreamDeleteConsumerAsync(_options.StreamName, _options.ConsumerGroup, owner)
                .WaitAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException)
        {
            if (exception is RedisTimeoutException)
            {
                RecordBackendTimeout("consumer_cleanup");
            }

            _logger.LogWarning(exception, "Could not remove unused stream consumer {Consumer}", owner);
        }
    }

    private async Task RemoveEmptyConsumersAsync(CancellationToken cancellationToken)
    {
        var consumers = await _database.StreamConsumerInfoAsync(
                _options.StreamName,
                _options.ConsumerGroup)
            .WaitAsync(cancellationToken);
        foreach (var consumer in consumers)
        {
            if (consumer.PendingMessageCount == 0)
            {
                await _database.StreamDeleteConsumerAsync(
                        _options.StreamName,
                        _options.ConsumerGroup,
                        consumer.Name)
                    .WaitAsync(cancellationToken);
            }
        }
    }

    public Task<LeaseOperationResult> CompleteAsync(
        string consumer,
        string entryId,
        string leaseToken,
        CancellationToken cancellationToken) =>
        ExecuteLeaseScriptAsync(
            "complete",
            RedisQueueScripts.CompleteLease,
            consumer,
            entryId,
            leaseToken,
            cancellationToken);

    public Task<LeaseOperationResult> RetryAsync(
        string consumer,
        string entryId,
        string leaseToken,
        CancellationToken cancellationToken) =>
        ExecuteLeaseScriptAsync(
            "retry",
            RedisQueueScripts.RetryLease,
            consumer,
            entryId,
            leaseToken,
            cancellationToken);

    private async Task<LeaseOperationResult> ExecuteLeaseScriptAsync(
        string operation,
        string script,
        string consumer,
        string entryId,
        string leaseToken,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            // All mutation scripts use only the stream key, so Redis Cluster
            // can route each script without cross-slot key requirements.
            var result = await _database.ScriptEvaluateAsync(
                script,
                [_options.StreamName],
                [_options.ConsumerGroup, entryId, consumer, leaseToken]);
            return (long)result switch
            {
                1 => LeaseOperationResult.Applied,
                2 => LeaseOperationResult.AlreadyApplied,
                -1 => LeaseOperationResult.LeaseLost,
                _ => LeaseOperationResult.OutcomeUnknown,
            };
        }
        catch (Exception exception) when (exception is RedisTimeoutException or RedisConnectionException)
        {
            if (exception is RedisTimeoutException)
            {
                RecordBackendTimeout(operation);
            }

            _logger.LogWarning(
                exception,
                "Redis lease mutation outcome is unknown for queue entry {EntryId}",
                entryId);
            return LeaseOperationResult.OutcomeUnknown;
        }
    }

    public async Task ClearPendingAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await _database.KeyDeleteAsync(_options.StreamName).WaitAsync(cancellationToken);
        }
        catch (RedisTimeoutException)
        {
            RecordBackendTimeout("clear_pending");
            throw;
        }
    }

    private void RecordBackendTimeout(string operation) =>
        _metrics?.BackendOperationTimedOut.Add(1, QueueMetricTags.BackendOperation(operation));

    private static RedisStreamEntry ToEntry(StreamEntry entry, int? deliveryCount = null)
    {
        var payload = entry.Values.FirstOrDefault(x => x.Name == RedisWorkQueue.PayloadField).Value;
        return new RedisStreamEntry(
            entry.Id.ToString(),
            payload.ToString(),
            Math.Max(1, deliveryCount ?? entry.DeliveryCount));
    }
}
