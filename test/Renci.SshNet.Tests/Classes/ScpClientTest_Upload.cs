#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Renci.SshNet.Common;
using Renci.SshNet.Tests.Common;

namespace Renci.SshNet.Tests.Classes
{
    [TestClass]
    public class ScpClientTest_Upload
    {
        [TestMethod]
        public void Upload_SendsTheFileInBufferSizedChunks()
        {
            var content = "twelve bytes"u8.ToArray();
            var localFile = Path.GetTempFileName();
            File.WriteAllBytes(localFile, content);
            File.SetLastWriteTimeUtc(localFile, DateTime.UnixEpoch.AddSeconds(1700000000));
            File.SetLastAccessTimeUtc(localFile, DateTime.UnixEpoch.AddSeconds(1600000000));

            try
            {
                var uploading = new List<ScpUploadEventArgs>();

                // The server acknowledges the exec request, the times, the file record and the content.
                var result = new ScpServerTranscript().Raw([0, 0, 0, 0]).Run(client =>
                {
                    client.BufferSize = 10;
                    client.Uploading += (_, e) => uploading.Add(e);
                    client.Upload(new FileInfo(localFile), "/home/sshnet/remote");
                });

                Assert.IsTrue(result.Completed);
                Assert.IsNull(result.Exception, result.Exception?.ToString());
                CollectionAssert.AreEqual(new[] { "scp -t -d /home/sshnet" }, result.ExecRequests.ToArray());

                Assert.HasCount(5, result.SentData);
                Assert.AreEqual("T1700000000 0 1600000000 0\n", Encoding.ASCII.GetString(result.SentData[0]));
                Assert.AreEqual("C0644 12 remote\n", Encoding.ASCII.GetString(result.SentData[1]));
                Assert.AreEqual("twelve byt", Encoding.ASCII.GetString(result.SentData[2]));
                Assert.AreEqual("es", Encoding.ASCII.GetString(result.SentData[3]));
                CollectionAssert.AreEqual(new byte[] { 0 }, result.SentData[4]);

                Assert.HasCount(2, uploading);
                Assert.AreEqual(Path.GetFileName(localFile), uploading[0].Filename);
                Assert.AreEqual(12, uploading[0].Size);
                Assert.AreEqual(10, uploading[0].Uploaded);
                Assert.AreEqual(Path.GetFileName(localFile), uploading[1].Filename);
                Assert.AreEqual(12, uploading[1].Size);
                Assert.AreEqual(12, uploading[1].Uploaded);
            }
            finally
            {
                File.Delete(localFile);
            }
        }
    }
}
