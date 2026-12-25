using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using Moq;

using Renci.SshNet.Channels;

namespace Renci.SshNet.Tests.Classes
{
    [TestClass]
    public class ForwardedPortLocalTest_Started_QueuedConnections
    {
        private const int ConnectionCount = 3;

        private Mock<ISession> _sessionMock;
        private Mock<IConnectionInfo> _connectionInfoMock;
        private ForwardedPortLocal _forwardedPort;
        private List<Socket> _clients;
        private ManualResetEvent _releaseChannels;
        private int _channelsBound;
        private CountdownEvent _allChannelsBound;

        [TestInitialize]
        public void Setup()
        {
            _clients = new List<Socket>();
            _releaseChannels = new ManualResetEvent(false);
            _allChannelsBound = new CountdownEvent(ConnectionCount);

            _connectionInfoMock = new Mock<IConnectionInfo>(MockBehavior.Strict);
            _connectionInfoMock.Setup(p => p.Timeout).Returns(TimeSpan.FromSeconds(15));

            _sessionMock = new Mock<ISession>(MockBehavior.Strict);
            _sessionMock.Setup(p => p.SessionLoggerFactory).Returns(NullLoggerFactory.Instance);
            _sessionMock.Setup(p => p.IsConnected).Returns(true);
            _sessionMock.Setup(p => p.ConnectionInfo).Returns(_connectionInfoMock.Object);
            _sessionMock.Setup(p => p.CreateChannelDirectTcpip()).Returns(CreateChannel);

            _forwardedPort = new ForwardedPortLocal(IPAddress.Loopback.ToString(), 0, "193.168.1.5", 22)
            {
                Session = _sessionMock.Object
            };
        }

        [TestCleanup]
        public void Cleanup()
        {
            _ = _releaseChannels.Set();

            foreach (var client in _clients)
            {
                client.Dispose();
            }

            _forwardedPort.Dispose();
            _releaseChannels.Dispose();
            _allChannelsBound.Dispose();
        }

        [TestMethod] // issue #1858
        public void EveryQueuedConnectionShouldGetAChannelWhileEarlierChannelsAreStillBound()
        {
            _forwardedPort.Start();

            var endPoint = new IPEndPoint(IPAddress.Loopback, (int)_forwardedPort.BoundPort);

            // Queue the connections back to back, so that the listener has more than one pending
            // connection and accepts complete synchronously.
            for (var i = 0; i < ConnectionCount; i++)
            {
                var client = new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                _clients.Add(client);
                client.Connect(endPoint);
            }

            // Bind blocks for the lifetime of a forwarded connection (here until the test releases it),
            // so it must not keep connections that were already accepted from being processed.
            Assert.IsTrue(_allChannelsBound.Wait(TimeSpan.FromSeconds(5)),
                          $"Only {Volatile.Read(ref _channelsBound)} of {ConnectionCount} queued connections got a bound channel.");
        }

        private IChannelDirectTcpip CreateChannel()
        {
            var channelMock = new Mock<IChannelDirectTcpip>(MockBehavior.Strict);
            channelMock.Setup(p => p.Open(_forwardedPort.Host, _forwardedPort.Port, _forwardedPort, It.IsAny<Socket>()));
            channelMock.Setup(p => p.Bind())
                       .Callback(() =>
                           {
                               _ = Interlocked.Increment(ref _channelsBound);
                               _ = _allChannelsBound.Signal();
                               _ = _releaseChannels.WaitOne(TimeSpan.FromSeconds(30));
                           });
            channelMock.Setup(p => p.Dispose());
            return channelMock.Object;
        }
    }
}
