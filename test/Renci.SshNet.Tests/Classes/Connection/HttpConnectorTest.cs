#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Renci.SshNet.Common;
using Renci.SshNet.Tests.TestServer;

namespace Renci.SshNet.Tests.Classes.Connection
{
    /// <summary>
    /// Connecting through an HTTP proxy, which the client asks to open a tunnel with <c>CONNECT</c>.
    /// </summary>
    [TestClass]
    public class HttpConnectorTest : ProxyServerTestBase
    {
        [TestMethod]
        [DataRow("proxyUser", "proxyPassword", "Proxy-Authorization: Basic cHJveHlVc2VyOnByb3h5UGFzc3dvcmQ=")]
        [DataRow("proxyUser", null, "Proxy-Authorization: Basic cHJveHlVc2VyOg==")]
        [DataRow("proxyUser", "", "Proxy-Authorization: Basic cHJveHlVc2VyOg==")]
        [DataRow(null, "proxyPassword", null)]
        [DataRow("", "proxyPassword", null)]
        public void Connect_SendsTheConnectRequest(string? proxyUsername, string? proxyPassword, string? expectedAuthorization)
        {
            Server.Start();

            var connectionInfo = CreateConnectionInfo(ProxyTypes.Http, proxyUsername, proxyPassword);
            var request = new List<string>();

            Proxy.Start(async proxy =>
            {
                for (var line = await proxy.ReadLineAsync(); line.Length > 0; line = await proxy.ReadLineAsync())
                {
                    request.Add(line);
                }

                await proxy.WriteAsync("HTTP/1.0 200 OK\r\n\r\n"u8.ToArray());
                await proxy.RelayAsync(connectionInfo.Host, connectionInfo.Port);
            });

            using var client = new SshClient(connectionInfo);
            client.Connect();

            var connect = string.Format(CultureInfo.InvariantCulture, "CONNECT {0}:{1} HTTP/1.0", connectionInfo.Host, connectionInfo.Port);

            CollectionAssert.AreEqual(expectedAuthorization is null ? new[] { connect } : new[] { connect, expectedAuthorization }, request);
        }

        [TestMethod]
        [DataRow("HTTP/1.0 200 OK\r\n\r\n", true)]
        [DataRow("HTTP/1.0 200 OK\r\nContent-Type: application/octet-stream\r\n\r\n", false)]
        [DataRow("HTTP/1.0 200 OK\r\nContent-Length: 10\r\nContent-Type: application/octet-stream\r\n\r\nTEEN_BYTES", false)]
        [DataRow("\r\nSSH.NET\r\nHTTP/1.0 200 OK\r\n\r\n", false)]
        public async Task Connect_ReadsOnlyTheResponse(string response, bool isAsync)
        {
            Server.Start();

            var connectionInfo = CreateConnectionInfo(ProxyTypes.Http);

            Proxy.Start(async proxy =>
            {
                while ((await proxy.ReadLineAsync()).Length > 0)
                {
                }

                await proxy.WriteAsync(Encoding.ASCII.GetBytes(response));
                await proxy.RelayAsync(connectionInfo.Host, connectionInfo.Port);
            });

            using var client = new SshClient(connectionInfo);

            await (isAsync ? client.ConnectAsync(CancellationToken.None) : Task.Run(client.Connect));

            Assert.IsTrue(client.IsConnected);
        }

        [TestMethod]
        [DataRow("HTTP/1.0 404 I searched everywhere, really...\r\n", "HTTP: Status code 404, \"I searched everywhere, really...\"")]
        [DataRow("Whatever\r\n", "HTTP response does not contain status line.")]
        [DataRow("", "HTTP response does not contain status line.")]
        public void ProxyRefusesTheTunnel_Throws(string response, string expectedMessage)
        {
            var connectionInfo = CreateConnectionInfo(ProxyTypes.Http);

            Proxy.Start(async proxy =>
            {
                while ((await proxy.ReadLineAsync()).Length > 0)
                {
                }

                await proxy.WriteAsync(Encoding.ASCII.GetBytes(response));
                proxy.ShutdownSend();
            });

            using var client = new SshClient(connectionInfo);

            var exception = Assert.ThrowsExactly<ProxyException>(client.Connect);

            Assert.AreEqual(expectedMessage, exception.Message);
        }

        [TestMethod]
        [DataRow("")]
        [DataRow("HTTP/1.0 200 OK\r\n")]
        [DataRow("HTTP/1.0 200 OK\r\nContent-Length: 10\r\n\r\nTOO_FEW")]
        public void ProxyStopsPartWayThroughTheResponse_TimesOut(string response)
        {
            var connectionInfo = CreateConnectionInfo(ProxyTypes.Http);
            connectionInfo.Timeout = TimeSpan.FromMilliseconds(200);

            Proxy.Start(async proxy =>
            {
                while ((await proxy.ReadLineAsync()).Length > 0)
                {
                }

                await proxy.WriteAsync(Encoding.ASCII.GetBytes(response));
            });

            using var client = new SshClient(connectionInfo);

            var exception = Assert.ThrowsExactly<SshOperationTimeoutException>(client.Connect);

            Assert.AreEqual("Socket read operation has timed out after 200 milliseconds.", exception.Message);
        }
    }
}
