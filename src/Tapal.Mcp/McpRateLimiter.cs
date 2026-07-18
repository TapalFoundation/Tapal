namespace Tapal.Mcp;

public interface IMcpRateLimiter
{
    bool TryConsume(
        AgentClient client,
        DateTimeOffset now,
        out TimeSpan retryAfter);
}

public sealed class InMemoryMcpRateLimiter : IMcpRateLimiter
{
    private readonly object gate = new();
    private readonly Dictionary<string, Queue<DateTimeOffset>> callsByClient = new(StringComparer.Ordinal);

    public bool TryConsume(
        AgentClient client,
        DateTimeOffset now,
        out TimeSpan retryAfter)
    {
        var limit = Math.Max(1, client.Policy.RequestsPerMinute);
        var windowStart = now - TimeSpan.FromMinutes(1);

        lock (gate)
        {
            if (!callsByClient.TryGetValue(client.Id, out var calls))
            {
                calls = new Queue<DateTimeOffset>();
                callsByClient[client.Id] = calls;
            }

            while (calls.Count > 0 && calls.Peek() <= windowStart)
            {
                calls.Dequeue();
            }

            if (calls.Count >= limit)
            {
                retryAfter = TimeSpan.FromMinutes(1) - (now - calls.Peek());
                return false;
            }

            calls.Enqueue(now);
            retryAfter = TimeSpan.Zero;
            return true;
        }
    }
}
