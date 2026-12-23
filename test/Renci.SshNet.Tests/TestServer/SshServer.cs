#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Org.BouncyCastle.Asn1.Sec;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;

using Renci.SshNet.Abstractions;
using Renci.SshNet.Common;
using Renci.SshNet.Messages;
using Renci.SshNet.Messages.Authentication;
using Renci.SshNet.Messages.Connection;
using Renci.SshNet.Messages.Transport;
using Renci.SshNet.Security;
using Renci.SshNet.Security.Cryptography.Ciphers;
using Renci.SshNet.Tests.Common;

namespace Renci.SshNet.Tests.TestServer
{
    /// <summary>
    /// A loopback SSH server for tests.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="Start()"/> runs identification, key exchange, authentication, and then
    /// reads until the client leaves. Custom behavior can be defined via an overload, e.g.
    /// </para>
    /// <code>
    /// Server.Start(async server =>
    /// {
    ///     await server.ExchangeIdentificationAsync();
    ///     await server.NegotiateAlgorithmsAsync();
    ///     await server.SendAsync(new IgnoreMessage());
    ///     await server.ServeAsync();
    /// });
    /// </code>
    /// <para>
    /// The server accepts one connection. If it hits an error, the exception is stored in
    /// its <see cref="Task"/> and surfaced by <see cref="ThrowIfFaulted"/>.
    /// </para>
    /// </remarks>
    public sealed class SshServer : IDisposable
    {
        private const string DefaultIdentification = "SSH-2.0-SshNetTestServer";

        private static readonly KeyHostAlgorithm HostKey = LoadHostKey();

        private readonly Socket _listener;
        private readonly List<SshData> _receivedMessages = new List<SshData>();
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1);

        private Task? _scriptTask;
        private Socket? _socket;
        private NetworkStream? _stream;

        private byte[] _clientKeyExchangeInit = Array.Empty<byte>();
        private byte[] _serverKeyExchangeInit = Array.Empty<byte>();
        private byte[] _sessionId = Array.Empty<byte>();

        private uint _inboundSequence;
        private uint _outboundSequence;
        private bool _strictKeyExchange;
        private AesCipher? _inboundCipher;
        private AesCipher? _outboundCipher;
        private HMACSHA256? _inboundMac;
        private HMACSHA256? _outboundMac;

        public SshServer()
        {
            _listener = new Socket(SocketType.Stream, ProtocolType.Tcp);
            _listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _listener.Listen(1);
        }

        /// <summary>
        /// Gets the identification string the server sends: <c>SSH-2.0-SshNetTestServer</c>, unless the script
        /// passes another to <see cref="ExchangeIdentificationAsync"/>.
        /// </summary>
        public string Identification { get; private set; } = DefaultIdentification;

        /// <summary>Gets the identification string the client sent, without its line ending.</summary>
        public string ClientIdentification { get; private set; } = string.Empty;

        /// <summary>Gets the messages the client has sent, in order, as far as the server decodes them.</summary>
        public IReadOnlyList<SshData> ReceivedMessages
        {
            get
            {
                lock (_receivedMessages)
                {
                    return _receivedMessages.ToArray();
                }
            }
        }

        /// <summary>Creates connection info for this server, with a password the server accepts.</summary>
        public ConnectionInfo CreateConnectionInfo()
        {
            return CreateConnectionInfo(new PasswordAuthenticationMethod("user", "password"));
        }

        /// <summary>Creates connection info for this server, with the given authentication methods.</summary>
        public ConnectionInfo CreateConnectionInfo(params AuthenticationMethod[] authenticationMethods)
        {
            var endPoint = (IPEndPoint)_listener.LocalEndPoint!;

            return new ConnectionInfo(endPoint.Address.ToString(), endPoint.Port, "user", authenticationMethods);
        }

        /// <summary>Starts the ordinary conversation in the background.</summary>
        public void Start()
        {
            Start(handleChannelRequest: null);
        }

