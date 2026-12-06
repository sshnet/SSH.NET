#nullable enable
using System;

using Renci.SshNet.Common;

namespace Renci.SshNet.Tests.TestServer
{
    /// <summary>
    /// An <c>SSH_MSG_USERAUTH_REQUEST</c> as the test server reads it.
    /// </summary>
    /// <remarks>
    /// The library's own request messages are written by the client and cannot be read back: their concrete
    /// type depends on the method, which comes partway through the payload.
    /// </remarks>
    public sealed class UserAuthRequest : SshData
    {
        public string UserName { get; private set; } = string.Empty;

        public string MethodName { get; private set; } = string.Empty;

        /// <summary>
        /// Gets the password, when <see cref="MethodName"/> is <c>password</c>; otherwise, <see langword="null"/>.
        /// </summary>
        public string? Password { get; private set; }

        protected override void LoadData()
        {
            UserName = ReadString();
            _ = ReadString(); // service name
            MethodName = ReadString();

            if (MethodName == "password")
            {
                _ = ReadBoolean(); // changing the password
                Password = ReadString();
            }
        }

        protected override void SaveData()
        {
            throw new NotSupportedException();
        }
    }
}
