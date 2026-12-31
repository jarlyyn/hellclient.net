using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Hellclient.World.Types;

namespace Hellclient.World.Infras.Components;

class TelnetClient
{
    public string ProxyUser { get; set; } = "";
    public string ProxyPassword { get; set; } = "";
    public int ProxyPort { get; set; } = 0;
    public string ProxyHost { get; set; } = "";
    public bool Connected { get => _client.Connected; }

    private TcpClient _client { get; set; } = new TcpClient()
    {
        SendTimeout = 3000
    };

    public void Connect(string hostname, int port)
    {
        if (ProxyHost == "" || ProxyPort == 0)
        {
            _client.Connect(hostname, port);
            return;
        }
        _client.Connect(ProxyHost, ProxyPort);
        try { ExecuteSocks5Handshake(hostname, port); }
        catch { _client.Dispose(); throw; }
    }
    private static void SendAll(Socket socket, byte[] data)
    {
        var sent = 0;
        while (sent < data.Length)
        {
            var count = socket.Send(data, sent, data.Length - sent, SocketFlags.None);
            if (count == 0) throw new IOException("SOCKS5 代理连接已关闭。");
            sent += count;
        }
    }
    private static byte[] ReceiveExactly(Socket socket, int length)
    {
        var data = new byte[length];
        var received = 0;
        while (received < length)
        {
            var count = socket.Receive(data, received, length - received, SocketFlags.None);
            if (count == 0) throw new IOException("SOCKS5 代理连接已关闭。");
            received += count;
        }
        return data;
    }
    private void ExecuteSocks5Handshake(string RemoteHost, int RemotePort)
    {
        Socket socket = _client.Client;
        bool hasAuth = !string.IsNullOrEmpty(ProxyUser);
        byte[] handshake = hasAuth
            ? new byte[] { 0x05, 0x02, 0x00, 0x02 }
            : new byte[] { 0x05, 0x01, 0x00 };
        SendAll(socket, handshake);
        byte[] response = ReceiveExactly(socket, 2);
        if (response[0] != 0x05)
        {
            throw new IOException("SOCKS5 代理服务器握手失败。");
        }
        if (response[1] == 0x02)
        {
            if (!hasAuth) throw new IOException("代理服务器需要账号密码，但未提供。");

            byte[] userBytes = Encoding.UTF8.GetBytes(ProxyUser);
            byte[] passBytes = Encoding.UTF8.GetBytes(ProxyPassword ?? "");
            if (userBytes.Length is < 1 or > 255 || passBytes.Length is < 1 or > 255)
                throw new IOException("SOCKS5 代理用户名或密码长度无效。");
            byte[] authRequest = new byte[3 + userBytes.Length + passBytes.Length];

            authRequest[0] = 0x01;
            authRequest[1] = (byte)userBytes.Length;
            Buffer.BlockCopy(userBytes, 0, authRequest, 2, userBytes.Length);
            int passOffset = 2 + userBytes.Length;
            authRequest[passOffset] = (byte)passBytes.Length;
            Buffer.BlockCopy(passBytes, 0, authRequest, passOffset + 1, passBytes.Length);

            SendAll(socket, authRequest);

            byte[] authResponse = ReceiveExactly(socket, 2);
            if (authResponse[0] != 0x01 || authResponse[1] != 0x00)
            {
                throw new IOException("SOCKS5 代理身份验证失败。");
            }
        }
        else if (response[1] == 0xFF)
        {
            throw new IOException("代理服务器拒绝了客户端的验证方法。");
        }
        else if (response[1] != 0x00)
        {
            throw new IOException("SOCKS5 代理选择了不支持的验证方法。");
        }

        // 3. 发送 CONNECT 请求告知目标地址
        byte[] requestHeader = new byte[] { 0x05, 0x01, 0x00 };
        byte[] addressBytes;
        byte addressType;

        if (IPAddress.TryParse(RemoteHost!, out IPAddress? ipAddress))
        {
            if (ipAddress == null) throw new IOException($"无法解析目标主机的 IP 地址: {RemoteHost}");
            addressBytes = ipAddress.GetAddressBytes();
            addressType = (byte)(ipAddress.AddressFamily == AddressFamily.InterNetwork ? 0x01 : 0x04);
        }
        else
        {
            addressType = 0x03;
            byte[] domainBytes = Encoding.ASCII.GetBytes(RemoteHost);
            if (domainBytes.Length is < 1 or > 255) throw new IOException("SOCKS5 目标域名长度无效。");
            addressBytes = new byte[domainBytes.Length + 1];
            addressBytes[0] = (byte)domainBytes.Length;
            Buffer.BlockCopy(domainBytes, 0, addressBytes, 1, domainBytes.Length);
        }

        if (RemotePort is < 1 or > 65535) throw new IOException("SOCKS5 目标端口无效。");
        byte[] portBytes = BitConverter.GetBytes((ushort)RemotePort);
        if (BitConverter.IsLittleEndian) Array.Reverse(portBytes);

        byte[] connectRequest = new byte[requestHeader.Length + 1 + addressBytes.Length + 2];
        int offset = 0;
        Buffer.BlockCopy(requestHeader, 0, connectRequest, offset, requestHeader.Length); offset += requestHeader.Length;
        connectRequest[offset++] = addressType;
        Buffer.BlockCopy(addressBytes, 0, connectRequest, offset, addressBytes.Length); offset += addressBytes.Length;
        Buffer.BlockCopy(portBytes, 0, connectRequest, offset, 2);

        SendAll(socket, connectRequest);

        // 4. 接收连接响应
        byte[] connectResponse = ReceiveExactly(socket, 4);

        if (connectResponse[0] != 0x05 || connectResponse[1] != 0x00 || connectResponse[2] != 0x00)
        {
            throw new IOException($"无法通过代理连接到目标服务器。错误码: {connectResponse[1]}");
        }
        int addressLength = connectResponse[3] switch
        {
            0x01 => 4,
            0x04 => 16,
            0x03 => ReceiveExactly(socket, 1)[0],
            _ => throw new IOException("SOCKS5 代理返回了无效的地址类型。")
        };
        ReceiveExactly(socket, addressLength + 2);

    }
    public NetworkStream GetStream()
    {
        return _client.GetStream();
    }
    public void Close()
    {
        _client.Close();
    }
    public void Dispose()
    {
        _client.Dispose();
    }
}
public class Telnet : IMudConnection
{
    public const int DefaultBufferSize = 4096;
    public const int StatusNormal = 0;
    public const int StatusIAC = 1;
    public const int StatusCmd = 2;
    public const int StatusSb = 3;
    public const int StatusSbIac = 4;
    private const int StatusSbDiscard = 5;
    private const int StatusSbDiscardIac = 6;
    private readonly object _connectionLock = new();
    private readonly object _stateLock = new();
    private ConnectionSession? _session;
    private long _generation;
    public string Host { get; set; } = "";
    public int Port { get; set; } = 0;
    private sealed class ParserState(List<byte> buffer)
    {
        public readonly List<byte> Buffer = buffer;
        public int Status;
        public byte CurrentCommand;
        public bool Compressed;
    }
    private sealed class ConnectionSession
    {
        public ConnectionSession(TelnetClient client, NetworkStream stream)
        {
            Client = client;
            Stream = stream;
            Token = Cancellation.Token;
        }
        public readonly TelnetClient Client;
        public readonly NetworkStream Stream;
        public readonly CancellationTokenSource Cancellation = new();
        public readonly CancellationToken Token;
        public readonly ParserState Parser = new(new List<byte>());
        public long Generation;
    }
    public required Action<Exception> Logger;
    public EventHandler<byte>? OnDataReceived { get; set; }
    public EventHandler<TelnetCommand>? OnCommandReceived { get; set; }

