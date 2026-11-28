using System.Buffers.Binary;
using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LiuLian.ToolBox;
using Xunit;

namespace ToolBox.Tests;

public sealed class DiscordVoiceRpcTests
{
    private const string App = "600238004342226954";
    private const string Owner = "127598720621641729";
    private const string AnotherUser = "127598720621641730";
    private const string Code = "test authorization code + &";
    private static readonly Channel Target = new("123456789012345678", "123456789012345679");

    [Fact]
    public async Task JoinsFromDisconnectedWithoutForceAndEchoesPing()
    {
        const string ping = "{ \"some\" : \"opaque ping\" }";
        var pipe = new ScriptedPipe(
            (opcode, message) => [.. Packet(3, Encoding.UTF8.GetBytes(ping)), .. Ready()(opcode, message)!],
            (opcode, message) =>
            {
                Assert.Equal(4, opcode);
                Assert.Equal(ping, message.GetRawText());
                return null;
            },
            Authorize("none"), Authenticate("test-token-1"), Select(false));
        var endpoint = new TokenEndpoint();
        using var rpc = Use(endpoint, pipe);

        await rpc.JoinAsync(Owner, Target, true, CancellationToken.None);

        pipe.AssertComplete();
        Assert.Single(endpoint.Verifiers);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ForceRequiresBothDiscordsMoveErrorAndLocalOptIn(bool allowMove)
    {
        Step[] steps = [Ready(), Authorize("none"), Authenticate("test-token-1"), Select(false, error: 5003)];
        var pipe = new ScriptedPipe(allowMove ? [.. steps, Select(true)] : steps);
        using var rpc = Use(new TokenEndpoint(), pipe);

        if (allowMove)
            await rpc.JoinAsync(Owner, Target, true, CancellationToken.None);
        else
            await Fails("RpcJoinFailed", rpc.JoinAsync(Owner, Target, false, CancellationToken.None));

        pipe.AssertComplete();
    }

    [Theory]
    [InlineData(4005, false)]
    [InlineData(5003, true)]
    public async Task DoesNotForceOnOtherErrorsOrAnUnmatchedMoveError(int error, bool staleNonce)
    {
        var pipe = new ScriptedPipe(Ready(), Authorize("none"), Authenticate("test-token-1"),
            Select(false, error: error, staleNonce: staleNonce));
        using var rpc = Use(new TokenEndpoint(), pipe);

        await Fails("RpcJoinFailed", rpc.JoinAsync(Owner, Target, true, CancellationToken.None));

        pipe.AssertComplete();
    }

    [Fact]
    public async Task NoSilentGrantDoesNotPromptExchangeOrSelect()
    {
        var pipe = new ScriptedPipe(Ready(), Authorize("none", error: 5000));
        var endpoint = new TokenEndpoint();
        using var rpc = Use(endpoint, pipe);

        await Fails("RpcAuthorizationRequired", rpc.JoinAsync(Owner, Target, true, CancellationToken.None));

        pipe.AssertComplete();
        Assert.Empty(endpoint.Verifiers);
    }

    [Fact]
    public async Task ExplicitConsentExchangesPkceAndCacheFollowsTheSameProcessOnly()
    {
        var challenges = new List<string>();
        var consent = new ScriptedPipe(Ready(), Authorize("consent", challenges.Add), Authenticate("test-token-1"));
        var sameProcess = new ScriptedPipe(Ready(), Authenticate("test-token-1"), Select(false));
        var restarted = new ScriptedPipe(Ready(), Authorize("none", challenges.Add), Authenticate("test-token-2"), Select(false))
        {
            Identity = consent.Identity with { StartedAt = consent.Identity.StartedAt + 1 }
        };
        var endpoint = new TokenEndpoint();
        using var rpc = Use(endpoint, consent, sameProcess, restarted);

        await rpc.AuthorizeAsync(Owner, CancellationToken.None);
        await rpc.JoinAsync(Owner, Target, true, CancellationToken.None);
        await rpc.JoinAsync(Owner, Target, true, CancellationToken.None);

        consent.AssertComplete();
        sameProcess.AssertComplete();
        restarted.AssertComplete();
        Assert.Collection(endpoint.Verifiers,
            verifier => Assert.Equal(challenges[0], Challenge(verifier)),
            verifier => Assert.Equal(challenges[1], Challenge(verifier)));
        Assert.NotEqual(challenges[0], challenges[1]);
    }

    [Fact]
    public async Task InvalidCachedTokenReauthorizesSilently()
    {
        var consent = new ScriptedPipe(Ready(), Authorize("consent"), Authenticate("test-token-1"));
        var join = new ScriptedPipe(Ready(), Authenticate("test-token-1", error: 4009), Authorize("none"),
            Authenticate("test-token-2"), Select(false));
        using var rpc = Use(new TokenEndpoint(), consent, join);

        await rpc.AuthorizeAsync(Owner, CancellationToken.None);
        await rpc.JoinAsync(Owner, Target, true, CancellationToken.None);

        consent.AssertComplete();
        join.AssertComplete();
    }

    [Theory]
    [InlineData("ready")]
    [InlineData("user")]
    [InlineData("application")]
    [InlineData("dispatch")]
    public async Task MismatchedIdentityNeverSelectsVoice(string mismatch)
    {
        var pipe = mismatch == "ready" ? new ScriptedPipe(Ready(AnotherUser)) :
            new ScriptedPipe(Ready(), Authorize("none"), Authenticate("test-token-1",
                user: mismatch == "user" ? AnotherUser : Owner,
                app: mismatch == "application" ? AnotherUser : App,
                changedUser: mismatch == "dispatch"));
        var endpoint = new TokenEndpoint();
        using var rpc = Use(endpoint, pipe);

        await Fails("RpcAccountMismatch", rpc.JoinAsync(Owner, Target, true, CancellationToken.None));

        pipe.AssertComplete();
        if (mismatch == "ready") Assert.Empty(endpoint.Verifiers);
    }

    [Fact]
    public async Task StaleAuthenticationReplyDoesNotPermitSelection()
    {
        var pipe = new ScriptedPipe(Ready(), Authorize("none"), Authenticate("test-token-1", staleNonce: true));
        using var rpc = Use(new TokenEndpoint(), pipe);

        await Fails("RpcAuthorizationRequired", rpc.JoinAsync(Owner, Target, true, CancellationToken.None));

        pipe.AssertComplete();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationStopsOrdinaryAndForcedSelections(bool duringMove)
    {
        using var cancel = new CancellationTokenSource();
        var pipe = new ScriptedPipe(duringMove
            ? [Ready(), Authorize("none"), Authenticate("test-token-1"), Select(false, error: 5003)]
            : [Ready(), Authorize("none"), Authenticate("test-token-1")]);
        pipe.AfterLastReply = cancel.Cancel;
        using var rpc = Use(new TokenEndpoint(), pipe);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rpc.JoinAsync(Owner, Target, true, cancel.Token));

        pipe.AssertComplete();
    }

    [Theory]
    [InlineData("123456789012345677", "123456789012345679")]
    [InlineData("123456789012345678", "123456789012345677")]
    public async Task AcknowledgementMustNameTheExactGuildAndChannel(string guild, string channel)
    {
        var pipe = new ScriptedPipe(Ready(), Authorize("none"), Authenticate("test-token-1"),
            Select(false, result: new Channel(guild, channel)));
        using var rpc = Use(new TokenEndpoint(), pipe);

        await Fails("RpcJoinFailed", rpc.JoinAsync(Owner, Target, true, CancellationToken.None));

        pipe.AssertComplete();
    }

    [Theory]
    [InlineData(1, -1)]
    [InlineData(1, 1024 * 1024 + 1)]
    [InlineData(2, 0)]
    [InlineData(8, 0)]
    public async Task InvalidFrameHeadersDoNotAuthorize(int opcode, int length)
    {
        var pipe = new ScriptedPipe((_, _) =>
        {
            var header = new byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(header, opcode);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), length);
            return header;
        });
        var endpoint = new TokenEndpoint();
        using var rpc = Use(endpoint, pipe);

