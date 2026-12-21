using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace VspcAutotaskPlugin.Vspc;

/// <summary>
/// TLS for the plugin's gRPC connections to VSPC 9.4 and later. VSPC's plugin registry (https://localhost:5017) uses
/// mutual TLS: at install VSPC writes vspc_communication.p12 (the certificate it issued to this plugin package, which
/// the plugin must present) and vspc_communication.cer (the registry's self-signed "CN=VSPC Plugin gRPC" certificate,
/// to trust) into the folder the plugin service runs from. Earlier VSPC versions write neither and use plain HTTP;
/// the handler then changes nothing.
/// </summary>
public static class VspcTls
{
    public const string ClientCertificateFile = "vspc_communication.p12";
    public const string RegistryCertificateFile = "vspc_communication.cer";

    // VSPC writes four per-install credential files (vspc_, service_ and agent_communication.*). None of them is
    // package content: they must never be reported in the registered manifest or served from /content.
    private const string InstallCredentialMarker = "_communication.";

    private static readonly Lazy<(X509Certificate2? Client, X509Certificate2? Registry, List<string> Notes)> Loaded =
        new(() => Load(ResolveDirectory(AppContext.BaseDirectory)));

    /// <summary>What was loaded, for the startup log (never key material).</summary>
    public static IReadOnlyList<string> Notes => Loaded.Value.Notes;

    /// <summary>
    /// Handler for a gRPC connection to VSPC: presents vspc_communication.p12 and trusts a server certificate that passes
    /// normal validation, matches <paramref name="trustedCertificateHash"/> (the SHA-1 hash discoverService returns), or
    /// is exactly vspc_communication.cer. The host name must always match.
    /// </summary>
    public static HttpMessageHandler CreateHandler(string? trustedCertificateHash = null)
    {
        var (client, registry, _) = Loaded.Value;
        return CreateHandler(client, registry, trustedCertificateHash);
    }

    /// <summary>The handler built from explicit certificates; <see cref="CreateHandler(string?)"/> supplies the installed ones.</summary>
    internal static HttpMessageHandler CreateHandler(
        X509Certificate2? client, X509Certificate2? registry, string? trustedCertificateHash)
    {
        var pinnedHash = string.IsNullOrWhiteSpace(trustedCertificateHash)
            ? null
            : new string(trustedCertificateHash.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();

        var ssl = new SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
            {
                if (errors == SslPolicyErrors.None)
                {
                    return true;
                }
                if (certificate == null || errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
                {
                    return false;
                }
                var presented = certificate as X509Certificate2 ?? new X509Certificate2(certificate);
                return (registry != null && presented.Thumbprint == registry.Thumbprint)
                    || (pinnedHash != null && Convert.ToHexString(presented.GetCertHash(HashAlgorithmName.SHA1)) == pinnedHash);
            },
        };
        if (client != null)
        {
            ssl.ClientCertificates = new X509CertificateCollection { client };
            ssl.LocalCertificateSelectionCallback = (_, _, _, _, _) => client;
        }
        return new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5), SslOptions = ssl };
    }

    /// <summary>
    /// True for the credential files VSPC writes at install (vspc_communication.p12/.cer, service_communication.p12,
    /// agent_communication.p12). They sit inside the package's content tree, so the manifest file list and the
    /// /content endpoint must skip them.
    /// </summary>
    public static bool IsInstallCredentialFile(string? path) =>
        !string.IsNullOrEmpty(path)
        && Path.GetFileName(path).Contains(InstallCredentialMarker, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The folder VSPC wrote the credential files to. That is the folder the service runs from, which for this package
    /// is content\any\any\service four levels below the deploy folder; the search continues up to the deploy folder
    /// (the first ancestor holding the package's "content" tree) in case VSPC wrote them there, and goes no higher.
    /// </summary>
    internal static string ResolveDirectory(string startDirectory)
    {
        // AppContext.BaseDirectory ends with a separator; drop it so every result reads the same in the log.
        var start = Path.TrimEndingDirectorySeparator(Path.GetFullPath(startDirectory));
        string? directory = start;
        for (var level = 0; level <= 5 && directory != null; level++)
        {
            if (File.Exists(Path.Combine(directory, ClientCertificateFile))
                || File.Exists(Path.Combine(directory, RegistryCertificateFile)))
            {
                return directory;
            }
            if (Directory.Exists(Path.Combine(directory, "content")))
            {
                break; // reached the deploy folder: nothing above it belongs to this package
            }
            directory = Path.GetDirectoryName(directory);
        }
        return start;
    }

    internal static (X509Certificate2? Client, X509Certificate2? Registry, List<string> Notes) Load(string directory)
    {
        var notes = new List<string> { $"Credential folder: '{directory}'." };
        X509Certificate2? client = null, registry = null;

        var clientPath = Path.Combine(directory, ClientCertificateFile);
        if (File.Exists(clientPath))
        {
            try
            {
                client = ImportPfx(File.ReadAllBytes(clientPath)).FirstOrDefault(c => c.HasPrivateKey);
                notes.Add(client == null
                    ? $"{ClientCertificateFile} has no certificate with a private key."
                    : $"{ClientCertificateFile}: {client.Subject} ({client.Thumbprint}), presented to VSPC.");
            }
            catch (Exception ex)
            {
                notes.Add($"{ClientCertificateFile} could not be read: {ex.GetType().Name}: {ex.Message}");
            }
        }
        else
        {
            notes.Add($"{ClientCertificateFile} is not in '{directory}' (expected before VSPC 9.4).");
        }

        var registryPath = Path.Combine(directory, RegistryCertificateFile);
        if (File.Exists(registryPath))
        {
            try
            {
                registry = new X509Certificate2(File.ReadAllBytes(registryPath));
                notes.Add($"{RegistryCertificateFile}: {registry.Subject} ({registry.Thumbprint}), trusted.");
            }
            catch (Exception ex)
            {
                notes.Add($"{RegistryCertificateFile} could not be read: {ex.GetType().Name}: {ex.Message}");
            }
        }
        else
        {
            notes.Add($"{RegistryCertificateFile} is not in '{directory}' (expected before VSPC 9.4).");
        }
        return (client, registry, notes);
    }

    // VSPC writes the .p12 without a password; an empty password is tried as well.
    private static List<X509Certificate2> ImportPfx(byte[] bytes)
    {
        foreach (var password in new[] { null, string.Empty })
        {
            try
            {
                var collection = new X509Certificate2Collection();
                collection.Import(bytes, password, X509KeyStorageFlags.DefaultKeySet);
                return collection.Cast<X509Certificate2>().ToList();
            }
            catch (CryptographicException) when (password == null)
            {
            }
        }
        return new List<X509Certificate2>();
    }
}
