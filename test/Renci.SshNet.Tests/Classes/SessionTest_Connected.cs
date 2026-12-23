#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Renci.SshNet.Common;
using Renci.SshNet.Messages.Connection;
using Renci.SshNet.Messages.Transport;
using Renci.SshNet.Tests.TestServer;

namespace Renci.SshNet.Tests.Classes
{
    /// <summary>
    /// What the client does once it is connected, when either end ends the connection or the server
    /// misbehaves.
    /// </summary>
    [TestClass]
    public class SessionTest_Connected : SshServerTestBase
    {
        private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(5);

        public enum ServerHangUp
        {
            ShutdownSend,
            ShutdownSendAfterPartialPacket,
            Reset,
        }

        [TestMethod]
        [Timeout(10_000)]
        public void Disconnect_TellsTheServerAndRaisesNoError()
        {
            Server.Start();

            using var client = new SshClient(Server.CreateConnectionInfo());
            var errors = new List<ExceptionEventArgs>();
            client.ErrorOccurred += (_, e) => errors.Add(e);
            client.Connect();

            client.Disconnect();

            Assert.IsFalse(client.IsConnected);
            Assert.IsTrue(SpinWait.SpinUntil(() => Server.ReceivedMessages.OfType<DisconnectMessage>().Any(), WaitTimeout));
            Assert.AreEqual(DisconnectReason.ByApplication, Server.ReceivedMessages.OfType<DisconnectMessage>().Single().ReasonCode);

            var exception = Assert.ThrowsExactly<SshConnectionException>(() => client.RunCommand("anything"));
            Assert.AreEqual("Client not connected.", exception.Message);

            client.Disconnect();
            client.Dispose();

            Assert.IsEmpty(errors);
        }

        [TestMethod]
        [Timeout(10_000)]
        [DataRow(false)]
        [DataRow(true)]
        public async Task ServerSendsDisconnect_DisconnectsWithoutError(bool thenShutsDownSocket)
        {
            Server.Start();

            using var client = new SshClient(Server.CreateConnectionInfo());
            var errors = new List<ExceptionEventArgs>();
            client.ErrorOccurred += (_, e) => errors.Add(e);
            client.Connect();

            await Server.SendAsync(new DisconnectMessage(DisconnectReason.ServiceNotAvailable, "Not today!"));

            if (thenShutsDownSocket)
            {
                Server.ShutdownSend();
            }

            Assert.IsTrue(SpinWait.SpinUntil(() => !client.IsConnected, WaitTimeout));

            client.Disconnect();
            client.Dispose();

            Assert.IsEmpty(errors);
        }

        [TestMethod]
        [Timeout(10_000)]
        [DataRow(ServerHangUp.ShutdownSend)]
        [DataRow(ServerHangUp.ShutdownSendAfterPartialPacket)]
        [DataRow(ServerHangUp.Reset)]
        public async Task ServerDropsConnection_RaisesErrorOccurred(ServerHangUp hangUp)
        {
            Server.Start();

            using var client = new SshClient(Server.CreateConnectionInfo());
            var errors = new List<ExceptionEventArgs>();
            using var errorOccurred = new ManualResetEventSlim();
            client.ErrorOccurred += (_, e) =>
            {
                errors.Add(e);
                errorOccurred.Set();
            };
            client.Connect();

            switch (hangUp)
            {
                case ServerHangUp.ShutdownSend:
                    Server.ShutdownSend();
                    break;
                case ServerHangUp.ShutdownSendAfterPartialPacket:
                    await Server.WriteRawAsync([0x0a, 0x05, 0x05]);
                    Server.ShutdownSend();
                    break;
                case ServerHangUp.Reset:
                    Server.Reset();
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(hangUp));
            }

            Assert.IsTrue(errorOccurred.Wait(WaitTimeout));

            // IsConnected settles just after ErrorOccurred is raised.
            Assert.IsTrue(SpinWait.SpinUntil(() => !client.IsConnected, WaitTimeout));

            client.Disconnect();
            client.Dispose();

            Assert.HasCount(1, errors);

            var exception = Assert.IsInstanceOfType<SshConnectionException>(errors[0].Exception);

            Assert.AreEqual(DisconnectReason.ConnectionLost, exception.DisconnectReason);

            if (hangUp != ServerHangUp.Reset)
            {
                Assert.AreEqual("An established connection was aborted by the server.", exception.Message);
            }
        }

        [TestMethod]
        [Timeout(10_000)]
        public async Task ServerSendsUnsupportedMessageType_RaisesErrorOccurred()
        {
            // This test verifies the current behavior, but this is not necessarily the behavior we want.
            // We should consider treating any exception as a "disconnect" since we're effectively interrupting
            // the message loop.

            Server.Start();

            using var client = new SshClient(Server.CreateConnectionInfo());
            var errors = new List<ExceptionEventArgs>();
            using var errorOccurred = new ManualResetEventSlim();
            client.ErrorOccurred += (_, e) =>
            {
                errors.Add(e);
                errorOccurred.Set();
            };
            client.Connect();

            // 255 is in the range reserved for local extensions, and nothing has claimed it.
            await Server.SendAsync([255, 5, 5]);

            Assert.IsTrue(errorOccurred.Wait(WaitTimeout));

            // IsConnected settles just after ErrorOccurred is raised.
            Assert.IsTrue(SpinWait.SpinUntil(() => !client.IsConnected, WaitTimeout));

            client.Disconnect();
            client.Dispose();

            Assert.HasCount(1, errors);

            var exception = Assert.IsExactInstanceOfType<SshException>(errors[0].Exception);

            Assert.AreEqual("Message type 255 is not supported.", errors[0].Exception.Message);
        }

