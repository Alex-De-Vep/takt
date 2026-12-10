using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Takt.Core.Assistant;
using Xunit;

namespace Takt.Core.Tests;

public sealed class GigaChatTests
{
    [Theory]
    [InlineData("https://ngw.devices.sberbank.ru:9443/api/v2/oauth", true)]
    [InlineData("https://api.giga.chat/v1/models", true)]
    [InlineData("http://api.giga.chat/v1/models", false)]
    [InlineData("https://api.giga.chat:9443/v1/models", false)]
    [InlineData("https://ngw.devices.sberbank.ru/api/v2/oauth", false)]
    [InlineData("https://different.example/v1/models", false)]
    [InlineData("https://user@api.giga.chat/v1/models", false)]
    public void TrustIsLimitedToOfficialOrigins(string address, bool expected) =>
        Assert.Equal(expected, GigaChatHandler.Allows(new Uri(address)));

    [Fact]
    public void UnknownCertificatesAndHostnameErrorsAreRejected()
    {
        using var key = ECDsa.Create();
        var certRequest = new CertificateRequest("CN=Fixture", key, HashAlgorithmName.SHA256);
        using var leaf = certRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var chain = new X509Chain();
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        Assert.False(chain.Build(leaf));
        using var request = new HttpRequestMessage(HttpMethod.Get, GigaChatHandler.ApiBase);
        Assert.False(GigaChatHandler.ValidateCertificate(request, leaf, chain, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.False(GigaChatHandler.ValidateCertificate(request, leaf, chain, SslPolicyErrors.RemoteCertificateNameMismatch));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CatalogUsesAnExchangedGigaChatToken(bool accepted)
    {
        using var transport = new Exchange(accepted);
        using var http = new HttpClient(transport);
        var client = new ChatClient(http);
        var connection = new ChatConnection("GigaChat", GigaChatHandler.ApiBase.AbsoluteUri, "", Provider: "giga", ProviderOption: "GIGACHAT_API_PERS");
        if (accepted)
        {
            var verified = await client.VerifyConnectionAsync(connection, "fixture-key", null, default);
            Assert.Equal(connection, verified.Connection);
            Assert.Equal("GigaChat", Assert.Single(verified.Catalog!));
            Assert.Equal("GigaChat", Assert.Single(await client.ModelsAsync(connection, "fixture-key", default)));
            Assert.Equal(2, transport.CatalogRequests);
        }
        else
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => client.VerifyAccessAsync(connection, "fixture-key", null, default));
            Assert.Contains("authorization key or API edition", failure.Message);
            Assert.Equal(0, transport.CatalogRequests);
        }
        Assert.Equal(1, transport.TokenRequests);
    }

    private sealed class Exchange(bool accepted) : HttpMessageHandler
    {
        internal int TokenRequests, CatalogRequests;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri == GigaChatHandler.TokenUri)
            {
                TokenRequests++;
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("Basic fixture-key", request.Headers.Authorization?.ToString());
                Assert.True(Guid.TryParse(Assert.Single(request.Headers.GetValues("RqUID")), out _));
                Assert.Equal("scope=GIGACHAT_API_PERS", await request.Content!.ReadAsStringAsync(cancellationToken));
                if (!accepted) return new(HttpStatusCode.Unauthorized);
                return Json(new { access_token = "fixture-access", expires_at = DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeMilliseconds() });
            }
            Assert.Equal(new Uri(GigaChatHandler.ApiBase, "models"), request.RequestUri);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("Bearer fixture-access", request.Headers.Authorization?.ToString());
            CatalogRequests++;
            return Json(new { data = new[] { new { id = "GigaChat" } } });
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
        };
    }
}
