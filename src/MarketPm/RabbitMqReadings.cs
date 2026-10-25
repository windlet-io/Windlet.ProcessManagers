using System.Runtime.CompilerServices;
using System.Threading.Channels;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Windlet.ProcessManagers.MarketPm;

/// <summary>
/// <see cref="IReadings"/> on RabbitMQ: a server-named, exclusive queue bound to the readings exchange, deleted with the
/// connection, read with automatic acknowledgement. A reading is transient: one sent while market-pm was not connected is gone,
/// and the node's next one says the same. The broker closing the connection or the channel, or cancelling the consumer (its
/// queue deleted), ends the stream with its reason.
/// </summary>
public sealed class RabbitMqReadings(MarketPmSettings settings) : IReadings
{
    /// <summary>What is held while market-pm decides: past it the oldest goes, as a node's next reading says the same.</summary>
    private const int Held = 10_000;

    public async IAsyncEnumerable<ReadingSignal> SubscribeAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var factory = new ConnectionFactory { Uri = new Uri(settings.BusLink), AutomaticRecoveryEnabled = false, ClientProvidedName = "windlet-market-pm" };
        await using var connection = await factory.CreateConnectionAsync(ct);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: ct);
        var signals = Channel.CreateBounded<ReadingSignal>(new BoundedChannelOptions(Held) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        Task Closed(object? _, ShutdownEventArgs e)
        {
            signals.Writer.TryComplete(new IOException($"the broker closed market-pm's readings ({e.ReplyText})"));
            return Task.CompletedTask;
        }
        connection.ConnectionShutdownAsync += Closed;
        channel.ChannelShutdownAsync += Closed;

        await channel.ExchangeDeclareAsync(settings.ReadingsExchange, ExchangeType.Fanout, durable: true, cancellationToken: ct);
        var queue = await channel.QueueDeclareAsync(string.Empty, durable: false, exclusive: true, autoDelete: true, cancellationToken: ct);
        await channel.QueueBindAsync(queue.QueueName, settings.ReadingsExchange, string.Empty, cancellationToken: ct);
        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.UnregisteredAsync += (_, _) =>
        {
            signals.Writer.TryComplete(new IOException("the broker cancelled market-pm's readings consumer"));
            return Task.CompletedTask;
        };
        consumer.ReceivedAsync += (_, delivery) =>
        {
            if (ReadingSignal.Read(delivery.BasicProperties.Type, delivery.Body.Span) is { } signal) signals.Writer.TryWrite(signal);
            return Task.CompletedTask;
        };
        await channel.BasicConsumeAsync(queue.QueueName, autoAck: true, consumer, ct);

        yield return new ReadingSignal.Live();
        await foreach (var signal in signals.Reader.ReadAllAsync(ct)) yield return signal;
    }
}
