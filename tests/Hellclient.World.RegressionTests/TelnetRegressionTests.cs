using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Hellclient.World.Infras.Components;
using Hellclient.World.Types;

static class TelnetRegressionTests
{
    public static async Task Run()
    {
        TestSingleByteCommands();
        TestCompressedPrefix();
        await TestCompression();
        await TestSocks();
        await TestSocksAuthentication();
        await TestReconnectWhileOldReaderBlocked();
    }

    private static void TestCompressedPrefix()
    {
        using var encoded = new MemoryStream();
        using (var zlib = new ZLibStream(encoded, CompressionMode.Compress, true))
            zlib.Write(Encoding.ASCII.GetBytes("buffered compressed data"));
        var bytes = encoded.ToArray();
        var prefixType = typeof(Telnet).Assembly.GetType("Hellclient.World.Infras.Components.PrefixReadStream")!;
        using var source = new MemoryStream(bytes[3..]);
        using var prefix = (Stream)Activator.CreateInstance(prefixType, [bytes[..3], source])!;
        using var decoder = new ZLibStream(prefix, CompressionMode.Decompress);
        using var decoded = new MemoryStream();
        decoder.CopyTo(decoded);
        Check(Encoding.ASCII.GetString(decoded.ToArray()) == "buffered compressed data", "compressed prefix not replayed");
    }

