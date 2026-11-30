using System;
using System.Net;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using Moq;

namespace Renci.SshNet.Tests.Classes
{
    /// <summary>
    /// Binding a local forward to a wildcard address (0.0.0.0) used to fail because the bound host was
    /// passed to <see cref="Dns.GetHostAddresses(string)"/>, which rejects 0.0.0.0 and :: as input.
    /// </summary>
    [TestClass]
    public class ForwardedPortLocalTest_Start_WildcardBoundHost
    {
        [TestMethod]
        public void StartShouldListenOnAllIpv4Interfaces()
        {
            var connectionInfoMock = new Mock<IConnectionInfo>(MockBehavior.Strict);
            var sessionMock = new Mock<ISession>(MockBehavior.Strict);

            _ = sessionMock.Setup(p => p.SessionLoggerFactory)
                           .Returns(NullLoggerFactory.Instance);
            _ = sessionMock.Setup(p => p.IsConnected)
                           .Returns(true);
            _ = sessionMock.Setup(p => p.ConnectionInfo)
                           .Returns(connectionInfoMock.Object);
            _ = connectionInfoMock.Setup(p => p.Timeout)
                                  .Returns(TimeSpan.FromSeconds(15));

            using (var forwardedPort = new ForwardedPortLocal("0.0.0.0", 0, "127.0.0.1", 80))
            {
                forwardedPort.Session = sessionMock.Object;

                forwardedPort.Start();

                Assert.IsTrue(forwardedPort.IsStarted);
                Assert.AreNotEqual(0u, forwardedPort.BoundPort);
            }
        }
    }
}
