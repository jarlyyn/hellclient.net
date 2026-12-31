using System.Net.WebSockets;
using Hellclient.WebUI;

static class WebsocketSendRegression
{
    public static async Task Run()
    {
        using var socket = new BlockingSocket();
        var connection = new WebsocketConnection(socket);
        var first = connection.Send([1]);
        await socket.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var second = connection.Send([2]);
        await Task.Delay(50);
        Check(socket.Calls == 1, "concurrent websocket sends started");
        socket.Release.TrySetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(3));
        Check(socket.MaxActive == 1 && socket.Values.SequenceEqual(new byte[] { 1, 2 }), "websocket sends overlapped or changed order");
        var closed = 0;
        connection.OnClose += (_, _) => closed++;
        await Task.WhenAll(connection.Close(), connection.Close());
        Check(closed == 1 && socket.State == WebSocketState.CloseSent, "websocket close was not idempotent");
    }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

    private sealed class BlockingSocket : WebSocket
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<byte> Values = [];
        public int Calls, Active, MaxActive;
        private WebSocketState _state = WebSocketState.Open;
        public override WebSocketState State => _state;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        public override void Abort() => _state = WebSocketState.Aborted;
        public override void Dispose() => _state = WebSocketState.Closed;
        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken token) => CloseOutputAsync(status, description, token);
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken token)
        { _state = WebSocketState.CloseSent; return Task.CompletedTask; }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken token) => throw new NotSupportedException();
        public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken token)
        {
            Calls++;
            Active++;
            MaxActive = Math.Max(MaxActive, Active);
            Started.TrySetResult();
            await Release.Task;
            Values.Add(buffer.Array![buffer.Offset]);
            Active--;
        }
    }
}
