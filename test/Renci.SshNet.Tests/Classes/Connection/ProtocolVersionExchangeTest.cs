#nullable enable
using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Renci.SshNet.Common;
using Renci.SshNet.Connection;
using Renci.SshNet.Tests.TestServer;

namespace Renci.SshNet.Tests.Classes.Connection
{
    /// <summary>
    /// How the client reads the lines a server sends before its identification string, and the
    /// identification string itself.
    /// </summary>
    [TestClass]
    public class ProtocolVersionExchangeTest : SshServerTestBase
    {
        private const int MaximumBannerLines = 1024;
        private const int MaximumBannerLineLength = 8192;

        [TestMethod]
        [DataRow("", "SSH-2.0-OurSSHAppliance", "OurSSHAppliance", null)]
        [DataRow("", "SSH-2.0-", "", null)]
        [DataRow("Welcome stranger!\r\n\r\n", "SSH-2.0-OurSSHAppliance", "OurSSHAppliance", null)]
        [DataRow("\r\nWelcome stranger!\r\n\r\n", "SSH-2.0-OurSSHAppliance-1.4.7 Use at own risk.한", "OurSSHAppliance-1.4.7", "Use at own risk.한")]
        public void ValidIdentification_IsReported(string banner, string identification, string softwareVersion, string? comments)
        {
            Server.Start(async server =>
            {
                await server.WriteRawAsync(Encoding.UTF8.GetBytes(banner));
                await server.ExchangeIdentificationAsync(identification);
                await server.NegotiateAlgorithmsAsync();
                await server.ExchangeKeysAsync();
                await server.AuthenticateAsync();
                await server.ServeAsync();
            });

            using var client = new SshClient(Server.CreateConnectionInfo());

            SshIdentification? actual = null;
            client.ServerIdentificationReceived += (_, e) => actual = e.SshIdentification;

            client.Connect();

            Assert.IsNotNull(actual);
            Assert.AreEqual("2.0", actual.ProtocolVersion);
            Assert.AreEqual(softwareVersion, actual.SoftwareVersion);
            Assert.AreEqual(comments, actual.Comments);
            Assert.AreEqual(client.ConnectionInfo.ClientVersion, Server.ClientIdentification);
        }

        /// <summary>
        /// The server ends its lines in a bare line feed, which RFC 4253 does not allow but which some
        /// servers do.
        /// </summary>
        [TestMethod]
        public void IdentificationTerminatedByLineFeedWithoutCarriageReturn_IsReported()
        {
            Server.Start(static async server =>
            {
                await server.WriteRawAsync(Encoding.ASCII.GetBytes("Welcome stranger!\n\n" + server.Identification + "\n"));
                await server.ReadIdentificationAsync();
                await server.NegotiateAlgorithmsAsync();
                await server.ExchangeKeysAsync();
                await server.AuthenticateAsync();
                await server.ServeAsync();
            });

            using var client = new SshClient(Server.CreateConnectionInfo());

            SshIdentification? actual = null;
            client.ServerIdentificationReceived += (_, e) => actual = e.SshIdentification;

            client.Connect();

            Assert.IsNotNull(actual);
            Assert.AreEqual("2.0", actual.ProtocolVersion);
            Assert.AreEqual("SshNetTestServer", actual.SoftwareVersion);
            Assert.IsNull(actual.Comments);
        }

        [TestMethod]
        public void ServerClosesWithoutSendingAnything_ShouldThrow()
        {
            Server.Start(static server =>
            {
                server.ShutdownSend();
                return Task.CompletedTask;
            });

            using var client = new SshClient(Server.CreateConnectionInfo());

            var exception = Assert.ThrowsExactly<SshConnectionException>(client.Connect);

            Assert.AreEqual("The connection to the remote server was closed before a valid SSH identification string was received.", exception.Message);
        }

