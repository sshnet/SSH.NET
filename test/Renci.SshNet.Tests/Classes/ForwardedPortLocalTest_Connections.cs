#nullable enable
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Renci.SshNet.Common;
using Renci.SshNet.Messages.Connection;

#if !NET
using System.IO;
#endif

namespace Renci.SshNet.Tests.Classes
{
    /// <summary>
    /// What a local forwarded port does with each connection it accepts: forwards it through the server to the
    /// port's host, on a <c>direct-tcpip</c> channel.
    /// </summary>
    [TestClass]
    public class ForwardedPortLocalTest_Connections : ForwardedPortTestBase
    {
        [TestMethod]
        [Timeout(10_000)]
        public void Connection_IsForwardedToTheHost()
        {
            StartServer(Echo);

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.Connect();

            using var port = new ForwardedPortLocal("127.0.0.1", 0, "10.0.0.1", 80);

            var exceptions = new ConcurrentQueue<Exception>();
            port.Exception += (_, e) => exceptions.Enqueue(e.Exception);

            client.AddForwardedPort(port);

            var requestsReceived = new ConcurrentQueue<PortForwardEventArgs>();
            port.RequestReceived += (_, e) => requestsReceived.Enqueue(e);
            port.Start();

            using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { ReceiveTimeout = 5000 };
            socket.Connect("127.0.0.1", (int)port.BoundPort);
            using var connection = new NetworkStream(socket);

            var localEndPoint = ((IPEndPoint)socket.LocalEndPoint!);

            connection.Write("hello"u8.ToArray(), 0, 5);

            var echo = new byte[5];
            connection.ReadExactly(echo, 0, echo.Length);

            Assert.AreEqual("hello", Encoding.ASCII.GetString(echo));

            var channelOpenInfo = (DirectTcpipChannelInfo)Server.ReceivedMessages.OfType<ChannelOpenMessage>().Single().Info;
            Assert.AreEqual("10.0.0.1", channelOpenInfo.HostToConnect);
            Assert.AreEqual(80u, channelOpenInfo.PortToConnect);

            // This would ideally(?) just be Address.ToString() but the forwarded port does not use dual-mode listener socket.
            var expectedOriginatorAddress = localEndPoint.Address.IsIPv4MappedToIPv6
                 ? localEndPoint.Address.MapToIPv4().ToString()
                 : localEndPoint.Address.ToString();

            Assert.AreEqual(expectedOriginatorAddress, channelOpenInfo.OriginatorAddress);
            Assert.AreEqual(localEndPoint.Port, (int)channelOpenInfo.OriginatorPort);

            var eventArgs = requestsReceived.Single();
            Assert.AreEqual(expectedOriginatorAddress, eventArgs.OriginatorHost);
            Assert.AreEqual(localEndPoint.Port, (int)eventArgs.OriginatorPort);
            Assert.IsEmpty(exceptions);
        }

        [TestMethod]
        [Timeout(10_000)]
        public void ServerRefusesTheChannel_ClosesTheConnection()
        {
            StartServer(static (channel, _) => channel.SendOpenFailureAsync(/* SSH_OPEN_CONNECT_FAILED */ 2, "connect failed"));

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.Connect();

            using var port = new ForwardedPortLocal("127.0.0.1", 0, "10.0.0.1", 80);

            var exceptions = new ConcurrentQueue<Exception>();
            port.Exception += (_, e) => exceptions.Enqueue(e.Exception);

            client.AddForwardedPort(port);
            port.Start();

            using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { ReceiveTimeout = 5000 };
            socket.Connect("127.0.0.1", (int)port.BoundPort);
            using var connection = new NetworkStream(socket);

            Assert.AreEqual(-1, connection.ReadByte());
            Assert.IsTrue(port.IsStarted);
            Assert.IsEmpty(exceptions);
        }

        [TestMethod]
        [Timeout(10_000)]
        public void ServerClosesTheChannel_ClosesTheConnection()
        {
            StartServer(static async (channel, _) =>
            {
                await channel.SendOpenConfirmationAsync();
                await channel.SendDataAsync("bye"u8.ToArray());
                await channel.SendEofAsync();
                await channel.SendCloseAsync();
            });

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.Connect();

            using var port = new ForwardedPortLocal("127.0.0.1", 0, "10.0.0.1", 80);

            var exceptions = new ConcurrentQueue<Exception>();
            port.Exception += (_, e) => exceptions.Enqueue(e.Exception);

            client.AddForwardedPort(port);
            port.Start();

            using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { ReceiveTimeout = 5000 };
            socket.Connect("127.0.0.1", (int)port.BoundPort);
            using var connection = new NetworkStream(socket);

            var received = new byte[3];
            connection.ReadExactly(received, 0, received.Length);

            Assert.AreEqual("bye", Encoding.ASCII.GetString(received));
            Assert.AreEqual(-1, connection.ReadByte());
            Assert.IsTrue(port.IsStarted);
            Assert.IsEmpty(exceptions);
        }

        [TestMethod]
        [Timeout(10_000)]
        public void ConnectionClosed_ClosesTheChannel()
        {
            StartServer(Echo);

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.Connect();

            using var port = new ForwardedPortLocal("127.0.0.1", 0, "10.0.0.1", 80);

            var exceptions = new ConcurrentQueue<Exception>();
            port.Exception += (_, e) => exceptions.Enqueue(e.Exception);

            client.AddForwardedPort(port);
            port.Start();

            using (var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { ReceiveTimeout = 5000 })
            {
                socket.Connect("127.0.0.1", (int)port.BoundPort);
                using var connection = new NetworkStream(socket);

                socket.Shutdown(SocketShutdown.Send);

                Assert.AreEqual(-1, connection.ReadByte());
            }

            Assert.IsTrue(SpinWait.SpinUntil(() => Server.ReceivedMessages.OfType<ChannelCloseMessage>().Any(), TimeSpan.FromSeconds(5)));
            Assert.IsNotEmpty(Server.ReceivedMessages.OfType<ChannelEofMessage>());
            Assert.IsTrue(port.IsStarted);
            Assert.IsEmpty(exceptions);
        }
    }
}
