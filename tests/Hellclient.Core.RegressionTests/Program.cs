using System.Reflection;
using System.Text;
using Hellclient.Core.Features.Repos;
using Hellclient.Core.Features.Services;
using Hellclient.Core.Features.States;
using Hellclient.Core.Infras.Components;
using Hellclient.Core.Types;
using Hellclient.World.Configs;
using Hellclient.World.Cores;
using Hellclient.World.Infras.Components;
using Hellclient.World.Types;

var root = Path.Combine("/tmp/opencode", "hellclient-regression-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var deployment = new Deployment { WorldsPath = root };
    var logger = new TestLogger();
    var context = new TitanContext { Deployment = deployment, Logger = logger, WorldFactory = new WorldFactory(logger) };
    var titan = new TitanService();
    await TestDeleteAndSave(context, titan, root);
    await TestBroadcast(context, titan);
    TestConnectionReplacement();
    await TestCommandOrder(deployment, logger);
    Console.WriteLine("Core regression tests passed.");
}
finally { Directory.Delete(root, true); }

static async Task TestDeleteAndSave(TitanContext context, TitanService titan, string root)
{
    var world = DispatchProxy.Create<IWorld, TestWorld>();
    var fake = (TestWorld)(object)world;
    fake.WorldId = "world";
    context.Worlds["world"] = world;
    var other = DispatchProxy.Create<IWorld, TestWorld>();
    ((TestWorld)(object)other).WorldId = "item";
    context.Worlds["item"] = other;
    foreach (var delete in new Action[]
    {
        () => titan.HandleCmdDeleteAlias(context, "world", "item"),
        () => titan.HandleCmdDeleteTimer(context, "world", "item"),
        () => titan.HandleCmdDeleteTrigger(context, "world", "item")
    })
    {
        File.Delete(Path.Combine(root, "world.toml"));
        await Task.Run(delete).WaitAsync(TimeSpan.FromSeconds(3));
        Check(File.ReadAllText(Path.Combine(root, "world.toml")) == "world", "wrong world saved");
        Check(!File.Exists(Path.Combine(root, "item.toml")), "item ID used as world ID");
    }
    Check(fake.Deleted == 3, "delete did not complete");
}

static async Task TestBroadcast(TitanContext context, TitanService titan)
{
    var worlds = context.Worlds.Values.ToArray();
    foreach (var world in worlds) titan.InstallTo(context, world);
    worlds[0].EventBus.BroadcastEvent?.Invoke(null, Broadcast.CreateBroadcast("channel", "message", false));
    await Task.WhenAll(worlds.Select(w => ((TestWorld)(object)w).Broadcast.Task)).WaitAsync(TimeSpan.FromSeconds(3));
    foreach (var world in worlds)
        Check(((TestWorld)(object)world).BroadcastCount == 1, "broadcast was duplicated or missed");
}

static void TestConnectionReplacement()
{
    var users = new Users();
    var old = new FakeConnection();
    var next = new FakeConnection();
    users.Login("user", old);
    users.Login("user", next);
    users.Logout("user", old);
    Check(ReferenceEquals(users.Identities["user"], next) && next.CloseCount == 0, "old connection logged out its replacement");
    users.Logout("user", next);
    Check(!users.Identities.ContainsKey("user"), "current connection was not removed");
}

static async Task TestCommandOrder(Deployment deployment, TestLogger logger)
{
    var titan = new TitanContext { Deployment = deployment, Logger = logger, WorldFactory = new WorldFactory(logger) };
    var ctx = new ProphetContext { TitanContext = titan, Deployment = deployment };
    var service = new ProphetService(new UserPasswordRepo(Path.Combine(deployment.WorldsPath, "auth")));
    using var firstStarted = new ManualResetEventSlim();
    using var releaseFirst = new ManualResetEventSlim();
    var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    ctx.Handlers.RegisterHandler("first", (_, _) => { firstStarted.Set(); releaseFirst.Wait(); });
    ctx.Handlers.RegisterHandler("second", (_, _) => second.TrySetResult());
    var conn = new FakeConnection();
    service.Enter(ctx, conn);
    try
    {
        conn.OnMessage?.Invoke(conn, Encoding.UTF8.GetBytes("first"));
        Check(firstStarted.Wait(TimeSpan.FromSeconds(3)), "first command did not start");
        conn.OnMessage?.Invoke(conn, Encoding.UTF8.GetBytes("second"));
        await Task.Delay(100);
        Check(!second.Task.IsCompleted, "commands executed concurrently");
        releaseFirst.Set();
        await second.Task.WaitAsync(TimeSpan.FromSeconds(3));
    }
    finally { releaseFirst.Set(); await conn.Close(); }
}

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

public class TestWorld : DispatchProxy
{
    public string WorldId = "";
    public SemaphoreSlim Gate = new(1, 1);
    public WorldEventBus Bus = new();
    public int Deleted;
    public int BroadcastCount;
    public TaskCompletionSource Broadcast = new(TaskCreationOptions.RunContinuationsAsynchronously);
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        switch (method!.Name)
        {
            case "get_ID": return WorldId;
            case "get_Lock": return Gate;
            case "get_EventBus": return Bus;
            case "GetTrigger": return new Trigger { ID = "item", byuser = true };
            case "GetAlias": var alias = new Alias { ID = "item" }; alias.SetByUser(true); return alias;
            case "GetTimer": return new Hellclient.World.Types.Timer { ID = "item", byuser = true };
            case "DoDeleteTrigger": case "DoDeleteAlias": case "DoDeleteTimer": Deleted++; return true;
            case "GetAutoSave": return true;
            case "DoEncode": return WorldId;
            case "DoSendBroadcastToScript": Interlocked.Increment(ref BroadcastCount); Broadcast.TrySetResult(); return null;
            default: throw new NotSupportedException(method.Name);
        }
    }
}

class TestLogger : Hellclient.World.Types.ILogger
{
    public void Log(string message) { }
    public void WorldLog(string world, string message) { }
}

class FakeConnection : IConnection
{
    public int CloseCount;
    public EventHandler<byte[]>? OnMessage { get; set; }
    public EventHandler? OnClose { get; set; }
    public string ID() => "test";
    public Task Send(byte[] data) => Task.CompletedTask;
    public Task Close() { CloseCount++; OnClose?.Invoke(this, EventArgs.Empty); return Task.CompletedTask; }
}
