using Hellclient.Core.Types;

namespace Hellclient.Core.Infras.Components;

public class Users
{
    public Dictionary<string, IConnection> Identities { get; set; } = [];

    private IConnection? _conn(string id)
    {
        lock (Identities)
            return Identities.TryGetValue(id, out var conn) ? conn : null;
    }
    private void onLogout(string id, IConnection conn)
    {
        conn.Close();
    }
    public void Login(string id, IConnection conn)
    {
        IConnection? oldConn;
        lock (Identities)
        {
            Identities.TryGetValue(id, out oldConn);
            Identities[id] = conn;
        }
        if (oldConn != null && !ReferenceEquals(oldConn, conn)) onLogout(id, oldConn);
    }
    public void Logout(string id, IConnection conn)
    {
        lock (Identities)
        {
            if (Identities.TryGetValue(id, out var user) && ReferenceEquals(user, conn))
                Identities.Remove(id);
        }
    }
    public async Task SendByID(string id, byte[] data)
    {
        if (_conn(id) is IConnection conn)
        {
            await conn.Send(data);
        }
    }
}
