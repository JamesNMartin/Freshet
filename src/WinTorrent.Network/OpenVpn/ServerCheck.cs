using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace WinTorrent.Network.OpenVpn;

/// <summary>Decides whether a VPN server is the one the file describes. Only the file's own authority counts, never those of Windows.</summary>
static class ServerCheck
{
    public static X509ChainPolicy Policy(OpenVpnProfile profile)
    {
        // Nothing may be fetched while checking: that would be a request over the computer's own connection.
        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck,
            DisableCertificateDownloads = true,
        };
        policy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1")); // must be a server, so another customer cannot pose as one
        if (profile.Ca is { } ca)
        {
            var all = new X509Certificate2Collection();
            try
            {
                all.ImportFromPem(ca);
            }
            catch (CryptographicException)
            {
            }
            if (all.Count == 0)
                throw new VpnException("BAD_FILE", "The certificate authority in the file is damaged.");
            foreach (var certificate in all)
                (certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData) ? policy.CustomTrustStore : policy.ExtraStore).Add(certificate);
            // Some files carry only an intermediate authority, which then has to be trusted as it is.
            if (policy.CustomTrustStore.Count == 0)
            {
                policy.CustomTrustStore.AddRange(all);
                policy.VerificationFlags |= X509VerificationFlags.AllowUnknownCertificateAuthority;
            }
        }
        return policy;
    }

    /// <summary>Null if the server is fine, otherwise what is wrong with it.</summary>
    public static string? Problem(OpenVpnProfile profile, X509Certificate2? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (certificate is null)
            return "it did not show a certificate";
        if (profile.Fingerprints.Count > 0)
            return profile.Fingerprints.Contains(certificate.GetCertHashString(HashAlgorithmName.SHA256)) ? null : "its fingerprint is not the one in the file";
        // OpenVPN compares names itself, with the rule in the file, so the usual host name check does not apply.
        if ((errors & ~SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
        {
            var status = chain?.ChainStatus.Aggregate(X509ChainStatusFlags.NoError, (all, s) => all | s.Status) ?? X509ChainStatusFlags.UntrustedRoot;
            return status.HasFlag(X509ChainStatusFlags.NotTimeValid) ? "its certificate has expired"
                : status.HasFlag(X509ChainStatusFlags.NotValidForUsage) ? "its certificate is not meant for a server"
                : "its certificate was not issued by the authority in the file";
        }
        if (chain is null || !Anchored(profile, chain))
            return "its certificate was not issued by the authority in the file";
        return NameMatches(profile, certificate) ? null : $"its certificate is for \"{certificate.GetNameInfo(X509NameType.SimpleName, false)}\", not the name in the file";
    }

    static bool Anchored(OpenVpnProfile profile, X509Chain chain)
    {
        var trusted = new X509Certificate2Collection();
        trusted.ImportFromPem(profile.Ca);
        return chain.ChainElements.Skip(1).Any(e => trusted.Any(t => t.RawDataMemory.Span.SequenceEqual(e.Certificate.RawDataMemory.Span)));
    }

    internal static bool NameMatches(OpenVpnProfile profile, X509Certificate2 certificate)
    {
        if (profile.VerifyName is not { } wanted)
            return true;
        var common = certificate.SubjectName.EnumerateRelativeDistinguishedNames(reversed: false)
            .Where(n => !n.HasMultipleElements && n.GetSingleElementType().Value == "2.5.4.3").Select(n => n.GetSingleElementValue()).LastOrDefault() ?? "";
        return profile.VerifyNameType switch
        {
            "name" => common == wanted,
            "name-prefix" => common.StartsWith(wanted, StringComparison.Ordinal),
            _ => Subject(certificate) == wanted,
        };
    }

    /// <summary>The subject the way OpenVPN writes it: in the order of the certificate, separated by a comma and a space.</summary>
    static string Subject(X509Certificate2 certificate)
        => string.Join(", ", certificate.SubjectName.EnumerateRelativeDistinguishedNames(reversed: false).Where(n => !n.HasMultipleElements).Select(n => n.GetSingleElementType().Value switch
        {
            "2.5.4.3" => "CN", "2.5.4.6" => "C", "2.5.4.7" => "L", "2.5.4.8" => "ST", "2.5.4.10" => "O", "2.5.4.11" => "OU", "2.5.4.41" => "name",
            "2.5.4.5" => "serialNumber", "1.2.840.113549.1.9.1" => "emailAddress", var other => other,
        } + "=" + n.GetSingleElementValue()));
}
