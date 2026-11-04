using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Hourglass.Services;

/// <summary>
/// One conversation with the Discord desktop app over its local pipe, the channel games
/// use to report what is being played. Each game needs a session of its own, because
/// Discord ties a connection to the application id it was opened with.
/// </summary>
public sealed class DiscordIpcSession : IDisposable
{
    private const int FrameHandshake = 0;
    private const int FrameMessage = 1;
    private const int FrameClose = 2;
    private const int PipeSlots = 10;
    private const int LargestFrame = 64 * 1024;

    private static readonly TimeSpan ConnectWait = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan ReplyWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan AcknowledgeWait = TimeSpan.FromMilliseconds(500);

    private readonly NamedPipeClientStream _pipe;

    private DiscordIpcSession(NamedPipeClientStream pipe) => _pipe = pipe;

    /// <exception cref="IOException">Discord is not listening or turned the id down.</exception>
    public static async Task<DiscordIpcSession> OpenAsync(string applicationId, CancellationToken cancellationToken)
    {
        // Discord takes the first free slot of ten, so it has to be looked for.
        for (var slot = 0; slot < PipeSlots; slot++)
        {
            var pipe = new NamedPipeClientStream(
                ".", $"discord-ipc-{slot}", PipeDirection.InOut, PipeOptions.Asynchronous);

            try
            {
                await pipe.ConnectAsync((int)ConnectWait.TotalMilliseconds, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                continue;
            }

            var session = new DiscordIpcSession(pipe);

            try
            {
                await session.HandshakeAsync(applicationId, cancellationToken).ConfigureAwait(false);
                return session;
            }
            catch
            {
                session.Dispose();
                throw;
            }
        }

        throw new IOException("Канал Discord не найден");
    }

    public async Task SetActivityAsync(DateTimeOffset startedAt, CancellationToken cancellationToken)
    {
        var request = new
        {
            cmd = "SET_ACTIVITY",
            args = new
            {
                pid = Environment.ProcessId,
                activity = new
                {
                    timestamps = new { start = startedAt.ToUnixTimeMilliseconds() },
                    instance = true
                }
            },
            nonce = Guid.NewGuid().ToString("N")
        };

        await WriteAsync(FrameMessage, JsonSerializer.Serialize(request), cancellationToken).ConfigureAwait(false);

        // The reply carries nothing we act on, and Discord is not always quick with it.
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        patience.CancelAfter(AcknowledgeWait);

        try
        {
            await ReadAsync(patience.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
    }

    public void Dispose() => _pipe.Dispose();

    private async Task HandshakeAsync(string applicationId, CancellationToken cancellationToken)
    {
        var hello = JsonSerializer.Serialize(new { v = 1, client_id = applicationId });
        await WriteAsync(FrameHandshake, hello, cancellationToken).ConfigureAwait(false);

        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        patience.CancelAfter(ReplyWait);

        try
        {
            var (kind, _) = await ReadAsync(patience.Token).ConfigureAwait(false);

            if (kind == FrameClose)
                throw new IOException("Discord отказался от этого приложения");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException("Discord не ответил на приветствие");
        }
    }

    private async Task WriteAsync(int kind, string payload, CancellationToken cancellationToken)
    {
        var body = Encoding.UTF8.GetBytes(payload);
        var frame = new byte[8 + body.Length];

        BinaryPrimitives.WriteInt32LittleEndian(frame, kind);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), body.Length);
        body.CopyTo(frame, 8);

        await _pipe.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        await _pipe.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<(int Kind, string Payload)> ReadAsync(CancellationToken cancellationToken)
    {
        var header = new byte[8];
        await _pipe.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);

        var kind = BinaryPrimitives.ReadInt32LittleEndian(header);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));

        if (length is < 0 or > LargestFrame)
            throw new IOException("Discord прислал кадр неверного размера");

        var body = new byte[length];
        await _pipe.ReadExactlyAsync(body, cancellationToken).ConfigureAwait(false);

        return (kind, Encoding.UTF8.GetString(body));
    }
}
