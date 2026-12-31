using Hellclient.World.Features.Services;
using Hellclient.World.Infras.Components;
using Hellclient.World.States;
using Hellclient.World.Types;
using System.Text;

static class QueueRegressionTests
{
    public static void Run()
    {
        var context = new WorldContext
        {
            Connection = new Telnet { Logger = _ => { } },
            Info = new Info { Lines = new Ring<Line>(1), Recent = new Ring<Line>(1), History = new Ring<string>(1) },
            Paths = new WorldPaths(), logger = new QueueTestLogger(), EngineCreator = _ => throw new NotSupportedException()
        };
        var queue = new QueueService();
        context.Queue.Pending = true;
        queue.Append(context, Command.Create("north\nsouth"));
        Check(context.Queue.List.Select(c => c.Message).SequenceEqual(["north", "south"]), "multi-line queue was not split");
        context.Queue.List[0].Locked = true;
        Check(queue.Flush(context, false) == 1, "non-forced flush count");
        Check(context.Queue.List.Count == 1 && context.Queue.List[0].Message == "north", "locked queue item was discarded");
        Check(queue.Flush(context, true) == 1 && context.Queue.List.Count == 0 && !context.Queue.Pending, "forced flush");

        var metronome = new MetronomeService();
        var locked = Command.Create("locked"); locked.Locked = true;
        context.Metronome.Queue.Add([locked, Command.Create("free")]);
        Check(metronome.Discard(context, false), "partial metronome discard not reported");
        Check(context.Metronome.Queue.Count == 1 && context.Metronome.Queue[0].SequenceEqual([locked]), "metronome locked item not preserved");
        Check(!metronome.Discard(context, false), "unchanged metronome reported a discard");
        Check(metronome.Discard(context, true) && context.Metronome.Queue.Count == 0, "forced metronome discard");

        var connection = new RecordingConnection();
        context.Connection = connection;
        context.Config.Data.Charset = "utf8";
        context.Config.Data.QueueDelay = 0;
        queue.Append(context, Command.Create("north\nsouth"));
        Check(Encoding.UTF8.GetString(connection.Bytes.ToArray()) == "north\rsouth\r", "multi-line commands were not sent exactly once");
    }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private sealed class QueueTestLogger : Hellclient.World.Types.ILogger
    {
        public void Log(string message) { }
        public void WorldLog(string world, string message) { }
    }
    private sealed class RecordingConnection : IMudConnection
    {
        public readonly List<byte> Bytes = [];
        public string Host { get; set; } = "";
        public int Port { get; set; }
        public EventHandler<byte>? OnDataReceived { get; set; }
        public EventHandler<TelnetCommand>? OnCommandReceived { get; set; }
        public EventHandler? OnDisconnected { get; set; }
        public EventHandler? OnConnected { get; set; }
        public void Connect(string host, int port, string proxytype, string proxyhost, int proxyport, string proxyusername, string proxypassword) { }
        public void Disconnect() { }
        public bool IsConnected() => true;
        public Task Send(byte[] data) { Bytes.AddRange(data); return Task.CompletedTask; }
        public Task SendTelnetCommand(TelnetCommand command) => Send(command.ToByteArray());
    }
}
