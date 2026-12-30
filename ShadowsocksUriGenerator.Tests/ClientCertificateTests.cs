using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using ShadowsocksUriGenerator.Server;
using ShadowsocksUriGenerator.Storage;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace ShadowsocksUriGenerator.Tests;

public sealed class ClientCertificateTests
{
    private const string ClientAuthentication = "1.3.6.1.5.5.7.3.2";
    private const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";
    private const string PublicPath = "/openapi/v1.json";

    [Test]
    public async Task HttpsAcceptsOnlyClientCertificatesFromTheConfiguredCAs()
    {
        using var firstRoot = new TestAuthority("First root");
        using var secondRoot = new TestAuthority("Second root");
        using var bundledIntermediate = new TestAuthority("Bundled intermediate", firstRoot);
        using var sentIntermediate = new TestAuthority("Sent intermediate", secondRoot);
        using var untrustedRoot = new TestAuthority("First root");
        using var direct = firstRoot.Issue(ClientAuthentication);
        using var anyUsage = secondRoot.Issue(usage: null);
        using var throughBundle = bundledIntermediate.Issue(ClientAuthentication);
        using var throughHandshake = sentIntermediate.Issue(ClientAuthentication);
        using var untrusted = untrustedRoot.Issue(ClientAuthentication);
        using var expired = firstRoot.Issue(ClientAuthentication, expired: true);
        using var serverOnly = firstRoot.Issue(ServerAuthentication);

        string bundle = $"# Comments are allowed.\n{firstRoot.Pem}\n{secondRoot.Pem}\n{bundledIntermediate.Pem}\n";
        List<string> endpoints = ["Https:Url=https://127.0.0.1:0"];
        if (QuicListener.IsSupported)
            endpoints.AddRange(["Quic:Url=https://127.0.0.1:0", "Quic:Protocols=Http3"]);
        await RunAsync(bundle, endpoints, async (server, _) =>
        {
            List<(string Address, Version Version)> targets = [(server.Addresses[0], HttpVersion.Version11), (server.Addresses[0], HttpVersion.Version20)];
            if (QuicListener.IsSupported)
                targets.Add((server.Addresses[1], HttpVersion.Version30));
            foreach (var (address, version) in targets)
            {
                foreach (var certificate in new[] { direct, anyUsage, throughBundle })
                {
                    using var client = CreateClient(address, version, certificate);
                    await Assert.That(await GetStatusAsync(client)).IsEqualTo(HttpStatusCode.OK);
                }

                // On Windows, sending an intermediate would require adding it to the certificate store of the current user.
                // IntermediatesFromTheHandshakeAreUsedButNotTrusted covers this case there.
                if (!OperatingSystem.IsWindows())
                {
                    // Later connections may resume the TLS session.
                    for (int i = 0; i < 3; i++)
                    {
                        using var client = CreateClient(address, version, throughHandshake, sentIntermediate.Certificate);
                        await Assert.That(await GetStatusAsync(client)).IsEqualTo(HttpStatusCode.OK);
                    }
                }

                foreach (var certificate in new[] { null, untrusted, expired, serverOnly, throughHandshake })
                {
                    using var client = CreateClient(address, version, certificate);
                    await Assert.That(() => GetStatusAsync(client)).Throws<HttpRequestException>();
                }
            }
        }, "--Kestrel:EndpointDefaults:ClientCertificateMode=NoCertificate");
    }

    [Test]
    public async Task MissingIntermediatesAreNotDownloaded()
    {
        using var root = new TestAuthority("Root");
        using var intermediate = new TestAuthority("Intermediate", root);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var leaf = intermediate.Issue(ClientAuthentication, issuerUrl: $"http://{listener.LocalEndpoint}/ca.cer");
        await RunAsync(root.Pem, ["Https:Url=https://127.0.0.1:0"], async (server, _) =>
        {
            // HTTP/3 is left out because .NET's QUIC implementation tries the download before it calls the server's validation.
            foreach (var version in new[] { HttpVersion.Version11, HttpVersion.Version20 })
            {
                using var client = CreateClient(server.Addresses[0], version, leaf);
                await Assert.That(() => GetStatusAsync(client)).Throws<HttpRequestException>();
            }
            await Assert.That(listener.Pending()).IsFalse();
        });
    }

