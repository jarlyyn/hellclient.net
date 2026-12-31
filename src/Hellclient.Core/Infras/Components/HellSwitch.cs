namespace Hellclient.Core.Infras.Components;

using System.Net.WebSockets;
using System.Text;
using Hellclient.World.Configs;

public class HellSwitch
{
    public static readonly byte[] CmdBroadcast = Encoding.UTF8.GetBytes("broadcast ");
    public static readonly byte[] CmdHello = Encoding.UTF8.GetBytes("hello ");
    public static readonly byte[] CmdPing = Encoding.UTF8.GetBytes("ping ");
    public const int StatusDisabled = 0;
    public const int StatusDisconnected = 1;
    public const int StatusConnected = 2;
    public static readonly TimeSpan ReconnectDuration = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan PingDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(10);
    private readonly SemaphoreSlim Lock = new(1, 1);
    private readonly object _lifecycleLock = new();
    private CancellationTokenSource? _lifetime;
    private Task? _pingTask;
    private Task? _reconnectTask;
    private CancellationTokenSource? _connectionLifetime;
    private volatile ClientWebSocket? _conn;

    public int Status()
    {
        var conn = _conn;
        if (conn == null) return StatusDisabled;
        return conn.State == WebSocketState.Open ? StatusConnected : StatusDisconnected;
    }

    public void Ping() => Send(CmdPing);

    public void Broadcast(byte[] msg)
    {
        using var ms = new MemoryStream();
        ms.Write(CmdBroadcast);
        ms.Write(msg);
        Send(ms.ToArray());
    }

    private void Send(byte[] msg)
    {
        CancellationToken token;
        lock (_lifecycleLock)
        {
            if (_lifetime == null || _conn == null) return;
            token = _lifetime.Token;
        }
        _ = SendAsync(msg, token);
    }

    private async Task SendAsync(byte[] msg, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(OperationTimeout);
        try
        {
            await Lock.WaitAsync(timeout.Token);
            try
            {
                if (_conn?.State == WebSocketState.Open)
                {
                    await _conn.SendAsync(new ArraySegment<byte>(msg), WebSocketMessageType.Text, true, timeout.Token);
                }
            }
            finally { Lock.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task RunTimer(TimeSpan interval, CancellationToken token, Func<CancellationToken, Task> action)
    {
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(token)) await action(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public Task Start()
    {
        CancellationTokenSource lifetime;
        CancellationToken token;
        lock (_lifecycleLock)
        {
            if (_lifetime == null)
            {
                _lifetime = new CancellationTokenSource();
                var generation = _lifetime;
                var generationToken = generation.Token;
                _pingTask = RunTimer(PingDuration, generationToken, _ => { Ping(); return Task.CompletedTask; });
                _reconnectTask = RunTimer(ReconnectDuration, generationToken, t => Connect(generation, t));
            }
            lifetime = _lifetime;
            token = lifetime.Token;
        }
        return Connect(lifetime, token);
    }

    private async Task Connect(CancellationTokenSource lifetime, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(OperationTimeout);
        bool connected = false;
        bool failed = false;
        try
        {
            await Lock.WaitAsync(timeout.Token);
            try
            {
                if (token.IsCancellationRequested || _conn != null || AppConfig.System.Switch == "") return;
                var uri = new Uri(AppConfig.System.Switch);
                var conn = new ClientWebSocket();
                try
                {
                    if (uri.UserInfo != "")
                        conn.Options.SetRequestHeader("Authorization", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(uri.UserInfo)));
                    await conn.ConnectAsync(uri, timeout.Token);
                    _conn = conn;
                    _connectionLifetime = lifetime;
                    connected = true;
                    _ = Listen(conn, token);
                }
                catch { conn.Dispose(); throw; }
            }
            finally { Lock.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { failed = true; }
        if (connected) OnSwitchStatusChange?.Invoke(this, StatusConnected);
        else if (failed) OnSwitchStatusChange?.Invoke(this, StatusDisconnected);
    }

    private async Task Listen(ClientWebSocket conn, CancellationToken token)
    {
        var buffer = new byte[4096];
        Send(CmdHello);
        try
        {
            while (conn.State == WebSocketState.Open)
            {
                var result = await conn.ReceiveAsync(new ArraySegment<byte>(buffer), token);
                if (result.MessageType == WebSocketMessageType.Close) break;
                if (result.MessageType == WebSocketMessageType.Text)
                    OnGlobalMessage?.Invoke(this, buffer.Take(result.Count).ToArray());
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            await Lock.WaitAsync();
            try
            {
                if (ReferenceEquals(_conn, conn))
                {
                    _conn = null;
                    _connectionLifetime = null;
                }
                conn.Dispose();
            }
            finally { Lock.Release(); }
        }
        if (!token.IsCancellationRequested) OnSwitchStatusChange?.Invoke(this, StatusDisconnected);
    }

    public async Task Stop()
    {
        CancellationTokenSource? lifetime;
        Task? pingTask;
        Task? reconnectTask;
        lock (_lifecycleLock)
        {
            lifetime = _lifetime;
            if (lifetime == null) return;
            _lifetime = null;
            pingTask = _pingTask;
            reconnectTask = _reconnectTask;
            _pingTask = null;
            _reconnectTask = null;
            lifetime.Cancel();
        }
        await Lock.WaitAsync();
        try
        {
            if (ReferenceEquals(_connectionLifetime, lifetime))
            {
                _conn?.Abort();
                _conn?.Dispose();
                _conn = null;
                _connectionLifetime = null;
            }
        }
        finally { Lock.Release(); }
        await Task.WhenAll(pingTask!, reconnectTask!);
        lifetime.Dispose();
    }

    public EventHandler<byte[]>? OnGlobalMessage { get; set; }
    public EventHandler<int>? OnSwitchStatusChange { get; set; }
}