        /// <summary>
        /// Starts the ordinary conversation in the background with the given channel
        /// request handling as passed to
        /// <see cref="ServeAsync(Func{ServerChannel, ChannelRequest, Task}?, Func{ServerChannel, ChannelOpenInfo, Task}?, uint)"/>.
        /// </summary>
        /// <param name="handleChannelRequest">
        /// <inheritdoc
        ///   cref="ServeAsync(Func{ServerChannel, ChannelRequest, Task}?, Func{ServerChannel, ChannelOpenInfo, Task}?, uint)"
        ///   path="/param[@name='handleChannelRequest']/node()"/>
        /// </param>
        public void Start(Func<ServerChannel, ChannelRequest, Task>? handleChannelRequest)
        {
            Start(async server =>
            {
                await server.ExchangeIdentificationAsync().ConfigureAwait(false);
                await server.NegotiateAlgorithmsAsync().ConfigureAwait(false);
                await server.ExchangeKeysAsync().ConfigureAwait(false);
                await server.AuthenticateAsync().ConfigureAwait(false);
                await server.ServeAsync(handleChannelRequest).ConfigureAwait(false);
            });
        }

        /// <summary>Starts <paramref name="script"/> in the background, once the client connects.</summary>
        public void Start(Func<SshServer, Task> script)
        {
            _scriptTask = Task.Run(async () =>
            {
                try
                {
                    _socket = await _listener.AcceptAsync().ConfigureAwait(false);
                    _stream = new NetworkStream(_socket);

                    await script(this).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is EndOfStreamException or IOException or SocketException or ObjectDisposedException)
                {
                    // The client hung up.
                }
                catch
                {
                    _socket?.Dispose();
                    throw;
                }
            });
        }

        /// <summary>Sends the server's identification string and reads the client's.</summary>
        public async Task ExchangeIdentificationAsync(string identification = DefaultIdentification)
        {
            Identification = identification;

            await WriteRawAsync(Encoding.UTF8.GetBytes(identification + "\r\n")).ConfigureAwait(false);
            await ReadIdentificationAsync().ConfigureAwait(false);
        }

        /// <summary>Reads the client's identification string.</summary>
        public async Task ReadIdentificationAsync()
        {
            var line = new StringBuilder();
            var character = new byte[1];

            do
            {
                await _stream!.ReadExactlyAsync(character, 0, 1).ConfigureAwait(false);
                _ = line.Append((char)character[0]);
            }
            while (character[0] != '\n');

            ClientIdentification = line.ToString().TrimEnd('\r', '\n');
        }

        /// <summary>
        /// Sends the server's <c>SSH_MSG_KEXINIT</c> and reads the client's, or the other way round when
        /// <paramref name="waitForClient"/> is <see langword="true"/>, as some devices do.
        /// </summary>
        public async Task NegotiateAlgorithmsAsync(bool offerStrictKeyExchange = true, bool waitForClient = false)
        {
            var keyExchangeInit = new KeyExchangeInitMessage
            {
                KeyExchangeAlgorithms = offerStrictKeyExchange
                    ? ["ecdh-sha2-nistp256", "kex-strict-s-v00@openssh.com"]
                    : ["ecdh-sha2-nistp256"],
                ServerHostKeyAlgorithms = ["ssh-ed25519"],
                EncryptionAlgorithmsClientToServer = ["aes128-ctr"],
                EncryptionAlgorithmsServerToClient = ["aes128-ctr"],
                MacAlgorithmsClientToServer = ["hmac-sha2-256"],
                MacAlgorithmsServerToClient = ["hmac-sha2-256"],
                CompressionAlgorithmsClientToServer = ["none"],
                CompressionAlgorithmsServerToClient = ["none"],
                LanguagesClientToServer = [],
                LanguagesServerToClient = [],
            };

            _serverKeyExchangeInit = keyExchangeInit.GetBytes();

            KeyExchangeInitMessage clientKeyExchangeInit;

            if (waitForClient)
            {
                (clientKeyExchangeInit, _clientKeyExchangeInit) = await ExpectAsync<KeyExchangeInitMessage>().ConfigureAwait(false);
                await SendAsync(_serverKeyExchangeInit).ConfigureAwait(false);
            }
            else
            {
                await SendAsync(_serverKeyExchangeInit).ConfigureAwait(false);
                (clientKeyExchangeInit, _clientKeyExchangeInit) = await ExpectAsync<KeyExchangeInitMessage>().ConfigureAwait(false);
            }

            // Strict key exchange is agreed on the first key exchange, when both sides offer it, and then
            // holds for the rest of the connection.
            if (_sessionId.Length == 0)
            {
                _strictKeyExchange = offerStrictKeyExchange && clientKeyExchangeInit.KeyExchangeAlgorithms.Contains("kex-strict-c-v00@openssh.com");
            }
        }

