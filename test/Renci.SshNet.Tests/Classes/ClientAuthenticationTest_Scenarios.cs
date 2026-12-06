#nullable enable
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Renci.SshNet.Common;
using Renci.SshNet.Tests.Common;
using Renci.SshNet.Tests.TestServer;

using static Renci.SshNet.AuthenticationResult;

namespace Renci.SshNet.Tests.Classes
{
    /// <summary>
    /// Which authentication methods the client tries, and in what order, given what the server allows.
    /// </summary>
    /// <remarks>
    /// Each test scripts the server: the method it expects next, its answer, and the methods it then allows.
    /// The script being used up shows that the client tried exactly those methods. A client built through
    /// the public API has a partial success limit of 5, so the tests that reach the limit do so at 5.
    /// </remarks>
    [TestClass]
    public class ClientAuthenticationTest_Scenarios : SshServerTestBase
    {
        private const int PartialSuccessLimit = 5;

        /// <summary>
        /// Starts the server, answering authentication requests with <paramref name="steps"/> in order.
        /// </summary>
        /// <returns>The steps the server has yet to use.</returns>
        private Queue<(string Method, AuthenticationResult Result, string[] AllowedMethods)> Start(
            params (string Method, AuthenticationResult Result, string[] AllowedMethods)[] steps)
        {
            var script = new Queue<(string Method, AuthenticationResult Result, string[] AllowedMethods)>(steps);

            Server.Start(async server =>
            {
                await server.ExchangeIdentificationAsync();
                await server.NegotiateAlgorithmsAsync();
                await server.ExchangeKeysAsync();
                await server.AuthenticateAsync(authRequest =>
                {
                    var (method, result, allowedMethods) = script.Dequeue();

                    if (authRequest.MethodName != method)
                    {
                        throw new InvalidDataException($"The client tried {authRequest.MethodName} where the script expected {method}.");
                    }

                    return (result, allowedMethods);
                });
                await server.ServeAsync();
            });

            return script;
        }

        private static PrivateKeyAuthenticationMethod GetPublicKeyAuthenticationMethod()
        {
            return new PrivateKeyAuthenticationMethod("user", new PrivateKeyFile(TestBase.GetData("Key.OPENSSH.ECDSA384.txt")));
        }

        private static PasswordAuthenticationMethod GetPasswordAuthenticationMethod()
        {
            return new PasswordAuthenticationMethod("user", "password");
        }

        [TestMethod]
        public void NoMethodTheServerAllowsIsConfigured_Throws()
        {
            var script = Start(("none", Failure, ["publickey"]));

            using var client = new SshClient(Server.CreateConnectionInfo(GetPasswordAuthenticationMethod()));

            var exception = Assert.ThrowsExactly<SshAuthenticationException>(client.Connect);

            Assert.AreEqual("No suitable authentication method found to complete authentication (publickey).", exception.Message);
            Assert.IsEmpty(script);
        }

        [TestMethod]
        public void TheOnlyAllowedMethodFails_Throws()
        {
            var script = Start(
                ("none", Failure, ["password"]),
                ("password", Failure, ["password"]));

            using var client = new SshClient(Server.CreateConnectionInfo(GetPasswordAuthenticationMethod()));

            var exception = Assert.ThrowsExactly<SshAuthenticationException>(client.Connect);

            Assert.AreEqual("Permission denied (password).", exception.Message);
            Assert.IsEmpty(script);
        }

        [TestMethod]
        public void AFailedMethodIsSkippedAndTheNextOneTried()
        {
            var script = Start(
                ("none", Failure, ["password", "publickey"]),
                ("password", Failure, ["password", "publickey"]),
                ("publickey", Success, []));

            using var client = new SshClient(Server.CreateConnectionInfo(GetPasswordAuthenticationMethod(), GetPublicKeyAuthenticationMethod()));

            client.Connect();

            Assert.IsEmpty(script);
        }

        [TestMethod]
        public void PartialSuccessAllowingTheSameMethod_TriesItAgain()
        {
            var script = Start(
                ("none", Failure, ["password"]),
                ("password", PartialSuccess, ["password"]),
                ("password", Success, []));

            using var client = new SshClient(Server.CreateConnectionInfo(GetPasswordAuthenticationMethod()));

            client.Connect();

            Assert.IsEmpty(script);
        }

        [TestMethod]
        public void PartialSuccessAllowingOtherMethods_TriesThemInTheClientsOrder()
        {
            var script = Start(
                ("none", Failure, ["password"]),
                ("password", PartialSuccess, ["keyboard-interactive", "publickey"]),
                ("publickey", Failure, ["keyboard-interactive", "publickey"]),
                ("keyboard-interactive", Success, []));

            using var client = new SshClient(Server.CreateConnectionInfo(
                GetPasswordAuthenticationMethod(),
                GetPublicKeyAuthenticationMethod(),
                new KeyboardInteractiveAuthenticationMethod("user")));

            client.Connect();

            Assert.IsEmpty(script);
        }

        /// <summary>
        /// A method that has partially succeeded is tried after the other methods the server allows.
        /// </summary>
        [TestMethod]
        public void APartiallySucceededMethodIsPostponedBehindTheOthers()
        {
            var script = Start(
                ("none", Failure, ["password"]),
                ("password", PartialSuccess, ["password", "publickey"]),
                ("publickey", Failure, ["password", "publickey"]),
                ("password", Success, []));

            using var client = new SshClient(Server.CreateConnectionInfo(GetPasswordAuthenticationMethod(), GetPublicKeyAuthenticationMethod()));

            client.Connect();

            Assert.IsEmpty(script);
        }

        [TestMethod]
        public void AMethodReachingThePartialSuccessLimit_IsAbandoned()
        {
            var script = Start(
            [
                ("none", Failure, ["password"]),
                .. Enumerable.Repeat(("password", PartialSuccess, new[] { "password" }), PartialSuccessLimit),
            ]);

            using var client = new SshClient(Server.CreateConnectionInfo(GetPasswordAuthenticationMethod()));

            var exception = Assert.ThrowsExactly<SshAuthenticationException>(client.Connect);

            Assert.AreEqual("Reached authentication attempt limit for method (password).", exception.Message);
            Assert.IsEmpty(script);
        }

        /// <summary>
        /// When password reaches the limit, the client goes back to the other method the server allowed at
        /// the outset.
        /// </summary>
        [TestMethod]
        [DataRow(Success, null)]
        [DataRow(Failure, "Permission denied (publickey).")]
        [DataRow(PartialSuccess, "Reached authentication attempt limit for method (publickey).")]
        public void AfterThePartialSuccessLimit_TheOtherBranchIsTried(AuthenticationResult otherBranch, string? expectedError)
        {
            // A partial success in the other branch keeps allowing only publickey, until it too reaches the limit.
            var script = Start(
            [
                ("none", Failure, ["password", "publickey"]),
                .. Enumerable.Repeat(("password", PartialSuccess, new[] { "password" }), PartialSuccessLimit),
                .. Enumerable.Repeat(("publickey", otherBranch, new[] { "publickey" }), otherBranch == PartialSuccess ? PartialSuccessLimit : 1),
            ]);

            using var client = new SshClient(Server.CreateConnectionInfo(GetPasswordAuthenticationMethod(), GetPublicKeyAuthenticationMethod()));

            if (expectedError is null)
            {
                client.Connect();
            }
            else
            {
                var exception = Assert.ThrowsExactly<SshAuthenticationException>(client.Connect);

                Assert.AreEqual(expectedError, exception.Message);
            }

            Assert.IsEmpty(script);
        }
    }
}
