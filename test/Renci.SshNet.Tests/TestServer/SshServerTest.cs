#nullable enable
using System;
using System.Diagnostics;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;

namespace Renci.SshNet.Tests.TestServer
{
    /// <summary>
    /// Tests of the test server itself.
    /// </summary>
    [TestClass]
    public class SshServerTest : SshServerTestBase
    {
        [TestMethod]
        public void Connect_CompletesAHandshake()
        {
            Server.Start();

            using var client = new SshClient(Server.CreateConnectionInfo());

            client.Connect();

            Assert.IsTrue(client.IsConnected);
            Assert.AreEqual("SSH-2.0-SshNetTestServer", client.ConnectionInfo.ServerVersion);
            Assert.AreEqual("ecdh-sha2-nistp256", client.ConnectionInfo.CurrentKeyExchangeAlgorithm);
            Assert.AreEqual("ssh-ed25519", client.ConnectionInfo.CurrentHostKeyAlgorithm);
            Assert.AreEqual("aes128-ctr", client.ConnectionInfo.CurrentClientEncryption);
            Assert.AreEqual("hmac-sha2-256", client.ConnectionInfo.CurrentClientHmacAlgorithm);
        }

        [TestMethod]
        public void Connect_WithoutStrictKeyExchange_CompletesAHandshake()
        {
            Server.Start(static async server =>
            {
                await server.ExchangeIdentificationAsync();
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
        public void Connect_RecordsTheClientMessages()
        {
            Server.Start();

            using var client = new SshClient(Server.CreateConnectionInfo());

            client.Connect();

            var messages = Server.ReceivedMessages;

            Assert.HasCount(5, messages);
            Assert.IsInstanceOfType<KeyExchangeInitMessage>(messages[0]);
            Assert.IsInstanceOfType<KeyExchangeEcdhInitMessage>(messages[1]);
            Assert.IsInstanceOfType<NewKeysMessage>(messages[2]);

            var requests = messages.Skip(3).OfType<UserAuthRequest>().ToArray();

            // The client asks with "none" to find out what it may use, and then uses the password.
            Assert.HasCount(2, requests);
            Assert.AreEqual("none", requests[0].MethodName);
            Assert.AreEqual("password", requests[1].MethodName);
            Assert.AreEqual("user", requests[1].UserName);
            Assert.AreEqual("password", requests[1].Password);
        }

        [TestMethod]
        public void FailingScript_DropsTheClientAndIsReported()
        {
            using var server = new SshServer();

            server.Start(static async server =>
            {
                await server.ExchangeIdentificationAsync();

                throw new NotImplementedException("the server gave up");
            });

            using var client = new SshClient(server.CreateConnectionInfo());

            // We assert that the test finishes without waiting for the client timeout
            // (i.e. much sooner).
            Assert.AreEqual(TimeSpan.FromSeconds(30), client.ConnectionInfo.Timeout);

            var stopwatch = Stopwatch.StartNew();

            _ = Assert.ThrowsExactly<SshConnectionException>(client.Connect);

            Assert.IsLessThan(TimeSpan.FromSeconds(10), stopwatch.Elapsed);

            server.Dispose();

            var exception = Assert.ThrowsExactly<InvalidOperationException>(server.ThrowIfFaulted);

            var innerException = Assert.IsInstanceOfType<NotImplementedException>(exception.InnerException);

            Assert.AreEqual("the server gave up", innerException.Message);
        }
    }
}
