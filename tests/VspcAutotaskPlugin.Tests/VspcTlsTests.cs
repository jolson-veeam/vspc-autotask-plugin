using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Veeam.AC.Service.PluginManager;
using VspcAutotaskPlugin.Vspc;
using Xunit;

namespace VspcAutotaskPlugin.Tests;

/// <summary>
/// VSPC 9.4 serves its plugin registry over mutual TLS: the plugin must present the certificate VSPC issued to its
/// package (vspc_communication.p12) and trust the registry's self-signed certificate (vspc_communication.cer). These
/// tests load both files the way VSPC writes them, then talk to a Kestrel server that behaves like the registry:
/// it serves a "CN=VSPC Plugin gRPC" certificate and accepts exactly the issued client certificate.
/// </summary>
public sealed class VspcTlsTests : IDisposable
{
    private const string ServerAuth = "1.3.6.1.5.5.7.3.1";
    private const string ClientAuth = "1.3.6.1.5.5.7.3.2";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vspc-tls-tests-" + Guid.NewGuid().ToString("N"));

    public VspcTlsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    // ------------------------------------------------------------------ loading

    [Fact]
    public void Load_reads_the_issued_certificate_and_the_registry_certificate()
    {
        var (issued, registry) = WriteVspcFiles(_dir);

        var (client, trusted, notes) = VspcTls.Load(_dir);

        Assert.NotNull(client);
        Assert.True(client!.HasPrivateKey);
        Assert.Equal(issued.Thumbprint, client.Thumbprint);
        Assert.Equal(registry.Thumbprint, trusted!.Thumbprint);
        Assert.Contains(notes, n => n.Contains("presented to VSPC") && n.Contains(issued.Thumbprint));
        Assert.Contains(notes, n => n.Contains("CN=VSPC Plugin gRPC") && n.Contains("trusted"));
    }

    [Fact]
    public void Load_without_the_files_presents_nothing_as_before_VSPC_9_4()
    {
        var (client, trusted, notes) = VspcTls.Load(_dir);

        Assert.Null(client);
        Assert.Null(trusted);
        Assert.Equal(2, notes.Count(n => n.Contains("expected before VSPC 9.4")));
    }

    [Fact]
    public void Load_ignores_a_p12_that_holds_no_private_key()
    {
        using var issued = SelfSigned("CN=Issued", ClientAuth);
        using var publicOnly = new X509Certificate2(issued.Export(X509ContentType.Cert));
        File.WriteAllBytes(Path.Combine(_dir, VspcTls.ClientCertificateFile), publicOnly.Export(X509ContentType.Pkcs12));

        var (client, _, notes) = VspcTls.Load(_dir);

        Assert.Null(client);
        Assert.Contains(notes, n => n.Contains("no certificate with a private key"));
    }

    [Fact]
    public void Load_reports_unreadable_files_instead_of_throwing()
    {
        File.WriteAllText(Path.Combine(_dir, VspcTls.ClientCertificateFile), "not a certificate");
        File.WriteAllText(Path.Combine(_dir, VspcTls.RegistryCertificateFile), "not a certificate");

        var (client, trusted, notes) = VspcTls.Load(_dir);

        Assert.Null(client);
        Assert.Null(trusted);
        Assert.Equal(2, notes.Count(n => n.Contains("could not be read")));
    }

    // ------------------------------------------------------------------ where VSPC wrote the files

    [Fact]
    public void ResolveDirectory_uses_the_folder_the_service_runs_from()
    {
        var service = CreateDeployTree(out _);
        WriteVspcFiles(service);

        Assert.Equal(Path.GetFullPath(service), VspcTls.ResolveDirectory(service + Path.DirectorySeparatorChar));
    }

    [Fact]
    public void ResolveDirectory_falls_back_to_the_deploy_folder()
    {
        var service = CreateDeployTree(out var deploy);
        WriteVspcFiles(deploy);

        Assert.Equal(Path.GetFullPath(deploy), VspcTls.ResolveDirectory(service));
    }

