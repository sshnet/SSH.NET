using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using Renci.SshNet.Messages.Connection;
using Renci.SshNet.Tests.TestServer;

namespace Renci.SshNet.Tests.Common
{
    /// <summary>
    /// Builds the byte stream an SCP server sends to the client, and replays it into a real
    /// <see cref="ScpClient"/> from the test server.
    /// </summary>
    public sealed class ScpServerTranscript
    {
        private readonly List<byte> _bytes = new List<byte>();

        /// <summary>
        /// Appends a control line, terminated by a line feed.
        /// </summary>
        public ScpServerTranscript Line(string line)
        {
            return Raw(line + "\n");
        }

        /// <summary>
        /// Appends <paramref name="data"/> encoded as UTF-8, which is the default
        /// <see cref="ConnectionInfo.Encoding"/>.
        /// </summary>
        public ScpServerTranscript Raw(string data)
        {
            return Raw(Encoding.UTF8.GetBytes(data));
        }

        public ScpServerTranscript Raw(byte[] data)
        {
            _bytes.AddRange(data);
            return this;
        }

        /// <summary>
        /// Appends a C (file) record, the file content, and the status byte that follows it.
        /// </summary>
        public ScpServerTranscript File(string name, string content)
        {
            var bytes = Encoding.UTF8.GetBytes(content);
            var length = bytes.Length.ToString(CultureInfo.InvariantCulture);

            return Line($"C0644 {length} {name}").Raw(bytes).Raw([0]);
        }

        /// <summary>
        /// Connects an <see cref="ScpClient"/> to a test server that answers the client's exec request by
        /// sending the transcript, and runs <paramref name="operation"/> on it.
        /// </summary>
        /// <param name="operation">The client operation to run.</param>
        /// <param name="closeChannel">
        /// <see langword="true"/> to close the channel after the transcript, as a server does when it has
        /// finished or given up; otherwise a read past the end waits for more.
        /// </param>
        /// <param name="timeout">How long to wait for <paramref name="operation"/> to finish.</param>
        public ScpTranscriptResult Run(Action<ScpClient> operation, bool closeChannel = false, TimeSpan? timeout = null)
        {
            using var server = new SshServer();

            server.Start(async (channel, request) =>
            {
                await channel.SendSuccessAsync();
                await channel.SendDataAsync(_bytes.ToArray());

                if (closeChannel)
                {
                    await channel.SendEofAsync();
                    await channel.SendCloseAsync();
                }
            });

            using var scpClient = new ScpClient(server.CreateConnectionInfo(), RemotePathTransformation.None);
            scpClient.Connect();

            Exception exception = null;

            var task = Task.Run(() =>
            {
                try
                {
                    operation(scpClient);
                }
                catch (Exception ex)
                {
                    exception = ex;
                }
            });

            bool completed = task.Wait(timeout ?? TimeSpan.FromSeconds(10));

            scpClient.Dispose();

            _ = task.Wait(TimeSpan.FromSeconds(10));

            server.Dispose();
            server.ThrowIfFaulted();

            return new ScpTranscriptResult(
                completed,
                exception,
                server.ReceivedMessages.OfType<ChannelDataMessage>().Select(m => m.Data.Skip(m.Offset).Take(m.Size).ToArray()).ToArray(),
                server.ReceivedMessages.OfType<ChannelRequest>().Where(r => r.RequestName == "exec").Select(r => r.Command).ToArray());
        }
    }
}