        /// <summary>
        /// Agrees the shared secret, signs the exchange hash, exchanges <c>SSH_MSG_NEWKEYS</c> and switches
        /// both directions to the new keys.
        /// </summary>
        /// <param name="resetSequenceNumber">
        /// Whether to reset the outbound sequence number after <c>SSH_MSG_NEWKEYS</c>, as strict key exchange
        /// requires. Pass <see langword="false"/> to misbehave in the way strict key exchange exists to catch.
        /// </param>
        public async Task ExchangeKeysAsync(bool resetSequenceNumber = true)
        {
            var (ecdhInit, _) = await ExpectAsync<KeyExchangeEcdhInitMessage>().ConfigureAwait(false);

            var curve = new ECDomainParameters(SecNamedCurves.GetByOid(SecObjectIdentifiers.SecP256r1));
            var generator = new ECKeyPairGenerator();
            generator.Init(new ECKeyGenerationParameters(curve, CryptoAbstraction.SecureRandom));
            var keyPair = generator.GenerateKeyPair();

            var agreement = new ECDHCBasicAgreement();
            agreement.Init(keyPair.Private);

            var serverExchangeValue = ((ECPublicKeyParameters)keyPair.Public).Q.GetEncoded();
            var clientPublicKey = new ECPublicKeyParameters("ECDH", curve.Curve.DecodePoint(ecdhInit.QC), curve);

            var sharedKey = agreement.CalculateAgreement(clientPublicKey).ToByteArray();

            var exchangeHash = SHA256.HashData(new KeyExchangeHashData
            {
                ClientVersion = ClientIdentification,
                ServerVersion = Identification,
                ClientPayload = _clientKeyExchangeInit,
                ServerPayload = _serverKeyExchangeInit,
                HostKey = HostKey.Data,
                ClientExchangeValue = ecdhInit.QC,
                ServerExchangeValue = serverExchangeValue,
                SharedKey = sharedKey,
            }.GetBytes());

            if (_sessionId.Length == 0)
            {
                _sessionId = exchangeHash;
            }

            using (var reply = new SshDataStream(512))
            {
                reply.WriteByte(31); // SSH_MSG_KEX_ECDH_REPLY
                reply.WriteBinary(HostKey.Data);
                reply.WriteBinary(serverExchangeValue);
                reply.WriteBinary(HostKey.Sign(exchangeHash));

                await SendAsync(reply.ToArray()).ConfigureAwait(false);
            }

            await SendAsync(new NewKeysMessage()).ConfigureAwait(false);

            if (_strictKeyExchange && resetSequenceNumber)
            {
                _outboundSequence = 0;
            }

            _ = await ExpectAsync<NewKeysMessage>().ConfigureAwait(false);

            if (_strictKeyExchange)
            {
                _inboundSequence = 0;
            }

            byte[] Key(char letter, int length)
            {
                Debug.Assert(length <= 32, "Need iterative procedure for key material longer than SHA-256 output.");

                using (var stream = new SshDataStream(256))
                {
                    stream.WriteBinary(sharedKey);
                    stream.Write(exchangeHash);
                    stream.WriteByte((byte)letter);
                    stream.Write(_sessionId);

                    return SHA256.HashData(stream.ToArray()).Take(length);
                }
            }

            _inboundCipher = new AesCipher(Key('C', 16), Key('A', 16), AesCipherMode.CTR);
            _outboundCipher = new AesCipher(Key('D', 16), Key('B', 16), AesCipherMode.CTR);
            _inboundMac = new HMACSHA256(Key('E', 32));
            _outboundMac = new HMACSHA256(Key('F', 32));
        }

        /// <summary>
        /// Authenticates the client with a default user/password combination.
        /// </summary>
        public Task AuthenticateAsync()
        {
            return AuthenticateAsync(static request => request is { MethodName: "password", UserName: "user", Password: "password" }
                ? (AuthenticationResult.Success, [])
                : (AuthenticationResult.Failure, ["password"]));
        }

