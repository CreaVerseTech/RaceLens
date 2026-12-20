using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace RaceLens.WebRTC;

/// <summary>
/// 浏览器只在安全上下文里给摄像头权限：localhost、https、file://。
/// 手机通过局域网 IP 访问时必须是 https，所以这里生成一张自签名证书。
/// 手机第一次打开会提示「不受信任」，点「高级 → 继续前往」即可。
/// 证书 SAN 覆盖本机所有局域网地址，换网卡不用重新走一遍警告。
/// </summary>
internal static class LocalCertificate
{
    public static X509Certificate2 GetOrCreate(IReadOnlyList<string> lanAddresses)
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RaceLens");
        Directory.CreateDirectory(dir);

        var ips = lanAddresses
            .Where(a => !string.IsNullOrWhiteSpace(a) && IPAddress.TryParse(a, out _))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // 文件名跟着地址走：换了网络就换一张证书，避免旧证书 SAN 里没有新地址
        string safe = ips.Count > 0 ? string.Join("-", ips).Replace('.', '_') : "local";
        string path = Path.Combine(dir, $"cert-{safe}.pfx");

        if (File.Exists(path))
        {
            try
            {
                return new X509Certificate2(File.ReadAllBytes(path), (string?)null, X509KeyStorageFlags.Exportable);
            }
            catch
            {
                try { File.Delete(path); } catch { }
            }
        }

        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=RaceLens", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);

        foreach (string ip in ips)
        {
            if (IPAddress.TryParse(ip, out var parsed)) san.AddIpAddress(parsed);
        }

        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));

        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));

        byte[] pfx = cert.Export(X509ContentType.Pfx);
        File.WriteAllBytes(path, pfx);

        return new X509Certificate2(pfx, (string?)null, X509KeyStorageFlags.Exportable);
    }
}
