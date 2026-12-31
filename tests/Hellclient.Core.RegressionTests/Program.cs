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

Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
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
    await TestCreateWorld(deployment, logger);
    await TestLockOrder(deployment, logger);
    TestFocus(deployment, logger);
    TestConnectionReplacement();
    await TestRoomConcurrency();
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

static async Task TestRoomConcurrency()
{
    var room = new Hellclient.Core.Infras.Components.Room();
    var first = new RoomConnection("first");
    var second = new RoomConnection("second");
    var late = new RoomConnection("late");
    room.Join(first);
    room.Join(second);
    first.OnSend = () => { room.Leave(second); room.Join(late); };
    room.Broadcast([1]);
    Check(first.SendCount == 1 && second.SendCount == 1 && late.SendCount == 0, "room broadcast did not use a membership snapshot");
    room.Members().Clear();
    Check(room.Members().Count == 2, "room membership exposed mutable state");

    var rooms = new Rooms();
    var connections = Enumerable.Range(0, 8).Select(i => new RoomConnection(i.ToString())).ToArray();
    await Task.WhenAll(connections.Select(conn => Task.Run(() =>
    {
        for (var i = 0; i < 2000; i++)
        {
            rooms.Join("room", conn);
            rooms.Broadcast("room", [1]);
            rooms.Leave("room", conn);
        }
    }))).WaitAsync(TimeSpan.FromSeconds(10));
    Check(rooms.RoomsMap.Count == 0, "empty room was not removed");
}

static async Task TestCreateWorld(Deployment deployment, TestLogger logger)
{
    var context = new TitanContext { Deployment = deployment, Logger = logger, WorldFactory = new TestWorldFactory() };
    var titan = new TitanService();
    var original = "existing world content";
    var path = Path.Combine(deployment.WorldsPath, "existing.toml");
    File.WriteAllText(path, original);
    Check(titan.NewWorld(context, "existing") == null && File.ReadAllText(path) == original, "existing world file overwritten");
    var attempts = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => titan.NewWorld(context, "unique"))));
    Check(attempts.Count(w => w != null) == 1, "duplicate world created concurrently");
    Check(File.ReadAllText(Path.Combine(deployment.WorldsPath, "unique.toml")) == "unique", "new world not persisted");
    Check(titan.NewWorld(context, "unique") == null, "open duplicate world accepted");
    var prophet = new ProphetService(new UserPasswordRepo(Path.Combine(deployment.WorldsPath, "auth"))) { TitanService = titan };
    var ctx = new ProphetContext { TitanContext = context, Deployment = deployment };
    var errors = 0;
    context.EventBus.MsgEvent += (_, msg) => { if (msg.Type == "createFail") errors++; };
    var command = new SeparatedCommand { CommandData = Encoding.UTF8.GetBytes("{\"ID\":\"existing\",\"Host\":\"host\",\"Port\":\"23\",\"Charset\":\"utf8\"}") };
    prophet.OnCmdCreateGame(ctx, new FakeConnection(), command);
    Check(errors == 1 && File.ReadAllText(path) == original, "duplicate creation did not report failure");

    var realContext = new TitanContext { Deployment = deployment, Logger = logger, WorldFactory = new WorldFactory(logger) };
    var realWorld = titan.NewWorld(realContext, "real");
    Check(realWorld != null && File.ReadAllText(Path.Combine(deployment.WorldsPath, "real.toml")).Length > 0, "real world creation failed");
    titan.CloseWorld(realContext, "real");
}

static async Task TestLockOrder(Deployment deployment, TestLogger logger)
{
    var context = new TitanContext { Deployment = deployment, Logger = logger, WorldFactory = new TestWorldFactory() };
    var titan = new TitanService();
    var world = DispatchProxy.Create<IWorld, TestWorld>();
    var fake = (TestWorld)(object)world;
    fake.WorldId = "locked";
    context.Worlds["locked"] = world;
    await fake.Gate.WaitAsync();
    try
    {
        fake.LockAccessed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var sort = Task.Run(() => titan.DoSortClients(context, ["locked"]));
        await fake.LockAccessed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var globalLock = Task.Run(() => { lock (context.Worlds) return true; });
        Check(await globalLock.WaitAsync(TimeSpan.FromSeconds(3)), "sorting held global lock while waiting for world lock");
        fake.Gate.Release();
        await sort.WaitAsync(TimeSpan.FromSeconds(3));
    }
    finally { if (fake.Gate.CurrentCount == 0) fake.Gate.Release(); }
}

static void TestFocus(Deployment deployment, TestLogger logger)
{
    var context = new TitanContext { Deployment = deployment, Logger = logger, WorldFactory = new TestWorldFactory() };
    var ctx = new ProphetContext { TitanContext = context, Deployment = deployment, Current = "old" };
    var titan = DispatchProxy.Create<ITitanService, FocusTitan>();
    var spy = (FocusTitan)(object)titan;
    new ProphetService(new UserPasswordRepo(Path.Combine(deployment.WorldsPath, "auth"))) { TitanService = titan }.Change(ctx, "new");
    Check(spy.Events.SequenceEqual(["leave:old", "focus:new"]) && ctx.Current == "new", "focus change notified wrong world");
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
    public TaskCompletionSource? LockAccessed;
    public TaskCompletionSource Broadcast = new(TaskCreationOptions.RunContinuationsAsynchronously);
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        switch (method!.Name)
        {
            case "get_ID": return WorldId;
            case "get_Lock": LockAccessed?.TrySetResult(); return Gate;
            case "get_EventBus": return Bus;
            case "GetTrigger": return new Trigger { ID = "item", byuser = true };
            case "GetAlias": var alias = new Alias { ID = "item" }; alias.SetByUser(true); return alias;
            case "GetTimer": return new Hellclient.World.Types.Timer { ID = "item", byuser = true };
            case "DoDeleteTrigger": case "DoDeleteAlias": case "DoDeleteTimer": Deleted++; return true;
            case "GetAutoSave": return true;
            case "DoEncode": return WorldId;
            case "DoSendBroadcastToScript": Interlocked.Increment(ref BroadcastCount); Broadcast.TrySetResult(); return null;
            case "SetPosition": return null;
            default: throw new NotSupportedException(method.Name);
        }
    }
}

public class FocusTitan : DispatchProxy
{
    public List<string> Events = [];
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name == "LoseFocus") Events.Add("leave:" + args![1]);
        if (method.Name == "Focus") Events.Add("focus:" + args![1]);
        return null;
    }
}

class TestWorldFactory : IWorldFactory
{
    public IWorld CreateWorld(string id, WorldPaths paths)
    {
        var world = DispatchProxy.Create<IWorld, TestWorld>();
        ((TestWorld)(object)world).WorldId = id;
        return world;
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

class RoomConnection(string id) : IConnection
{
    public int SendCount;
    public Action? OnSend;
    public EventHandler<byte[]>? OnMessage { get; set; }
    public EventHandler? OnClose { get; set; }
    public string ID() => id;
    public Task Send(byte[] data) { Interlocked.Increment(ref SendCount); OnSend?.Invoke(); return Task.CompletedTask; }
    public Task Close() => Task.CompletedTask;
}
