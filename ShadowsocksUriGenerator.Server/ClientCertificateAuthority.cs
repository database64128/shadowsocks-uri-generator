using Microsoft.AspNetCore.Server.Kestrel.Https;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace ShadowsocksUriGenerator.Server;

/// <summary>Verifies TLS client certificates against the CA certificates in one PEM file.</summary>
internal sealed class ClientCertificateAuthority : IDisposable
{
    public const string ConfigurationKey = "ClientCertificates:TrustedCAPath";

    private static readonly Oid s_clientAuthentication = new("1.3.6.1.5.5.7.3.2");

    private readonly X509Certificate2Collection _roots = [];
    private readonly X509Certificate2Collection _intermediates = [];

    private ClientCertificateAuthority()
    {
    }

    /// <summary>Loads the configured CA certificates, or returns null when none are configured.</summary>
    public static ClientCertificateAuthority? Load(IConfiguration configuration, string contentRoot)
    {
        var section = configuration.GetSection(ConfigurationKey);
        if (section.GetChildren().Any())
            throw new InvalidOperationException($"{ConfigurationKey} must be a single path.");
        if (string.IsNullOrEmpty(section.Value))
            return null;

        var authority = new ClientCertificateAuthority();
        try
        {
            authority.AddPem(File.ReadAllText(Path.GetFullPath(section.Value, contentRoot)));
            return authority;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or CryptographicException or InvalidDataException)
        {
            authority.Dispose();
            throw new InvalidOperationException($"Failed to load {ConfigurationKey} '{section.Value}': {ex.Message}", ex);
        }
    }

    /// <summary>Requires a client certificate on HTTPS endpoints whose configuration does not set another mode.</summary>
    public void Configure(HttpsConnectionAdapterOptions options)
    {
        options.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
        options.ClientCertificateValidation = Validate;
    }

    /// <summary>
    /// Builds a new chain that ends at a configured root. The handshake's own result is ignored because it depends on the
    /// system's trusted roots. Its chain only supplies the intermediate certificates that the client sent.
    /// </summary>
    public bool Validate(X509Certificate2 certificate, X509Chain? handshakeChain, SslPolicyErrors handshakeErrors)
    {
        using var chain = new X509Chain();
        var policy = chain.ChainPolicy;
        policy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        policy.CustomTrustStore.AddRange(_roots);
        policy.ExtraStore.AddRange(_intermediates);
        if (handshakeChain is not null)
            policy.ExtraStore.AddRange(handshakeChain.ChainPolicy.ExtraStore);
        policy.RevocationMode = X509RevocationMode.NoCheck;
        policy.DisableCertificateDownloads = true;
        policy.ApplicationPolicy.Add(s_clientAuthentication);
        return chain.Build(certificate);
    }

    public void Dispose()
    {
        foreach (var certificate in _roots.Concat(_intermediates))
            certificate.Dispose();
    }

    private void AddPem(ReadOnlySpan<char> pem)
    {
        while (PemEncoding.TryFind(pem, out var fields))
        {
            // TryFind skips malformed blocks, which must not go unnoticed.
            ThrowIfMalformed(pem[..fields.Location.Start]);
            if (!pem[fields.Label].SequenceEqual("CERTIFICATE"))
                throw new InvalidDataException($"Unexpected PEM block '{pem[fields.Label]}'.");

            var certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(pem[fields.Base64Data].ToString()));
            // Only a self-issued certificate can end a chain on every platform.
            bool isRoot = certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData);
            (isRoot ? _roots : _intermediates).Add(certificate);
            if (!IsCertificateAuthority(certificate))
                throw new InvalidDataException($"'{certificate.Subject}' is not a CA certificate.");
            pem = pem[fields.Location.End..];
        }
        ThrowIfMalformed(pem);

        var now = DateTime.Now;
        if (!_roots.Any(x => x.NotBefore <= now && now <= x.NotAfter))
            throw new InvalidDataException("The file contains no currently valid root CA certificate.");
    }

    private static void ThrowIfMalformed(ReadOnlySpan<char> textOutsideBlocks)
    {
        if (textOutsideBlocks.Contains("-----", StringComparison.Ordinal))
            throw new InvalidDataException("The file contains a malformed PEM block.");
    }

    private static bool IsCertificateAuthority(X509Certificate2 certificate) =>
        certificate.Extensions.OfType<X509BasicConstraintsExtension>().Any(x => x.CertificateAuthority)
        && certificate.Extensions.OfType<X509KeyUsageExtension>().All(x => x.KeyUsages.HasFlag(X509KeyUsageFlags.KeyCertSign));
}
