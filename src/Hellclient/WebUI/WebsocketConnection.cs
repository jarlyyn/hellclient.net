using System.Net.WebSockets;
using System.Text;
using Hellclient.Core.Types;
using Hellclient.World.Infras.Adapters;

namespace Hellclient.WebUI;

public class WebsocketConnection : IConnection
{
    public const int MaxMessageBytes = 4 * 1024 * 1024;
    public WebsocketConnection(System.Net.WebSockets.WebSocket socket)
    {
        _socket = socket;
        id = SimpleID.Instance.GenerateID();
    }
    private string id { get; init; }
    private System.Net.WebSockets.WebSocket _socket { init; get; }
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private int _closed;
    public async Task Run()
    {
        var buffer = new Memory<byte>(new byte[4096]);
        try
        {
            while (_socket.State == WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                ValueWebSocketReceiveResult result;
                do
                {
                    try
                    {
                        result = await _socket.ReceiveAsync(buffer, CancellationToken.None);
                    }
                    catch
                    {
                        return;
                    }
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        return;
                    }
                    if (ms.Length + result.Count > MaxMessageBytes)
                    {
                        await CloseOutput(WebSocketCloseStatus.MessageTooBig, "Message too large");
                        return;
                    }
                    ms.Write(buffer.Span[..result.Count]);

                } while (!result.EndOfMessage);
                ms.Seek(0, SeekOrigin.Begin);
                OnMessage?.Invoke(this, ms.ToArray());
            }
        }
        finally
        {
            await Close();
        }
    }
    public async Task Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        OnClose?.Invoke(this, EventArgs.Empty);
        await CloseOutput(WebSocketCloseStatus.NormalClosure, "");
    }
    private async Task CloseOutput(WebSocketCloseStatus status, string description)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await _sendLock.WaitAsync(timeout.Token);
            try
            {
                if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await _socket.CloseOutputAsync(status, description, timeout.Token);
            }
            finally { _sendLock.Release(); }
        }
        catch (OperationCanceledException) { _socket.Abort(); }
        catch (WebSocketException) { _socket.Abort(); }
        catch (ObjectDisposedException) { }
    }
    public async Task Send(byte[] data)
    {
        try
        {
            await _sendLock.WaitAsync();
            try
            {
                if (Volatile.Read(ref _closed) != 0 || _socket.State != WebSocketState.Open) return;
                await _socket.SendAsync(new ArraySegment<byte>(data), WebSocketMessageType.Text, true, CancellationToken.None);
            }
            finally { _sendLock.Release(); }
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException)
        {
            if (Volatile.Read(ref _closed) == 0)
                Console.Error.WriteLine($"WebSocket send failed: {ex.Message}");
            _socket.Abort();
        }


    }
    public string ID()
    {
        return id;
    }
    public EventHandler<byte[]>? OnMessage { get; set; }
    public EventHandler? OnClose { get; set; }

}