        [TestMethod]
        public void ServerSendsOnlyProtocolVersionAndCloses_ShouldThrow()
        {
            // "SSH-2.0" has no dash after the protocol version, so it is not an identification string,
            // and the client goes on looking for one until the server closes the connection.

            Server.Start(static async server =>
            {
                await server.ExchangeIdentificationAsync("SSH-2.0");
                server.ShutdownSend();
            });

            using var client = new SshClient(Server.CreateConnectionInfo());

            var exception = Assert.ThrowsExactly<SshConnectionException>(client.Connect);

            Assert.AreEqual("The connection to the remote server was closed before a valid SSH identification string was received.", exception.Message);
        }

        [TestMethod]
        public void ServerSendsNullCharacter_ShouldThrow()
        {
            Server.Start(static async server =>
            {
                await server.ExchangeIdentificationAsync("한!\0한SSH-2.0-SshNetTestServer");
            });

            using var client = new SshClient(Server.CreateConnectionInfo());

            var exception = Assert.ThrowsExactly<SshConnectionException>(client.Connect);

            Assert.AreEqual("The server response contained an invalid null character before a valid SSH identification string was received.", exception.Message);
        }

        [TestMethod]
        public void ServerSendsNoIdentificationWithinTimeout_ShouldThrow()
        {
            Server.Start(static server => server.WriteRawAsync(Encoding.ASCII.GetBytes("Welcome!\r\n")));

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.ConnectionInfo.Timeout = TimeSpan.FromMilliseconds(200);

            var exception = Assert.ThrowsExactly<SshOperationTimeoutException>(client.Connect);

            Assert.AreEqual("Socket read operation has timed out after 200 milliseconds.", exception.Message);
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task TooManyBannerLines_ShouldThrow(bool isAsync)
        {
            Server.Start(static async server =>
            {
                await server.WriteRawAsync(Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("Banner line\r\n", MaximumBannerLines))));
                await server.ExchangeIdentificationAsync();
            });

            using var client = new SshClient(Server.CreateConnectionInfo());

            var exception = await Assert.ThrowsExactlyAsync<SshConnectionException>(() => Connect(client, isAsync));

            Assert.StartsWith("The server response exceeded the maximum allowed number of banner lines", exception.Message, StringComparison.Ordinal);
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task BannerLineTooLong_ShouldThrow(bool isAsync)
        {
            Server.Start(static async server =>
            {
                await server.WriteRawAsync(Encoding.ASCII.GetBytes(new string('A', MaximumBannerLineLength - 1) + "\r\n"));
                await server.ExchangeIdentificationAsync();
            });

            using var client = new SshClient(Server.CreateConnectionInfo());

            var exception = await Assert.ThrowsExactlyAsync<SshConnectionException>(() => Connect(client, isAsync));

            Assert.StartsWith("The server returned a banner line that exceeds the maximum allowed length", exception.Message, StringComparison.Ordinal);
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task BannerLineOfMaximumLength_ShouldConnect(bool isAsync)
        {
            Server.Start(static async server =>
            {
                await server.WriteRawAsync(Encoding.ASCII.GetBytes(new string('A', MaximumBannerLineLength - 2) + "\r\n"));
                await server.ExchangeIdentificationAsync();
                await server.NegotiateAlgorithmsAsync();
                await server.ExchangeKeysAsync();
                await server.AuthenticateAsync();
                await server.ServeAsync();
            });

            using var client = new SshClient(Server.CreateConnectionInfo());

            await Connect(client, isAsync);

            Assert.IsTrue(client.IsConnected);
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task MaximumNumberOfBannerLines_ShouldConnect(bool isAsync)
        {
            Server.Start(static async server =>
            {
                // The identification string counts as one of the lines.
                await server.WriteRawAsync(Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("Banner line\r\n", MaximumBannerLines - 1))));
                await server.ExchangeIdentificationAsync();
                await server.NegotiateAlgorithmsAsync();
                await server.ExchangeKeysAsync();
                await server.AuthenticateAsync();
                await server.ServeAsync();
            });

            using var client = new SshClient(Server.CreateConnectionInfo());

            await Connect(client, isAsync);

            Assert.IsTrue(client.IsConnected);
        }

        private async Task Connect(SshClient client, bool isAsync)
        {
            if (isAsync)
            {
                await client.ConnectAsync(CancellationToken.None);
            }
            else
            {
                client.Connect();
            }
        }
    }
}
