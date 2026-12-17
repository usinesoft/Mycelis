using System.Net.Sockets;

namespace Mycelis.Mesh;

/// <summary>
/// One client connection to one node: the client handshake, then one request and its response at a time. Used through
/// a <see cref="NodeConnectionPool"/>, which gives it to one caller at a time.
/// </summary>
internal sealed class MeshConnection : IDisposable
{
    private readonly TcpClient client;
    private readonly NetworkStream stream;

    private MeshConnection(NodeAddress node, TcpClient client, object generation)
    {
        Node = node;
        this.client = client;
        stream = client.GetStream();
        Generation = generation;
    }

    public NodeAddress Node { get; }

    /// <summary>The pool generation it was opened in: a connection from before the node was marked down is not reused.</summary>
    public object Generation { get; }

    /// <summary>Connects to <paramref name="node"/> and sends the client handshake, within <see cref="MeshClientOptions.ConnectTimeout"/>.</summary>
    public static async Task<MeshConnection> OpenAsync(NodeAddress node, object generation, MeshClientOptions options, CancellationToken cancellationToken)
    {
        var client = new TcpClient(node.Address.AddressFamily) { NoDelay = true };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(options.ConnectTimeout);
            await client.ConnectAsync(node.ToEndPoint(), timeout.Token).ConfigureAwait(false);
            await MessageFraming.WriteAsync(client.GetStream(), Handshake.CreateClient(), timeout.Token).ConfigureAwait(false);
            return new MeshConnection(node, client, generation);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Sends one request frame and returns the body of the first <paramref name="expected"/> frame, within
    /// <see cref="MeshClientOptions.RequestTimeout"/>. After any exception the stream may hold part of a frame: the
    /// connection must not be reused.
    /// </summary>
    /// <param name="wait">Time allowed for the answer, instead of <see cref="MeshClientOptions.RequestTimeout"/>.</param>
    /// <exception cref="TimeoutException">No answer within the request timeout.</exception>
    public async Task<byte[]> ExchangeAsync(
        MessageKind request, ReadOnlyMemory<byte> body, MessageKind expected, MeshClientOptions options, CancellationToken cancellationToken, TimeSpan? wait = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(wait ?? options.RequestTimeout);
        try
        {
            await MessageFraming.WriteAsync(stream, request, body, timeout.Token).ConfigureAwait(false);
            while (true)
            {
                var frame = await MessageFraming.ReadAsync(stream, options.MaxMessageSize, timeout.Token).ConfigureAwait(false)
                    ?? throw new IOException("The node closed the connection.");

                if (frame.Length > 0 && (MessageKind)frame[0] == expected)
                {
                    return frame[1..];
                }
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"{Node} did not answer within {(wait ?? options.RequestTimeout).TotalSeconds:0.###} s.", ex);
        }
    }

    public void Dispose() => client.Dispose();
}