    [Test]
    public async Task EndpointsCanOptOutAndPlainHttpIsUnaffected()
    {
        using var root = new TestAuthority("Root");
        using var trusted = root.Issue(ClientAuthentication);
        await RunAsync(root.Pem,
        [
            "Http:Url=http://127.0.0.1:0",
            "Https:Url=https://127.0.0.1:0",
            "Open:Url=https://127.0.0.1:0",
            "Open:ClientCertificateMode=NoCertificate",
            "Sni:Url=https://127.0.0.1:0",
            "Sni:Sni:*:ClientCertificateMode=RequireCertificate",
            "Sni:Sni:default.example:Protocols=Http1",
            "Sni:Sni:open.example:ClientCertificateMode=NoCertificate",
        ], async (server, _) =>
        {
            // The endpoints replace the address in --urls.
            await Assert.That(server.Addresses.Count).IsEqualTo(4);
            await Assert.That(await IsAcceptedAsync(server.Addresses[0])).IsTrue();
            // A TLS session from the open endpoint must not help on the others.
            await Assert.That(await IsAcceptedAsync(server.Addresses[2])).IsTrue();
            await Assert.That(await IsAcceptedAsync(server.Addresses[1])).IsFalse();
            await Assert.That(await IsAcceptedAsync(server.Addresses[1], trusted)).IsTrue();
            foreach (string? host in new[] { null, "default.example", "other.example" })
            {
                await Assert.That(await IsAcceptedAsync(server.Addresses[3], null, host)).IsFalse();
                await Assert.That(await IsAcceptedAsync(server.Addresses[3], trusted, host)).IsTrue();
            }
            await Assert.That(await IsAcceptedAsync(server.Addresses[3], null, "open.example")).IsTrue();
        });
    }

