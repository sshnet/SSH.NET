#nullable enable
using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Renci.SshNet.Common;
using Renci.SshNet.Tests.TestServer;

namespace Renci.SshNet.Tests.Classes.Connection
{
    /// <summary>
    /// Connecting through a SOCKS4 proxy.
    /// </summary>
    [TestClass]
    public class Socks4ConnectorTest : ProxyServerTestBase
    {
        /// <summary>Version 0, request granted, and the bound port and address, which the client ignores.</summary>
        private static readonly byte[] Granted = [0x00, 0x5a, 0x12, 0x34, 10, 0, 0, 1];

        [TestMethod]
        [DataRow("proxyUser", false)]
        [DataRow("proxyUser", true)]
        [DataRow(null, false)]
        public async Task Connect_SendsTheConnectRequest(string? proxyUsername, bool isAsync)
        {
            Server.Start();

            var connectionInfo = CreateConnectionInfo(ProxyTypes.Socks4, proxyUsername);

            // Version 4, CONNECT, the port, the IPv4 address, and the user ID ended by a null.
            byte[] expectedRequest =
            [
                0x04, 0x01, (byte)(connectionInfo.Port >> 8), (byte)connectionInfo.Port, 127, 0, 0, 1,
                .. Encoding.ASCII.GetBytes(proxyUsername ?? string.Empty), 0x00,
            ];
            byte[]? request = null;

            Proxy.Start(async proxy =>
            {
                request = await proxy.ReadAsync(expectedRequest.Length);
                await proxy.WriteAsync(Granted);
                await proxy.RelayAsync(connectionInfo.Host, connectionInfo.Port);
            });

            using var client = new SshClient(connectionInfo);

            if (isAsync)
            {
                await client.ConnectAsync(CancellationToken.None);
            }
            else
            {
                client.Connect();
            }

            Assert.IsTrue(client.IsConnected);
            CollectionAssert.AreEqual(expectedRequest, request);
        }

        [TestMethod]
        [DataRow(new byte[] { 0x00, 0x5b }, "SOCKS4: Connection rejected.")]
        [DataRow(new byte[] { 0x00, 0x5c }, "SOCKS4: Client is not running identd or not reachable from the server.")]
        [DataRow(new byte[] { 0x00, 0x5d }, "SOCKS4: Client's identd could not confirm the user ID string in the request.")]
        [DataRow(new byte[] { 0x00, 0x42 }, "SOCKS4: Not valid response.")]
        [DataRow(new byte[] { 0x04, 0x5a }, "SOCKS4: Null is expected.")]
        public void ProxyRefusesTheConnection_Throws(byte[] reply, string expectedMessage)
        {
            var connectionInfo = CreateConnectionInfo(ProxyTypes.Socks4);

            Proxy.Start(async proxy =>
            {
                await proxy.ReadAsync(18); // the request, with "proxyUser"
                await proxy.WriteAsync(reply);
            });

            using var client = new SshClient(connectionInfo);

            var exception = Assert.ThrowsExactly<ProxyException>(client.Connect);

            Assert.AreEqual(expectedMessage, exception.Message);
            Assert.IsNull(exception.InnerException);
        }

        [TestMethod]
        [DataRow(0)]
        [DataRow(1)]
        [DataRow(2)]
        [DataRow(7)]
        public void ProxyStopsPartWayThroughTheReply_TimesOut(int replyLength)
        {
            var connectionInfo = CreateConnectionInfo(ProxyTypes.Socks4);
            connectionInfo.Timeout = TimeSpan.FromMilliseconds(200);

            Proxy.Start(async proxy =>
            {
                await proxy.ReadAsync(18); // the request, with "proxyUser"
                await proxy.WriteAsync(Granted.Take(replyLength).ToArray());
            });

            using var client = new SshClient(connectionInfo);

            var exception = Assert.ThrowsExactly<SshOperationTimeoutException>(client.Connect);

            Assert.AreEqual("Socket read operation has timed out after 200 milliseconds.", exception.Message);
        }
    }
}
