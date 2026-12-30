#nullable enable
using System.Net;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Renci.SshNet.Tests.TestServer
{
    public abstract class ProxyServerTestBase : SshServerTestBase
    {
        protected ProxyServer Proxy { get; private set; } = null!;

        [TestInitialize]
        public void CreateProxy()
        {
            Proxy = new ProxyServer();
        }

        [TestCleanup]
        public void DisposeProxy()
        {
            Proxy.Dispose();
            Proxy.ThrowIfFaulted();
        }

        /// <summary>Creates connection info for the server, through the proxy.</summary>
        protected ConnectionInfo CreateConnectionInfo(ProxyTypes proxyType, string? proxyUsername = "proxyUser", string? proxyPassword = "proxyPassword")
        {
            var server = Server.CreateConnectionInfo();

            return new ConnectionInfo(
                // SOCKS4 destination cannot be IPv6, so use mapped IPv4 for dual-mode sockets.
                IPAddress.TryParse(server.Host, out IPAddress? serverIp) && serverIp.IsIPv4MappedToIPv6
                    ? serverIp.MapToIPv4().ToString()
                    : server.Host,
                server.Port,
                "user",
                proxyType,
                "127.0.0.1",
                Proxy.Port,
                proxyUsername,
                proxyPassword,
                new PasswordAuthenticationMethod("user", "password"));
        }
    }
}
