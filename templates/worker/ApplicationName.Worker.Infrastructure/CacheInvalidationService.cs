using ApplicationName.Worker.Application;
using MapsterMapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;

namespace ApplicationName.Worker.Infrastructure;

public class CacheInvalidationService(
    IConnectionMultiplexer connectionMultiplexer,
    IServiceProvider serviceProvider,
    IMapper mapper,
    DatabaseReadiness databaseReadiness,
    ILogger<CacheInvalidationService> logger) : BackgroundService
{
    private const string ProjectionPrefix = "projections:";

    private const int MaxRebuildPasses = 5;

    private static readonly TimeSpan InitialRebuildRetryDelay = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan MaxRebuildRetryDelay = TimeSpan.FromSeconds(30);

    private ISubscriber _sub = null!;

    // Capacity 1 coalesces reconnects: one rebuild can run while one more is pending.
    private readonly Channel<bool> _rebuildRequests = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.DropWrite
    });

    private readonly ConcurrentDictionary<string, byte> _queuedOrRunning = new(StringComparer.Ordinal);

    private readonly Channel<string> _queue = Channel.CreateBounded<string>(new BoundedChannelOptions(10_000)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.DropWrite
    });

    private readonly Dictionary<string, CacheProjectionMapping> _mappingsByPrefix =
        CacheProjectionRegistry.Mappings.ToDictionary(m => m.CacheKeyPrefix, StringComparer.Ordinal);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            _sub = connectionMultiplexer.GetSubscriber();

            await _sub.SubscribeAsync(RedisChannel.Literal("__keyevent@0__:del"), OnKeyEvent);
            await _sub.SubscribeAsync(RedisChannel.Literal("__keyevent@0__:expired"), OnKeyEvent);
            connectionMultiplexer.ConnectionRestored += OnConnectionRestored;

            await databaseReadiness.WaitUntilReadyAsync(stoppingToken);

            _rebuildRequests.Writer.TryWrite(true);

            logger.LogInformation("Cache invalidation service started. Listening for DEL/EXPIRED under '{Prefix}'.", ProjectionPrefix);

            await Task.WhenAll(ProcessQueueAsync(stoppingToken), ProcessRebuildRequestsAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // normal shutdown
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to start cache invalidation service");
            throw;
        }
    }

    private void OnKeyEvent(RedisChannel channel, RedisValue keyValue)
    {
        _ = TryEnqueueKey(keyValue.ToString());
    }

    internal void OnConnectionRestored(object? sender, ConnectionFailedEventArgs args)
    {
        if (args.ConnectionType == ConnectionType.Interactive)
        {
            _rebuildRequests.Writer.TryWrite(true);
        }
    }

    internal bool IsRebuildPending => _rebuildRequests.Reader.Count > 0;

    internal bool TryEnqueueKey(string key)
    {
        if (!key.StartsWith(ProjectionPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        if (!_queuedOrRunning.TryAdd(key, 0))
        {
            return false;
        }

        if (_queue.Writer.TryWrite(key))
        {
            return true;
        }

        _queuedOrRunning.TryRemove(key, out _);
        return false;
    }

    internal bool IsQueuedOrRunning(string key)
    {
        return _queuedOrRunning.ContainsKey(key);
    }

    private async Task ProcessQueueAsync(CancellationToken stoppingToken)
    {
        await foreach (var key in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await RebuildSingleProjectionAsync(key, stoppingToken);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error rebuilding projection {Key}", key);
            }
            finally
            {
                _queuedOrRunning.TryRemove(key, out _);
            }
        }
    }

    private async Task ProcessRebuildRequestsAsync(CancellationToken stoppingToken)
    {
        await foreach (var _ in _rebuildRequests.Reader.ReadAllAsync(stoppingToken))
        {
            await RebuildUntilCompleteAsync(stoppingToken);
        }
    }

    // Valkey may accept connections before its AOF has finished loading.
    internal async Task RebuildUntilCompleteAsync(CancellationToken stoppingToken)
    {
        var delay = InitialRebuildRetryDelay;

        while (true)
        {
            try
            {
                await RebuildAllProjectionsAsync(stoppingToken);
                return;
            }
            catch (Exception ex)
            {
                stoppingToken.ThrowIfCancellationRequested();
                logger.LogWarning(ex, "Projection rebuild failed. Retrying in {Delay}", delay);
            }

            await Task.Delay(delay, stoppingToken);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxRebuildRetryDelay.Ticks));
        }
    }

    private async Task RebuildAllProjectionsAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Rebuilding projections for all registered document types...");

        var totalCount = 0;

        foreach (var mapping in CacheProjectionRegistry.Mappings)
        {
            stoppingToken.ThrowIfCancellationRequested();
            totalCount += await RebuildProjectionsForDocumentTypeAsync(mapping, stoppingToken);
        }

        logger.LogInformation("Rebuilt {Count} projections", totalCount);
    }

    private async Task<int> RebuildProjectionsForDocumentTypeAsync(CacheProjectionMapping mapping, CancellationToken stoppingToken)
    {
        using var scope = serviceProvider.CreateScope();
        var documentRepository = scope.ServiceProvider.GetRequiredService<IDocumentRepository>();
        var protoCacheRepository = scope.ServiceProvider.GetRequiredService<IProtoCacheRepository>();

        // Re-read to catch handler updates committed during a rebuild pass.
        var written = new Dictionary<Guid, string>();
        var stable = false;

        for (var pass = 0; pass < MaxRebuildPasses && !stable; pass++)
        {
            stable = pass > 0;

            foreach (var document in await documentRepository.GetAllByTypeAsync(mapping.DocumentType))
            {
                stoppingToken.ThrowIfCancellationRequested();

                var snapshot = JsonSerializer.Serialize(document, mapping.DocumentType);
                if (written.TryGetValue(document.Id, out var previous) && previous == snapshot)
                {
                    continue;
                }

                var projection = mapper.Map(document, mapping.DocumentType, mapping.ProjectionType);
                await protoCacheRepository.SetAsync($"{ProjectionPrefix}{mapping.CacheKeyPrefix}:{document.Id:N}", projection);

                written[document.Id] = snapshot;
                stable = false;
            }
        }

        if (!stable)
        {
            logger.LogWarning("{DocumentType} kept changing during rebuild; relying on handler writes for the latest versions", mapping.DocumentType.Name);
        }

        // The API's DTOs are derived from projections and may predate them, so drop them last.
        foreach (var id in written.Keys)
        {
            await protoCacheRepository.RemoveAsync($"{mapping.CacheKeyPrefix}:details:{id:N}");
        }

        await protoCacheRepository.RemoveAsync($"{mapping.CacheKeyPrefix}:collection");

        logger.LogInformation("Built {Count} for {DocumentType}", written.Count, mapping.DocumentType.Name);
        return written.Count;
    }

    private async Task RebuildSingleProjectionAsync(string cacheKey, CancellationToken stoppingToken)
    {
        if (!TryParseProjectionKey(cacheKey, out var cacheKeyPrefix, out var id))
        {
            return;
        }

        if (!_mappingsByPrefix.TryGetValue(cacheKeyPrefix, out var mapping))
        {
            return;
        }

        using var scope = serviceProvider.CreateScope();
        var documentRepository = scope.ServiceProvider.GetRequiredService<IDocumentRepository>();
        var protoCacheRepository = scope.ServiceProvider.GetRequiredService<IProtoCacheRepository>();

        var document = await documentRepository.GetByIdAndTypeAsync(id, mapping.DocumentType);
        if (document is null)
        {
            await protoCacheRepository.RemoveAsync(cacheKey);
            logger.LogInformation("Removed stale projection key {Key}", cacheKey);
            return;
        }

        stoppingToken.ThrowIfCancellationRequested();

        var projection = mapper.Map(document, mapping.DocumentType, mapping.ProjectionType);
        await protoCacheRepository.SetAsync(cacheKey, projection);

        logger.LogInformation("Rebuilt projection {Key}", cacheKey);
    }

    internal static bool TryParseProjectionKey(string key, out string cacheKeyPrefix, out Guid id)
    {
        cacheKeyPrefix = "";
        id = Guid.Empty;

        if (!key.StartsWith(ProjectionPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        // projections:{prefix}:{guid}
        var rest = key.AsSpan(ProjectionPrefix.Length);
        var colon = rest.IndexOf(':');
        if (colon <= 0) return false;

        if (!Guid.TryParse(rest[(colon + 1)..], out id))
        {
            return false;
        }

        cacheKeyPrefix = rest[..colon].ToString();
        return true;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("Cache invalidation service stopping...");

        connectionMultiplexer.ConnectionRestored -= OnConnectionRestored;

        _queue.Writer.TryComplete();
        _rebuildRequests.Writer.TryComplete();

        if (_sub != null)
        {
            try
            {
                await _sub.UnsubscribeAsync(RedisChannel.Literal("__keyevent@0__:del"));
                await _sub.UnsubscribeAsync(RedisChannel.Literal("__keyevent@0__:expired"));
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error unsubscribing");
            }
        }

        await base.StopAsync(cancellationToken);
    }
}
