using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

sealed record ShareEvent(string Kind, string? Name = null, string? From = null, string? ClientId = null);

/// <summary>Fans share activity out to every connected browser.</summary>
sealed class EventHub
{
    private readonly ConcurrentDictionary<Guid, Channel<ShareEvent>> _subscribers = new();

    public void Publish(ShareEvent shareEvent)
    {
        foreach (var channel in _subscribers.Values)
        {
            channel.Writer.TryWrite(shareEvent);
        }
    }

    public async IAsyncEnumerable<ShareEvent> Subscribe([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<ShareEvent>(
            new BoundedChannelOptions(100) { FullMode = BoundedChannelFullMode.DropOldest });
        _subscribers[id] = channel;

        // Completing the channel ends the stream normally instead of throwing on every closed tab.
        using var registration = cancellationToken.Register(() => channel.Writer.TryComplete());

        try
        {
            yield return new ShareEvent("connected");

            await foreach (var shareEvent in channel.Reader.ReadAllAsync(CancellationToken.None))
            {
                yield return shareEvent;
            }
        }
        finally
        {
            _subscribers.TryRemove(id, out _);
        }
    }
}
