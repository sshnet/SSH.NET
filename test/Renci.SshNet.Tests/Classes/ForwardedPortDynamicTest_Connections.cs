#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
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
    /// What a dynamic forwarded port does with each connection it accepts: acts as a SOCKS4 or SOCKS5 proxy, and
    /// forwards the connection through the server to wherever the SOCKS client asks, on a <c>direct-tcpip</c>
    /// channel.
    /// </summary>
    [TestClass]
    public class ForwardedPortDynamicTest_Connections : ForwardedPortTestBase
    {
        [TestMethod]
        [Timeout(10_000)]
        public void Socks4_IsForwardedToTheRequestedHost()
        {
            StartServer(Echo);

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.Connect();

            using var port = new ForwardedPortDynamic("127.0.0.1", 0);

            var exceptions = new ConcurrentQueue<Exception>();
            port.Exception += (_, e) => exceptions.Enqueue(e.Exception);

            client.AddForwardedPort(port);

            var requestsReceived = new ConcurrentQueue<PortForwardEventArgs>();
            port.RequestReceived += (_, e) => requestsReceived.Enqueue(e);
            port.Start();

            using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { ReceiveTimeout = 5000 };
            socket.Connect("127.0.0.1", (int)port.BoundPort);
            using var connection = new NetworkStream(socket);

            // Version 4, CONNECT, port 8080, 10.1.2.3, and the user ID "user" ended by a null.
            connection.Write([0x04, 0x01, 0x1f, 0x90, 10, 1, 2, 3, .. "user"u8, 0x00], 0, 13);

            var reply = new byte[8];
            connection.ReadExactly(reply, 0, reply.Length);

            // Version 0, granted, and the port and address asked for.
            CollectionAssert.AreEqual(new byte[] { 0x00, 0x5a, 0x1f, 0x90, 10, 1, 2, 3 }, reply);

            connection.Write("hello"u8.ToArray(), 0, 5);

            var echo = new byte[5];
            connection.ReadExactly(echo, 0, echo.Length);

            Assert.AreEqual("hello", Encoding.ASCII.GetString(echo));

            var channelOpenInfo = (DirectTcpipChannelInfo)Server.ReceivedMessages.OfType<ChannelOpenMessage>().Single().Info;
            Assert.AreEqual("10.1.2.3", channelOpenInfo.HostToConnect);
            Assert.AreEqual(8080u, channelOpenInfo.PortToConnect);

            // A dynamic port reports the host and port asked for, not those of the SOCKS client.
            // TODO that doesn't seem right?
            var eventArgs = requestsReceived.Single();
            Assert.AreEqual("10.1.2.3", eventArgs.OriginatorHost);
            Assert.AreEqual(8080u, eventArgs.OriginatorPort);
            Assert.IsEmpty(exceptions);
        }

        [TestMethod]
        [Timeout(10_000)]
        [DynamicData(nameof(Socks5Addresses))]
        public void Socks5_IsForwardedToTheRequestedHost(byte[] addressBytes, string expectedHost)
        {
            StartServer(Echo);

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.Connect();

            using var port = new ForwardedPortDynamic("127.0.0.1", 0);

            var exceptions = new ConcurrentQueue<Exception>();
            port.Exception += (_, e) => exceptions.Enqueue(e.Exception);

            client.AddForwardedPort(port);
            port.Start();

            using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { ReceiveTimeout = 5000 };
            socket.Connect("127.0.0.1", (int)port.BoundPort);
            using var connection = new NetworkStream(socket);

            // Version 5, offering only no authentication.
            connection.Write([0x05, 0x01, 0x00], 0, 3);

            var methodReply = new byte[2];
            connection.ReadExactly(methodReply, 0, methodReply.Length);
            CollectionAssert.AreEqual(new byte[] { 0x05, 0x00 }, methodReply);

            // Version 5, CONNECT, reserved, the address, and port 8080.
            byte[] request = [0x05, 0x01, 0x00, .. addressBytes, 0x1f, 0x90];
            connection.Write(request, 0, request.Length);

            var reply = new byte[10];
            connection.ReadExactly(reply, 0, reply.Length);

            // Version 5, succeeded, reserved, and an empty IPv4 bound address and port.
            CollectionAssert.AreEqual(new byte[] { 0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, reply);

            connection.Write("hello"u8.ToArray(), 0, 5);

            var echo = new byte[5];
            connection.ReadExactly(echo, 0, echo.Length);

            Assert.AreEqual("hello", Encoding.ASCII.GetString(echo));

            var channelOpenInfo = (DirectTcpipChannelInfo)Server.ReceivedMessages.OfType<ChannelOpenMessage>().Single().Info;
            Assert.AreEqual(expectedHost, channelOpenInfo.HostToConnect);
            Assert.AreEqual(8080u, channelOpenInfo.PortToConnect);
            Assert.IsEmpty(exceptions);
        }

        private static IEnumerable<(byte[] AddressBytes, string ExpectedHost)> Socks5Addresses
        {
            get
            {
                return
                [
                    ([0x01, 10, 1, 2, 3], "10.1.2.3"),
                    ([0x03, 11, .. "example.com"u8], "example.com"),
                    ([0x04, 0xfe, 0x80, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1], "fe80::1"),
                ];
            }
        }

        /// <summary>The port answers the SOCKS client with a failure, and closes the connection.</summary>
        [TestMethod]
        [Timeout(10_000)]
        [DataRow(new byte[] { 0x04, 0x01, 0x1f, 0x90, 10, 1, 2, 3, 0x00 }, new byte[] { 0x00, 0x5b })] // TODO this should be 8 byte reply.
        [DataRow(new byte[] { 0x05, 0x01, 0x00, 0x05, 0x01, 0x00, 0x01, 10, 1, 2, 3, 0x1f, 0x90 }, new byte[] { 0x05, 0x00, 0x05, 0x01, 0x00, 0x01, 0, 0, 0, 0, 0, 0 })]
        public void ServerRefusesTheChannel_RefusesTheSocksRequest(byte[] request, byte[] expectedReply)
        {
            StartServer(static (channel, _) => channel.SendOpenFailureAsync(/* SSH_OPEN_CONNECT_FAILED */ 2, "connect failed"));

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.Connect();

            using var port = new ForwardedPortDynamic("127.0.0.1", 0);

            var exceptions = new ConcurrentQueue<Exception>();
            port.Exception += (_, e) => exceptions.Enqueue(e.Exception);

            client.AddForwardedPort(port);
            port.Start();

            using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { ReceiveTimeout = 5000 };
            socket.Connect("127.0.0.1", (int)port.BoundPort);
            using var connection = new NetworkStream(socket);

            connection.Write(request, 0, request.Length);

            var reply = new byte[expectedReply.Length];
            connection.ReadExactly(reply, 0, reply.Length);

            CollectionAssert.AreEqual(expectedReply, reply);
            Assert.AreEqual(-1, connection.ReadByte());
            Assert.IsTrue(port.IsStarted);
            Assert.IsEmpty(exceptions);
        }

        /// <summary>The port supports no SOCKS5 authentication, so a client that needs it is refused.</summary>
        [TestMethod]
        [Timeout(10_000)]
        public void Socks5ClientOffersOnlyUsernameAndPassword_IsRefused()
        {
            StartServer(Echo);

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.Connect();

            using var port = new ForwardedPortDynamic("127.0.0.1", 0);
            client.AddForwardedPort(port);
            port.Start();

            using (var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { ReceiveTimeout = 5000 })
            {
                socket.Connect("127.0.0.1", (int)port.BoundPort);
                using var connection = new NetworkStream(socket);

                connection.Write([0x05, 0x01, 0x02], 0, 3);

                var reply = new byte[2];
                connection.ReadExactly(reply, 0, reply.Length);

                CollectionAssert.AreEqual(new byte[] { 0x05, 0xff }, reply);
            }

            Assert.IsEmpty(Server.ReceivedMessages.OfType<ChannelOpenMessage>());
            Assert.IsTrue(port.IsStarted);
        }

        [TestMethod]
        [Timeout(10_000)]
        public void UnsupportedSocksVersion_ClosesTheConnectionAndIsReported()
        {
            StartServer(Echo);

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.Connect();

            using var port = new ForwardedPortDynamic("127.0.0.1", 0);

            var exceptions = new ConcurrentQueue<Exception>();
            using var exceptionRaised = new ManualResetEventSlim();
            port.Exception += (_, e) =>
            {
                exceptions.Enqueue(e.Exception);
                exceptionRaised.Set();
            };

            client.AddForwardedPort(port);
            port.Start();

            using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { ReceiveTimeout = 5000 };
            socket.Connect("127.0.0.1", (int)port.BoundPort);
            using var connection = new NetworkStream(socket);

            connection.Write([0x06], 0, 1);

            Assert.AreEqual(-1, connection.ReadByte());
            Assert.IsTrue(exceptionRaised.Wait(TimeSpan.FromSeconds(5)));

            var exception = exceptions.Single();
            Assert.IsInstanceOfType<NotSupportedException>(exception);
            Assert.AreEqual("SOCKS version 6 is not supported.", exception.Message);
            Assert.IsEmpty(Server.ReceivedMessages.OfType<ChannelOpenMessage>());
            Assert.IsTrue(port.IsStarted);
        }

        [TestMethod]
        [Timeout(10_000)]
        public void ConnectionClosedBeforeTheSocksRequest_ClosesTheConnection()
        {
            StartServer(Echo);

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.Connect();

            using var port = new ForwardedPortDynamic("127.0.0.1", 0);

            var exceptions = new ConcurrentQueue<Exception>();
            port.Exception += (_, e) => exceptions.Enqueue(e.Exception);

            client.AddForwardedPort(port);
            port.Start();

            using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { ReceiveTimeout = 5000 };
            socket.Connect("127.0.0.1", (int)port.BoundPort);
            using var connection = new NetworkStream(socket);

            socket.Shutdown(SocketShutdown.Send);

            Assert.AreEqual(-1, connection.ReadByte());
            Assert.IsEmpty(Server.ReceivedMessages.OfType<ChannelOpenMessage>());
            Assert.IsTrue(port.IsStarted);
            Assert.IsEmpty(exceptions);
        }

        [TestMethod]
        [Timeout(10_000)]
        [DataRow("Stop")]
        [DataRow("Dispose")]
        public void StopOrDispose_DuringTheSocksHandshake_ClosesTheConnection(string stopOrDispose)
        {
            StartServer(Echo);

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.Connect();

            using var port = new ForwardedPortDynamic("127.0.0.1", 0);

            var exceptions = new ConcurrentQueue<Exception>();
            port.Exception += (_, e) => exceptions.Enqueue(e.Exception);

            client.AddForwardedPort(port);
            port.Start();

            using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { ReceiveTimeout = 5000 };
            socket.Connect("127.0.0.1", (int)port.BoundPort);
            using var connection = new NetworkStream(socket);

            connection.Write([0x05, 0x01, 0x00], 0, 3);

            var methodReply = new byte[2];
            connection.ReadExactly(methodReply, 0, methodReply.Length);

            if (stopOrDispose == "Stop")
            {
                port.Stop();
            }
            else
            {
                port.Dispose();
            }

            Assert.AreEqual(-1, connection.ReadByte());
            Assert.IsEmpty(Server.ReceivedMessages.OfType<ChannelOpenMessage>());
            Assert.IsEmpty(exceptions); // TODO this can be flaky due to ObjectDisposedException (needs library fix)
        }
    }
}
