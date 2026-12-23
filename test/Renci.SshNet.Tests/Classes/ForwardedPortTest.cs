#nullable enable
using System;
using System.Collections.Concurrent;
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
    /// Starting, stopping and disposing a forwarded port, whatever the kind of port.
    /// </summary>
    [TestClass]
    public class ForwardedPortTest : ForwardedPortTestBase
    {
        [TestMethod]
        [DataRow("Local")]
        [DataRow("Dynamic")]
        public void Start_ForwardsConnectionsThroughTheServer(string kind)
        {
            StartServer(Echo);

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.Connect();

            using ForwardedPort port = kind == "Local"
                ? new ForwardedPortLocal("127.0.0.1", 0, "10.0.0.1", 80)
                : new ForwardedPortDynamic("127.0.0.1", 0);

            var exceptions = new ConcurrentQueue<Exception>();
            port.Exception += (_, e) => exceptions.Enqueue(e.Exception);

            var closingCount = 0;
            port.Closing += (_, _) => Interlocked.Increment(ref closingCount);

            client.AddForwardedPort(port);
            port.Start();

            Assert.IsTrue(port.IsStarted);

            using (var connection = ConnectThrough(port))
            {
                connection.Write("hello"u8.ToArray(), 0, 5);

                var echo = new byte[5];
                connection.ReadExactly(echo, 0, echo.Length);

                Assert.AreEqual("hello", Encoding.ASCII.GetString(echo));
            }

            Assert.AreEqual(0, closingCount);
            Assert.IsEmpty(exceptions);
        }

        [TestMethod]
        [DataRow("Local")]
        [DataRow("Dynamic")]
        public void Start_WhenStarted_Throws(string kind)
        {
            StartServer(Echo);

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.Connect();

            using ForwardedPort port = kind == "Local"
                ? new ForwardedPortLocal("127.0.0.1", 0, "10.0.0.1", 80)
                : new ForwardedPortDynamic("127.0.0.1", 0);
            client.AddForwardedPort(port);
            port.Start();

            var exception = Assert.ThrowsExactly<InvalidOperationException>(port.Start);

            Assert.AreEqual("Forwarded port is already started.", exception.Message);
            Assert.IsTrue(port.IsStarted);
        }

        [TestMethod]
        [DataRow("Local")]
        [DataRow("Dynamic")]
        public void Start_AfterStop_ForwardsConnectionsAgain(string kind)
        {
            StartServer(Echo);

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.Connect();

            using ForwardedPort port = kind == "Local"
                ? new ForwardedPortLocal("127.0.0.1", 0, "10.0.0.1", 80)
                : new ForwardedPortDynamic("127.0.0.1", 0);
            client.AddForwardedPort(port);
            port.Start();
            port.Stop();
            port.Start();

            Assert.IsTrue(port.IsStarted);

            using (var connection = ConnectThrough(port))
            {
                connection.Write("hello"u8.ToArray(), 0, 5);

                var echo = new byte[5];
                connection.ReadExactly(echo, 0, echo.Length);

                Assert.AreEqual("hello", Encoding.ASCII.GetString(echo));
            }
        }

        [TestMethod]
        [DataRow("Local")]
        [DataRow("Dynamic")]
        public void Start_NotAddedToAClient_Throws(string kind)
        {
            using ForwardedPort port = kind == "Local"
                ? new ForwardedPortLocal("127.0.0.1", 0, "10.0.0.1", 80)
                : new ForwardedPortDynamic("127.0.0.1", 0);

            var exception = Assert.ThrowsExactly<InvalidOperationException>(port.Start);

            Assert.AreEqual("Forwarded port is not added to a client.", exception.Message);
            Assert.IsFalse(port.IsStarted);
        }

        [TestMethod]
        [DataRow("Local")]
        [DataRow("Dynamic")]
        public void Start_AfterTheConnectionIsLost_Throws(string kind)
        {
            StartServer(Echo);

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.Connect();

            using ForwardedPort port = kind == "Local"
                ? new ForwardedPortLocal("127.0.0.1", 0, "10.0.0.1", 80)
                : new ForwardedPortDynamic("127.0.0.1", 0);
            client.AddForwardedPort(port);

            using var connectionLost = new ManualResetEventSlim();
            client.ErrorOccurred += (_, _) => connectionLost.Set();

            Server.Reset();
            Assert.IsTrue(connectionLost.Wait(TimeSpan.FromSeconds(5)));

            var exception = Assert.ThrowsExactly<SshConnectionException>(port.Start);

            Assert.AreEqual("Client not connected.", exception.Message);
            Assert.IsFalse(port.IsStarted);
        }

        [TestMethod]
        [DataRow("Local")]
        [DataRow("Dynamic")]
        public void Start_WhenDisposed_Throws(string kind)
        {
            StartServer(Echo);

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.Connect();

            ForwardedPort port = kind == "Local"
                ? new ForwardedPortLocal("127.0.0.1", 0, "10.0.0.1", 80)
                : new ForwardedPortDynamic("127.0.0.1", 0);
            client.AddForwardedPort(port);

            port.Dispose();

            Assert.ThrowsExactly<ObjectDisposedException>(port.Start);
            Assert.IsFalse(port.IsStarted);
        }

        [TestMethod]
        [DataRow("Local", "Stop")]
        [DataRow("Local", "Dispose")]
        [DataRow("Dynamic", "Stop")]
        [DataRow("Dynamic", "Dispose")]
        public void StopOrDispose_WhenStarted_StopsListening(string kind, string stopOrDispose)
        {
            StartServer(Echo);

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.Connect();

            using ForwardedPort port = kind == "Local"
                ? new ForwardedPortLocal("127.0.0.1", 0, "10.0.0.1", 80)
                : new ForwardedPortDynamic("127.0.0.1", 0);

            var exceptions = new ConcurrentQueue<Exception>();
            port.Exception += (_, e) => exceptions.Enqueue(e.Exception);

            var closingCount = 0;
            port.Closing += (_, _) => Interlocked.Increment(ref closingCount);

            client.AddForwardedPort(port);
            port.Start();
            var boundPort = port is ForwardedPortLocal local ? local.BoundPort : ((ForwardedPortDynamic)port).BoundPort;

            if (stopOrDispose == "Stop")
            {
                port.Stop();
            }
            else
            {
                port.Dispose();
            }

            Assert.IsFalse(port.IsStarted);
            Assert.AreEqual(1, closingCount);
            Assert.IsEmpty(exceptions);

            using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            var exception = Assert.ThrowsExactly<SocketException>(() => socket.Connect("127.0.0.1", (int)boundPort));
            Assert.AreEqual(SocketError.ConnectionRefused, exception.SocketErrorCode);
        }

        [TestMethod]
        [DataRow("Local", "Stop")]
        [DataRow("Local", "Dispose")]
        [DataRow("Dynamic", "Stop")]
        [DataRow("Dynamic", "Dispose")]
        public void StopOrDispose_WhenNeverStarted_DoesNothing(string kind, string stopOrDispose)
        {
            StartServer(Echo);

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.Connect();

            using ForwardedPort port = kind == "Local"
                ? new ForwardedPortLocal("127.0.0.1", 0, "10.0.0.1", 80)
                : new ForwardedPortDynamic("127.0.0.1", 0);

            var exceptions = new ConcurrentQueue<Exception>();
            port.Exception += (_, e) => exceptions.Enqueue(e.Exception);

            var closingCount = 0;
            port.Closing += (_, _) => Interlocked.Increment(ref closingCount);

            client.AddForwardedPort(port);

            if (stopOrDispose == "Stop")
            {
                port.Stop();
            }
            else
            {
                port.Dispose();
            }

            Assert.IsFalse(port.IsStarted);
            Assert.AreEqual(0, closingCount);
            Assert.IsEmpty(exceptions);
        }

        /// <summary>
        /// The connections being forwarded are closed, along with their channels, rather than waited for.
        /// </summary>
        [TestMethod]
        [Timeout(10_000)]
        [DataRow("Local", "Stop")]
        [DataRow("Local", "Dispose")]
        [DataRow("Dynamic", "Stop")]
        [DataRow("Dynamic", "Dispose")]
        public void StopOrDispose_WithAConnectionBeingForwarded_ClosesIt(string kind, string stopOrDispose)
        {
            StartServer(Echo);

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.Connect();

            using ForwardedPort port = kind == "Local"
                ? new ForwardedPortLocal("127.0.0.1", 0, "10.0.0.1", 80)
                : new ForwardedPortDynamic("127.0.0.1", 0);

            var exceptions = new ConcurrentQueue<Exception>();
            port.Exception += (_, e) => exceptions.Enqueue(e.Exception);

            var closingCount = 0;
            port.Closing += (_, _) => Interlocked.Increment(ref closingCount);

            client.AddForwardedPort(port);
            port.Start();

            using var connection = ConnectThrough(port);

            connection.Write("hello"u8.ToArray(), 0, 5);

            var echo = new byte[5];
            connection.ReadExactly(echo, 0, echo.Length);

            Assert.AreEqual("hello", Encoding.ASCII.GetString(echo));

            if (stopOrDispose == "Stop")
            {
                port.Stop();
            }
            else
            {
                port.Dispose();
            }

            Assert.AreEqual(-1, connection.ReadByte());
            Assert.IsTrue(SpinWait.SpinUntil(() => Server.ReceivedMessages.OfType<ChannelCloseMessage>().Any(), TimeSpan.FromSeconds(5)));
            Assert.IsFalse(port.IsStarted);
            Assert.AreEqual(1, closingCount);
            Assert.IsEmpty(exceptions);
        }

        /// <summary>The port stops when the client loses its connection to the server, and reports why.</summary>
        [TestMethod]
        [Timeout(10_000)]
        [DataRow("Local")]
        [DataRow("Dynamic")]
        [Ignore("Occassionally hangs due to dispose of CountdownEvent. Pending library fix")]
        public void ConnectionLost_WithAConnectionBeingForwarded_StopsThePort(string kind)
        {
            StartServer(Echo);

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.Connect();

            using ForwardedPort port = kind == "Local"
                ? new ForwardedPortLocal("127.0.0.1", 0, "10.0.0.1", 80)
                : new ForwardedPortDynamic("127.0.0.1", 0);

            var exceptions = new ConcurrentQueue<Exception>();
            port.Exception += (_, e) => exceptions.Enqueue(e.Exception);

            var closingCount = 0;
            using var closing = new ManualResetEventSlim();
            port.Closing += (_, _) =>
            {
                Interlocked.Increment(ref closingCount);
                closing.Set();
            };

            client.AddForwardedPort(port);
            port.Start();

            using var connection = ConnectThrough(port);

            connection.Write("hello"u8.ToArray(), 0, 5);

            var echo = new byte[5];
            connection.ReadExactly(echo, 0, echo.Length);

            Assert.AreEqual("hello", Encoding.ASCII.GetString(echo));

            Server.Reset();

            Assert.IsTrue(closing.Wait(TimeSpan.FromSeconds(5)));
            Assert.IsFalse(port.IsStarted);
            Assert.AreEqual(-1, connection.ReadByte());
            Assert.AreEqual(1, closingCount);
            Assert.IsInstanceOfType<SshConnectionException>(exceptions.Single());
        }

        /// <summary>Connects to the port, and for a dynamic port asks it, with SOCKS4, for a connection.</summary>
        private static NetworkStream ConnectThrough(ForwardedPort port)
        {
            var boundPort = port is ForwardedPortLocal local ? local.BoundPort : ((ForwardedPortDynamic)port).BoundPort;
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            socket.Connect("127.0.0.1", (int)boundPort);

            var connection = new NetworkStream(socket, ownsSocket: true) { ReadTimeout = 5000 };

            if (port is ForwardedPortDynamic)
            {
                connection.Write([0x04, 0x01, 0, 80, 10, 0, 0, 1, 0x00], 0, 9);

                var reply = new byte[8];
                connection.ReadExactly(reply, 0, reply.Length);
                Assert.AreEqual(0x5a, reply[1]);
            }

            return connection;
        }
    }
}
