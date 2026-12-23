#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Renci.SshNet.Common;
using Renci.SshNet.Messages;
using Renci.SshNet.Messages.Connection;

namespace Renci.SshNet.Tests.TestServer
{
    /// <summary>
    /// The server's end of a channel the client opened.
    /// </summary>
    public sealed class ServerChannel
    {
        private readonly SshServer _server;
        private readonly uint _serverMaximumPacketSize;
        private int _closeSent;

        internal ServerChannel(
            SshServer server,
            uint serverChannelNumber,
            uint clientChannelNumber,
            uint clientMaximumPacketSize,
            uint serverMaximumPacketSize)
        {
            _server = server;
            ServerChannelNumber = serverChannelNumber;
            ClientChannelNumber = clientChannelNumber;
            ClientMaximumPacketSize = clientMaximumPacketSize;
            _serverMaximumPacketSize = serverMaximumPacketSize;
        }

        /// <summary>Gets the server's number for the channel.</summary>
        public uint ServerChannelNumber { get; }

        /// <summary>Gets the client's number for the channel.</summary>
        public uint ClientChannelNumber { get; }

        public uint ClientMaximumPacketSize { get; }

        /// <summary>
        /// Gets the data the client sends on the channel. Reads return 0 once the client has sent EOF or
        /// closed the channel, or the connection has ended.
        /// </summary>
        public PipeStream Data { get; } = new PipeStream();

        public Task SendOpenConfirmationAsync()
        {
            return _server.SendAsync(new ChannelOpenConfirmationMessage(
                ClientChannelNumber,
                // Note: the test server does not adjust its window.
                initialWindowSize: uint.MaxValue,
                _serverMaximumPacketSize,
                ServerChannelNumber));
        }

        /// <summary>Refuses the channel, with an <c>SSH_OPEN_*</c> reason code from RFC 4254.</summary>
        public Task SendOpenFailureAsync(uint reasonCode, string description)
        {
            return _server.SendAsync(new ChannelOpenFailureMessage(ClientChannelNumber, description, reasonCode));
        }

        public Task SendSuccessAsync()
        {
            return _server.SendAsync(new ChannelSuccessMessage(ClientChannelNumber));
        }

        public Task SendFailureAsync()
        {
            return _server.SendAsync(new ChannelFailureMessage(ClientChannelNumber));
        }

        /// <summary>
        /// Sends <paramref name="data"/>, in as many messages as the client's maximum packet size needs.
        /// </summary>
        /// <remarks>
        /// The server does not keep to the client's window: the client opens channels with a 2 GiB window,
        /// which no test comes near.
        /// </remarks>
        public Task SendDataAsync(byte[] data)
        {
            return SendInPacketsAsync(data, chunk => new ChannelDataMessage(ClientChannelNumber, chunk));
        }

        /// <summary>Sends <paramref name="data"/> as standard error, as <see cref="SendDataAsync"/> does.</summary>
        public Task SendExtendedDataAsync(byte[] data)
        {
            return SendInPacketsAsync(data, chunk => new ChannelExtendedDataMessage(ClientChannelNumber, /* SSH_EXTENDED_DATA_STDERR */ 1, chunk));
        }

        public Task SendExitStatusAsync(uint exitStatus)
        {
            return _server.SendAsync(new ChannelRequestMessage(ClientChannelNumber, new ExitStatusRequestInfo(exitStatus)));
        }

        public Task SendEofAsync()
        {
            return _server.SendAsync(new ChannelEofMessage(ClientChannelNumber));
        }

        /// <summary>
        /// Sends <c>SSH_MSG_CHANNEL_CLOSE</c>, unless the server has already sent it: the server answers the
        /// client's close with its own.
        /// </summary>
        public Task SendCloseAsync()
        {
            return Interlocked.Exchange(ref _closeSent, 1) == 0
                ? _server.SendAsync(new ChannelCloseMessage(ClientChannelNumber))
                : Task.CompletedTask;
        }

        private async Task SendInPacketsAsync(byte[] data, Func<byte[], Message> createMessage)
        {
            for (var offset = 0; offset < data.Length; offset += (int)ClientMaximumPacketSize)
            {
                var chunk = data.Skip(offset).Take((int)ClientMaximumPacketSize).ToArray();

                await _server.SendAsync(createMessage(chunk)).ConfigureAwait(false);
            }
        }
    }
}
