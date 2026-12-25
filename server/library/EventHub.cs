using System.Collections.Concurrent;
using System.Threading.Channels;

namespace ServerTransfer.Server;

public sealed class EventHub
{
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<Guid, Channel<ServerEvent>>> _subscriptions = new(StringComparer.Ordinal);

    public (Guid Id, ChannelReader<ServerEvent> Reader) Subscribe(string deviceId)
    {
        var channel = Channel.CreateBounded<ServerEvent>(new BoundedChannelOptions(128) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        var id = Guid.NewGuid();
        _subscriptions.GetOrAdd(deviceId, _ => new())[id] = channel;
        return (id, channel.Reader);
    }

    public void Unsubscribe(string deviceId, Guid id)
    {
        if (_subscriptions.TryGetValue(deviceId, out var subscribers) && subscribers.TryRemove(id, out var channel))
            channel.Writer.TryComplete();
    }

    public void Publish(string deviceId, string type, object? data = null)
    {
        if (!_subscriptions.TryGetValue(deviceId, out var subscribers)) return;
        var message = new ServerEvent(type, DateTimeOffset.UtcNow, data);
        foreach (var channel in subscribers.Values) channel.Writer.TryWrite(message);
    }

    public void PublishMany(IEnumerable<string> deviceIds, string type, object? data = null)
    {
        foreach (var deviceId in deviceIds.Distinct(StringComparer.Ordinal)) Publish(deviceId, type, data);
    }
}
