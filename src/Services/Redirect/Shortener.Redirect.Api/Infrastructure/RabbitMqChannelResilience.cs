using System.Net.Sockets;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace Shortener.Redirect.Api.Infrastructure;

internal static class RabbitMqChannelResilience
{
    private static readonly TimeSpan InitialRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);

    public static async Task<IChannel> AcquireChannelAsync(
        Func<IConnection> connectionFactory,
        Func<IChannel, CancellationToken, Task> configureAsync,
        TimeProvider timeProvider,
        ILogger logger,
        string serviceName,
        CancellationToken stoppingToken)
    {
        var delay = InitialRetryDelay;

        while (true)
        {
            IChannel? candidate = null;
            try
            {
                var connection = connectionFactory();
                candidate = await connection.CreateChannelAsync(cancellationToken: stoppingToken);
                await configureAsync(candidate, stoppingToken);
                return candidate;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested && IsTransientException(ex))
            {
                await DisposeQuietlyAsync(candidate, logger);
                logger.LogWarning(
                    ex,
                    "RabbitMQ unavailable for {ServiceName}; retrying in {RetryDelay}",
                    serviceName,
                    delay);
                await Task.Delay(delay, timeProvider, stoppingToken);
                delay = NextDelay(delay);
            }
        }
    }

    public static async Task RunConsumerAsync(
        Func<IConnection> connectionFactory,
        Func<IChannel, CancellationToken, Task> configureConsumerAsync,
        TimeProvider timeProvider,
        ILogger logger,
        string consumerName,
        CancellationToken stoppingToken)
    {
        var delay = InitialRetryDelay;

        while (!stoppingToken.IsCancellationRequested)
        {
            IChannel? channel = null;
            var channelClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            AsyncEventHandler<ShutdownEventArgs> onShutdown = (_, _) =>
            {
                channelClosed.TrySetResult();
                return Task.CompletedTask;
            };

            try
            {
                var connection = connectionFactory();
                channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);
                channel.ChannelShutdownAsync += onShutdown;

                await configureConsumerAsync(channel, stoppingToken);
                delay = InitialRetryDelay;

                if (channel.IsOpen)
                {
                    await channelClosed.Task.WaitAsync(stoppingToken);
                }

                if (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(
                        "RabbitMQ channel closed for {ConsumerName}; recreating in {RetryDelay}",
                        consumerName,
                        delay);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested && IsTransientException(ex))
            {
                logger.LogWarning(
                    ex,
                    "RabbitMQ unavailable for {ConsumerName}; retrying in {RetryDelay}",
                    consumerName,
                    delay);
            }
            finally
            {
                if (channel is not null)
                {
                    channel.ChannelShutdownAsync -= onShutdown;
                }

                await DisposeQuietlyAsync(channel, logger);
            }

            if (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(delay, timeProvider, stoppingToken);
                delay = NextDelay(delay);
            }
        }
    }

    public static async Task DisposeQuietlyAsync(IChannel? channel, ILogger logger)
    {
        if (channel is null)
        {
            return;
        }

        try
        {
            await channel.DisposeAsync();
        }
        catch (Exception ex) when (IsTransientException(ex) || ex is OperationCanceledException)
        {
            logger.LogDebug(ex, "Ignoring error while disposing faulted RabbitMQ channel");
        }
    }

    public static bool IsTransientException(Exception ex) =>
        ex is RabbitMQClientException
            or IOException
            or SocketException
            or TimeoutException
            or ObjectDisposedException;

    private static TimeSpan NextDelay(TimeSpan currentDelay)
    {
        var doubled = TimeSpan.FromTicks(currentDelay.Ticks * 2);
        return doubled > MaxRetryDelay ? MaxRetryDelay : doubled;
    }
}
