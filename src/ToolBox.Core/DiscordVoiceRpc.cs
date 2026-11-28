using System.Buffers.Binary;
using System.Buffers.Text;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace LiuLian.ToolBox;

internal sealed class DiscordVoiceRpc : IDisposable
{
    private const string ApplicationId = "600238004342226954";
    private const string RedirectUri = "https://discord.com/api/oauth2/authorize";
    private static readonly Uri TokenEndpoint = new("https://discord.com/api/oauth2/token");
    private const string Unavailable = "RpcUnavailable";
    private const string AuthorizationRequired = "RpcAuthorizationRequired";
    private const string AccountMismatch = "RpcAccountMismatch";
    private const string JoinFailed = "RpcJoinFailed";
    private const int InvalidToken = 4009;
    private const int VoiceMoveRequiresForce = 5003;
    private static readonly string[] Scopes = ["rpc", "identify"];

    internal readonly record struct PipeIdentity(int ProcessId, long StartedAt);
    private sealed class CommandError(int code) : Exception { internal int Code { get; } = code; }
    private sealed class Credential(string owner, PipeIdentity server, string token, DateTimeOffset expires)
    {
        internal string Owner { get; } = owner;
        internal PipeIdentity Server { get; } = server;
        internal string Token { get; } = token;
        internal DateTimeOffset Expires { get; } = expires;
    }

    private readonly HttpClient http;
    private readonly Func<CancellationToken, Task<(Stream Pipe, PipeIdentity Server)>> openPipe;
    private readonly object cacheLock = new();
    private readonly CancellationTokenSource lifetime = new();
    private Credential? cached;
    private bool disposed;

    internal DiscordVoiceRpc() : this(OpenWindowsPipeAsync, new HttpClientHandler()) { }

