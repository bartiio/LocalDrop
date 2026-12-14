using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace BetterLocalSend.Core.Security;

/// <summary>
/// Manages the local ECDSA P-256 X.509 certificate and TOFU peer fingerprint verification.
/// </summary>
public sealed class CertificateService
{
    private readonly ConcurrentDictionary<string, string> _pinnedPeerFingerprints = new(StringComparer.Ordinal);

    public CertificateService(string? appDataBaseDir = null)
    {
        string baseDir = string.IsNullOrWhiteSpace(appDataBaseDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BetterLocalSend")
            : appDataBaseDir;

        Directory.CreateDirectory(baseDir);
        CertificatePath = Path.Combine(baseDir, "cert.pfx");

        Certificate = LoadOrCreateCertificate(CertificatePath);
        Fingerprint = ComputeFingerprint(Certificate);
        FormattedFingerprint = FormatFingerprint(Fingerprint);
    }

    public X509Certificate2 Certificate { get; }
    public string CertificatePath { get; }
    public string Fingerprint { get; }
    public string FormattedFingerprint { get; }

    public static string ComputeFingerprint(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        byte[] hash = SHA256.HashData(certificate.RawData);
        return Convert.ToHexString(hash);
    }

    public static string NormalizeFingerprint(string? fingerprint)
    {
        if (string.IsNullOrWhiteSpace(fingerprint))
        {
            return string.Empty;
        }

        Span<char> buffer = stackalloc char[fingerprint.Length];
        int written = 0;
        foreach (char ch in fingerprint)
        {
            if (ch is ':' or '-' or ' ' or '\t' or '\r' or '\n')
            {
                continue;
            }

            buffer[written++] = char.ToUpperInvariant(ch);
        }

        return new string(buffer[..written]);
    }

    public bool VerifyPeerCertificate(string? peerKey, X509Certificate2? remoteCertificate, string? expectedFingerprint = null)
    {
        if (remoteCertificate is null)
        {
            return false;
        }

        string actual = ComputeFingerprint(remoteCertificate);

        if (!string.IsNullOrWhiteSpace(expectedFingerprint))
        {
            string normalizedExpected = NormalizeFingerprint(expectedFingerprint);
            if (!string.Equals(actual, normalizedExpected, StringComparison.Ordinal))
            {
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(peerKey))
        {
            bool matched = true;
            _pinnedPeerFingerprints.AddOrUpdate(
                peerKey,
                actual,
                (_, existing) =>
                {
                    if (!string.Equals(existing, actual, StringComparison.Ordinal))
                    {
                        matched = false;
                    }

                    return existing;
                });

            if (!matched)
            {
                return false;
            }
        }

        return true;
    }

    public void PinFingerprint(string peerKey, string fingerprint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(peerKey);
        string normalized = NormalizeFingerprint(fingerprint);
        if (string.IsNullOrEmpty(normalized))
        {
            throw new ArgumentException("Fingerprint cannot be empty.", nameof(fingerprint));
        }

        _pinnedPeerFingerprints[peerKey] = normalized;
    }

    public bool TryGetPinnedFingerprint(string peerKey, out string? fingerprint)
    {
        if (string.IsNullOrWhiteSpace(peerKey))
        {
            fingerprint = null;
            return false;
        }

        return _pinnedPeerFingerprints.TryGetValue(peerKey, out fingerprint);
    }

    public void ClearPinnedFingerprint(string peerKey)
    {
        if (!string.IsNullOrWhiteSpace(peerKey))
        {
            _pinnedPeerFingerprints.TryRemove(peerKey, out _);
        }
    }

    private static string FormatFingerprint(string normalizedHex)
    {
        if (string.IsNullOrEmpty(normalizedHex))
        {
            return string.Empty;
        }

        return string.Join(':', Enumerable.Range(0, normalizedHex.Length / 2)
            .Select(i => normalizedHex.Substring(i * 2, 2)));
    }

    private static X509Certificate2 LoadOrCreateCertificate(string certPath)
    {
        const X509KeyStorageFlags flags = X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet;

        if (File.Exists(certPath))
        {
            return X509CertificateLoader.LoadPkcs12FromFile(certPath, string.Empty, flags);
        }

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=BetterLocalSend", ecdsa, HashAlgorithmName.SHA256);

        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(
                new OidCollection
                {
                    new("1.3.6.1.5.5.7.3.1"), // Server Authentication
                    new("1.3.6.1.5.5.7.3.2")  // Client Authentication
                },
                false));

        var sanBuilder = new SubjectAlternativeNameBuilder();
        sanBuilder.AddDnsName("localhost");
        sanBuilder.AddIpAddress(IPAddress.Loopback);
        sanBuilder.AddIpAddress(IPAddress.IPv6Loopback);

        if (!string.IsNullOrWhiteSpace(Environment.MachineName))
        {
            try
            {
                sanBuilder.AddDnsName(Environment.MachineName);
            }
            catch
            {
                // Ignore invalid machine name DNS edge cases.
            }
        }

        var seenIps = new HashSet<IPAddress> { IPAddress.Loopback, IPAddress.IPv6Loopback };
        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                IPInterfaceProperties props = ni.GetIPProperties();
                foreach (UnicastIPAddressInformation unicast in props.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetwork &&
                        seenIps.Add(unicast.Address))
                    {
                        sanBuilder.AddIpAddress(unicast.Address);
                    }
                }
            }
        }
        catch
        {
            // Continue with localhost/loopback SANs if network enumeration fails.
        }

        request.CertificateExtensions.Add(sanBuilder.Build());

        DateTimeOffset now = DateTimeOffset.UtcNow;
        using X509Certificate2 generated = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(5));
        byte[] pfxBytes = generated.Export(X509ContentType.Pfx, string.Empty);

        string tempPath = $"{certPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(tempPath, pfxBytes);
            File.Move(tempPath, certPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // Ignore temp file cleanup failures.
                }
            }
        }

        return X509CertificateLoader.LoadPkcs12FromFile(certPath, string.Empty, flags);
    }
}