        [TestMethod]
        [Timeout(10_000)]
        public void GlobalRequests_AreRefusedWhenAReplyIsWanted()
        {
            Server.Start(static async server =>
            {
                await server.ExchangeIdentificationAsync();
                await server.NegotiateAlgorithmsAsync();
                await server.ExchangeKeysAsync();
                await server.AuthenticateAsync();
                await server.SendAsync(new GlobalRequestMessage(Encoding.ASCII.GetBytes("unknown-request"), wantReply: false));
                await server.SendAsync(new GlobalRequestMessage(Encoding.ASCII.GetBytes("unknown-request"), wantReply: true));
                await server.ServeAsync();
            });

            using var client = new SshClient(Server.CreateConnectionInfo());
            var errors = new List<ExceptionEventArgs>();
            client.ErrorOccurred += (_, e) => errors.Add(e);
            client.Connect();

            Assert.IsTrue(SpinWait.SpinUntil(() => Server.ReceivedMessages.OfType<RequestFailureMessage>().Any(), WaitTimeout));

            // The client answers in order, so once the server has read the client's disconnect it has read
            // any answer to the first request too.
            client.Disconnect();

            Assert.IsTrue(SpinWait.SpinUntil(() => Server.ReceivedMessages.OfType<DisconnectMessage>().Any(), WaitTimeout));
            Assert.HasCount(1, Server.ReceivedMessages.OfType<RequestFailureMessage>().ToArray());
            Assert.IsEmpty(errors);
        }

        /// <summary>
        /// The server starts a second key exchange straight after authentication. The connection carries on
        /// under the new keys, and the client does not offer strict key exchange again: it is agreed on the
        /// first key exchange only.
        /// </summary>
        [TestMethod]
        [Timeout(10_000)]
        public void ServerStartsAnotherKeyExchange_ConnectionCarriesOn()
        {
            Server.Start(static async server =>
            {
                await server.ExchangeIdentificationAsync();
                await server.NegotiateAlgorithmsAsync();
                await server.ExchangeKeysAsync();
                await server.AuthenticateAsync();

                await server.NegotiateAlgorithmsAsync();
                await server.ExchangeKeysAsync();

                // The client answers this under the new keys, and the server only records the answer if its
                // MAC verifies.
                await server.SendAsync(new GlobalRequestMessage(Encoding.ASCII.GetBytes("are-you-there"), wantReply: true));
                await server.ServeAsync();
            });

            using var client = new SshClient(Server.CreateConnectionInfo());

            client.Connect();

            Assert.IsTrue(SpinWait.SpinUntil(() => Server.ReceivedMessages.OfType<RequestFailureMessage>().Any(), WaitTimeout));
            Assert.IsTrue(client.IsConnected);

            var keyExchangeInits = Server.ReceivedMessages.OfType<KeyExchangeInitMessage>().ToArray();

            Assert.HasCount(2, keyExchangeInits);
            Assert.Contains("kex-strict-c-v00@openssh.com", keyExchangeInits[0].KeyExchangeAlgorithms);
            Assert.DoesNotContain("kex-strict-c-v00@openssh.com", keyExchangeInits[1].KeyExchangeAlgorithms);
        }

        [TestMethod]
        [Timeout(60_000)]
        public async Task ServerAndClientDisconnectAtOnce_NeitherThrows()
        {
            for (var i = 0; i < 50; i++)
            {
                var server = new SshServer();

                try
                {
                    server.Start();

                    using var client = new SshClient(server.CreateConnectionInfo());

                    client.Connect();

                    var serverDisconnect = server.SendAsync(new DisconnectMessage(DisconnectReason.ServiceNotAvailable, "Not today!"));

                    client.Disconnect();

                    try
                    {
                        await serverDisconnect;
                    }
                    catch (IOException)
                    {
                        // The client closed the connection first.
                    }
                }
                finally
                {
                    server.Dispose();
                }

                server.ThrowIfFaulted();
            }
        }

        [TestMethod]
        public void ChannelRemotePacketSizeZero_SendingDataReturns()
        {
            Server.Start(static async server =>
            {
                await server.ExchangeIdentificationAsync();
                await server.NegotiateAlgorithmsAsync();
                await server.ExchangeKeysAsync();
                await server.AuthenticateAsync();
                await server.ServeAsync(static (channel, _) => channel.SendSuccessAsync(), maximumPacketSize: 0);
            });

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.Connect();
            using var command = client.CreateCommand("cat");

            _ = command.BeginExecute();

            using (var inputStream = command.CreateInputStream())
            {
                inputStream.Write([1, 2, 3, 4], 0, 4); // Regression test against infinite loop (6ee878f3).
            }

            Assert.IsTrue(SpinWait.SpinUntil(() => Server.ReceivedMessages.OfType<ChannelEofMessage>().Any(), WaitTimeout));
            Assert.IsEmpty(Server.ReceivedMessages.OfType<ChannelDataMessage>());
        }
    }
}
