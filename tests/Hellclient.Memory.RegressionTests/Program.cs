using System.Net.WebSockets;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using Hellclient.Core.Infras.Components;
using Hellclient.Infras.Components;
using Hellclient.PythonEngine.Features.Services;
using Hellclient.PythonEngine.Features.States;
using Hellclient.WebUI;
using Hellclient.World.Configs;
using Hellclient.World.Cores;
using Hellclient.World.Features.Services;
using Hellclient.World.Infras.Components;
using Hellclient.World.States;
using Hellclient.World.Types;
using Python.Runtime;
using Converter = Hellclient.World.Infras.Components.Convert;

Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
await TestSwitch();
await TestSwitchConnection();
TestLineLimit();
TestMetronomeLimit();
await TestWebsocketLimit();
await WebsocketSendRegression.Run();
if (Environment.GetEnvironmentVariable("PYTHONNET_PYDLL") is { Length: > 0 } pythonDll)
    TestPython(pythonDll);
else
    Console.WriteLine("Python test skipped: set PYTHONNET_PYDLL to run it.");
Console.WriteLine("Memory regression tests passed.");

static async Task TestSwitch()
{
    var old = AppConfig.System.Switch;
    AppConfig.System.Switch = "invalid address";
    try
    {
        var sw = new HellSwitch();
        await sw.Start().WaitAsync(TimeSpan.FromSeconds(3));
        await sw.Stop().WaitAsync(TimeSpan.FromSeconds(3));
        await sw.Start().WaitAsync(TimeSpan.FromSeconds(3));
        await sw.Stop().WaitAsync(TimeSpan.FromSeconds(3));
        var weak = await CreateAndStopSwitch();
        for (var i = 0; i < 3 && weak.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(20);
        }
        Check(!weak.IsAlive, "stopped switch remains rooted");
    }
    finally { AppConfig.System.Switch = old; }
}

