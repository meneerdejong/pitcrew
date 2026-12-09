using System.Diagnostics;
using System.Net;

namespace PitCrewSharp.Services;

/// <summary>
/// Per-provider rate limiter with sliding window, concurrency control,
/// and exponential backoff retry on 429 responses.
/// </summary>
public class ApiRateLimiter
{
    private readonly record struct ProviderLimits(
        int RequestsPerMinute, int MaxConcurrent, int MaxRetries);

    private static readonly Dictionary<string, ProviderLimits> Limits = new()
    {
        ["openai"]    = new(40, 2, 3),
        ["anthropic"] = new(40, 2, 3),
        ["gemini"]    = new(14, 2, 3),   // Gemini free tier: 15/min, keep margin
        ["openrouter"] = new(40, 2, 3),  // ":free" models are limited to ~20/min upstream; the 429 retry covers that
        ["ollama"]    = new(int.MaxValue, 2, 0),
    };

    private static readonly ProviderLimits DefaultLimits = new(20, 2, 3);

    private readonly Dictionary<string, SemaphoreSlim> _semaphores = new();
    private readonly Dictionary<string, Queue<DateTime>> _requestLog = new();
    private readonly object _lock = new();

    public async Task<T> ExecuteAsync<T>(
        string provider,
        Func<Task<T>> action,
        CancellationToken ct = default)
    {
        var limits = Limits.GetValueOrDefault(provider, DefaultLimits);
        var semaphore = GetSemaphore(provider, limits.MaxConcurrent);

        await semaphore.WaitAsync(ct);
        try
        {
            await WaitForRateWindowAsync(provider, limits.RequestsPerMinute, ct);
            RecordRequest(provider);
            return await ExecuteWithRetryAsync(provider, action, limits.MaxRetries, ct);
        }
        finally
        {
            semaphore.Release();
        }
    }

    private SemaphoreSlim GetSemaphore(string provider, int max)
    {
        lock (_lock)
        {
            if (!_semaphores.TryGetValue(provider, out var sem))
            {
                sem = new SemaphoreSlim(max, max);
                _semaphores[provider] = sem;
                _requestLog[provider] = new Queue<DateTime>();
            }
            return sem;
        }
    }

    private async Task WaitForRateWindowAsync(
        string provider, int maxPerMinute, CancellationToken ct)
    {
        if (maxPerMinute == int.MaxValue) return;

        while (true)
        {
            TimeSpan delay;
            lock (_lock)
            {
                var log = _requestLog[provider];
                var cutoff = DateTime.UtcNow.AddMinutes(-1);
                while (log.Count > 0 && log.Peek() < cutoff)
                    log.Dequeue();

                if (log.Count < maxPerMinute)
                    return; // Within limit

                // Wait until the oldest request falls off the 1-minute window
                var waitUntil = log.Peek().AddMinutes(1);
                delay = waitUntil - DateTime.UtcNow;
                if (delay <= TimeSpan.Zero)
                    return;
            }

            Debug.WriteLine($"[RateLimiter] {provider}: rate window vol, wacht {delay.TotalSeconds:F1}s");
            await Task.Delay(delay, ct);
        }
    }

    private void RecordRequest(string provider)
    {
        lock (_lock)
        {
            if (!_requestLog.ContainsKey(provider))
                _requestLog[provider] = new Queue<DateTime>();
            _requestLog[provider].Enqueue(DateTime.UtcNow);
        }
    }

    private static async Task<T> ExecuteWithRetryAsync<T>(
        string provider,
        Func<Task<T>> action,
        int maxRetries,
        CancellationToken ct)
    {
        int attempt = 0;
        while (true)
        {
            try
            {
                return await action();
            }
            catch (HttpRequestException ex) when (
                attempt < maxRetries && ex.StatusCode == HttpStatusCode.TooManyRequests)
            {
                attempt++;
                var backoffSeconds = Math.Min(Math.Pow(2, attempt), 30);
                Debug.WriteLine(
                    $"[RateLimiter] {provider}: 429 ontvangen, retry {attempt}/{maxRetries} na {backoffSeconds}s");
                await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), ct);
            }
        }
    }
}
