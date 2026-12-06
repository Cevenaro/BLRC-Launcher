using System.Collections.Concurrent;
using System.Net;
using BlrClientUpdate.Server.Configuration;

namespace BlrClientUpdate.Server.Security;

/// <summary>
/// Lightweight thread-safe per-IP sliding-subbucket rate limiter with automatic stale bucket cleanup.
/// </summary>
public sealed class SlidingRateLimiter
{
    public const int DefaultMaxBuckets = 50_000;

    private readonly ConcurrentDictionary<string, IpWindowBucket> _buckets = new(StringComparer.Ordinal);
    private readonly object _evictionSync = new();
    private readonly TimeSpan _window;
    private readonly int _maxBuckets;
    private long _operationCounter;

    public SlidingRateLimiter()
        : this(window: null, maxBuckets: DefaultMaxBuckets)
    {
    }

    public SlidingRateLimiter(TimeSpan? window, int maxBuckets = DefaultMaxBuckets)
    {
        if (maxBuckets < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBuckets), maxBuckets, "maxBuckets must be at least 1.");
        }

        _window = window ?? TimeSpan.FromMinutes(1);
        _maxBuckets = maxBuckets;
    }

    public int BucketCount => _buckets.Count;

    public bool TryAcquire(string bucketScope, string clientIp, int maxRequestsPerWindow, out int retryAfterSeconds)
    {
        retryAfterSeconds = 0;
        if (maxRequestsPerWindow <= 0)
        {
            return true;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        long nowTicks = now.UtcTicks;
        long windowTicks = _window.Ticks;

        string key = $"{bucketScope}:{clientIp}";
        if (!_buckets.TryGetValue(key, out IpWindowBucket? bucket))
        {
            if (_buckets.Count >= _maxBuckets)
            {
                EvictToCapacity(nowTicks, windowTicks);
            }

            bucket = _buckets.GetOrAdd(key, static _ => new IpWindowBucket());
        }

        bool allowed = bucket.TryAcquire(nowTicks, windowTicks, maxRequestsPerWindow, out retryAfterSeconds);

        if ((Interlocked.Increment(ref _operationCounter) & 0x3FF) == 0)
        {
            EvictExpired(nowTicks - (windowTicks * 2));
        }

        return allowed;
    }

    public static string ResolveClientIp(HttpContext context, IReadOnlyList<IPNetwork> trustedProxies)
    {
        IPAddress? remoteIp = context.Connection.RemoteIpAddress;
        if (remoteIp is not null)
        {
            remoteIp = ServerOptions.NormalizeIpAddress(remoteIp);
        }

        bool isTrustedProxy = ServerOptions.MatchesAnyNetwork(remoteIp, trustedProxies);
        if (isTrustedProxy)
        {
            string? cfIp = context.Request.Headers["CF-Connecting-IP"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(cfIp) && IPAddress.TryParse(cfIp.Trim(), out IPAddress? parsedCf))
            {
                return ServerOptions.NormalizeIpAddress(parsedCf).ToString();
            }

            string? xRealIp = context.Request.Headers["X-Real-IP"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(xRealIp) && IPAddress.TryParse(xRealIp.Trim(), out IPAddress? parsedReal))
            {
                return ServerOptions.NormalizeIpAddress(parsedReal).ToString();
            }

            // Walk X-Forwarded-For right-to-left, skipping trusted proxy hops, and return the first untrusted hop.
            var xffValues = context.Request.Headers["X-Forwarded-For"];
            if (xffValues.Count > 0)
            {
                var hops = new List<string>();
                for (int h = 0; h < xffValues.Count; h++)
                {
                    string? rawHeader = xffValues[h];
                    if (string.IsNullOrWhiteSpace(rawHeader))
                    {
                        continue;
                    }

                    foreach (string part in rawHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        hops.Add(part);
                    }
                }

                for (int i = hops.Count - 1; i >= 0; i--)
                {
                    if (!IPAddress.TryParse(hops[i], out IPAddress? parsedHop))
                    {
                        // Stop at malformed entries rather than trusting spoofed hops to the left.
                        break;
                    }

                    IPAddress normalizedHop = ServerOptions.NormalizeIpAddress(parsedHop);
                    if (!ServerOptions.MatchesAnyNetwork(normalizedHop, trustedProxies))
                    {
                        return normalizedHop.ToString();
                    }
                }
            }
        }

        return remoteIp?.ToString() ?? "local";
    }

    private void EvictExpired(long cutoffTicks)
    {
        foreach ((string key, IpWindowBucket bucket) in _buckets)
        {
            if (bucket.LastSeenTicks < cutoffTicks)
            {
                _buckets.TryRemove(key, out _);
            }
        }
    }

    private void EvictToCapacity(long nowTicks, long windowTicks)
    {
        lock (_evictionSync)
        {
            if (_buckets.Count < _maxBuckets)
            {
                return;
            }

            // First evict any buckets whose sliding window has fully elapsed.
            EvictExpired(nowTicks - windowTicks);
            if (_buckets.Count < _maxBuckets)
            {
                return;
            }

            // Still at capacity (e.g. rotating spoofed IPs): evict oldest entries to make headroom.
            int targetCount = Math.Max(0, _maxBuckets - Math.Max(1, _maxBuckets / 10));
            int toEvict = _buckets.Count - targetCount;
            if (toEvict <= 0)
            {
                return;
            }

            KeyValuePair<string, IpWindowBucket>[] oldest = _buckets
                .OrderBy(static kv => kv.Value.LastSeenTicks)
                .Take(toEvict)
                .ToArray();

            for (int i = 0; i < oldest.Length; i++)
            {
                _buckets.TryRemove(oldest[i].Key, out _);
            }
        }
    }

    private sealed class IpWindowBucket
    {
        private readonly object _sync = new();
        private readonly Queue<long> _timestamps = new();
        private long _lastSeenTicks;

        public long LastSeenTicks => Volatile.Read(ref _lastSeenTicks);

        public bool TryAcquire(long nowTicks, long windowTicks, int limit, out int retryAfterSeconds)
        {
            lock (_sync)
            {
                Volatile.Write(ref _lastSeenTicks, nowTicks);
                long cutoff = nowTicks - windowTicks;
                while (_timestamps.Count > 0 && _timestamps.Peek() <= cutoff)
                {
                    _timestamps.Dequeue();
                }

                if (_timestamps.Count >= limit)
                {
                    long oldest = _timestamps.Peek();
                    long remainingTicks = Math.Max(TimeSpan.TicksPerSecond, (oldest + windowTicks) - nowTicks);
                    retryAfterSeconds = (int)Math.Ceiling((double)remainingTicks / TimeSpan.TicksPerSecond);
                    return false;
                }

                _timestamps.Enqueue(nowTicks);
                retryAfterSeconds = 0;
                return true;
            }
        }
    }
}
