using System.Net.WebSockets;
using System.Text;

namespace Signet.Services;

/// <summary>
/// What a socket opened for the bridge reports back. Text frames only: the WalletConnect relay
/// speaks JSON-RPC.
/// </summary>
public abstract record BridgeWebSocketEvent
{
    public sealed record Open : BridgeWebSocketEvent;
    public sealed record Message(string Text) : BridgeWebSocketEvent;
    public sealed record Closed(string Reason) : BridgeWebSocketEvent;
}

/// <summary>A socket the bridge's <c>NativeWebSocket</c> drives (<c>__signet.websocketOpen/Send/Close</c>).</summary>
public interface IBridgeWebSocket
{
    void Send(string text);
    void Close();
}

/// <summary>
/// Opens a socket for the bridge, or refuses (null). The bridge has none unless it is given
/// one, so only the WalletConnect bridge can open sockets, and only where its factory allows.
/// </summary>
public delegate IBridgeWebSocket? BridgeWebSocketFactory(Uri url, Action<BridgeWebSocketEvent> events);

public static class WalletConnectSocketPolicy
{
    /// <summary>The WalletConnect relay and nothing else: <c>wss://relay.walletconnect.org</c>, default port.</summary>
    public static bool Allows(Uri url) =>
        url.IsAbsoluteUri && url.Scheme == "wss" && url.Host.Equals("relay.walletconnect.org", StringComparison.OrdinalIgnoreCase)
        && (url.IsDefaultPort || url.Port == 443) && url.UserInfo.Length == 0;

    public static readonly BridgeWebSocketFactory Factory = (url, events) => Allows(url) ? new ClientBridgeWebSocket(url, events) : null;
}

/// <summary>
/// <see cref="ClientWebSocket"/> as a bridge socket (upstream's <c>URLSessionBridgeWebSocket</c>):
/// reports open, each text frame (at most 1 MB) and the close, once. No proxy and no cookies.
/// </summary>
public sealed class ClientBridgeWebSocket : IBridgeWebSocket
{
    public const int MaximumMessageSize = 1 << 20;

    private readonly Lock gate = new();
    private readonly Action<BridgeWebSocketEvent> events;
    private readonly ClientWebSocket socket = new();
    private readonly CancellationTokenSource cancel = new();
    private readonly SemaphoreSlim sending = new(1, 1);
    private bool finished;

    public ClientBridgeWebSocket(Uri url, Action<BridgeWebSocketEvent> events)
    {
        this.events = events;
        socket.Options.Proxy = null;
        socket.Options.Cookies = null;
        _ = Run(url);
    }

    public void Send(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        _ = Task.Run(async () =>
        {
            await sending.WaitAsync();
            try { await socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancel.Token); }
            catch (Exception) { Finish("send failed"); }
            finally { sending.Release(); }
        });
    }

    public void Close()
    {
        lock (gate) finished = true;
        try { cancel.Cancel(); } catch (ObjectDisposedException) { }
        socket.Abort();
    }

    private async Task Run(Uri url)
    {
        try
        {
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token))
            {
                connect.CancelAfter(TimeSpan.FromSeconds(30));
                await socket.ConnectAsync(url, connect.Token);
            }
            if (IsFinished) return;
            events(new BridgeWebSocketEvent.Open());
            var buffer = new byte[64 * 1024];
            using var message = new MemoryStream();
            while (true)
            {
                var received = await socket.ReceiveAsync(buffer, cancel.Token);
                if (received.MessageType == WebSocketMessageType.Close) break;
                if (message.Length + received.Count > MaximumMessageSize) break;
                message.Write(buffer, 0, received.Count);
                if (!received.EndOfMessage) continue;
                // Binary frames mean nothing here.
                if (received.MessageType == WebSocketMessageType.Text && !IsFinished)
                    events(new BridgeWebSocketEvent.Message(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length)));
                message.SetLength(0);
            }
        }
        catch (Exception) { }
        Finish("closed");
    }

    private bool IsFinished { get { lock (gate) return finished; } }

    private void Finish(string reason)
    {
        lock (gate)
        {
            if (finished) return;
            finished = true;
        }
        events(new BridgeWebSocketEvent.Closed(reason));
        Close();
    }
}
