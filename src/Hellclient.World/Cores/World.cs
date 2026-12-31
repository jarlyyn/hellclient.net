using Hellclient.World.Configs;
using Hellclient.World.Features.WorldServices;
using Hellclient.World.Infras.Components;
using Hellclient.World.States;
using Hellclient.World.Types;

namespace Hellclient.World.Cores;


public partial class World : IWorld
{
    private readonly object _connectionLifecycleLock = new();
    private int _disposed;
    public World(string id, IWorldService service, WorldPaths paths, ILogger logger, Func<IWorld,Func<string, IScriptEngine>> scriptEngineCreatorFactory)
    {
        Context = new WorldContext()
        {
            ID = id,
            Paths = paths,
            Info = new Info()
            {
                Lines = new Ring<Line>(AppConfig.System.MaxLines),
                History = new Ring<string>(AppConfig.System.MaxHistory),
                Recent = new Ring<Line>(AppConfig.System.MaxRecent),
            },
            Connection=new Telnet()
            {
                Logger = (ex) => service.LogService.HandleConnError(Context!, ex)
            },
            logger = logger,
            EngineCreator = scriptEngineCreatorFactory.Invoke(this),
        };
        Service = service;
        Service.InstallTo(Context);

    }
    public void Dispose()
    {
        // Mark closed before scheduling cleanup so a delayed connect cannot start.
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _ = Task.Run(() =>
        {
            // If a connect is already running, close only after it has returned.
            lock (_connectionLifecycleLock) DoCloseServer();
        });
    }
    private IWorldService Service { get; init; }
    public WorldEventBus EventBus { get => Context.EventBus; }
    public Mapper Mapper { get => Context.Mapper; }
    public WorldContext Context { get; init; }
}
