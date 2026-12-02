using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace DeviceBatteryInfo.Sources.KdeConnect;

internal sealed class KdeConnectIdentity : IDisposable
{
    private readonly string _exported;

    private KdeConnectIdentity(X509Certificate2 certificate, string exported)
    {
        Certificate = certificate;
        _exported = exported;
        DeviceId = certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
    }

    public string DeviceId { get; }

    public X509Certificate2 Certificate { get; }

    public byte[] PublicKey => Certificate.PublicKey.ExportSubjectPublicKeyInfo();

    // The peer rejects us unless the certificate's common name is our device id.
    public static KdeConnectIdentity Create()
    {
        var deviceId = Guid.NewGuid().ToString("N");
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(
            $"CN={deviceId}, O=KDE, OU=Kde connect",
            key,
            HashAlgorithmName.SHA256
        );
        var now = DateTimeOffset.UtcNow;
        using var created = request.CreateSelfSigned(now.AddYears(-1), now.AddYears(10));
        return Import(Convert.ToBase64String(created.Export(X509ContentType.Pfx)));
    }

    // Loaded from PKCS#12 rather than kept as the ephemeral key: SChannel cannot serve TLS with one.
    public static KdeConnectIdentity Import(string exported) =>
        new(X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(exported), password: null), exported);

    public string Export() => _exported;

    public void Dispose() => Certificate.Dispose();
}
