using System.Reflection;
using Hellclient.World.Components.Automation;
using Hellclient.World.Features.Services;
using Hellclient.World.Infras.Components;
using Hellclient.World.States;
using Hellclient.World.Types;
using WorldTimer = Hellclient.World.Types.Timer;
using WorldQueue = Hellclient.World.Infras.Components.Queue;

System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
TestTimerIndexes();
await TestQueueTimer();
TestTelnetBuffer();
QueueRegressionTests.Run();
await TelnetRegressionTests.Run();
Console.WriteLine("All regression tests passed.");

static void TestTimerIndexes()
{
    var timers = new Timers();
    for (var i = 0; i < 1000; i++)
    {
        var timer = new WorldTimer { ID = i.ToString(), byuser = i % 2 == 0 };
        Check(timers.AddTimer(timer, false), "add timer");
        Check(timers.RemoveTimer(timer.ID), "remove timer");
    }
    Check(timers.GetTimersByType(true).Count == 0, "removed user timers remain indexed");
    Check(timers.GetTimersByType(false).Count == 0, "removed script timers remain indexed");

    timers.AddTimer(new WorldTimer { ID = "first", Name = "named" }, false);
    timers.AddTimer(new WorldTimer { ID = "second", Name = "named" }, true);
    Check(timers.GetTimersByType(false).Select(t => t.ID).SequenceEqual(["second"]), "replaced timer remains indexed");
    timers.AddTimer(new WorldTimer { ID = "user", byuser = true }, false);
    timers.Flush();
    Check(timers.GetTimersByType(true).Count == 0 && timers.GetTimersByType(false).Count == 0, "flush left timers indexed");

    var oneShot = new WorldTimer { ID = "oneshot", OneShot = true };
    timers.AddTimer(oneShot, false);
    timers.TimerCallback(oneShot);
    Check(timers.GetTimersByType(false).Count == 0, "one-shot timer remains indexed");

    timers.AddTimer(new WorldTimer { ID = "updated" }, false);
    timers.DoUpdateTimer(new WorldTimer { ID = "updated", Temporary = true });
    Check(timers.GetTimersByType(false).Count == 0, "temporary update left timer indexed");
}

static async Task TestQueueTimer()
{
    var queue = new WorldQueue();
    var ticked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    queue.StartTimer(TimeSpan.FromMilliseconds(10), () => ticked.TrySetResult());
    await ticked.Task.WaitAsync(TimeSpan.FromSeconds(5));
    queue.StopTimer();
    queue.StartTimer(TimeSpan.FromHours(1), () => { });
    Check(queue.Timer != null, "queue timer did not restart");
    queue.Close();
    Check(queue.Timer == null, "queue timer not stopped on close");
    queue.StartTimer(TimeSpan.FromHours(1), () => { });
    Check(queue.Timer == null, "queue timer restarted after close");

    var context = new WorldContext
    {
        Connection = new Telnet { Logger = _ => { } },
        Info = new Info { Lines = new Ring<Line>(1), Recent = new Ring<Line>(1), History = new Ring<string>(1) },
        Paths = new WorldPaths(),
        logger = new TestLogger(),
        EngineCreator = _ => throw new NotSupportedException()
    };
    new QueueService().InstallTo(context);
    context.Queue.StartTimer(TimeSpan.FromHours(1), () => { });
    context.EventBus.CloseEvent?.Invoke(null, EventArgs.Empty);
    Check(context.Queue.Timer == null, "close event did not stop queue timer");
    context.Queue.StartTimer(TimeSpan.FromHours(1), () => { });
    Check(context.Queue.Timer == null, "close event allowed queue timer to restart");
}

static void TestTelnetBuffer()
{
    var telnet = new Telnet { Logger = _ => { } };
    var onByte = typeof(Telnet).GetMethod("ProcessByte", BindingFlags.NonPublic | BindingFlags.Instance)!;
    var buffer = new List<byte>();
    var parser = Activator.CreateInstance(typeof(Telnet).GetNestedType("ParserState", BindingFlags.NonPublic)!, [buffer])!;
    var commands = new List<TelnetCommand>();
    var data = new List<byte>();
    telnet.OnCommandReceived += (_, command) => commands.Add(command);
    telnet.OnDataReceived += (_, value) => data.Add(value);
    void Feed(byte value) => onByte.Invoke(telnet, [parser, value]);
    void Begin() { Feed(TelnetCommand.CmdIAC); Feed(TelnetCommand.CmdSubnegotiation); }
    void End() { Feed(TelnetCommand.CmdIAC); Feed(TelnetCommand.CmdEndSubnegotiation); }

    Begin();
    for (var i = 0; i < Telnet.DefaultBufferSize; i++) Feed(42);
    End();
    Check(commands.Count == 1 && commands[0].Data.Length == Telnet.DefaultBufferSize, "maximum-size subnegotiation rejected");

    commands.Clear();
    Begin();
    for (var i = 0; i < Telnet.DefaultBufferSize; i++) Feed(42);
    Feed(TelnetCommand.CmdIAC);
    Feed(TelnetCommand.CmdIAC); // An escaped IAC exceeds the limit.
    Check(buffer.Count == 0, "oversized subnegotiation not cleared");
    Feed(65);
    Feed(TelnetCommand.CmdIAC);
    Feed(TelnetCommand.CmdIAC);
    Feed(66);
    Check(commands.Count == 0 && data.Count == 0, "oversized subnegotiation was published");
    End();
    Feed(67);
    Check(data.SequenceEqual([(byte)67]), "parser did not recover after oversized subnegotiation");

    Begin();
    Feed(42);
    End();
    Check(commands.Count == 1, "subnegotiation did not recover after overflow");

    commands.Clear();
    Begin();
    for (var i = 0; i <= Telnet.DefaultBufferSize; i++) Feed(42);
    Check(buffer.Count == 0, "ordinary byte overflow not cleared");
    End();
    Check(commands.Count == 0, "ordinary byte overflow was published");
}

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

class TestLogger : Hellclient.World.Types.ILogger
{
    public void Log(string message) { }
    public void WorldLog(string world, string message) { }
}
