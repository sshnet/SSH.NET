#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Renci.SshNet.Common;
using Renci.SshNet.Tests.TestServer;

namespace Renci.SshNet.Tests.Classes.Connection
{
    /// <summary>
    /// Connecting through a SOCKS5 proxy.
    /// </summary>
    [TestClass]
    public class Socks5ConnectorTest : ProxyServerTestBase
    {
        /// <summary>Version 5, offering no authentication and username/password.</summary>
        private static readonly byte[] ClientHello = [0x05, 0x02, 0x00, 0x02];

        /// <summary>Version 5, succeeded, reserved, and the bound IPv4 address and port, which the client ignores.</summary>
        private static readonly byte[] Succeeded = [0x05, 0x00, 0x00, 0x01, 10, 0, 0, 1, 0x12, 0x34];

        [TestMethod]
        [DynamicData(nameof(Hosts))]
        public async Task Connect_WithoutAuthentication_SendsTheConnectRequest(string host, byte[] expectedAddress, bool isAsync)
        {
            Server.Start();

            // The proxy connects to the server wherever the client asks it to.
            var server = Server.CreateConnectionInfo();
            var connectionInfo = new ConnectionInfo(host, server.Port, "user", ProxyTypes.Socks5, "127.0.0.1", Proxy.Port, "proxyUser", "proxyPassword", new PasswordAuthenticationMethod("user", "password"));

            // Version 5, CONNECT, reserved, the address, and the port.
            byte[] expectedConnectRequest = [0x05, 0x01, 0x00, .. expectedAddress, (byte)(server.Port >> 8), (byte)server.Port];
            byte[]? clientHello = null;
            byte[]? connectRequest = null;

            Proxy.Start(async proxy =>
            {
                clientHello = await proxy.ReadAsync(ClientHello.Length);
                await proxy.WriteAsync([0x05, 0x00]); // server hello: no authentication
                connectRequest = await proxy.ReadAsync(expectedConnectRequest.Length);
                await proxy.WriteAsync(Succeeded);
                await proxy.RelayAsync(server.Host, server.Port);
            });

            using var client = new SshClient(connectionInfo);

            await (isAsync ? client.ConnectAsync(CancellationToken.None) : Task.Run(client.Connect));

            Assert.IsTrue(client.IsConnected);
            CollectionAssert.AreEqual(ClientHello, clientHello);
            CollectionAssert.AreEqual(expectedConnectRequest, connectRequest);
        }

        private static IEnumerable<(string Host, byte[] ExpectedAddress, bool IsAsync)> Hosts
        {
            get
            {
                return
                [
                    ("127.0.0.1", [0x01, 127, 0, 0, 1], false),
                    ("127.0.0.1", [0x01, 127, 0, 0, 1], true),
                    ("::1", [0x04, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1], false),
                    ("localhost", [0x03, 9, .. "localhost"u8], false),
                ];
            }
        }

        [TestMethod]
        public void Connect_WithUsernameAndPassword_Authenticates()
        {
            Server.Start();

            var connectionInfo = CreateConnectionInfo(ProxyTypes.Socks5, "proxyUser", "proxyPassword");

            // Version 1, then the username and password, each preceded by its length.
            byte[] expectedAuthentication = [0x01, 9, .. "proxyUser"u8, 13, .. "proxyPassword"u8];
            byte[]? authentication = null;

            Proxy.Start(async proxy =>
            {
                await proxy.ReadAsync(ClientHello.Length);
                await proxy.WriteAsync([0x05, 0x02]); // server hello: username/password
                authentication = await proxy.ReadAsync(expectedAuthentication.Length);
                await proxy.WriteAsync([0x01, 0x00]); // success
                await proxy.ReadAsync(10); // the request, for an IPv4 address
                await proxy.WriteAsync(Succeeded);
                await proxy.RelayAsync(connectionInfo.Host, connectionInfo.Port);
            });

            using var client = new SshClient(connectionInfo);
            client.Connect();

            Assert.IsTrue(client.IsConnected);
            CollectionAssert.AreEqual(expectedAuthentication, authentication);
        }

        [TestMethod]
        public void Connect_ReplyHasAnIPv6BoundAddress_Connects()
        {
            Server.Start();

            var connectionInfo = CreateConnectionInfo(ProxyTypes.Socks5);

            Proxy.Start(async proxy =>
            {
                await proxy.ReadAsync(ClientHello.Length);
                await proxy.WriteAsync([0x05, 0x00]); // server hello: no authentication
                await proxy.ReadAsync(10);
                await proxy.WriteAsync([0x05, 0x00, 0x00, 0x04, 0xfe, 0x80, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0x12, 0x34]);
                await proxy.RelayAsync(connectionInfo.Host, connectionInfo.Port);
            });

            using var client = new SshClient(connectionInfo);
            client.Connect();

            Assert.IsTrue(client.IsConnected);
        }

