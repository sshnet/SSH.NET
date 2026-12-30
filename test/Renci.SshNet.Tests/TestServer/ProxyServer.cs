#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

#if !NET
using Renci.SshNet.Abstractions;
#endif

namespace Renci.SshNet.Tests.TestServer
{
    /// <summary>
    /// A loopback proxy for tests, which speaks no protocol of its own: a script reads the client's
    /// handshake and writes the reply, then relays the connection to the server.
    /// </summary>
    /// <remarks>
    /// <code>
    /// Proxy.Start(async proxy =>
    /// {
    ///     var request = await proxy.ReadAsync(9);
    ///     await proxy.WriteAsync([0x00, 0x5a, 0, 0, 0, 0, 0, 0]);
    ///     await proxy.RelayAsync(connectionInfo.Host, connectionInfo.Port);
    /// });
    /// </code>
    /// The proxy accepts one connection. Failures are reported as <see cref="SshServer"/> reports them.
    /// </remarks>
    public sealed class ProxyServer : IDisposable
    {
        private readonly Socket _listener;

        private Task? _scriptTask;
        private Socket? _socket;
        private NetworkStream? _stream;

        public ProxyServer()
        {
            _listener = new Socket(SocketType.Stream, ProtocolType.Tcp);
            _listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _listener.Listen(1);
        }

        public int Port
        {
            get { return ((IPEndPoint)_listener.LocalEndPoint!).Port; }
        }

        /// <summary>Starts <paramref name="script"/> in the background, once the client connects.</summary>
        public void Start(Func<ProxyServer, Task> script)
        {
            _scriptTask = Task.Run(async () =>
            {
                try
                {
                    _socket = await _listener.AcceptAsync().ConfigureAwait(false);
                    _stream = new NetworkStream(_socket);

                    await script(this).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is EndOfStreamException or IOException or SocketException or ObjectDisposedException)
                {
                    // The client hung up.
                }
                catch
                {
                    _socket?.Dispose();
                    throw;
                }
            });
        }

        public async Task<byte[]> ReadAsync(int count)
        {
            var buffer = new byte[count];

            await _stream!.ReadExactlyAsync(buffer, 0, count).ConfigureAwait(false);

            return buffer;
        }

        /// <summary>Reads an ASCII line, and returns it without its line ending.</summary>
        public async Task<string> ReadLineAsync()
        {
            var line = new StringBuilder();
            var character = new byte[1];

            do
            {
                await _stream!.ReadExactlyAsync(character, 0, 1).ConfigureAwait(false);
                _ = line.Append((char)character[0]);
            }
            while (character[0] != '\n');

            return line.ToString().TrimEnd('\r', '\n');
        }

        /// <summary>Reads until the client closes the connection.</summary>
        public async Task<byte[]> ReadToEndAsync()
        {
            var bytes = new List<byte>();
            var buffer = new byte[256];
            int read;

            while ((read = await _stream!.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
            {
                bytes.AddRange(new ArraySegment<byte>(buffer, 0, read));
            }

            return bytes.ToArray();
        }

        public Task WriteAsync(byte[] bytes)
        {
            return _stream!.WriteAsync(bytes, 0, bytes.Length);
        }

        public void ShutdownSend()
        {
            _socket!.Shutdown(SocketShutdown.Send);
        }

        /// <summary>
        /// Connects to <paramref name="host"/> and relays between it and the client, until either of them
        /// closes the connection.
        /// </summary>
        public async Task RelayAsync(string host, int port)
        {
            using (var target = new Socket(SocketType.Stream, ProtocolType.Tcp))
            {
                await target.ConnectAsync(host, port).ConfigureAwait(false);

                using (var targetStream = new NetworkStream(target))
                {
                    _ = await Task.WhenAny(
                        _stream!.CopyToAsync(targetStream),
                        targetStream.CopyToAsync(_stream!)).ConfigureAwait(false);
                }
            }
        }

        public void ThrowIfFaulted()
        {
            if (_scriptTask is { IsFaulted: true })
            {
                throw new InvalidOperationException("The proxy server failed.", _scriptTask.Exception.InnerException);
            }
        }

        public void Dispose()
        {
            _listener.Dispose();
            _socket?.Dispose();

            try
            {
                _ = _scriptTask?.Wait(TimeSpan.FromSeconds(5));
            }
            catch (AggregateException)
            {
                // Reported by ThrowIfFaulted.
            }

            _stream?.Dispose();
        }
    }
}
