#nullable enable
using System;
using System.Net;
using System.Net.Sockets;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;
using Renci.SshNet.Tests.TestServer;

namespace Renci.SshNet.Tests.Classes
{
    /// <summary>
    /// What the client does while it connects, against a server that misbehaves or is not there.
    /// </summary>
    [TestClass]
    public class SessionTest_Connecting : SshServerTestBase
    {
        [TestMethod]
        public void NothingListensOnThePort_ShouldThrow()
        {
            // A bound socket that is not listening holds the port, so the connection is refused.
            using var notListening = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            notListening.Bind(new IPEndPoint(IPAddress.Loopback, 0));

            using var client = new SshClient("127.0.0.1", ((IPEndPoint)notListening.LocalEndPoint!).Port, "user", "password");

            var exception = Assert.ThrowsExactly<SocketException>(client.Connect);

            Assert.AreEqual(SocketError.ConnectionRefused, exception.SocketErrorCode);
        }

        [TestMethod]
        public void ConnectionIsNotEstablishedInTime_ShouldThrow()
        {
            // The one place in the listener's queue is taken, so the client's connection is left waiting.
            using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(0);

            using var queued = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            queued.Connect(listener.LocalEndPoint!);

            using var client = new SshClient("127.0.0.1", ((IPEndPoint)listener.LocalEndPoint!).Port, "user", "password");
            client.ConnectionInfo.Timeout = TimeSpan.FromMilliseconds(200);

            var exception = Assert.ThrowsExactly<SshOperationTimeoutException>(client.Connect);

            Assert.AreEqual("Connection failed to establish within 200 milliseconds.", exception.Message);
        }

        [TestMethod]
        public void ServerWaitsForClientKeyExchangeInit_ShouldConnect()
        {
            // A regression test for https://github.com/sshnet/SSH.NET/issues/767.

            Server.Start(static async server =>
            {
                await server.ExchangeIdentificationAsync();
                await server.NegotiateAlgorithmsAsync(waitForClient: true);
                await server.ExchangeKeysAsync();
                await server.AuthenticateAsync();
                await server.ServeAsync();
            });

            using var client = new SshClient(Server.CreateConnectionInfo());

            client.Connect();

            Assert.IsTrue(client.IsConnected);
        }

        [TestMethod]
        public void ServerSendsBadPacketLength_ShouldThrow()
        {
            Server.Start(static async server =>
            {
                await server.ExchangeIdentificationAsync();

                // Sent before key exchange so that it is actually raw (plaintext) at the client.
                await server.WriteRawAsync([0x0a, 0x05, 0x05, 0x05, 0x05, 0x05, 0x05, 0x05, 0x05, 0x05]);
                await server.ServeAsync();
            });

            using var client = new SshClient(Server.CreateConnectionInfo());

            var exception = Assert.ThrowsExactly<SshConnectionException>(client.Connect);

            Assert.AreEqual(DisconnectReason.ProtocolError, exception.DisconnectReason);
            Assert.AreEqual("Bad packet length: 168101125.", exception.Message);
            Assert.IsNull(exception.InnerException);
        }

        [TestMethod]
        public void StrictKex_ServerSendsIgnoreMessageBeforeKexInit_ShouldThrow()
        {
            Server.Start(static async server =>
            {
                await server.ExchangeIdentificationAsync();

                await server.SendAsync(new IgnoreMessage());

                await server.NegotiateAlgorithmsAsync();
                await server.ExchangeKeysAsync();
                await server.AuthenticateAsync();
                await server.ServeAsync();
            });

            using var client = new SshClient(Server.CreateConnectionInfo());

            var exception = Assert.ThrowsExactly<SshConnectionException>(client.Connect);

            Assert.AreEqual(DisconnectReason.KeyExchangeFailed, exception.DisconnectReason);
            Assert.AreEqual("KEXINIT was not the first packet during strict key exchange.", exception.Message);
        }

        [TestMethod]
        public void StrictKex_ServerSendsIgnoreMessageAfterKexInit_ShouldThrow()
        {
            Server.Start(static async server =>
            {
                await server.ExchangeIdentificationAsync();
                await server.NegotiateAlgorithmsAsync();

                await server.SendAsync(new IgnoreMessage());

                await server.ExchangeKeysAsync();
                await server.AuthenticateAsync();
                await server.ServeAsync();
            });

            using var client = new SshClient(Server.CreateConnectionInfo());

            var exception = Assert.ThrowsExactly<SshException>(client.Connect);

            Assert.AreEqual("Message type 2 is not valid in the current context.", exception.Message);
        }