    [Fact]
    public void ResolveDirectory_never_looks_above_the_deploy_folder()
    {
        var service = CreateDeployTree(out var deploy);
        WriteVspcFiles(Path.GetDirectoryName(deploy)!); // e.g. a stale copy next to other versions

        Assert.Equal(Path.GetFullPath(service), VspcTls.ResolveDirectory(service));
    }

    [Theory]
    [InlineData("vspc_communication.p12", true)]
    [InlineData("vspc_communication.cer", true)]
    [InlineData("service_communication.p12", true)]
    [InlineData("agent_communication.p12", true)]
    [InlineData(@"C:\deploy\1.5.7\content\any\any\service\VSPC_COMMUNICATION.P12", true)]
    [InlineData("/content/any/any/service/vspc_communication.p12", true)]
    [InlineData("favicon.png", false)]
    [InlineData("VspcAutotaskPlugin.exe", false)]
    [InlineData("/content/any/any/rest-specification/api.yml", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsInstallCredentialFile_matches_only_the_files_VSPC_writes(string? path, bool expected) =>
        Assert.Equal(expected, VspcTls.IsInstallCredentialFile(path));

    // ------------------------------------------------------------------ end to end against a registry-like server

    [Fact]
    public async Task Mutual_TLS_presents_the_issued_certificate_and_trusts_the_registry()
    {
        var (issued, registry) = WriteVspcFiles(_dir);
        var (client, trusted, _) = VspcTls.Load(_dir);
        await using var server = await Registry.StartAsync(registry, requiredClient: issued);

        using var http = Http(VspcTls.CreateHandler(client, trusted, null));
        var seen = await http.SendAsync(Get(server.Https("/whoami")));

        Assert.Equal(issued.Thumbprint, await seen.EnsureSuccessStatusCode().Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Register_succeeds_through_the_grpc_client_factory_as_wired_in_Program()
    {
        var (issued, registry) = WriteVspcFiles(_dir);
        var (client, trusted, _) = VspcTls.Load(_dir);
        await using var server = await Registry.StartAsync(registry, requiredClient: issued);

        var services = new ServiceCollection().AddLogging();
        services
            .AddGrpcClient<PluginRegistry.PluginRegistryClient>(o => o.Address = server.Https(""))
            .ConfigurePrimaryHttpMessageHandler(() => VspcTls.CreateHandler(client, trusted, null));
        await using var provider = services.BuildServiceProvider();

        await provider.GetRequiredService<PluginRegistry.PluginRegistryClient>()
            .registerAsync(new PluginRegisterRequest { PluginId = "7A4C3E529D144F6BB7A152AE23C90D11" }).ResponseAsync;

        Assert.Equal(issued.Thumbprint, server.RegisteredBy);
    }

    [Fact]
    public async Task A_server_presenting_another_self_signed_certificate_is_refused()
    {
        var (issued, _) = WriteVspcFiles(_dir);
        var (client, trusted, _) = VspcTls.Load(_dir);
        using var impostor = SelfSigned("CN=VSPC Plugin gRPC", ServerAuth, "localhost");
        await using var server = await Registry.StartAsync(impostor, requiredClient: issued);

        using var http = Http(VspcTls.CreateHandler(client, trusted, null));

        await Assert.ThrowsAnyAsync<HttpRequestException>(() => http.SendAsync(Get(server.Https("/whoami"))));
    }

    [Fact]
    public async Task Without_a_client_certificate_the_registry_refuses_the_connection()
    {
        var (issued, registry) = WriteVspcFiles(_dir);
        var (_, trusted, _) = VspcTls.Load(_dir);
        await using var server = await Registry.StartAsync(registry, requiredClient: issued);

        using var http = Http(VspcTls.CreateHandler(null, trusted, null));

        await Assert.ThrowsAnyAsync<HttpRequestException>(() => http.SendAsync(Get(server.Https("/whoami"))));
    }

    [Fact]
    public async Task Presenting_a_certificate_VSPC_did_not_issue_is_refused()
    {
        var (issued, registry) = WriteVspcFiles(_dir);
        var (_, trusted, _) = VspcTls.Load(_dir);
        using var serviceCommunication = SelfSigned("CN=Veeam Software", ClientAuth); // like service_communication.p12
        await using var server = await Registry.StartAsync(registry, requiredClient: issued);

        using var http = Http(VspcTls.CreateHandler(serviceCommunication, trusted, null));

        await Assert.ThrowsAnyAsync<HttpRequestException>(() => http.SendAsync(Get(server.Https("/whoami"))));
    }

    [Fact]
    public async Task The_hash_discoverService_reports_is_trusted_in_any_notation()
    {
        var (issued, _) = WriteVspcFiles(_dir);
        var (client, _, _) = VspcTls.Load(_dir);
        using var users = SelfSigned("CN=VSPC Users", ServerAuth, "localhost");
        await using var server = await Registry.StartAsync(users, requiredClient: issued);
        var hash = string.Join(":", Convert.ToHexString(users.GetCertHash()).ToLowerInvariant().Chunk(2).Select(c => new string(c)));

        // No registry certificate: only the reported hash can make this server trusted.
        using var http = Http(VspcTls.CreateHandler(client, null, hash));
        var seen = await http.SendAsync(Get(server.Https("/whoami")));

        Assert.Equal(issued.Thumbprint, await seen.EnsureSuccessStatusCode().Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_trusted_certificate_is_still_refused_for_the_wrong_host()
    {
        var (issued, _) = WriteVspcFiles(_dir);
        var (client, _, _) = VspcTls.Load(_dir);
        using var elsewhere = SelfSigned("CN=VSPC Plugin gRPC", ServerAuth, "registry.invalid");
        await using var server = await Registry.StartAsync(elsewhere, requiredClient: issued);

        // Both the pinned hash and the "registry" certificate match, but the name does not.
        using var http = Http(VspcTls.CreateHandler(client, elsewhere, Convert.ToHexString(elsewhere.GetCertHash())));

        await Assert.ThrowsAnyAsync<HttpRequestException>(() => http.SendAsync(Get(server.Https("/whoami"))));
    }

    [Fact]
    public async Task A_plain_HTTP_registry_works_unchanged_before_VSPC_9_4()
    {
        await using var server = await Registry.StartAsync(serverCertificate: null, requiredClient: null);

        // The production entry point: the test folder holds no VSPC files, as on VSPC 9.3 and earlier.
        var services = new ServiceCollection().AddLogging();
        services
            .AddGrpcClient<PluginRegistry.PluginRegistryClient>(o => o.Address = server.Http(""))
            .ConfigurePrimaryHttpMessageHandler(() => VspcTls.CreateHandler());
        await using var provider = services.BuildServiceProvider();

        await provider.GetRequiredService<PluginRegistry.PluginRegistryClient>()
            .registerAsync(new PluginRegisterRequest { PluginId = "7A4C3E529D144F6BB7A152AE23C90D11" }).ResponseAsync;

        Assert.Equal("none", server.RegisteredBy);
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>Writes vspc_communication.cer / .p12 the way VSPC does (the .p12 without a password).</summary>
    private static (X509Certificate2 Issued, X509Certificate2 Registry) WriteVspcFiles(string directory)
    {
        var registry = SelfSigned("CN=VSPC Plugin gRPC", ServerAuth, "localhost");
        var issued = SelfSigned("CN=7A4C3E529D144F6BB7A152AE23C90D11", ClientAuth);
        File.WriteAllBytes(Path.Combine(directory, VspcTls.RegistryCertificateFile), registry.Export(X509ContentType.Cert));
        File.WriteAllBytes(Path.Combine(directory, VspcTls.ClientCertificateFile), issued.Export(X509ContentType.Pkcs12));
        return (issued, registry);
    }

    /// <summary>deploy\vspcautotaskplugin\1.5.7\content\any\any\service, as VSPC lays this package out.</summary>
    private string CreateDeployTree(out string deploy)
    {
        deploy = Path.Combine(_dir, "deploy", "vspcautotaskplugin", "1.5.7");
        var service = Path.Combine(deploy, "content", "any", "any", "service");
        Directory.CreateDirectory(service);
        return service;
    }

    private static X509Certificate2 SelfSigned(string subject, string usage, params string[] dnsNames)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid(usage) }, false));
        if (dnsNames.Length > 0)
        {
            var san = new SubjectAlternativeNameBuilder();
            foreach (var name in dnsNames) san.AddDnsName(name);
            if (dnsNames.Contains("localhost"))
            {
                san.AddIpAddress(IPAddress.Loopback);
                san.AddIpAddress(IPAddress.IPv6Loopback);
            }
            request.CertificateExtensions.Add(san.Build());
        }
        using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        // SChannel cannot use an ephemeral key for TLS: round-trip through PFX so the key is persisted.
        return new X509Certificate2(ephemeral.Export(X509ContentType.Pfx), (string?)null, X509KeyStorageFlags.Exportable);
    }

    private static HttpClient Http(HttpMessageHandler handler) => new(handler) { Timeout = TimeSpan.FromSeconds(20) };

    // gRPC always speaks HTTP/2, so the TLS tests do too (ALPN "h2", as against the real registry).
    private static HttpRequestMessage Get(Uri uri) => new(HttpMethod.Get, uri)
    {
        Version = HttpVersion.Version20,
        VersionPolicy = HttpVersionPolicy.RequestVersionExact
    };

    /// <summary>
    /// A loopback stand-in for VSPC's plugin registry: HTTP/2, optionally TLS with a given server certificate, and
    /// optionally requiring exactly one client certificate (as VSPC does with the certificate issued to the package).
    /// Answers /PluginRegistry/register with an empty PluginRegisterReply and /whoami with the client thumbprint.
    /// </summary>
    private sealed class Registry : IAsyncDisposable
    {
        private WebApplication _app = null!;
        private int _port;

        public string? RegisteredBy { get; private set; }

        public Uri Https(string path) => new($"https://localhost:{_port}{path}");
        public Uri Http(string path) => new($"http://localhost:{_port}{path}");

        public static async Task<Registry> StartAsync(X509Certificate2? serverCertificate, X509Certificate2? requiredClient)
        {
            var registry = new Registry();
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0, listen =>
            {
                listen.Protocols = HttpProtocols.Http2;
                if (serverCertificate == null) return; // plain HTTP/2, like the registry before VSPC 9.4
                listen.UseHttps(https =>
                {
                    https.ServerCertificate = serverCertificate;
                    if (requiredClient == null) return;
                    https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                    https.ClientCertificateValidation = (presented, _, _) => presented.Thumbprint == requiredClient.Thumbprint;
                });
            }));

            var app = builder.Build();
            app.MapGet("/whoami", (HttpContext ctx) => ctx.Connection.ClientCertificate?.Thumbprint ?? "none");
            app.MapPost("/PluginRegistry/register", async (HttpContext ctx) =>
            {
                registry.RegisteredBy = ctx.Connection.ClientCertificate?.Thumbprint ?? "none";
                // One gRPC frame: not compressed, length 0 (PluginRegisterReply has no fields), then OK status.
                ctx.Response.ContentType = "application/grpc";
                await ctx.Response.Body.WriteAsync(new byte[5]);
                ctx.Response.AppendTrailer("grpc-status", "0");
            });
            await app.StartAsync();

            registry._app = app;
            registry._port = new Uri(app.Urls.First()).Port;
            return registry;
        }

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }
}
