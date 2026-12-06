#nullable enable
using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Renci.SshNet.Common;
using Renci.SshNet.Messages.Connection;
using Renci.SshNet.Tests.Properties;
using Renci.SshNet.Tests.TestServer;

namespace Renci.SshNet.Tests.Classes
{
    [TestClass]
    public class SshCommandTest : SshServerTestBase
    {
        /// <summary>
        /// Runs a command that writes to both output streams and exits with status 42.
        /// </summary>
        private static readonly Func<ServerChannel, ChannelRequest, Task> RunCommand = static async (channel, request) =>
        {
            Assert.AreEqual("exec", request.RequestName);

            await channel.SendSuccessAsync();
            await channel.SendDataAsync("output A "u8.ToArray());
            await channel.SendExtendedDataAsync("error A "u8.ToArray());
            await channel.SendDataAsync("output B"u8.ToArray());
            await channel.SendExtendedDataAsync("error B"u8.ToArray());
            await channel.SendExitStatusAsync(42);
            await channel.SendEofAsync();
            await channel.SendCloseAsync();
        };

        [TestMethod]
        public void Test_Execute_SingleCommand_Without_Connecting()
        {
            using (var client = new SshClient(Resources.HOST, Resources.USERNAME, Resources.PASSWORD))
            {
                Assert.ThrowsExactly<SshConnectionException>(() => client.CreateCommand("echo Hello"));
            }
        }

        [TestMethod]
        [Timeout(10_000)]
        public void EndExecute_ReturnsTheOutput()
        {
            Server.Start(RunCommand);

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.Connect();
            using var command = client.CreateCommand("the command");

            var asyncResult = command.BeginExecute();

            Assert.AreEqual("output A output B", command.EndExecute(asyncResult));
            Assert.AreEqual("output A output B", command.EndExecute(asyncResult));
            Assert.AreEqual("output A output B", command.Result);
            Assert.AreEqual("error A error B", command.Error);
            Assert.AreEqual(42, command.ExitStatus);
            Assert.AreEqual("the command", Server.ReceivedMessages.OfType<ChannelRequest>().Single().Command);
        }

        [TestMethod]
        [Timeout(10_000)]
        public void EndExecute_DecodesTheOutputWithTheCommandsEncoding()
        {
            // Latin-1 and UTF-8 disagree about every byte above 0x7f.
            var latin1 = Encoding.GetEncoding("iso-8859-1");

            Server.Start(async (channel, request) =>
            {
                await channel.SendSuccessAsync();
                await channel.SendDataAsync(latin1.GetBytes("santé"));
                await channel.SendCloseAsync();
            });

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.Connect();
            using var command = client.CreateCommand("the command", latin1);

            Assert.AreEqual("santé", command.Execute());
        }

        [TestMethod]
        [Timeout(10_000)]
        public void BeginExecute_WhileExecuting_Throws()
        {
            // The command starts and never finishes.
            Server.Start(static (channel, _) => channel.SendSuccessAsync());

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.Connect();
            using var command = client.CreateCommand("the command");

            _ = command.BeginExecute();

            var exception = Assert.ThrowsExactly<InvalidOperationException>(command.BeginExecute);

            Assert.AreEqual("Asynchronous operation is already in progress.", exception.Message);
        }

        [TestMethod]
        [Timeout(10_000)]
        public void BeginExecute_AfterEndExecute_ReturnsANewAsyncResult()
        {
            Server.Start(RunCommand);

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.Connect();
            using var command = client.CreateCommand("the command");

            var first = command.BeginExecute();
            _ = command.EndExecute(first);

            var second = command.BeginExecute();

            Assert.IsNotNull(second);
            Assert.AreNotSame(first, second);
        }

        [TestMethod]
        [Timeout(10_000)]
        public void EndExecute_WithNullAsyncResult_Throws()
        {
            Server.Start();

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.Connect();
            using var command = client.CreateCommand("the command");

            var exception = Assert.ThrowsExactly<ArgumentNullException>(() => command.EndExecute(null!));

            Assert.AreEqual("asyncResult", exception.ParamName);
        }

        [TestMethod]
        [Timeout(10_000)]
        public void EndExecute_WithAsyncResultFromAnotherCommand_Throws()
        {
            Server.Start(RunCommand);

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.Connect();
            using var command = client.CreateCommand("the command");
            using var otherCommand = client.CreateCommand("the command");

            var otherAsyncResult = otherCommand.BeginExecute();

            var exception = Assert.ThrowsExactly<ArgumentException>(() => command.EndExecute(otherAsyncResult));

            Assert.AreEqual("asyncResult", exception.ParamName);
            Assert.StartsWith("Argument does not correspond to the currently executing command.", exception.Message, StringComparison.Ordinal);
        }

        [TestMethod]
        [Timeout(10_000)]
        public void Dispose_WhileExecuting_ClosesTheChannelAndTheOutputStreams()
        {
            // The command starts and never finishes.
            Server.Start(static (channel, _) => channel.SendSuccessAsync());

            using var client = new SshClient(Server.CreateConnectionInfo());
            client.Connect();
            var command = client.CreateCommand("the command");

            _ = command.BeginExecute();

            var outputStream = command.OutputStream;
            var extendedOutputStream = command.ExtendedOutputStream;

            command.Dispose();

            Assert.IsTrue(SpinWait.SpinUntil(() => Server.ReceivedMessages.OfType<ChannelCloseMessage>().Any(), TimeSpan.FromSeconds(5)));
            Assert.AreEqual(-1, outputStream.ReadByte());
            Assert.AreEqual(-1, extendedOutputStream.ReadByte());

            command.Dispose();
        }
    }
}
