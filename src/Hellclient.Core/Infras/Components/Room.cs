using Hellclient.Core.Types;

namespace Hellclient.Core.Infras.Components;

public class Room
{
    public string Id { get; set; } = "";
    private readonly object _lock = new();
    private readonly List<IConnection> _conns = new();
    // Expose snapshots so callers cannot mutate the membership without the lock.
    public List<IConnection> Conns => Members();
    public List<IConnection> Members()
    {
        lock (_lock) return new List<IConnection>(_conns);
    }
    public bool Join(IConnection conn)
    {
        lock (_lock)
        {
            if (_conns.Contains(conn)) return false;
            _conns.Add(conn);
            return true;
        }
    }
    public bool Leave(IConnection conn)
    {
        var newid = conn.ID();
        lock (_lock)
        {
            for (int i = 0; i < _conns.Count; i++)
            {
                if (_conns[i].ID() == newid)
                {
                    _conns.RemoveAt(i);
                    return true;
                }
            }
            return false;
        }
    }
    public void Broadcast(byte[] data)
    {
        foreach (var conn in Members())
        {
            conn.Send(data);
        }
    }
}

public class Rooms
{
    private readonly object _lock = new();
    private readonly Dictionary<string, Room> _rooms = [];
    public Dictionary<string, Room> RoomsMap
    {
        get { lock (_lock) return new Dictionary<string, Room>(_rooms); }
    }
    public void Join(string roomId, IConnection conn)
    {
        lock (_lock)
        {
            if (!_rooms.TryGetValue(roomId, out var room))
            {
                room = new Room { Id = roomId };
                _rooms[roomId] = room;
            }
            room.Join(conn);
        }
    }
    public void Leave(string roomId, IConnection conn)
    {
        lock (_lock)
        {
            if (_rooms.TryGetValue(roomId, out var room))
            {
                room.Leave(conn);
                if (room.Members().Count == 0) _rooms.Remove(roomId);
            }
        }
    }
    public void Broadcast(string roomId, byte[] data)
    {
        List<IConnection> members;
        lock (_lock)
        {
            members = _rooms.TryGetValue(roomId, out var room) ? room.Members() : [];
        }
        foreach (var conn in members) conn.Send(data);
    }
}
