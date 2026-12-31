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
    private TelnetClient _client { get; set; } = new TelnetClient();
    private CancellationTokenSource _cts = new CancellationTokenSource();
    public string Host { get; set; } = "";
    public int Port { get; set; } = 0;
    private List<byte> _buffer = new();
    private int status = StatusNormal;
    private byte currentcmd = 0;
    public required Action<Exception> Logger;
    public EventHandler<byte>? OnDataReceived { get; set; }
    public EventHandler<TelnetCommand>? OnCommandReceived { get; set; }

    public EventHandler? OnDisconnected { get; set; }
    public EventHandler? OnConnected { get; set; }
    private bool Compressed = false;
    private void reset()
    {
        Compressed = false;
        _buffer.Clear();
        status = StatusNormal;
    }
    private void Publish(byte data)
    {
        OnDataReceived?.Invoke(this, data);
    }
    private void StartCompress()
    {
        if (!Compressed)
        {
            Compressed = true;
        }
    }
    private void AppendSubnegotiationByte(byte data)
    {
        if (_buffer.Count >= DefaultBufferSize)
        {
            _buffer.Clear();
            status = StatusSbDiscard;
            return;
        }
        _buffer.Add(data);
        status = StatusSb;
    }
    private void OnByte(byte data)
    {
        switch (status)
        {
            case StatusNormal:
                if (data == TelnetCommand.CmdIAC)
                {
                    status = StatusIAC;
                }
                else
                {
                    Publish(data);
                }
                return;
            case StatusIAC:
                if (data == TelnetCommand.CmdIAC)
                {
                    status = StatusNormal;
                    Publish(data);
                }
                else
                {
                    switch (data)
                    {
                        case TelnetCommand.CmdSubnegotiation:
                            status = StatusSb;
                            break;
                        case TelnetCommand.CmdDo:
                        case TelnetCommand.CmdDont:
                        case TelnetCommand.CmdWill:
                        case TelnetCommand.CmdWont:
                            currentcmd = data;
                            status = StatusCmd;
                            break;
                        default:
                            status = StatusNormal;
                            OnCommandReceived?.Invoke(this, new TelnetCommand(data, []));
                            break;
                    }
                }
                return;
            case StatusCmd:
                status = StatusNormal;
                OnCommandReceived?.Invoke(this, new TelnetCommand(currentcmd, [data]));
                return;
            case StatusSb:
                if (data == 0xFF) // IAC
                {
                    status = StatusSbIac;
                }
                else
                {
                    AppendSubnegotiationByte(data);
                }
                return;
            case StatusSbIac:
                if (data == 0xFF) // IAC
                {
                    AppendSubnegotiationByte(data);
                }
                else if (data == TelnetCommand.CmdEndSubnegotiation)
                {
                    var content = _buffer.ToArray();
                    OnCommandReceived?.Invoke(this, new TelnetCommand(TelnetCommand.CmdSubnegotiation, content));
                    _buffer.Clear();
                    status = StatusNormal;
                    if (content.Length == 1 && content[0] == TelnetCommand.CmdMCCP2)
                    {
                        StartCompress();
                    }
                }
                else
                {
                    _buffer.Clear();
                    status = StatusNormal;
                }
                return;
            case StatusSbDiscard:
                if (data == TelnetCommand.CmdIAC)
                {
                    status = StatusSbDiscardIac;
                }
                return;
            case StatusSbDiscardIac:
                status = data == TelnetCommand.CmdEndSubnegotiation ? StatusNormal : StatusSbDiscard;
                return;
        }
    }
    private void Connected()
    {
        reset();
        OnConnected?.Invoke(this, EventArgs.Empty);
    }
    private void Disconnected()
    {
        OnDisconnected?.Invoke(this, EventArgs.Empty);
    }
    private Stream? DataStream = null;
    private async Task listen()
    {
        _cts = new CancellationTokenSource();
        using (NetworkStream rawstream = _client.GetStream())
        {
            DataStream = rawstream;
            byte[] buffer = new byte[DefaultBufferSize];
            try
            {
                while (_client.Connected)
                {
                    int bytesRead = await DataStream.ReadAsync(buffer, 0, buffer.Length);


                    if (bytesRead == 0)
                    {
                        break;
                    }
                    var currentCompressed = Compressed;
                    for (int i = 0; i < bytesRead; i++)
                    {
                        OnByte(buffer[i]);
                        if (currentCompressed != Compressed)
                        {
                            var prefix = buffer.AsMemory(i + 1, bytesRead - i - 1).ToArray();
                            DataStream = new ZLibStream(new PrefixReadStream(prefix, rawstream), CompressionMode.Decompress);
                            break;
                        }

                    }

                }
            }
            catch (IOException)
            {
                _cts.Cancel();
                return;
            }
            catch (Exception ex)
            {
                Logger(ex);
                _cts.Cancel();
                return;
            }
            finally
            {
                Disconnected();
            }
        }

    }
    public void Connect(string host, int port, string proxytype, string proxyhost, int proxyport, string proxyusername, string proxypassword)
    {
        Host = host;
        Port = port;
        Disconnect();
        _client = new TelnetClient();
        if (proxytype != "")
        {
            var pt = proxytype.ToLower();
            if (pt != "socks5" && pt != "socks")
            {
                throw new NotSupportedException("Only SOCKS5 proxy is supported.");
            }
            _client.ProxyHost = proxyhost;
            _client.ProxyPort = proxyport;
            _client.ProxyUser = proxyusername;
            _client.ProxyPassword = proxypassword;
        }
        _client.Connect(host, port);
        Connected();
        Task.Run(async () => await listen());
    }
    public void Disconnect()
    {
        if (_client.Connected)
        {
            _cts.Cancel();
            _client.Close();
            _client.Dispose();
            if (Compressed && DataStream is ZLibStream)
            {
                Compressed = false;
                (DataStream as ZLibStream)?.Dispose();
                DataStream = null;
            }
        }
    }

    public async Task Send(byte[] data)
    {
        if (_client.Connected)
        {
            await _client.GetStream().WriteAsync(data, 0, data.Length);
        }
    }
    public bool IsConnected()
    {
        return _client.Connected;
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