    [Test]
    public async Task UnixSocketsAreUnaffected()
    {
        using var root = new TestAuthority("Root");
        using var serverCertificate = root.Issue(ServerAuthentication);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(directory.FullName, "ca.pem");
            await File.WriteAllTextAsync(path, root.Pem);
            using var authority = Load((ClientCertificateAuthority.ConfigurationKey, path))!;
            string socketPath = Path.Combine(directory.FullName, "s");
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.ConfigureHttpsDefaults(authority.Configure);
                options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(serverCertificate));
                options.ListenUnixSocket(socketPath);
            });
            await using var app = builder.Build();
            app.MapGet(PublicPath, () => "");
            await app.StartAsync();
            using var client = new HttpClient(new SocketsHttpHandler
            {
                UseProxy = false,
                ConnectCallback = async (_, cancellationToken) =>
                {
                    var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken);
                    return new NetworkStream(socket, ownsSocket: true);
                },
            })
            { BaseAddress = new Uri("http://localhost") };

            await Assert.That(await GetStatusAsync(client)).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(await IsAcceptedAsync(app.Urls.Single(x => x.StartsWith("https:", StringComparison.Ordinal)))).IsFalse();
            await app.StopAsync();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ClientCertificatesDoNotReplaceTokens()
    {
        using var root = new TestAuthority("Root");
        using var trusted = root.Issue(ClientAuthentication);
        await RunAsync(root.Pem, ["Https:Url=https://127.0.0.1:0"], async (server, directory) =>
        {
            using var store = await ApplicationDatabase.OpenAsync(directory);
            await new AdminDatabase(store.Options).AddUsersAsync(["alice"]);
            var (managementToken, managementHash) = ManagementToken.Generate();
            await new ManagementTokenStore(store.Options).CreateAsync("alice", "primary", managementHash);
            var (probeToken, probeHash) = ManagementToken.Generate();
            await new ProbeDatabase(store.Options).CreateAsync("alice", "probe", 3, probeHash);
            using var client = CreateClient(server.Addresses[0], HttpVersion.Version20, trusted);

            // A CDN adds forwarding headers. Without a trusted proxy, they must not hide that the connection itself uses TLS.
            foreach (string? forwardedProto in new[] { null, "https", "http" })
            {
                foreach (string? token in new[] { null, probeToken })
                    await Assert.That(await SendAsync(HttpMethod.Get, "/manage/v1/groups", token, forwardedProto)).IsEqualTo(HttpStatusCode.Unauthorized);
                foreach (string? token in new[] { null, managementToken })
                    await Assert.That(await SendAsync(HttpMethod.Post, "/probe/v1/runs", token, forwardedProto)).IsEqualTo(HttpStatusCode.Unauthorized);
                await Assert.That(await SendAsync(HttpMethod.Get, "/manage/v1/groups", managementToken, forwardedProto)).IsEqualTo(HttpStatusCode.OK);
            }
            await Assert.That(await SendAsync(HttpMethod.Post, "/probe/v1/runs", probeToken, "https")).IsEqualTo(HttpStatusCode.Created);

            async Task<HttpStatusCode> SendAsync(HttpMethod method, string path, string? token, string? forwardedProto)
            {
                using var request = new HttpRequestMessage(method, path) { Version = client.DefaultRequestVersion, VersionPolicy = client.DefaultVersionPolicy };
                if (method == HttpMethod.Post)
                    request.Content = JsonContent.Create(new { name = "probe", ipv4 = true, ipv6 = true });
                if (token is not null)
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                if (forwardedProto is not null)
                {
                    request.Headers.Add("X-Forwarded-For", "198.51.100.1");
                    request.Headers.Add("X-Forwarded-Proto", forwardedProto);
                }
                using var response = await client.SendAsync(request);
                return response.StatusCode;
            }
        });
    }

    [Test]
    public async Task AnEmptyPathLeavesKestrelUnchanged()
    {
        await RunAsync(null, ["Https:Url=https://127.0.0.1:0"], async (server, _) =>
        {
            using var client = CreateClient(server.Addresses[0], HttpVersion.Version11);
            await Assert.That(await GetStatusAsync(client)).IsEqualTo(HttpStatusCode.OK);
        }, $"--{ClientCertificateAuthority.ConfigurationKey}=");
    }

    [Test]
    [Arguments("missing")]
    [Arguments("empty")]
    [Arguments("corrupted")]
    [Arguments("leaf")]
    public async Task InvalidFilesPreventStartupBeforeTheDatabaseIsOpened(string kind)
    {
        using var root = new TestAuthority("Root");
        using var leaf = root.Issue(ClientAuthentication);
        string? content = kind switch
        {
            "empty" => "",
            "corrupted" => root.Pem + "\n" + root.Pem.Replace("M", "!", StringComparison.Ordinal),
            "leaf" => root.Pem + "\n" + leaf.ExportCertificatePem(),
            _ => null,
        };
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            if (content is not null)
                await File.WriteAllTextAsync(Path.Combine(directory.FullName, "ca.pem"), content);
            var error = await Assert.That(() => ServerProcess.StartAsync(directory.FullName, $"--{ClientCertificateAuthority.ConfigurationKey}=ca.pem")).Throws<InvalidOperationException>();
            await Assert.That(error!.Message).Contains("(exit code 1)");
            await Assert.That(error.Message).Contains($"Failed to load {ClientCertificateAuthority.ConfigurationKey} 'ca.pem'");
            await Assert.That(File.Exists(Path.Combine(directory.FullName, ApplicationDatabase.DefaultFileName))).IsFalse();
        }
        finally
        {
            TestDirectory.Delete(directory.FullName, recursive: true);
        }
    }

    [Test]
    public async Task LoadRejectsAnythingButCompleteCACertificates()
    {
        using var root = new TestAuthority("Root");
        using var intermediate = new TestAuthority("Intermediate", root);
        using var expired = new TestAuthority("Expired root", expired: true);
        using var noSigning = new TestAuthority("No signing", keyUsages: X509KeyUsageFlags.CrlSign);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var directory = Directory.CreateTempSubdirectory();
        string path = Path.Combine(directory.FullName, "ca.pem");
        try
        {
            foreach (string content in new[]
            {
                "not a certificate",
                root.Pem[..^10],
                root.Pem[10..],
                root.Pem[..100] + "\n" + root.Pem,
                root.Pem + "\n-----BEGIN CERTIFICATE-----",
                root.Pem + "\n" + PemEncoding.WriteString("CERTIFICATE", []),
                root.Pem + "\n" + PemEncoding.WriteString("CERTIFICATE", [1, 2, 3]),
                root.Pem + "\n" + PemEncoding.WriteString("TRUSTED CERTIFICATE", root.Certificate.RawData),
                root.Pem + "\n" + key.ExportPkcs8PrivateKeyPem(),
                root.Pem + "\n" + noSigning.Pem,
                intermediate.Pem,
                expired.Pem,
            })
            {
                await File.WriteAllTextAsync(path, content);
                await Assert.That(() => Load((ClientCertificateAuthority.ConfigurationKey, path))).Throws<InvalidOperationException>().Because(content);
            }
            await Assert.That(() => Load((ClientCertificateAuthority.ConfigurationKey, directory.FullName))).Throws<InvalidOperationException>();

            // An expired root may stay in the file during a rotation.
            await File.WriteAllTextAsync(path, expired.Pem + "\r\n\r\n" + root.Pem);
            using (var authority = Load((ClientCertificateAuthority.ConfigurationKey, path)))
                await Assert.That(authority).IsNotNull();

            // A list of paths must not look like an empty path.
            await Assert.That(() => Load((ClientCertificateAuthority.ConfigurationKey, ""), ($"{ClientCertificateAuthority.ConfigurationKey}:0", path))).Throws<InvalidOperationException>();
            await Assert.That(Load((ClientCertificateAuthority.ConfigurationKey, ""))).IsNull();
            await Assert.That(Load()).IsNull();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task IntermediatesFromTheHandshakeAreUsedButNotTrusted()
    {
        using var root = new TestAuthority("Root");
        using var untrustedRoot = new TestAuthority("Untrusted root");
        using var intermediate = new TestAuthority("Intermediate", root);
        using var untrustedIntermediate = new TestAuthority("Untrusted intermediate", untrustedRoot);
        using var trusted = intermediate.Issue(ClientAuthentication);
        using var untrusted = untrustedIntermediate.Issue(ClientAuthentication);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(directory.FullName, "ca.pem");
            await File.WriteAllTextAsync(path, root.Pem);
            using var authority = Load((ClientCertificateAuthority.ConfigurationKey, path))!;

            await Assert.That(Validate(authority, trusted, intermediate)).IsTrue();
            await Assert.That(Validate(authority, trusted)).IsFalse();
            await Assert.That(authority.Validate(trusted, null, SslPolicyErrors.None)).IsFalse();
            await Assert.That(Validate(authority, untrusted, untrustedIntermediate, untrustedRoot)).IsFalse();
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        static bool Validate(ClientCertificateAuthority authority, X509Certificate2 certificate, params TestAuthority[] sent)
        {
            using var chain = new X509Chain();
            foreach (var issuer in sent)
                chain.ChainPolicy.ExtraStore.Add(issuer.Certificate);
            return authority.Validate(certificate, chain, SslPolicyErrors.RemoteCertificateChainErrors);
        }
    }

    private static ClientCertificateAuthority? Load(params (string Key, string Value)[] settings) => ClientCertificateAuthority.Load(
        new ConfigurationBuilder().AddInMemoryCollection(settings.Select(x => KeyValuePair.Create(x.Key, (string?)x.Value))).Build(),
        Path.GetTempPath());

    /// <summary>Runs the server with a server certificate and the given Kestrel endpoints.</summary>
    private static async Task RunAsync(string? bundle, IEnumerable<string> endpoints, Func<ServerProcess, string, Task> test, params string[] arguments)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using (var serverRoot = new TestAuthority("Server root"))
            using (var serverCertificate = serverRoot.Issue(ServerAuthentication))
                await File.WriteAllBytesAsync(Path.Combine(directory.FullName, "server.pfx"), serverCertificate.Export(X509ContentType.Pfx));
            if (bundle is not null)
            {
                await File.WriteAllTextAsync(Path.Combine(directory.FullName, "ca.pem"), bundle);
                arguments = [.. arguments, $"--{ClientCertificateAuthority.ConfigurationKey}=ca.pem"];
            }
            await using var server = await ServerProcess.StartAsync(directory.FullName,
                ["--Kestrel:Certificates:Default:Path=server.pfx", .. endpoints.Select(x => $"--Kestrel:Endpoints:{x}"), .. arguments]);
            await test(server, directory.FullName);
        }
        finally
        {
            TestDirectory.Delete(directory.FullName, recursive: true);
        }
    }

    private static HttpClient CreateClient(string address, Version version, X509Certificate2? certificate = null, params X509Certificate2[] intermediates)
    {
        var handler = new SocketsHttpHandler { UseProxy = false };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        if (certificate is not null)
            handler.SslOptions.ClientCertificateContext = SslStreamCertificateContext.Create(certificate, [.. intermediates], offline: true);
        return new HttpClient(handler)
        {
            BaseAddress = new Uri(address),
            DefaultRequestVersion = version,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Timeout = TimeSpan.FromSeconds(60),
        };
    }

    private static async Task<HttpStatusCode> GetStatusAsync(HttpClient client)
    {
        using var response = await client.GetAsync(PublicPath);
        return response.StatusCode;
    }

    private static async Task<bool> IsAcceptedAsync(string address, X509Certificate2? certificate = null, string? host = null)
    {
        using var client = CreateClient(address, HttpVersion.Version11, certificate);
        client.DefaultRequestHeaders.Host = host;
        try
        {
            return await GetStatusAsync(client) == HttpStatusCode.OK;
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }

    /// <summary>Issues certificates for tests.</summary>
    private sealed class TestAuthority : IDisposable
    {
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        public TestAuthority(string name, TestAuthority? issuer = null, bool expired = false, X509KeyUsageFlags keyUsages = X509KeyUsageFlags.KeyCertSign)
        {
            var request = new CertificateRequest($"CN={name}", _key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: true, hasPathLengthConstraint: false, 0, critical: true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(keyUsages, critical: true));
            Certificate = Sign(request, issuer?._key ?? _key, issuer?.Certificate.SubjectName ?? request.SubjectName, expired);
        }

        public X509Certificate2 Certificate { get; }
        public string Pem => Certificate.ExportCertificatePem();

        public X509Certificate2 Issue(string? usage, bool expired = false, string? issuerUrl = null)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=Leaf", key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: false, hasPathLengthConstraint: false, 0, critical: true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
            if (usage is not null)
                request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(usage)], critical: false));
            if (issuerUrl is not null)
                request.CertificateExtensions.Add(new X509AuthorityInformationAccessExtension(ocspUris: null, caIssuersUris: [issuerUrl]));
            using var certificate = Sign(request, _key, Certificate.SubjectName, expired);
            using var withKey = certificate.CopyWithPrivateKey(key);
            // TLS on Windows cannot use an ephemeral private key.
            return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
        }

        public void Dispose()
        {
            Certificate.Dispose();
            _key.Dispose();
        }

        private static X509Certificate2 Sign(CertificateRequest request, ECDsa issuerKey, X500DistinguishedName issuer, bool expired)
        {
            var now = DateTimeOffset.UtcNow;
            return request.Create(issuer, X509SignatureGenerator.CreateForECDsa(issuerKey),
                now.AddDays(-2), now.AddDays(expired ? -1 : 2), RandomNumberGenerator.GetBytes(16));
        }
    }
}
