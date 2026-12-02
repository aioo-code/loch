using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace LanDeviceBridge.Host;

public static class DevelopmentCertificate
{
    public static string Create(string directory, IPAddress address, string? password)
    {
        var rootPath = Path.Combine(directory, "bridge-root.cer");
        var serverPath = Path.Combine(directory, "bridge.pfx");
        if (File.Exists(rootPath) || File.Exists(serverPath))
            throw new IOException("Certificate output already exists. Choose another directory.");

        Directory.CreateDirectory(directory);
        var now = DateTimeOffset.UtcNow;
        using var rootKey = RSA.Create(2048);
        var root = new CertificateRequest("CN=LAN Device Bridge Development", rootKey,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        root.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        root.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        root.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(root.PublicKey, false));
        using var issuer = root.CreateSelfSigned(now.AddHours(-1), now.AddDays(14));

        using var serverKey = RSA.Create(2048);
        var server = new CertificateRequest("CN=LAN Device Bridge", serverKey,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(address);
        server.CertificateExtensions.Add(names.Build());
        server.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        server.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        server.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        server.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(
            issuer, includeKeyIdentifier: true, includeIssuerAndSerial: false));

        using var publicCertificate = server.Create(issuer, now.AddMinutes(-5), now.AddDays(7),
            RandomNumberGenerator.GetBytes(16));
        using var certificate = publicCertificate.CopyWithPrivateKey(serverKey);
        File.WriteAllBytes(serverPath, certificate.Export(X509ContentType.Pfx, password));
        File.WriteAllBytes(rootPath, issuer.Export(X509ContentType.Cert));
        return Path.GetFullPath(rootPath);
    }
}