        await Fails("RpcUnavailable", rpc.JoinAsync(Owner, Target, true, CancellationToken.None));

        pipe.AssertComplete();
        Assert.Empty(endpoint.Verifiers);
    }

    [Fact]
    public async Task WrongReadyVersionCannotAuthorize()
    {
        var pipe = new ScriptedPipe(Ready(version: 2));
        var endpoint = new TokenEndpoint();
        using var rpc = Use(endpoint, pipe);

        await Fails("RpcUnavailable", rpc.JoinAsync(Owner, Target, true, CancellationToken.None));

        pipe.AssertComplete();
        Assert.Empty(endpoint.Verifiers);
    }

    [Fact]
    public async Task TokenExchangeRejectsRedirectWithoutAuthenticating()
    {
        var pipe = new ScriptedPipe(Ready(), Authorize("none"));
        var endpoint = new TokenEndpoint(HttpStatusCode.TemporaryRedirect);
        using var rpc = Use(endpoint, pipe);

        await Fails("RpcAuthorizationRequired", rpc.JoinAsync(Owner, Target, true, CancellationToken.None));

        pipe.AssertComplete();
        Assert.Single(endpoint.Verifiers);
    }

    private static async Task Fails(string code, Task action) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<BotError>(() => action)).Code);

    private static DiscordVoiceRpc Use(TokenEndpoint endpoint, params ScriptedPipe[] pipes)
    {
        var connections = new Queue<ScriptedPipe>(pipes);
        return new DiscordVoiceRpc(_ =>
        {
            var pipe = connections.Dequeue();
            return Task.FromResult<(Stream, DiscordVoiceRpc.PipeIdentity)>((pipe, pipe.Identity));
        }, endpoint);
    }

    private static string Challenge(string verifier) =>
        Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    private delegate byte[]? Step(int opcode, JsonElement message);

    private static Step Ready(string owner = Owner, int version = 1) => (opcode, message) =>
    {
        Assert.Equal(0, opcode);
        Assert.Equal(1, message.GetProperty("v").GetInt32());
        Assert.Equal(App, message.GetProperty("client_id").GetString());
        return JsonPacket(new { cmd = "DISPATCH", evt = "READY", data = new { v = version, user = new { id = owner } } });
    };

    private static Step Authorize(string prompt, Action<string>? challenge = null, int error = 0) => (opcode, message) =>
    {
        var args = ExpectCommand(opcode, message, "AUTHORIZE");
        Assert.Equal(App, args.GetProperty("client_id").GetString());
        Assert.Equal(prompt, args.GetProperty("prompt").GetString());
        Assert.Equal("S256", args.GetProperty("code_challenge_method").GetString());
        Assert.Equal(new[] { "rpc", "identify" }, args.GetProperty("scopes").EnumerateArray().Select(s => s.GetString()));
        var hash = args.GetProperty("code_challenge").GetString();
        Assert.Matches("^[A-Za-z0-9_-]{43}$", hash!);
        challenge?.Invoke(hash!);
        return error == 0 ? Reply(message, new { code = Code }) : Error(message, error);
    };

    private static Step Authenticate(string token, string user = Owner, string app = App, int error = 0,
        bool staleNonce = false, bool changedUser = false) => (opcode, message) =>
    {
        var args = ExpectCommand(opcode, message, "AUTHENTICATE");
        Assert.Equal(token, args.GetProperty("access_token").GetString());
        if (changedUser)
            return JsonPacket(new { cmd = "DISPATCH", evt = "CURRENT_USER_UPDATE", data = new { id = AnotherUser } });
        return error == 0 ? Reply(message, new { user = new { id = user }, application = new { id = app } }, staleNonce)
            : Error(message, error);
    };

    private static Step Select(bool force, int error = 0, bool staleNonce = false, Channel? result = null) => (opcode, message) =>
    {
        var args = ExpectCommand(opcode, message, "SELECT_VOICE_CHANNEL");
        Assert.Equal(Target.ChannelId, args.GetProperty("channel_id").GetString());
        if (force) Assert.True(args.GetProperty("force").GetBoolean());
        else Assert.False(args.TryGetProperty("force", out _));
        var channel = result ?? Target;
        return error == 0 ? Reply(message, new { id = channel.ChannelId, guild_id = channel.GuildId })
            : Error(message, error, staleNonce);
    };

    private static JsonElement ExpectCommand(int opcode, JsonElement message, string command)
    {
        Assert.Equal(1, opcode);
        Assert.Equal(command, message.GetProperty("cmd").GetString());
        return message.GetProperty("args");
    }

    private static byte[] Error(JsonElement request, int code, bool staleNonce = false) =>
        Reply(request, new { code, message = "untrusted diagnostic" }, staleNonce, "ERROR");

    private static byte[] Reply(JsonElement request, object data, bool staleNonce = false, string? evt = null) =>
        JsonPacket(new
        {
            cmd = request.GetProperty("cmd").GetString(), evt, data,
            nonce = staleNonce ? "unmatched" : request.GetProperty("nonce").GetString()
        });

    private static byte[] JsonPacket(object message) => Packet(1, JsonSerializer.SerializeToUtf8Bytes(message));

    private static byte[] Packet(int opcode, byte[] body)
    {
        var packet = new byte[8 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(packet, opcode);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(4), body.Length);
        body.CopyTo(packet, 8);
        return packet;
    }

    private sealed class TokenEndpoint(HttpStatusCode status = HttpStatusCode.OK) : HttpClientHandler
    {
        internal List<string> Verifiers { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.False(AllowAutoRedirect);
            Assert.False(UseCookies);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://discord.com/api/oauth2/token", request.RequestUri?.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            Assert.Equal("application/x-www-form-urlencoded", request.Content?.Headers.ContentType?.MediaType);
            var form = (await request.Content!.ReadAsStringAsync(ct)).Split('&').Select(value => value.Split('=', 2))
                .ToDictionary(item => WebUtility.UrlDecode(item[0]), item => WebUtility.UrlDecode(item[1]));
            Assert.Equal(new[] { "client_id", "code", "code_verifier", "grant_type", "redirect_uri" }, form.Keys.Order());
            Assert.Equal("authorization_code", form["grant_type"]);
            Assert.Equal(Code, form["code"]);
            Assert.Equal(App, form["client_id"]);
            Assert.Equal("https://discord.com/api/oauth2/authorize", form["redirect_uri"]);
            Assert.Matches("^[A-Za-z0-9_-]{43}$", form["code_verifier"]);
            Verifiers.Add(form["code_verifier"]);
            if (status == HttpStatusCode.OK) return new HttpResponseMessage(status)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    access_token = $"test-token-{Verifiers.Count}", expires_in = 3600
                }), Encoding.UTF8, "application/json")
            };
            var redirect = new HttpResponseMessage(status);
            redirect.Headers.Location = new Uri("https://untrusted.example/token");
            return redirect;
        }
    }

    private sealed class ScriptedPipe(params Step[] steps) : Stream
    {
        private readonly MemoryStream outgoing = new();
        private readonly HashSet<string> nonces = [];
        private byte[] incoming = [];
        private int offset, step;
        internal DiscordVoiceRpc.PipeIdentity Identity { get; init; } = new(42, 104);
        internal Action? AfterLastReply { get; set; }

        internal void AssertComplete() => Assert.Equal(steps.Length, step);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var read = Math.Min(3, Math.Min(buffer.Length, incoming.Length - offset));
            incoming.AsMemory(offset, read).CopyTo(buffer);
            offset += read;
            if (read > 0 && step == steps.Length && offset == incoming.Length) AfterLastReply?.Invoke();
            return ValueTask.FromResult(read);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            outgoing.Write(buffer.Span);
            if (outgoing.Length < 8) return ValueTask.CompletedTask;
            var bytes = outgoing.GetBuffer();
            var length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4));
            if (outgoing.Length < 8 + length) return ValueTask.CompletedTask;
            Assert.Equal(8L + length, outgoing.Length);
            Assert.True(step < steps.Length, "Discord received an unexpected additional IPC frame");
            using var json = JsonDocument.Parse(bytes.AsMemory(8, length));
            if (json.RootElement.TryGetProperty("nonce", out var nonce))
            {
                var value = nonce.GetString()!;
                Assert.True(Guid.TryParse(value, out _));
                Assert.True(nonces.Add(value), "Discord IPC requests must use distinct nonces");
            }
            var reply = steps[step++](BinaryPrimitives.ReadInt32LittleEndian(bytes), json.RootElement);
            outgoing.SetLength(0);
            if (reply is not null)
            {
                Assert.Equal(incoming.Length, offset);
                incoming = reply;
                offset = 0;
            }
            return ValueTask.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) outgoing.Dispose();
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