static async Task TestSwitchConnection()
{
    var portFinder = new TcpListener(IPAddress.Loopback, 0);
    portFinder.Start();
    var port = ((IPEndPoint)portFinder.LocalEndpoint).Port;
    portFinder.Stop();
    using var listener = new HttpListener();
    listener.Prefixes.Add($"http://127.0.0.1:{port}/");
    listener.Start();
    var old = AppConfig.System.Switch;
    AppConfig.System.Switch = $"ws://127.0.0.1:{port}/";
    var sw = new HellSwitch();
    try
    {
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        sw.OnGlobalMessage += (_, bytes) => received.TrySetResult(Encoding.UTF8.GetString(bytes));
        var start = sw.Start();
        var http = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(5));
        using var socket = (await http.AcceptWebSocketAsync(null)).WebSocket;
        await start.WaitAsync(TimeSpan.FromSeconds(5));
        var buffer = new byte[128];
        var hello = await socket.ReceiveAsync(buffer.AsMemory(), CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Check(Encoding.UTF8.GetString(buffer, 0, hello.Count) == "hello ", "switch did not send hello");
        await socket.SendAsync(Encoding.UTF8.GetBytes("test"), WebSocketMessageType.Text, true, CancellationToken.None);
        Check(await received.Task.WaitAsync(TimeSpan.FromSeconds(5)) == "test", "switch did not receive message");
        sw.Broadcast(Encoding.UTF8.GetBytes("test"));
        var broadcast = await socket.ReceiveAsync(buffer.AsMemory(), CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Check(Encoding.UTF8.GetString(buffer, 0, broadcast.Count) == "broadcast test", "switch did not send broadcast");
        await sw.Stop().WaitAsync(TimeSpan.FromSeconds(5));
        Check(sw.Status() == HellSwitch.StatusDisabled, "switch did not close socket");
    }
    finally
    {
        await sw.Stop();
        AppConfig.System.Switch = old;
    }
}

[MethodImpl(MethodImplOptions.NoInlining)]
static async Task<WeakReference> CreateAndStopSwitch()
{
    var sw = new HellSwitch();
    await sw.Start();
    await sw.Stop();
    return new WeakReference(sw);
}

static void TestLineLimit()
{
    var converter = new Converter { Charset = "utf8" };
    var lines = new List<string>();
    converter.OnLine += (_, line) => lines.Add(line.ToPlainText());
    for (var i = 0; i < Converter.MaxLineBytes; i++) converter.AppendBuffer((byte)'a');
    Check(converter.GetBuffer().Length == Converter.MaxLineBytes, "line limit rejected exact boundary");
    converter.AppendBuffer((byte)'b');
    Check(converter.GetBuffer().Length == 0, "oversized line was not cleared");
    converter.AppendBuffer((byte)'c');
    converter.Publish();
    Check(lines.Count == 0, "oversized line was published");
    converter.AppendBuffer((byte)'x');
    converter.Publish();
    Check(lines.SequenceEqual(["x"]), "line parser did not recover");
    Check(converter._buffer.Capacity < Converter.MaxLineBytes, "large line buffer retained");
}

static WorldContext NewContext() => new()
{
    Connection = new Telnet { Logger = _ => { } },
    Info = new Info { Lines = new Ring<Line>(1), Recent = new Ring<Line>(1), History = new Ring<string>(1) },
    Paths = new WorldPaths(), logger = new TestLogger(), EngineCreator = _ => throw new NotSupportedException()
};

static void TestMetronomeLimit()
{
    var context = NewContext();
    var service = new MetronomeService();
    service.Push(context, [Command.Create(string.Join('\n', Enumerable.Repeat("x", Metronome.MaxQueuedCommands)))], true);
    Check(context.Metronome.Queue.Sum(group => group.Count) == Metronome.MaxQueuedCommands, "queue boundary rejected");
    try { service.Push(context, [Command.Create("extra")], false); throw new Exception("queue overflow accepted"); }
    catch (InvalidOperationException) { }
    Check(context.Metronome.Queue.Sum(group => group.Count) == Metronome.MaxQueuedCommands, "queue overflow changed existing items");
    service.Discard(context, true);
    try { service.Push(context, [Command.Create(new string('x', Metronome.MaxQueuedCharacters + 1))], true); throw new Exception("oversized command accepted"); }
    catch (InvalidOperationException) { }
    Check(context.Metronome.Queue.Count == 0, "oversized group was partially queued");
}

static async Task TestWebsocketLimit()
{
    var exactSocket = new FakeWebSocket(WebsocketConnection.MaxMessageBytes);
    var exact = new WebsocketConnection(exactSocket);
    var received = 0;
    exact.OnMessage += (_, bytes) => received = bytes.Length;
    await exact.Run();
    Check(received == WebsocketConnection.MaxMessageBytes, "websocket exact limit rejected");

    var oversizedSocket = new FakeWebSocket(WebsocketConnection.MaxMessageBytes + 1);
    var oversized = new WebsocketConnection(oversizedSocket);
    var delivered = false;
    oversized.OnMessage += (_, _) => delivered = true;
    await oversized.Run();
    Check(!delivered && oversizedSocket.CloseStatus == WebSocketCloseStatus.MessageTooBig, "oversized websocket message not rejected");
}

static void TestPython(string pythonDll)
{
    Runtime.PythonDLL = pythonDll;
    Python.Runtime.PythonEngine.Initialize();
    using (Py.GIL())
    {
        var context = new PythonEngineContext(System.Reflection.DispatchProxy.Create<IWorld, StubWorld>());
        var service = new PythonScriptService();
        service.InstallTo(context);
        context.Scope.Exec("released = 0\nclass Result:\n def __bool__(self): return True\n def __del__(self):\n  global released\n  released += 1\ndef on_line(line, ansi):\n assert line == 'hello' and ansi == 'ansi'\n return Result()\ndef after(line, ansi): return Result()\ndef trigger(name, line, matches):\n assert name == 'test' and line == 'hello' and matches['word'] == 'value' and matches['0'] == 'first'\n return Result()\n");
        context.Events.OnLine = "on_line";
        context.Events.OnAfterLine = "after";
        for (var i = 0; i < 1000; i++)
        {
            Check(service.OnLine(context, "hello", "ansi"), "python boolean callback changed");
            service.OnAfterLine(context, "hello", "ansi");
        }
        service.OnTrigger(context, new Line { Words = [new Word { Text = "hello" }] },
            new Trigger { Name = "test", Script = "trigger" },
            new MatchResult { Named = new() { ["word"] = "value" }, List = ["full", "first"] });
        using var released = context.Scope.Eval("released");
        Check(released.As<int>() == 2001, "python callback results were not promptly released");
        service.Close(context);
    }
    Python.Runtime.PythonEngine.Shutdown();
}

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

public class StubWorld : System.Reflection.DispatchProxy
{
    protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args) => null;
}

class TestLogger : Hellclient.World.Types.ILogger
{
    public void Log(string message) { }
    public void WorldLog(string world, string message) { }
}

class FakeWebSocket(int size) : WebSocket
{
    private int _remaining = size;
    private WebSocketState _state = WebSocketState.Open;
    private WebSocketCloseStatus? _status;
    public override WebSocketCloseStatus? CloseStatus => _status;
    public override string? CloseStatusDescription => null;
    public override WebSocketState State => _state;
    public override string? SubProtocol => null;
    public override void Abort() => _state = WebSocketState.Aborted;
    public override void Dispose() => _state = WebSocketState.Closed;
    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
    { _status = closeStatus; _state = WebSocketState.Closed; return Task.CompletedTask; }
    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
    { _status = closeStatus; _state = WebSocketState.CloseSent; return Task.CompletedTask; }
    public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
    {
        if (_remaining == 0) { _state = WebSocketState.CloseReceived; return Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true)); }
        var count = Math.Min(buffer.Count, _remaining);
        _remaining -= count;
        return Task.FromResult(new WebSocketReceiveResult(count, WebSocketMessageType.Text, _remaining == 0));
    }
    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) => Task.CompletedTask;
}