        [TestMethod]
        public void StrictKex_ServerSendsDebugMessageAfterKexInit_ShouldThrow()
        {
            Server.Start(static async server =>
            {
                await server.ExchangeIdentificationAsync();
                await server.NegotiateAlgorithmsAsync();

                //   byte      SSH_MSG_DEBUG(4)
                //   boolean   always_display
                //   string    message
                //   string    language tag
                await server.SendAsync(payload: [4, 0, 0, 0, 0, 0, 0, 0, 0, 0]);

                await server.ExchangeKeysAsync();
                await server.AuthenticateAsync();
                await server.ServeAsync();
            });

            using var client = new SshClient(Server.CreateConnectionInfo());

            var exception = Assert.ThrowsExactly<SshException>(client.Connect);

            Assert.AreEqual("Message type 4 is not valid in the current context.", exception.Message);
        }

        [TestMethod]
        public void StrictKex_ServerSendsDisconnectMessageAfterKexInit_ShouldBeAllowed()
        {
            Server.Start(static async server =>
            {
                await server.ExchangeIdentificationAsync();
                await server.NegotiateAlgorithmsAsync();
                await server.SendAsync(new DisconnectMessage(DisconnectReason.TooManyConnections, "too many connections"));
                await server.ServeAsync();
            });

            using var client = new SshClient(Server.CreateConnectionInfo());

            var exception = Assert.ThrowsExactly<SshConnectionException>(client.Connect);

            Assert.AreEqual(DisconnectReason.TooManyConnections, exception.DisconnectReason);
        }

        [TestMethod]
        public void StrictKex_ServerDoesNotResetSequenceNumberAfterNewKeys_ShouldThrow()
        {
            Server.Start(static async server =>
            {
                await server.ExchangeIdentificationAsync();
                await server.NegotiateAlgorithmsAsync();
                await server.ExchangeKeysAsync(resetSequenceNumber: false);
                await server.AuthenticateAsync();
                await server.ServeAsync();
            });

            using var client = new SshClient(Server.CreateConnectionInfo());

            var exception = Assert.ThrowsExactly<SshConnectionException>(client.Connect);

            Assert.AreEqual(DisconnectReason.MacError, exception.DisconnectReason);
        }

        [TestMethod]
        public void ServerSendsPacketWithCorruptMac_ShouldThrow()
        {
            Server.Start(static async server =>
            {
                await server.ExchangeIdentificationAsync();
                await server.NegotiateAlgorithmsAsync();
                await server.ExchangeKeysAsync();

                // The last byte of an encrypted packet is the last byte of its MAC.
                var packet = server.Enframe(new IgnoreMessage().GetBytes());
                packet[packet.Length - 1] ^= 0xff;

                await server.WriteRawAsync(packet);
                await server.ServeAsync();
            });

            using var client = new SshClient(Server.CreateConnectionInfo());

            var exception = Assert.ThrowsExactly<SshConnectionException>(client.Connect);

            Assert.AreEqual(DisconnectReason.MacError, exception.DisconnectReason);
        }

        [TestMethod]
        public void NoStrictKex_ServerSendsIgnoreMessageBeforeKexInit_ShouldConnect()
        {
            Server.Start(static async server =>
            {
                await server.ExchangeIdentificationAsync();
                await server.SendAsync(new IgnoreMessage());
                await server.NegotiateAlgorithmsAsync(offerStrictKeyExchange: false);
                await server.ExchangeKeysAsync();
                await server.AuthenticateAsync();
                await server.ServeAsync();
            });

            using var client = new SshClient(Server.CreateConnectionInfo());

            client.Connect();

            Assert.IsTrue(client.IsConnected);
        }

        [TestMethod]
        public void NoStrictKex_ServerSendsIgnoreMessageAfterKexInit_ShouldConnect()
        {
            Server.Start(static async server =>
            {
                await server.ExchangeIdentificationAsync();
                await server.NegotiateAlgorithmsAsync(offerStrictKeyExchange: false);
                await server.SendAsync(new IgnoreMessage());
                await server.ExchangeKeysAsync();
                await server.AuthenticateAsync();
                await server.ServeAsync();
            });

            using var client = new SshClient(Server.CreateConnectionInfo());

            client.Connect();

            Assert.IsTrue(client.IsConnected);
        }
    }
}
