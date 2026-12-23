#nullable enable
using System;
using System.IO;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Renci.SshNet.Common;
using Renci.SshNet.Tests.TestServer;

namespace Renci.SshNet.Tests.Classes
{
    /// <summary>
    /// Every transfer fails cleanly when the server refuses to run <c>scp</c>, as the test server does by
    /// default.
    /// </summary>
    [TestClass]
    public class ScpClientTest_ExecRequestRefused : SshServerTestBase
    {
        [TestMethod]
        [Timeout(10_000)]
        [DataRow("Download to Stream", "scp -f /home/sshnet/remote")]
        [DataRow("Download to FileInfo", "scp -pf /home/sshnet/remote")]
        [DataRow("Download to DirectoryInfo", "scp -prf /home/sshnet/remote")]
        [DataRow("Upload Stream", "scp -t -d /home/sshnet")]
        [DataRow("Upload FileInfo", "scp -t -d /home/sshnet")]
        [DataRow("Upload DirectoryInfo", "scp -r -p -d -t /home/sshnet/remote")]
        public void Transfer_Throws(string transfer, string expectedCommand)
        {
            Server.Start();

            var localFile = Path.GetTempFileName();

            try
            {
                using var client = new ScpClient(Server.CreateConnectionInfo(), RemotePathTransformation.None);
                var progressEvents = 0;
                client.Uploading += (_, _) => progressEvents++;
                client.Downloading += (_, _) => progressEvents++;
                client.Connect();

                var directory = new DirectoryInfo(Path.GetTempPath());

                Action action = transfer switch
                {
                    "Download to Stream" => () => client.Download("/home/sshnet/remote", Stream.Null),
                    "Download to FileInfo" => () => client.Download("/home/sshnet/remote", new FileInfo(localFile)),
                    "Download to DirectoryInfo" => () => client.Download("/home/sshnet/remote", directory),
                    "Upload Stream" => () => client.Upload(Stream.Null, "/home/sshnet/remote"),
                    "Upload FileInfo" => () => client.Upload(new FileInfo(localFile), "/home/sshnet/remote"),
                    "Upload DirectoryInfo" => () => client.Upload(directory, "/home/sshnet/remote"),
                    _ => throw new ArgumentOutOfRangeException(nameof(transfer)),
                };

                var exception = Assert.ThrowsExactly<SshException>(action);

                Assert.AreEqual("Secure copy execution request was rejected by the server. Please consult the server logs.", exception.Message);
                Assert.AreEqual(expectedCommand, Server.ReceivedMessages.OfType<ChannelRequest>().Single().Command);
                Assert.AreEqual(0, progressEvents);
            }
            finally
            {
                File.Delete(localFile);
            }
        }
    }
}