        [TestMethod]
        [DataRow(new byte[] { 0x04, 0x00 }, "SOCKS Version '4' is not supported.")]
        [DataRow(new byte[] { 0x05, 0xff }, "SOCKS5: No acceptable authentication methods were offered.")]
        [DataRow(new byte[] { 0x05, 0x01 }, "SOCKS5: Chosen authentication method '0x01' is not supported.")]
        public void ProxyRefusesTheClientHello_Throws(byte[] serverHello, string expectedMessage)
        {
            var connectionInfo = CreateConnectionInfo(ProxyTypes.Socks5);

            Proxy.Start(async proxy =>
            {
                await proxy.ReadAsync(ClientHello.Length);
                await proxy.WriteAsync(serverHello);
            });

            using var client = new SshClient(connectionInfo);

            var exception = Assert.ThrowsExactly<ProxyException>(client.Connect);

            Assert.AreEqual(expectedMessage, exception.Message);
        }

        [TestMethod]
        [DataRow(new byte[] { 0x01, 0x01 }, "SOCKS5: Username/Password authentication failed.")]
        [DataRow(new byte[] { 0x02, 0x00 }, "SOCKS5: Server authentication version is not valid.")]
        public void ProxyRefusesTheUsernameAndPassword_Throws(byte[] reply, string expectedMessage)
        {
            var connectionInfo = CreateConnectionInfo(ProxyTypes.Socks5, "proxyUser", "proxyPassword");

            Proxy.Start(async proxy =>
            {
                await proxy.ReadAsync(ClientHello.Length);
                await proxy.WriteAsync([0x05, 0x02]); // server hello: username/password
                await proxy.ReadAsync(25); // the authentication request
                await proxy.WriteAsync(reply);
            });

            using var client = new SshClient(connectionInfo);

            var exception = Assert.ThrowsExactly<ProxyException>(client.Connect);

            Assert.AreEqual(expectedMessage, exception.Message);
        }

        [TestMethod]
        [DataRow(256, 13, "Proxy username is too long.")]
        [DataRow(9, 256, "Proxy password is too long.")]
        public void UsernameOrPasswordTooLong_Throws(int usernameLength, int passwordLength, string expectedMessage)
        {
            var connectionInfo = CreateConnectionInfo(ProxyTypes.Socks5, new string('u', usernameLength), new string('p', passwordLength));

            Proxy.Start(async proxy =>
            {
                await proxy.ReadAsync(ClientHello.Length);
                await proxy.WriteAsync([0x05, 0x02]); // server hello: username/password
            });

            using var client = new SshClient(connectionInfo);

            var exception = Assert.ThrowsExactly<ProxyException>(client.Connect);

            Assert.AreEqual(expectedMessage, exception.Message);
        }

        [TestMethod]
        [DataRow(new byte[] { 0x05, 0x01 }, "SOCKS5: General failure.")]
        [DataRow(new byte[] { 0x05, 0x02 }, "SOCKS5: Connection not allowed by ruleset.")]
        [DataRow(new byte[] { 0x05, 0x03 }, "SOCKS5: Network unreachable.")]
        [DataRow(new byte[] { 0x05, 0x04 }, "SOCKS5: Host unreachable.")]
        [DataRow(new byte[] { 0x05, 0x05 }, "SOCKS5: Connection refused by destination host.")]
        [DataRow(new byte[] { 0x05, 0x06 }, "SOCKS5: TTL expired.")]
        [DataRow(new byte[] { 0x05, 0x07 }, "SOCKS5: Command not supported or protocol error.")]
        [DataRow(new byte[] { 0x05, 0x08 }, "SOCKS5: Address type not supported.")]
        [DataRow(new byte[] { 0x05, 0x09 }, "SOCKS5: Not valid response.")]
        [DataRow(new byte[] { 0x04, 0x00 }, "SOCKS5: Version 5 is expected.")]
        [DataRow(new byte[] { 0x05, 0x00, 0x01 }, "SOCKS5: 0 byte is expected.")]
        [DataRow(new byte[] { 0x05, 0x00, 0x00, 0x03 }, "Address type '3' is not supported.")]
        public void ProxyRefusesTheConnection_Throws(byte[] reply, string expectedMessage)
        {
            var connectionInfo = CreateConnectionInfo(ProxyTypes.Socks5);

            Proxy.Start(async proxy =>
            {
                await proxy.ReadAsync(ClientHello.Length);
                await proxy.WriteAsync([0x05, 0x00]); // server hello: no authentication
                await proxy.ReadAsync(10);
                await proxy.WriteAsync(reply);
            });

            using var client = new SshClient(connectionInfo);

            var exception = Assert.ThrowsExactly<ProxyException>(client.Connect);

            Assert.AreEqual(expectedMessage, exception.Message);
        }

        [TestMethod]
        [DataRow(0)]
        [DataRow(4)]
        [DataRow(9)]
        public void ProxyStopsPartWayThroughTheReply_TimesOut(int replyLength)
        {
            var connectionInfo = CreateConnectionInfo(ProxyTypes.Socks5);
            connectionInfo.Timeout = TimeSpan.FromMilliseconds(200);

            Proxy.Start(async proxy =>
            {
                await proxy.ReadAsync(ClientHello.Length);
                await proxy.WriteAsync([0x05, 0x00]); // server hello: no authentication
                await proxy.ReadAsync(10);
                await proxy.WriteAsync(Succeeded.Take(replyLength).ToArray());
            });

            using var client = new SshClient(connectionInfo);

            var exception = Assert.ThrowsExactly<SshOperationTimeoutException>(client.Connect);

            Assert.AreEqual("Socket read operation has timed out after 200 milliseconds.", exception.Message);
        }
    }
}
