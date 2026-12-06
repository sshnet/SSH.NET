using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Renci.SshNet.Tests.TestServer
{
    public abstract class SshServerTestBase
    {
        protected SshServer Server { get; private set; }

        [TestInitialize]
        public void CreateServer()
        {
            Server = new SshServer();
        }

        [TestCleanup]
        public void DisposeServer()
        {
            Server.Dispose();
            Server.ThrowIfFaulted();
        }
    }
}
