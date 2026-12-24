using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using AutoSendCv.Config;
using AutoSendCv.Handlers;

namespace AutoSendCv.Tests;

public class OAuthTests
{
    private class Transport(Func<HttpRequestMessage, string, (int, string)> reply) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            var (status, body) = reply(request, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
            return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) };
        }
    }

    private class Clock : TimeProvider
    {
        public TimeSpan Offset { get; set; }
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset;
    }

    private static readonly OAuthClient App = new("app-id", "app-secret");
    private static readonly Transport NoNetwork = new((_, _) => throw new InvalidOperationException("não devia chegar ao provedor"));

    private static (OAuthHandler Handler, TestApp App) Create(FakeCredentials repo, HttpMessageHandler transport, TimeProvider? time = null)
    {
        var handler = new OAuthHandler(repo, new OAuthConfig("https://panel.example", App, App), transport, time);
        return (handler, new TestApp(handler.MapRoutes, "https://panel.example"));
    }

    private static async Task<(System.Collections.Specialized.NameValueCollection Query, string Cookie)> StartAsync(TestApp app, string provider)
    {
        var response = await app.Client.GetAsync($"/api/v1/oauth/{provider}/start");
        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        var cookie = response.Headers.GetValues("Set-Cookie").Single();
        Assert.All(["httponly", "secure", "samesite=lax", "max-age=600", $"path=/api/v1/oauth/{provider}"], a => Assert.Contains(a, cookie.ToLowerInvariant()));
        return (HttpUtility.ParseQueryString(response.Headers.Location!.Query), cookie.Split(';')[0]);
    }

    private static async Task<(string Status, string? Email, HttpResponseMessage Response)> CallbackAsync(TestApp app, string provider, string query, string? cookie)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/oauth/{provider}/callback?{query}");
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        var response = await app.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        var location = response.Headers.Location!;
        Assert.StartsWith("https://panel.example/#credenciais?", location.OriginalString);
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        Assert.All(["app-secret", "refresh-secret", "access-secret", "auth-code"], s => Assert.DoesNotContain(s, location.OriginalString));
        var result = HttpUtility.ParseQueryString(location.OriginalString.Split('?')[1]);
        return (result["oauth"]!, result["email"], response);
    }

    [Theory]
    [InlineData("google")]
    [InlineData("microsoft")]
    public async Task Connects_with_pkce_and_saves_the_verified_account(string provider)
    {
        var repo = new FakeCredentials();
        OAuthHandler handler = null!;
        System.Collections.Specialized.NameValueCollection start = null!;
        var transport = new Transport((request, body) =>
        {
            var p = handler.Providers[provider];
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal((p.ProfileUrl, "Bearer access-secret"), (request.RequestUri!.OriginalString, request.Headers.Authorization!.ToString()));
                return (200, """{"email":"candidate@example.com","email_verified":true,"mail":"candidate@example.com","userPrincipalName":"other@example.com"}""");
            }
            Assert.Equal(p.TokenUrl, request.RequestUri!.OriginalString);
            var form = HttpUtility.ParseQueryString(body);
            Assert.Equal(("auth-code", "authorization_code", "app-id", "app-secret", start["redirect_uri"]),
                (form["code"], form["grant_type"], form["client_id"], form["client_secret"], form["redirect_uri"]));
            Assert.True(form["code_verifier"]!.Length >= 43);
            Assert.Equal(start["code_challenge"], Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"]!))));
            return (200, $$"""{"access_token":"access-secret","refresh_token":"refresh-secret","scope":"{{p.Scope}}"}""");
        });
        (handler, var app) = Create(repo, transport);
        await using var _ = app;

        (start, var cookie) = await StartAsync(app, provider);
        Assert.Equal(("app-id", "code", "S256", "consent", null), (start["client_id"], start["response_type"], start["code_challenge_method"], start["prompt"], start["client_secret"]));
        Assert.Contains(handler.Providers[provider].SendScope, start["scope"]);
        if (provider == "google") Assert.Equal("offline", start["access_type"]);

        var query = $"state={start["state"]}&code=auth-code&email=attacker@example.com";
        var (status, email, response) = await CallbackAsync(app, provider, query, cookie);
        Assert.Equal(("connected", "candidate@example.com"), (status, email));
        Assert.Equal(new("candidate@example.com", provider, "refresh-secret", "app-id", "app-secret"), Assert.Single(repo.Saved));
        Assert.Contains("max-age=0", response.Headers.GetValues("Set-Cookie").Single());

        // O state serve uma vez só.
        Assert.Equal("invalid_state", (await CallbackAsync(app, provider, query, cookie)).Status);
        Assert.Equal(2, transport.Requests);
    }

    [Theory]
    [InlineData("missing state")]
    [InlineData("wrong state")]
    [InlineData("missing cookie")]
    [InlineData("wrong cookie")]
    [InlineData("expired")]
    [InlineData("wrong provider")]
    public async Task Rejects_invalid_state(string scenario)
    {
        var repo = new FakeCredentials();
        var clock = new Clock();
        var (_, app) = Create(repo, NoNetwork, clock);
        await using var _ = app;
        var (start, cookie) = await StartAsync(app, "google");
        var (provider, state) = ("google", start["state"]);
        string? sent = cookie;
        switch (scenario)
        {
            case "missing state": state = ""; break;
            case "wrong state": state = "unknown"; break;
            case "missing cookie": sent = null; break;
            case "wrong cookie": sent = "email_oauth_google=another-browser"; break;
            case "expired": clock.Offset = TimeSpan.FromMinutes(11); break;
            case "wrong provider": (provider, sent) = ("microsoft", cookie.Replace("google", "microsoft")); break;
        }
        Assert.Equal("invalid_state", (await CallbackAsync(app, provider, $"state={state}&code=auth-code", sent)).Status);
        Assert.Empty(repo.Saved);
    }

    private const string GoodToken = """{"access_token":"access-secret","refresh_token":"refresh-secret"}""";
    private const string GoodProfile = """{"email":"candidate@example.com","email_verified":true}""";

    [Theory]
    [InlineData("cancelled", "google", "access_denied", 200, "", "")]
    [InlineData("provider_error", "google", "server_error", 200, "", "")]
    [InlineData("provider_error", "google", "", 400, """{"error":"secret provider details"}""", "")]
    [InlineData("provider_error", "google", "", 200, "broken", "")]
    [InlineData("provider_error", "google", "", 200, "{}", "")]
    [InlineData("missing_refresh_token", "google", "", 200, """{"access_token":"access-secret"}""", "")]
    [InlineData("missing_permission", "google", "", 200, """{"access_token":"access-secret","refresh_token":"refresh-secret","scope":"openid email"}""", "")]
    [InlineData("profile_error", "google", "", 200, GoodToken, """{"email":"candidate@example.com","email_verified":false}""")]
    [InlineData("profile_error", "google", "", 200, GoodToken, "{}")]
    [InlineData("profile_error", "google", "", 200, GoodToken, "broken")]
    [InlineData("save_error", "google", "", 200, GoodToken, GoodProfile)]
    [InlineData("connected", "microsoft", "", 200, GoodToken, """{"mail":null,"userPrincipalName":"candidate@example.com"}""")]
    public async Task Failure_results(string want, string provider, string error, int tokenStatus, string token, string profile)
    {
        var repo = new FakeCredentials { SaveError = want == "save_error" ? new Exception("private database error") : null };
        var transport = new Transport((request, _) => request.Method == HttpMethod.Get ? (200, profile) : (tokenStatus, token));
        var (_, app) = Create(repo, transport);
        await using var _ = app;
        var (start, cookie) = await StartAsync(app, provider);
        Assert.Equal(want, (await CallbackAsync(app, provider, $"state={start["state"]}&code=auth-code&error={error}", cookie)).Status);
        Assert.Equal(want is "connected" or "save_error", repo.Saved.Count == 1);
        if (error != "") Assert.Equal(0, transport.Requests);
    }

    [Fact]
    public async Task Starts_on_the_configured_host_and_reports_unconfigured_providers()
    {
        var (handler, app) = Create(new(), NoNetwork);
        await using var _ = app;
        var alias = await app.Client.GetAsync("http://alias.example/api/v1/oauth/google/start");
        Assert.Equal("https://panel.example/api/v1/oauth/google/start", alias.Headers.Location!.OriginalString);
        Assert.False(alias.Headers.Contains("Set-Cookie"));

        handler.Providers.Remove("google");
        foreach (var provider in new[] { "unknown", "google" })
            Assert.Contains("oauth=unavailable", (await app.Client.GetAsync($"/api/v1/oauth/{provider}/start")).Headers.Location!.OriginalString);
    }

    [Theory]
    [InlineData("https://panel.example", true)]
    [InlineData("https://panel.example/", true)]
    [InlineData("http://localhost:8080", true)]
    [InlineData("http://[::1]:8080", true)]
    [InlineData("http://public.example", false)]
    [InlineData("https://example.com/path", false)]
    [InlineData("//evil.example", false)]
    [InlineData("https://user:pass@example.com", false)]
    [InlineData("https://example.com?foo=bar", false)]
    [InlineData("ftp://localhost", false)]
    public void Base_url_validation(string url, bool valid) =>
        Assert.Equal(valid, new OAuthHandler(new FakeCredentials(), new OAuthConfig(url, App, App)).ConfiguredProvider("google") is not null);
}