    private static void TestSingleByteCommands()
    {
        var client = new Telnet { Logger = _ => { } };
        var onByte = typeof(Telnet).GetMethod("ProcessByte", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var parser = Activator.CreateInstance(typeof(Telnet).GetNestedType("ParserState", BindingFlags.NonPublic)!, [new List<byte>()])!;
        var commands = new List<TelnetCommand>();
        var data = new List<byte>();
        client.OnCommandReceived += (_, command) => commands.Add(command);
        client.OnDataReceived += (_, value) => data.Add(value);
        foreach (var b in new byte[] { 255, TelnetCommand.CmdEndOfRecord, (byte)'x', 255, TelnetCommand.CmdWill, 1 })
            onByte.Invoke(client, [parser, b]);
        Check(data.SequenceEqual([(byte)'x']), "single byte command consumed data");
        Check(commands.Count == 2 && commands[0].Command == TelnetCommand.CmdEndOfRecord && commands[0].Data.Length == 0 &&
              commands[1].Command == TelnetCommand.CmdWill && commands[1].Data.SequenceEqual([(byte)1]), "telnet command parsing");
    }

    private static async Task TestCompression()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionMode.Compress, true))
            zlib.Write(Encoding.ASCII.GetBytes("compressed output\n"));
        var payload = new byte[] { 255, 250, 86, 255, 240 }.Concat(compressed.ToArray()).ToArray();
        var received = new List<byte>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new List<Exception>();
        var client = new Telnet { Logger = errors.Add };
        client.OnDataReceived += (_, b) => { received.Add(b); if (b == (byte)'\n') done.TrySetResult(); };
        var server = Task.Run(async () =>
        {
            using var peer = await listener.AcceptTcpClientAsync();
            await peer.GetStream().WriteAsync(payload);
            await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        });
        try
        {
            client.Connect("127.0.0.1", port, "", "", 0, "", "");
            await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await server;
            Check(Encoding.ASCII.GetString(received.ToArray()) == "compressed output\n", "compressed payload lost");
            Check(errors.Count == 0, "compression read failed");
        }
        finally { client.Disconnect(); }
    }

    private static async Task TestSocks()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new Telnet { Logger = _ => { } };
        var received = new List<byte>();
        client.OnDataReceived += (_, b) => { received.Add(b); if (b == (byte)'\n') done.TrySetResult(); };
        var server = Task.Run(async () =>
        {
            using var peer = await listener.AcceptTcpClientAsync();
            var stream = peer.GetStream();
            var greeting = new byte[3];
            await stream.ReadExactlyAsync(greeting);
            await stream.WriteAsync(new byte[] { 5 });
            await Task.Delay(30);
            await stream.WriteAsync(new byte[] { 0 });
            var header = new byte[4];
            await stream.ReadExactlyAsync(header);
            Check(header.SequenceEqual(new byte[] { 5, 1, 0, 3 }), "SOCKS request header");
            var length = new byte[1];
            await stream.ReadExactlyAsync(length);
            await stream.ReadExactlyAsync(new byte[length[0] + 2]);
            await stream.WriteAsync(new byte[] { 5, 0, 0, 1 });
            await Task.Delay(30);
            await stream.WriteAsync(new byte[] { 127, 0, 0, 1, 0, 80, (byte)'o', (byte)'k', (byte)'\n' });
            await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        });
        try
        {
            await Task.Run(() => client.Connect("example.org", 23, "socks5", "127.0.0.1", port, "", ""))
                .WaitAsync(TimeSpan.FromSeconds(5));
            await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await server;
            Check(Encoding.ASCII.GetString(received.ToArray()) == "ok\n", "SOCKS reply leaked into game data");
        }
        finally { client.Disconnect(); }
    }

    private static async Task TestSocksAuthentication()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new Telnet { Logger = _ => { } };
        var received = new List<byte>();
        client.OnDataReceived += (_, b) => { received.Add(b); if (b == (byte)'\n') done.TrySetResult(); };
        var server = Task.Run(async () =>
        {
            using var peer = await listener.AcceptTcpClientAsync();
            var stream = peer.GetStream();
            var greeting = new byte[4];
            await stream.ReadExactlyAsync(greeting);
            await stream.WriteAsync(new byte[] { 5, 2 });
            var auth = new byte[5];
            await stream.ReadExactlyAsync(auth);
            Check(auth.SequenceEqual(new byte[] { 1, 1, (byte)'u', 1, (byte)'p' }), "SOCKS authentication request");
            await stream.WriteAsync(new byte[] { 1 });
            await Task.Delay(30);
            await stream.WriteAsync(new byte[] { 0 });
            var request = new byte[10];
            await stream.ReadExactlyAsync(request);
            Check(request[3] == 1, "SOCKS IPv4 request");
            await stream.WriteAsync(new byte[] { 5, 0, 0, 3, 3, (byte)'f' });
            await Task.Delay(30);
            await stream.WriteAsync(new byte[] { (byte)'o', (byte)'o', 0, 80, (byte)'x', (byte)'\n' });
            await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        });
        try
        {
            await Task.Run(() => client.Connect("127.0.0.1", 23, "socks5", "127.0.0.1", port, "u", "p"))
                .WaitAsync(TimeSpan.FromSeconds(5));
            await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await server;
            Check(Encoding.ASCII.GetString(received.ToArray()) == "x\n", "SOCKS domain reply leaked into game data");
        }
        finally { client.Disconnect(); }
    }

    private static async Task TestReconnectWhileOldReaderBlocked()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var releaseOld = new ManualResetEventSlim();
        var oldStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newData = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = 0;
        var client = new Telnet { Logger = _ => { } };
        client.OnDataReceived += (_, b) =>
        {
            if (b == (byte)'a') { oldStarted.TrySetResult(); releaseOld.Wait(TimeSpan.FromSeconds(5)); }
            if (b == (byte)'b') newData.TrySetResult();
        };
        client.OnDisconnected += (_, _) => Interlocked.Increment(ref disconnected);
        try
        {
            client.Connect("127.0.0.1", port, "", "", 0, "", "");
            using var oldPeer = await listener.AcceptTcpClientAsync();
            await oldPeer.GetStream().WriteAsync(new byte[] { (byte)'a', 255 });
            await oldStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            client.Connect("127.0.0.1", port, "", "", 0, "", "");
            using var newPeer = await listener.AcceptTcpClientAsync();
            await newPeer.GetStream().WriteAsync(new byte[] { (byte)'b' });
            await newData.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(client.IsConnected() && disconnected == 1, "replacement connection was affected by old reader");
            releaseOld.Set();
            await Task.Delay(100);
            Check(client.IsConnected() && disconnected == 1, "old reader reported a stale disconnect");
        }
        finally { releaseOld.Set(); client.Disconnect(); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
