using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LiuLian.ToolBox;
using Xunit;

namespace ToolBox.Tests;

public class BotClientTests
{
    private sealed class RedirectHandler : HttpClientHandler
    {
        public List<(Uri Uri, string? Token)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("LiuLianToolBox", Assert.Single(request.Headers.UserAgent).Product!.Name);
            Requests.Add((request.RequestUri!, request.Headers.Authorization?.Parameter));
            var response = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            response.Headers.Location = new Uri("https://another.example/v1/link");
            return Task.FromResult(response);
        }
    }

    private sealed class MailboxHandler(HttpStatusCode status, string code) : HttpClientHandler
    {
        public List<(Uri Uri, string? Scheme, string? Token, JsonElement Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Requests.Add((request.RequestUri!, request.Headers.Authorization?.Scheme, request.Headers.Authorization?.Parameter, body));
            return new(status) { Content = JsonContent.Create(new { code }) };
        }
    }

    [Theory]
    [InlineData("link", null)]
    [InlineData("sync", "device-token")]
    public async Task RequestsStayOnTheOfficialApi(string route, string? token)
    {
        var handler = new RedirectHandler();
        using var client = new BotClient(token, handler);
        var error = await Assert.ThrowsAsync<BotError>(() => client.Post<Reply>(route, new { }));
        Assert.Equal("BotUnavailable", error.Code);
        Assert.False(handler.AllowAutoRedirect);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://www.liulian.dev/toolbox/v1/" + route, request.Uri.AbsoluteUri);
        Assert.Equal(token, request.Token);
    }

    [Theory]
    [InlineData("https://another.example/v1/sync")]
    [InlineData("//another.example/v1/sync")]
    [InlineData("/v1/sync")]
    [InlineData("../link")]
    [InlineData("sync?next=other")]
    [InlineData("mail/received")]
    public async Task RejectsUnknownRoutesBeforeSendingCredentials(string route)
    {
        var handler = new RedirectHandler();
        using var client = new BotClient("device-token", handler);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.Post<Reply>(route, new { }));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task RequestsMailboxVerificationWithAddressAndDeviceToken()
    {
        var handler = new MailboxHandler(HttpStatusCode.OK, "MailCodeSent");
        using var client = new BotClient("device-token", handler);
        var reply = await client.VerifyMailbox("Inbox@liulian.dev", default);
        Assert.Equal("MailCodeSent", reply.Code);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://www.liulian.dev/toolbox/v1/mailbox/verify", request.Uri.AbsoluteUri);
        Assert.Equal("Bearer", request.Scheme);
        Assert.Equal("device-token", request.Token);
        var address = Assert.Single(request.Body.EnumerateObject());
        Assert.Equal("email", address.Name);
        Assert.Equal("Inbox@liulian.dev", address.Value.GetString());
    }

    [Theory]
    [InlineData(true, "dm", "Inbox@liulian.dev", "012345")]
    [InlineData(true, "email", "Inbox@liulian.dev", "")]
    [InlineData(false, "dm", "", "")]
    public async Task SavesMailboxWithAddressAndOptionalCode(bool enabled, string route, string email, string code)
    {
        var handler = new MailboxHandler(HttpStatusCode.OK, "Saved");
        using var client = new BotClient("device-token", handler);
        var reply = await client.SaveMailbox(new(enabled, route, email), code, default);
        Assert.Equal("Saved", reply.Code);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://www.liulian.dev/toolbox/v1/mailbox", request.Uri.AbsoluteUri);
        Assert.Equal("Bearer", request.Scheme);
        Assert.Equal("device-token", request.Token);
        Assert.Equal(new[] { "code", "email", "enabled", "route" }, request.Body.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(enabled, request.Body.GetProperty("enabled").GetBoolean());
        Assert.Equal(route, request.Body.GetProperty("route").GetString());
        Assert.Equal(email, request.Body.GetProperty("email").GetString());
        Assert.Equal(code, request.Body.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData(true, "MailAddressInvalid")]
    [InlineData(true, "MailVerificationWait")]
    [InlineData(true, "MailUnavailable")]
    [InlineData(false, "MailVerificationRequired")]
    public async Task MailboxFailuresPreserveServerCode(bool verify, string code)
    {
        var handler = new MailboxHandler(HttpStatusCode.BadRequest, code);
        using var client = new BotClient("device-token", handler);
        var error = await Assert.ThrowsAsync<BotError>(() => verify
            ? client.VerifyMailbox("Inbox@liulian.dev", default)
            : client.SaveMailbox(new(true, "dm", "Inbox@liulian.dev"), "123456", default));
        Assert.Equal(code, error.Code);
    }
}
