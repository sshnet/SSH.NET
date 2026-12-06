#nullable enable
using System;
using System.Diagnostics;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Renci.SshNet.Common;

namespace Renci.SshNet.Tests.TestServer
{
    /// <summary>
    /// Tests of the proxy server itself.
    /// </summary>
    [TestClass]
    public class ProxyServerTest
    {
        [TestMethod]
        public void FailingScript_DropsTheClientAndIsReported()
        {
            using var proxy = new ProxyServer();

            proxy.Start(static async proxy =>
            {
                await proxy.ReadAsync(4); // the SOCKS5 client hello

                throw new NotImplementedException("the proxy gave up");
            });

            using var client = new SshClient(new ConnectionInfo("127.0.0.1", 22, "user", ProxyTypes.Socks5, "127.0.0.1", proxy.Port, "proxyUser", "proxyPassword", new PasswordAuthenticationMethod("user", "password")));

            // We assert that the test finishes without waiting for the client timeout
            // (i.e. much sooner).
            Assert.AreEqual(TimeSpan.FromSeconds(30), client.ConnectionInfo.Timeout);

            var stopwatch = Stopwatch.StartNew();

            _ = Assert.ThrowsExactly<SshConnectionException>(client.Connect);

            Assert.IsLessThan(TimeSpan.FromSeconds(10), stopwatch.Elapsed);

            proxy.Dispose();

            var exception = Assert.ThrowsExactly<InvalidOperationException>(proxy.ThrowIfFaulted);

            var innerException = Assert.IsInstanceOfType<NotImplementedException>(exception.InnerException);

            Assert.AreEqual("the proxy gave up", innerException.Message);
        }
    }
}