    internal DiscordVoiceRpc(Func<CancellationToken, Task<(Stream Pipe, PipeIdentity Server)>> openPipe,
        HttpClientHandler handler)
    {
        this.openPipe = openPipe;
        handler.AllowAutoRedirect = false;
        handler.UseCookies = false;
        http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(8),
            MaxResponseContentBufferSize = 16 * 1024
        };
    }

    internal Task AuthorizeAsync(string ownerId, CancellationToken ct) =>
        RunAsync(ownerId, null, false, ct);

    internal Task JoinAsync(string ownerId, Channel target, bool allowMove, CancellationToken ct) =>
        RunAsync(ownerId, target, allowMove, ct);

    private async Task RunAsync(string ownerId, Channel? target, bool allowMove, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ulong.TryParse(ownerId, NumberStyles.None, CultureInfo.InvariantCulture, out var owner) || owner == 0)
            throw new BotError(AccountMismatch);
        if (target is { Valid: false }) throw new BotError(JoinFailed);
        using var budget = CreateBudget(target is null, ct);
        var cancellation = budget.Token;
        var failure = Unavailable;
        try
        {
            var (stream, server) = await openPipe(cancellation).ConfigureAwait(false);
            using var pipe = stream;
            var session = new Session(pipe, ownerId);
            await session.HandshakeAsync(cancellation).ConfigureAwait(false);

            failure = AuthorizationRequired;
            await AuthenticateAsync(session, ownerId, server, target is null, cancellation).ConfigureAwait(false);
            if (target is null) return;

            failure = JoinFailed;
            try
            {
                await session.SelectVoiceAsync(target, false, cancellation).ConfigureAwait(false);
            }
            catch (CommandError ex) when (ex.Code == VoiceMoveRequiresForce && allowMove)
            {
                await session.SelectVoiceAsync(target, true, cancellation).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !Volatile.Read(ref disposed))
        {
            throw new BotError(failure);
        }
        catch (Exception ex) when (ex is CommandError or IOException or InvalidDataException or JsonException or
            HttpRequestException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            ct.ThrowIfCancellationRequested();
            throw new BotError(failure);
        }
    }

    private async Task AuthenticateAsync(Session session, string ownerId, PipeIdentity server, bool interactive,
        CancellationToken ct)
    {
        if (!interactive && FindCredential(ownerId, server) is { } existing)
        {
            try
            {
                await session.AuthenticateAsync(existing.Token, ct).ConfigureAwait(false);
                return;
            }
            catch (CommandError ex) when (ex.Code == InvalidToken)
            {
                lock (cacheLock)
                    if (ReferenceEquals(cached, existing)) cached = null;
            }
        }

        // Silent authorization reuses grants in Discord, never stored tokens or an automatic consent modal.
        var (verifier, challenge) = CreatePkce();
        var code = await session.AuthorizeAsync(challenge, interactive, ct).ConfigureAwait(false);
        Credential fresh;
        try { fresh = await ExchangeCodeAsync(ownerId, server, code, verifier, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            throw new BotError("RpcExchangeFailed");
        }
        try { await session.AuthenticateAsync(fresh.Token, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is CommandError or IOException or InvalidDataException or JsonException)
        {
            ct.ThrowIfCancellationRequested();
            throw new BotError("RpcSessionRejected");
        }
        ct.ThrowIfCancellationRequested();
        lock (cacheLock)
            if (!disposed) cached = fresh;
    }

    private static (string Verifier, string Challenge) CreatePkce()
    {
        Span<byte> hash = stackalloc byte[32];
        RandomNumberGenerator.Fill(hash);
        var verifier = Base64Url.EncodeToString(hash);
        Span<byte> ascii = stackalloc byte[verifier.Length];
        System.Text.Encoding.ASCII.GetBytes(verifier, ascii);
        SHA256.HashData(ascii, hash);
        return (verifier, Base64Url.EncodeToString(hash));
    }

    private async Task<Credential> ExchangeCodeAsync(string owner, PipeIdentity server, string code, string verifier,
        CancellationToken ct)
    {
        using var form = new FormUrlEncodedContent(
        [
            new("grant_type", "authorization_code"),
            new("client_id", ApplicationId),
            new("redirect_uri", RedirectUri),
            new("code", code),
            new("code_verifier", verifier)
        ]);
        using var response = await http.PostAsync(TokenEndpoint, form, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string? error = null;
            if (response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var reason = await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);
                error = Text(reason.RootElement, "error");
            }
            throw new BotError(error switch
            {
                "invalid_client" => "RpcInvalidClient",
                "invalid_grant" => "RpcInvalidGrant",
                _ => "RpcExchangeFailed"
            });
        }
        using var payload = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(payload, cancellationToken: ct).ConfigureAwait(false);
        var token = Text(json.RootElement, "access_token");
        var seconds = Number(json.RootElement, "expires_in");
        if (string.IsNullOrWhiteSpace(token) || seconds <= 0) throw new BotError("RpcExchangeFailed");
        return new Credential(owner, server, token, DateTimeOffset.UtcNow.AddSeconds(seconds));
    }

    private Credential? FindCredential(string owner, PipeIdentity server)
    {
        lock (cacheLock)
        {
            if (cached is { } value && value.Owner == owner && value.Server == server &&
                value.Expires > DateTimeOffset.UtcNow) return value;
            cached = null;
            return null;
        }
    }

    private CancellationTokenSource CreateBudget(bool interactive, CancellationToken ct)
    {
        lock (cacheLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            budget.CancelAfter(TimeSpan.FromSeconds(interactive ? 120 : 20));
            return budget;
        }
    }

    public void Dispose()
    {
        lock (cacheLock)
        {
            if (disposed) return;
            Volatile.Write(ref disposed, true);
            cached = null;
        }
        lifetime.Cancel();
        lifetime.Dispose();
        http.Dispose();
    }

    private static async Task<(Stream Pipe, PipeIdentity Server)> OpenWindowsPipeAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) throw new BotError(Unavailable);
        for (var slot = 0; slot < 10; slot++)
        {
            ct.ThrowIfCancellationRequested();
            var pipe = new NamedPipeClientStream(".", $"discord-ipc-{slot}", PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            var keep = false;
            try
            {
                await pipe.ConnectAsync(150, ct).ConfigureAwait(false);
                if (IdentifyServer(pipe.SafePipeHandle) is not { } server) continue;
                keep = true;
                return (pipe, server);
            }
            catch (TimeoutException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            finally { if (!keep) pipe.Dispose(); }
        }
        throw new BotError(Unavailable);
    }

    private static PipeIdentity? IdentifyServer(SafePipeHandle pipe)
    {
        if (!GetNamedPipeServerProcessId(pipe, out var pid) || pid is 0 or > int.MaxValue) return null;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            // Avoid handing out credentials to unrelated pipes, and do not reuse a token across process restarts.
            var name = process.ProcessName;
            if (!name.Equals("Discord", StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("DiscordPTB", StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("DiscordCanary", StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("DiscordDevelopment", StringComparison.OrdinalIgnoreCase)) return null;
            return new PipeIdentity(process.Id, process.StartTime.ToUniversalTime().Ticks);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    private static JsonElement Field(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    private static string? Text(JsonElement value, string name) =>
        Field(value, name) is { ValueKind: JsonValueKind.String } property ? property.GetString() : null;

    private static int Number(JsonElement value, string name) =>
        Field(value, name) is { ValueKind: JsonValueKind.Number } property && property.TryGetInt32(out var number)
            ? number : 0;

    private static bool Is(JsonElement value, string name, string expected) =>
        Field(value, name) is { ValueKind: JsonValueKind.String } property && property.ValueEquals(expected);

    private sealed class Session(Stream pipe, string ownerId)
    {
        private const int Handshake = 0, Frame = 1, Ping = 3, Pong = 4;
        private const int MaxFrameSize = 1024 * 1024;
        private readonly byte[] header = new byte[8];

        internal async Task HandshakeAsync(CancellationToken ct)
        {
            await WriteJsonAsync(Handshake, new { v = 1, client_id = ApplicationId }, ct).ConfigureAwait(false);
            using var ready = await ReadFrameAsync(ct).ConfigureAwait(false);
            if (!Is(ready.RootElement, "cmd", "DISPATCH") || !Is(ready.RootElement, "evt", "READY"))
                throw new InvalidDataException();
            CheckReady(Field(ready.RootElement, "data"));
        }

        internal async Task<string> AuthorizeAsync(string challenge, bool interactive, CancellationToken ct)
        {
            using var response = await CommandAsync("AUTHORIZE", new
            {
                client_id = ApplicationId,
                scopes = Scopes,
                code_challenge = challenge,
                code_challenge_method = "S256",
                prompt = interactive ? "consent" : "none"
            }, ct).ConfigureAwait(false);
            var code = Text(Field(response.RootElement, "data"), "code");
            return string.IsNullOrWhiteSpace(code) ? throw new BotError(AuthorizationRequired) : code;
        }

        internal async Task AuthenticateAsync(string token, CancellationToken ct)
        {
            using var response = await CommandAsync("AUTHENTICATE", new { access_token = token }, ct)
                .ConfigureAwait(false);
            var data = Field(response.RootElement, "data");
            CheckOwner(Field(data, "user"));
            if (!Is(Field(data, "application"), "id", ApplicationId)) throw new BotError(AccountMismatch);
        }

        internal async Task SelectVoiceAsync(Channel target, bool force, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            // Omit force entirely until Discord reports a move needs it and the user has opted in.
            var response = force
                ? await CommandAsync("SELECT_VOICE_CHANNEL", new { channel_id = target.ChannelId, force = true }, ct)
                    .ConfigureAwait(false)
                : await CommandAsync("SELECT_VOICE_CHANNEL", new { channel_id = target.ChannelId }, ct)
                    .ConfigureAwait(false);
            using (response)
            {
                var data = Field(response.RootElement, "data");
                if (!Is(data, "id", target.ChannelId) || !Is(data, "guild_id", target.GuildId))
                    throw new BotError(JoinFailed);
            }
        }

        private void CheckReady(JsonElement data)
        {
            if (Number(data, "v") != 1) throw new InvalidDataException();
            CheckOwner(Field(data, "user"));
        }

        private void CheckOwner(JsonElement user)
        {
            if (!Is(user, "id", ownerId)) throw new BotError(AccountMismatch);
        }

        private async Task<JsonDocument> CommandAsync<T>(string command, T args, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var nonce = Guid.NewGuid().ToString("N");
            await WriteJsonAsync(Frame, new { cmd = command, args, nonce }, ct).ConfigureAwait(false);
            while (true)
            {
                var frame = await ReadFrameAsync(ct).ConfigureAwait(false);
                var matched = false;
                try
                {
                    var message = frame.RootElement;
                    var evt = Text(message, "evt");
                    if (Is(message, "cmd", "DISPATCH") && Field(message, "nonce").ValueKind is
                        JsonValueKind.Undefined or JsonValueKind.Null)
                    {
                        if (evt == "READY") CheckReady(Field(message, "data"));
                        if (evt == "CURRENT_USER_UPDATE") CheckOwner(Field(message, "data"));
                        if (evt == "ERROR") throw new InvalidDataException();
                        continue;
                    }
                    if (!Is(message, "nonce", nonce) || !Is(message, "cmd", command))
                        throw new InvalidDataException();
                    if (evt == "ERROR") throw new CommandError(Number(Field(message, "data"), "code"));
                    if (Field(message, "evt").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                        throw new InvalidDataException();
                    matched = true;
                    return frame;
                }
                finally { if (!matched) frame.Dispose(); }
            }
        }

        private async Task<JsonDocument> ReadFrameAsync(CancellationToken ct)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                await pipe.ReadExactlyAsync(header, ct).ConfigureAwait(false);
                var opcode = BinaryPrimitives.ReadInt32LittleEndian(header);
                var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
                if (length < 0 || length > MaxFrameSize || opcode is not (Frame or Ping or Pong))
                    throw new InvalidDataException();
                var payload = GC.AllocateUninitializedArray<byte>(length);
                await pipe.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
                if (opcode == Frame) return JsonDocument.Parse(payload);
                if (opcode == Ping) await WriteFrameAsync(Pong, payload, ct).ConfigureAwait(false);
            }
        }

        private Task WriteJsonAsync<T>(int opcode, T value, CancellationToken ct) =>
            WriteFrameAsync(opcode, JsonSerializer.SerializeToUtf8Bytes(value), ct);

        private async Task WriteFrameAsync(int opcode, ReadOnlyMemory<byte> payload, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (payload.Length > MaxFrameSize) throw new InvalidDataException();
            BinaryPrimitives.WriteInt32LittleEndian(header, opcode);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), payload.Length);
            await pipe.WriteAsync(header, ct).ConfigureAwait(false);
            if (!payload.IsEmpty) await pipe.WriteAsync(payload, ct).ConfigureAwait(false);
        }
    }
}
