using System.Collections.Concurrent;
using System.Text.Json;
using Toni.Api.Data;
using Toni.Api.Push;

namespace Toni.Api.Tests;

/// <summary>Collects the notifications the API would send, per push endpoint.</summary>
public class FakePushSender : IPushSender
{
    public ConcurrentQueue<(string Endpoint, PushNote Note)> Sent { get; } = new();
    /// <summary>Endpoints that answer like a browser that unsubscribed.</summary>
    public ConcurrentBag<string> Gone { get; } = [];

    public Task<bool> SendAsync(PushDevice device, string payload, CancellationToken ct)
    {
        if (Gone.Contains(device.Endpoint)) return Task.FromResult(false);
        Sent.Enqueue((device.Endpoint, JsonSerializer.Deserialize<PushNote>(payload, JsonSerializerOptions.Web)!));
        return Task.FromResult(true);
    }

    /// <summary>Waits until the background sender has delivered <paramref name="count"/> notifications.</summary>
    public async Task<List<(string Endpoint, PushNote Note)>> WaitForAsync(int count)
    {
        for (var i = 0; i < 100 && Sent.Count < count; i++) await Task.Delay(20);
        await Task.Delay(50); // nothing more arrives than expected
        return [.. Sent];
    }
}