        /// <summary>
        /// Accepts the client's request for the authentication service, and then answers each of its
        /// authentication requests as <paramref name="decide"/> says, until one succeeds. A failure or partial
        /// success tells the client which methods it may continue with.
        /// </summary>
        public async Task AuthenticateAsync(Func<UserAuthRequest, (AuthenticationResult Result, string[] AllowedMethods)> decide)
        {
            var (serviceRequest, _) = await ReadAsync().ConfigureAwait(false);

            if (serviceRequest[0] != 5)
            {
                throw new InvalidDataException(
                    $"Expected SSH_MSG_SERVICE_REQUEST from the client but received message number {serviceRequest[0]}.");
            }

            using (var accept = new SshDataStream(32))
            {
                accept.WriteByte(6); // SSH_MSG_SERVICE_ACCEPT
                accept.Write("ssh-userauth", Encoding.ASCII);

                await SendAsync(accept.ToArray()).ConfigureAwait(false);
            }

            while (true)
            {
                var (request, _) = await ExpectAsync<UserAuthRequest>().ConfigureAwait(false);

                var (result, allowedMethods) = decide(request);

                if (result == AuthenticationResult.Success)
                {
                    await SendAsync(new SuccessMessage()).ConfigureAwait(false);
                    return;
                }

                using (var failure = new SshDataStream(64))
                {
                    failure.WriteByte(51); // SSH_MSG_USERAUTH_FAILURE
                    failure.Write(string.Join(',', allowedMethods), Encoding.ASCII);
                    failure.WriteByte(result == AuthenticationResult.PartialSuccess ? (byte)1 : (byte)0);

                    await SendAsync(failure.ToArray()).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Serves the client until it leaves: refuses its global requests, passes each channel it opens to
        /// <paramref name="handleChannelOpen"/>, and each channel request to <paramref name="handleChannelRequest"/>.
        /// </summary>
        /// <remarks>
        /// The handlers run alongside the loop that reads from the client, so they can hold a conversation on
        /// the channel: what the client sends arrives in <see cref="ServerChannel.Data"/>. If one throws, the
        /// server drops the connection and reports the exception like a failed script.
        /// </remarks>
        /// <param name="handleChannelRequest">
        /// Handles each channel request. By default the server refuses them, replying with SSH_MSG_CHANNEL_FAILURE
        /// if it wants a reply.
        /// </param>
        /// <param name="handleChannelOpen">
        /// Handles each channel the client opens, confirming or refusing it. By default the server confirms them.
        /// </param>
        /// <param name="maximumPacketSize">
        /// The largest channel data the server tells the client to put in one message.
        /// </param>
#pragma warning disable S2190 // Loops and recursions should not be infinite: the client leaving ends it.
        public async Task ServeAsync(
            Func<ServerChannel, ChannelRequest, Task>? handleChannelRequest = null,
            Func<ServerChannel, ChannelOpenInfo, Task>? handleChannelOpen = null,
            uint maximumPacketSize = 32 * 1024)
        {
            handleChannelRequest ??= static (channel, request) => request.WantReply ? channel.SendFailureAsync() : Task.CompletedTask;
            handleChannelOpen ??= static (channel, _) => channel.SendOpenConfirmationAsync();

            var channels = new Dictionary<uint, ServerChannel>();
            var handlers = new List<Task>();

            try
            {
                while (true)
                {
                    var (_, message) = await ReadAsync().ConfigureAwait(false);

                    switch (message)
                    {
                        case GlobalRequestMessage { WantReply: true }:
                            await SendAsync(new RequestFailureMessage()).ConfigureAwait(false);
                            break;

                        case ChannelOpenMessage open:
                            var openedChannel = new ServerChannel(this, (uint)channels.Count, open.LocalChannelNumber, open.MaximumPacketSize, maximumPacketSize);
                            channels.Add(openedChannel.ServerChannelNumber, openedChannel);

                            Handle(() => handleChannelOpen(openedChannel, open.Info));
                            break;

                        case ChannelRequest request:
                            var channel = channels[request.RecipientChannel];

                            Handle(() => handleChannelRequest(channel, request));
                            break;

                        case ChannelDataMessage data:
                            channels[data.LocalChannelNumber].Data.Write(data.Data, data.Offset, data.Size);
                            break;

                        case ChannelEofMessage eof:
                            channels[eof.LocalChannelNumber].Data.Dispose();
                            break;

                        case ChannelCloseMessage close:
                            channels[close.LocalChannelNumber].Data.Dispose();
                            await channels[close.LocalChannelNumber].SendCloseAsync().ConfigureAwait(false);
                            break;

                        default:
                            break;
                    }
                }
            }
            finally
            {
                foreach (var channel in channels.Values)
                {
                    channel.Data.Dispose();
                }

                // A handler's failure is the reason the loop ended.
                await Task.WhenAll(handlers).ConfigureAwait(false);
            }

            void Handle(Func<Task> handler)
            {
                handlers.Add(Task.Run(async () =>
                {
                    try
                    {
                        await handler().ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not (IOException or SocketException or ObjectDisposedException))
                    {
                        // Drop the client, so that it fails at once, and the loop with it.
                        _socket!.Dispose();
                        throw;
                    }
                }));
            }
        }
#pragma warning restore S2190

        public Task SendAsync(Message message)
        {
            return SendAsync(message.GetBytes());
        }

        /// <summary>
        /// Sends <paramref name="payload"/> as the next packet.
        /// </summary>
        /// <remarks>
        /// Safe to call while another send is in progress, unlike
        /// <see cref="Enframe"/> and <see cref="WriteRawAsync"/>.
        /// </remarks>
        public async Task SendAsync(byte[] payload)
        {
            await _sendLock.WaitAsync().ConfigureAwait(false);

            try
            {
                await WriteRawAsync(Enframe(payload)).ConfigureAwait(false);
            }
            finally
            {
                _ = _sendLock.Release();
            }
        }

        /// <summary>
        /// Frames, pads, MACs and encrypts <paramref name="payload"/> as the next packet, without sending it.
        /// </summary>
        public byte[] Enframe(byte[] payload)
        {
            var blockSize = _outboundCipher?.BlockSize ?? 8;
            var paddingLength = blockSize - ((4 + 1 + payload.Length) % blockSize);

            if (paddingLength < 4)
            {
                paddingLength += blockSize;
            }

            // packet_length || padding_length || payload || padding
            var packet = new byte[4 + 1 + payload.Length + paddingLength];

            BinaryPrimitives.WriteUInt32BigEndian(packet, (uint)(packet.Length - 4));

            packet[4] = (byte)paddingLength;

            payload.AsSpan().CopyTo(packet.AsSpan(5));

            CryptoAbstraction.Randomizer.GetBytes(packet, 5 + payload.Length, paddingLength);

            var mac = _outboundMac is null ? Array.Empty<byte>() : ComputeMac(_outboundMac, _outboundSequence, packet);

            _ = _outboundCipher?.Encrypt(packet, 0, packet.Length, packet, 0);

            _outboundSequence++;

            return packet.Concat(mac).ToArray();
        }

        /// <summary>Writes bytes to the client exactly as given.</summary>
        public Task WriteRawAsync(byte[] bytes)
        {
            return _stream!.WriteAsync(bytes, 0, bytes.Length);
        }

        /// <summary>Closes the server's side of the connection, so the client reads end of stream.</summary>
        public void ShutdownSend()
        {
            _socket!.Shutdown(SocketShutdown.Send);
        }

        /// <summary>Drops the connection with a reset rather than an orderly close.</summary>
        public void Reset()
        {
            _socket!.LingerState = new LingerOption(enable: true, seconds: 0);
            _socket.Close();
        }

        /// <summary>Throws if the script failed, saying why and what the client had sent.</summary>
        /// <remarks>Call after <see cref="Dispose"/>, which waits for the script to finish.</remarks>
        public void ThrowIfFaulted()
        {
            if (_scriptTask is { IsFaulted: true })
            {
                throw new InvalidOperationException(
                    "The test server failed. The client had sent: " + string.Join(", ", ReceivedMessages.Select(m => m.GetType().Name)),
                    _scriptTask.Exception.InnerException);
            }
        }

        public void Dispose()
        {
            _listener.Dispose();
            _socket?.Dispose();

            try
            {
                _ = _scriptTask?.Wait(TimeSpan.FromSeconds(5));
            }
            catch (AggregateException)
            {
                // Reported by ThrowIfFaulted.
            }

            _sendLock.Dispose();
            _inboundCipher?.Dispose();
            _outboundCipher?.Dispose();
            _inboundMac?.Dispose();
            _outboundMac?.Dispose();
        }

        private static byte[] ComputeMac(HMACSHA256 mac, uint sequenceNumber, byte[] packet)
        {
            byte[] input = [0, 0, 0, 0, .. packet];

            BinaryPrimitives.WriteUInt32BigEndian(input, sequenceNumber);

            return mac.ComputeHash(input);
        }

        private static KeyHostAlgorithm LoadHostKey()
        {
            using (var stream = TestBase.GetData("Key.OPENSSH.ED25519.txt"))
            using (var privateKey = new PrivateKeyFile(stream))
            {
                return new KeyHostAlgorithm("ssh-ed25519", privateKey.Key);
            }
        }

        /// <summary>Reads the next message, which must be a <typeparamref name="T"/>.</summary>
        private async Task<(T Message, byte[] Payload)> ExpectAsync<T>()
            where T : SshData
        {
            var (payload, message) = await ReadAsync().ConfigureAwait(false);

            if (message is not T expected)
            {
                throw new InvalidDataException(
                    $"Expected {typeof(T).Name} from the client but received message number {payload[0]}.");
            }

            return (expected, payload);
        }

        /// <summary>
        /// Reads, checks and records the next packet.
        /// </summary>
        private async Task<(byte[] Payload, SshData? Message)> ReadAsync()
        {
            var firstBlockSize = _inboundCipher?.BlockSize ?? 4;

            var packet = new byte[firstBlockSize];

            await _stream!.ReadExactlyAsync(packet, 0, firstBlockSize).ConfigureAwait(false);

            _ = _inboundCipher?.Decrypt(packet, 0, firstBlockSize, packet, 0);

            var packetLength = BinaryPrimitives.ReadUInt32BigEndian(packet);

            if (packetLength is < 12 or > 64 * 1024)
            {
                throw new InvalidDataException(
                    $"The client sent a packet length of {packetLength} (or the two ends disagree about the keys).");
            }

            Array.Resize(ref packet, 4 + (int)packetLength);

            await _stream.ReadExactlyAsync(packet, firstBlockSize, packet.Length - firstBlockSize).ConfigureAwait(false);

            _ = _inboundCipher?.Decrypt(packet, firstBlockSize, packet.Length - firstBlockSize, packet, firstBlockSize);

            if (_inboundMac != null)
            {
                var mac = new byte[32];

                await _stream.ReadExactlyAsync(mac, 0, mac.Length).ConfigureAwait(false);

                if (!CryptoAbstraction.FixedTimeEquals(mac, ComputeMac(_inboundMac, _inboundSequence, packet)))
                {
                    throw new InvalidDataException($"The MAC on inbound packet {_inboundSequence} did not verify.");
                }
            }

            _inboundSequence++;

            var payload = packet.Skip(5).Take(packet.Length - 5 - packet[4]).ToArray();

            SshData? message = payload[0] switch
            {
                1 => new DisconnectMessage(),
                2 => new IgnoreMessage(),
                20 => new KeyExchangeInitMessage(),
                21 => new NewKeysMessage(),
                30 => new KeyExchangeEcdhInitMessage(Array.Empty<byte>()),
                50 => new UserAuthRequest(),
                80 => new GlobalRequestMessage(),
                82 => new RequestFailureMessage(),
                90 => new ChannelOpenMessage(),
                94 => new ChannelDataMessage(),
                96 => new ChannelEofMessage(),
                97 => new ChannelCloseMessage(),
                98 => new ChannelRequest(),
                _ => null,
            };

            if (message != null)
            {
                message.Load(payload, 1, payload.Length - 1);

                lock (_receivedMessages)
                {
                    _receivedMessages.Add(message);
                }

                if (message is DisconnectMessage)
                {
                    throw new EndOfStreamException("The client disconnected.");
                }
            }

            return (payload, message);
        }
    }
}
