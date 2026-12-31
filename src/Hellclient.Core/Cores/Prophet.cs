using Hellclient.Core.Features.Services;
using Hellclient.Core.Features.States;
using Hellclient.Core.Infras.Components;
using Hellclient.Core.Types;

namespace Hellclient.Core.Cores;

public partial class Prophet
{
    private bool _started;
    public void Init()
    {
        initAdapter();
        initHandlers();
        Context.TitanContext.EventBus.MsgEvent += (sender, msg) => ProphetService.Publish(Context, msg);
        ProphetService.LoadAuth(Context);
        Start();
    }

    public required ProphetContext Context { private get; init; }
    public Rooms Rooms { get => Context.Rooms; }

    public required IProphetService ProphetService { private get; init; }

    public void Start()
    {
        if (_started) return;
        _started = true;
        ProphetService.Start(Context);
    }

    public async Task Stop()
    {
        _started = false;
        Context.TitanContext.HellSwitch.OnGlobalMessage = null;
        Context.TitanContext.HellSwitch.OnSwitchStatusChange = null;
        await Context.TitanContext.HellSwitch.Stop();
    }

    public void Enter(IConnection conn) => ProphetService.Enter(Context, conn);

    public async Task SendToUser(byte[] data) => await ProphetService.SendToUser(Context, data);
    public void OnMessage(ConnectionMessage msg) => Task.Run(() => Context.Handlers.Exec(msg));
    public void OnOpen(IConnection conn) => ProphetService.OnOpen(Context, conn);
    public void OnClose(IConnection conn) => ProphetService.OnClose(Context, conn);
    public string GetCurrent() => ProphetService.GetCurrent(Context);
    public void SetAuth(string username, string password) => ProphetService.SetAuth(Context, username, password);
    public bool CheckAuth(string username, string password) => ProphetService.CheckAuth(Context, username, password);
}
