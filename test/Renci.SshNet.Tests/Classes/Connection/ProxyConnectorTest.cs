#nullable enable
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Renci.SshNet.Common;
using Renci.SshNet.Tests.TestServer;

namespace Renci.SshNet.Tests.Classes.Connection
{
    /// <summary>
    /// What connecting through a proxy does whatever the kind of proxy.
    /// </summary>
    [TestClass]
    public class ProxyConnectorTest : ProxyServerTestBase
    {
        [TestMethod]
        [DataRow(ProxyTypes.Http)]
        [DataRow(ProxyTypes.Socks4)]
        [DataRow(ProxyTypes.Socks5)]
        public void NothingListensOnTheProxyPort_Throws(ProxyTypes proxyType)
        {
            // A bound socket that is not listening holds the port, so the connection is refused.
            using var notListening = new Socket(SocketType.Stream, ProtocolType.Tcp);
            notListening.Bind(new IPEndPoint(IPAddress.Loopback, 0));

            var server = Server.CreateConnectionInfo();
            var connectionInfo = new ConnectionInfo(server.Host, server.Port, "user", proxyType, "127.0.0.1", ((IPEndPoint)notListening.LocalEndPoint!).Port, "proxyUser", "proxyPassword", new PasswordAuthenticationMethod("user", "password"));

            using var client = new SshClient(connectionInfo);

            var exception = Assert.ThrowsExactly<SocketException>(client.Connect);

            Assert.AreEqual(SocketError.ConnectionRefused, exception.SocketErrorCode);
        }

        [TestMethod]
        [DataRow(ProxyTypes.Http)]
        [DataRow(ProxyTypes.Socks4)]
        [DataRow(ProxyTypes.Socks5)]
        public void ProxyHostDoesNotResolve_Throws(ProxyTypes proxyType)
        {
            var server = Server.CreateConnectionInfo();
            var connectionInfo = new ConnectionInfo(server.Host, server.Port, "user", proxyType, "invalid.", Proxy.Port, "proxyUser", "proxyPassword", new PasswordAuthenticationMethod("user", "password"));

            using var client = new SshClient(connectionInfo);

            var exception = Assert.ThrowsExactly<SocketException>(client.Connect);

            Assert.IsTrue(exception.SocketErrorCode is SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData, exception.SocketErrorCode.ToString());
        }

        [TestMethod]
        [DynamicData(nameof(Refusals))]
        public void ProxyRefusesTheTunnel_TheConnectionToTheProxyIsClosed(ProxyTypes proxyType, byte[] reply, string expectedMessage)
        {
            using var closed = new ManualResetEventSlim();

            Proxy.Start(async proxy =>
            {
                await proxy.WriteAsync(reply);
                await proxy.ReadToEndAsync();
                closed.Set();
            });

            using var client = new SshClient(CreateConnectionInfo(proxyType));

            var exception = Assert.ThrowsExactly<ProxyException>(client.Connect);

            Assert.AreEqual(expectedMessage, exception.Message);
            Assert.IsTrue(closed.Wait(TimeSpan.FromSeconds(5)));
        }

        private static IEnumerable<(ProxyTypes ProxyType, byte[] Reply, string ExpectedMessage)> Refusals
        {
            get
            {
                return
                [
                    (ProxyTypes.Http, "HTTP/1.0 403 Forbidden\r\n"u8.ToArray(), "HTTP: Status code 403, \"Forbidden\""),
                    (ProxyTypes.Socks4, [0x00, 0x5b], "SOCKS4: Connection rejected."),
                    (ProxyTypes.Socks5, [0x05, 0xff], "SOCKS5: No acceptable authentication methods were offered."),
                ];
            }
        }
    }
}
