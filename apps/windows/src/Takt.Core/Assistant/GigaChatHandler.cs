using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Takt.Core.Assistant;

internal sealed class GigaChatHandler : HttpClientHandler
{
    internal static readonly Uri TokenUri = new("https://ngw.devices.sberbank.ru:9443/api/v2/oauth");
    internal static readonly Uri ApiBase = new("https://api.giga.chat/v1/");
    private static readonly Lazy<X509Certificate2> Root = new(LoadRoot);

    internal GigaChatHandler()
    {
        AllowAutoRedirect = false;
        UseCookies = false;
        UseDefaultCredentials = false;
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli;
        MaxConnectionsPerServer = 4;
        MaxResponseHeadersLength = 32;
        ServerCertificateCustomValidationCallback = ValidateCertificate;
    }

    internal static bool Allows(Uri? uri) => uri is { IsAbsoluteUri: true, Scheme: "https", UserInfo.Length: 0 } &&
        ((uri.IdnHost == TokenUri.IdnHost && uri.Port == TokenUri.Port) ||
         (uri.IdnHost == ApiBase.IdnHost && uri.Port == ApiBase.Port));

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!Allows(request.RequestUri)) throw new InvalidOperationException("Choose the official GigaChat endpoint.");
        return base.SendAsync(request, cancellationToken);
    }

    internal static bool ValidateCertificate(HttpRequestMessage request, X509Certificate2? leaf, X509Chain? presented, SslPolicyErrors errors)
    {
        if (!Allows(request.RequestUri)) return false;
        if (errors == SslPolicyErrors.None) return true;
        // Only retry an unknown issuer. Windows still checks the hostname and the leaf must be valid for a TLS server.
        const X509ChainStatusFlags missingTrust = X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.PartialChain;
        if (errors != SslPolicyErrors.RemoteCertificateChainErrors || leaf is null || presented is null ||
            presented.ChainStatus.Any(s => (s.Status & ~missingTrust) != 0)) return false;
        using var chain = new X509Chain();
        var policy = chain.ChainPolicy;
        policy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        policy.CustomTrustStore.Add(Root.Value);
        policy.DisableCertificateDownloads = true;
        policy.RevocationMode = presented.ChainPolicy.RevocationMode;
        policy.RevocationFlag = presented.ChainPolicy.RevocationFlag;
        policy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1")); // TLS Web Server Authentication
        policy.ExtraStore.AddRange(presented.ChainPolicy.ExtraStore);
        foreach (var issuer in presented.ChainElements.Cast<X509ChainElement>().Skip(1))
            policy.ExtraStore.Add(issuer.Certificate);
        return chain.Build(leaf);
    }

    private static X509Certificate2 LoadRoot()
    {
        using var stream = typeof(GigaChatHandler).Assembly.GetManifestResourceStream("Takt.GigaChat.RussianTrustedRootCA.der")
            ?? throw new InvalidDataException("The GigaChat root certificate is missing from this build.");
        using var reader = new BinaryReader(stream);
        return X509CertificateLoader.LoadCertificate(reader.ReadBytes(checked((int)stream.Length)));
    }
}
