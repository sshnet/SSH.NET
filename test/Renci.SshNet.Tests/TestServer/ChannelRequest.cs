#nullable enable
using System;

using Renci.SshNet.Common;

namespace Renci.SshNet.Tests.TestServer
{
    /// <summary>
    /// An <c>SSH_MSG_CHANNEL_REQUEST</c> as the test server reads it.
    /// </summary>
    /// <remarks>
    /// The library's own request message reads only the request types a server sends to a client.
    /// </remarks>
    public sealed class ChannelRequest : SshData
    {
        public uint RecipientChannel { get; private set; }

        public string RequestName { get; private set; } = string.Empty;

        public bool WantReply { get; private set; }

        /// <summary>
        /// Gets the command, when <see cref="RequestName"/> is <c>exec</c>; otherwise, <see langword="null"/>.
        /// </summary>
        public string? Command { get; private set; }

        protected override void LoadData()
        {
            RecipientChannel = ReadUInt32();
            RequestName = ReadString();
            WantReply = ReadBoolean();

            if (RequestName == "exec")
            {
                Command = ReadString();
            }
        }

        protected override void SaveData()
        {
            throw new NotSupportedException();
        }
    }
}