    public EventHandler? OnDisconnected { get; set; }
    public EventHandler? OnConnected { get; set; }
    private void Publish(byte data)
    {
        OnDataReceived?.Invoke(this, data);
    }
    private static void AppendSubnegotiationByte(ParserState parser, byte data)
    {
        if (parser.Buffer.Count >= DefaultBufferSize)
        {
            parser.Buffer.Clear();
            parser.Status = StatusSbDiscard;
            return;
        }
        parser.Buffer.Add(data);
        parser.Status = StatusSb;
    }
    private void ProcessByte(ParserState parser, byte data)
    {
        switch (parser.Status)
        {
            case StatusNormal:
                if (data == TelnetCommand.CmdIAC)
                {
                    parser.Status = StatusIAC;
                }
                else
                {
                    Publish(data);
                }
                return;
            case StatusIAC:
                if (data == TelnetCommand.CmdIAC)
                {
                    parser.Status = StatusNormal;
                    Publish(data);
                }
                else
                {
                    switch (data)
                    {
                        case TelnetCommand.CmdSubnegotiation:
                            parser.Status = StatusSb;
                            break;
                        case TelnetCommand.CmdDo:
                        case TelnetCommand.CmdDont:
                        case TelnetCommand.CmdWill:
                        case TelnetCommand.CmdWont:
                            parser.CurrentCommand = data;
                            parser.Status = StatusCmd;
                            break;
                        default:
                            parser.Status = StatusNormal;
                            OnCommandReceived?.Invoke(this, new TelnetCommand(data, []));
                            break;
                    }
                }
                return;
            case StatusCmd:
                parser.Status = StatusNormal;
                OnCommandReceived?.Invoke(this, new TelnetCommand(parser.CurrentCommand, [data]));
                return;
            case StatusSb:
                if (data == 0xFF) // IAC
                {
                    parser.Status = StatusSbIac;
                }
                else
                {
                    AppendSubnegotiationByte(parser, data);
                }
                return;
            case StatusSbIac:
                if (data == 0xFF) // IAC
                {
                    AppendSubnegotiationByte(parser, data);
                }
                else if (data == TelnetCommand.CmdEndSubnegotiation)
                {
                    var content = parser.Buffer.ToArray();
                    OnCommandReceived?.Invoke(this, new TelnetCommand(TelnetCommand.CmdSubnegotiation, content));
                    parser.Buffer.Clear();
                    parser.Status = StatusNormal;
                    if (content.Length == 1 && content[0] == TelnetCommand.CmdMCCP2)
                    {
                        parser.Compressed = true;
                    }
                }
                else
                {
                    parser.Buffer.Clear();
                    parser.Status = StatusNormal;
                }
                return;
            case StatusSbDiscard:
                if (data == TelnetCommand.CmdIAC)
                {
                    parser.Status = StatusSbDiscardIac;
                }
                return;
            case StatusSbDiscardIac:
                parser.Status = data == TelnetCommand.CmdEndSubnegotiation ? StatusNormal : StatusSbDiscard;
                return;
        }
    }
    private bool IsCurrent(ConnectionSession session)
    {
        lock (_stateLock) return ReferenceEquals(_session, session);
    }
    private async Task listen(ConnectionSession session)
    {
        Stream dataStream = session.Stream;
        var parser = session.Parser;
        try
        {
            byte[] buffer = new byte[DefaultBufferSize];
            while (!session.Token.IsCancellationRequested && IsCurrent(session))
            {
                int bytesRead = await dataStream.ReadAsync(buffer, session.Token);
                if (bytesRead == 0) break;
                var currentCompressed = parser.Compressed;
                for (int i = 0; i < bytesRead && IsCurrent(session); i++)
                {
                    ProcessByte(parser, buffer[i]);
                    if (currentCompressed != parser.Compressed)
                    {
                        var prefix = buffer.AsMemory(i + 1, bytesRead - i - 1).ToArray();
                        dataStream = new ZLibStream(new PrefixReadStream(prefix, session.Stream), CompressionMode.Decompress);
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (session.Token.IsCancellationRequested) { }
        catch (IOException) { }
        catch (ObjectDisposedException) when (session.Token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (IsCurrent(session)) Logger(ex);
        }
        finally
        {
            bool notify;
            lock (_stateLock)
            {
                notify = ReferenceEquals(_session, session);
                if (notify) _session = null;
            }
            dataStream.Dispose();
            session.Client.Dispose();
            session.Cancellation.Dispose();
            if (notify)
            {
                lock (_stateLock) notify = _session == null && _generation == session.Generation;
                if (notify) OnDisconnected?.Invoke(this, EventArgs.Empty);
            }
        }
    }
    public void Connect(string host, int port, string proxytype, string proxyhost, int proxyport, string proxyusername, string proxypassword)
    {
        lock (_connectionLock)
        {
            Host = host;
            Port = port;
            Disconnect();
            var client = new TelnetClient();
            try
            {
                if (proxytype != "")
                {
                    var pt = proxytype.ToLowerInvariant();
                    if (pt != "socks5" && pt != "socks")
                        throw new NotSupportedException("Only SOCKS5 proxy is supported.");
                    client.ProxyHost = proxyhost;
                    client.ProxyPort = proxyport;
                    client.ProxyUser = proxyusername;
                    client.ProxyPassword = proxypassword;
                }
                client.Connect(host, port);
                var session = new ConnectionSession(client, client.GetStream());
                lock (_stateLock)
                {
                    session.Generation = ++_generation;
                    _session = session;
                }
                try { OnConnected?.Invoke(this, EventArgs.Empty); }
                catch { Disconnect(); throw; }
                finally { _ = Task.Run(() => listen(session)); }
            }
            catch { client.Dispose(); throw; }
        }
    }
    public void Disconnect()
    {
        lock (_connectionLock)
        {
            ConnectionSession? session;
            lock (_stateLock)
            {
                session = _session;
                _session = null;
                if (session != null) _generation++;
                session?.Cancellation.Cancel();
            }
            if (session == null) return;
            session.Client.Dispose();
            OnDisconnected?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task Send(byte[] data)
    {
        ConnectionSession? session;
        lock (_stateLock) session = _session;
        if (session != null) await session.Stream.WriteAsync(data, session.Token);
    }
    public bool IsConnected()
    {
        lock (_stateLock) return _session?.Client.Connected ?? false;
    }
    public async Task SendTelnetCommand(TelnetCommand command)
    {
        await Send(command.ToByteArray());
    }
}

// Replays bytes already read from the socket before continuing with the live stream.
internal sealed class PrefixReadStream(byte[] prefix, Stream stream) : Stream
{
    private int _position;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer)
    {
        if (_position == prefix.Length) return stream.Read(buffer);
        var count = Math.Min(buffer.Length, prefix.Length - _position);
        prefix.AsSpan(_position, count).CopyTo(buffer);
        _position += count;
        return count;
    }
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_position == prefix.Length) return stream.ReadAsync(buffer, cancellationToken);
        var count = Math.Min(buffer.Length, prefix.Length - _position);
        prefix.AsMemory(_position, count).CopyTo(buffer);
        _position += count;
        return ValueTask.FromResult(count);
    }
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    protected override void Dispose(bool disposing) { if (disposing) stream.Dispose(); base.Dispose(disposing); }
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
