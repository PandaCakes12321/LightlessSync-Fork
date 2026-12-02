namespace LightlessSync.WebAPI.Files;

/// <summary>
/// Client-side adaptive throttling
///
/// See: https://sre.google/sre-book/handling-overload/#eq2101
///
/// p_reject = max(0, (requests - K*accepts) / (requests + 1)), K = 2.
/// Here, requests are completed HTTP responses and accepts are responses that
/// were not rate limited. In-flight requests must not be counted as failures.
/// </summary>
public sealed class AdaptiveThrottle
{
    private const double _k = 2.0;
    private double _responses;
    private double _rateLimitedResponses;
    private readonly Lock _gate = new();

    public void RecordResponse(bool wasRateLimited)
    {
        lock (_gate)
        {
            Decay();
            _responses += 1;
            if (wasRateLimited)
            {
                _rateLimitedResponses += 1;
            }
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _responses = 0;
            _rateLimitedResponses = 0;
        }
    }

    public bool ShouldReject()
    {
        double p;
        lock (_gate)
        {
            Decay();
            p = Math.Max(
                0.0,
                (_k * _rateLimitedResponses - (_k - 1.0) * _responses) / (_responses + 1.0));
        }
        return p > 0 && Random.Shared.NextDouble() < p;
    }

    private void Decay()
    {
        _responses *= 0.99;
        _rateLimitedResponses *= 0.99;
    }
}
